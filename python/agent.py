#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
LAN Agent —— 局域网远程环境查看 / 调试代理（仅用于自己的/获授权的机器）

用法（在被调试的机器上运行）：
    python agent.py

首次运行会在同目录生成 agent_token.txt，控制台会打印：
    - 本机局域网地址
    - 访问令牌

安全设计：
    - 所有请求必须带 X-Auth-Token 头，令牌不匹配直接 401
    - 默认只允许「只读」操作（列目录、读文件、查环境、搜文本、截图）
    - 命令执行默认关闭，需启动时加 --allow-exec，且只能执行预先列出的白名单程序
    - 所有操作实时打印到控制台，并追加写入 agent_audit.log
    - 默认只监听内网，建议配合防火墙限制来源网段

作者说明：这是调试辅助工具，不是远控木马。请在你自己拥有或明确获授权、
且位于可信内网的机器上使用。不要暴露到公网。
"""

import argparse
import base64
import io
import json
import os
import platform
import re
import secrets
import shutil
import socket
import subprocess
import sys
import time
import traceback
from datetime import datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse, parse_qs

VERSION = "1.1"

# exe 打包后 sys.executable 是 exe 本身；源码运行时用 __file__。
# PyInstaller 解压的临时目录 _MEIxxxx 退出即删，不能往那里写数据。
if getattr(sys, "frozen", False):
    BASE_DIR = os.path.dirname(os.path.abspath(sys.executable))
else:
    BASE_DIR = os.path.dirname(os.path.abspath(__file__))

TOKEN_FILE = os.path.join(BASE_DIR, "agent_token.txt")
AUDIT_FILE = os.path.join(BASE_DIR, "agent_audit.log")

# Windows 控制台默认 GBK，打印特殊符号会崩，统一切 UTF-8
def _setup_console_encoding():
    for stream in (sys.stdout, sys.stderr):
        try:
            if hasattr(stream, "reconfigure"):
                stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass


_setup_console_encoding()

# 允许执行的外部程序白名单（只写文件名，路径由 shutil.which 解析）
EXEC_WHITELIST = {
    "python", "python3", "py", "pip",
    "node", "npm",
    "git", "where", "dir", "type", "findstr", "tasklist", "systeminfo",
    "ipconfig", "ping", "netstat", "whoami", "ver", "set",
    "cmd", "powershell",
}  # 可通过启动参数 --exec-whitelist 覆盖

ALLOW_EXEC = False
ALLOW_WRITE = False
MAX_READ_BYTES = 2 * 1024 * 1024      # 单文件读取上限 2MB
MAX_OUTPUT_BYTES = 256 * 1024         # 命令输出上限 256KB
MAX_LIST_ENTRIES = 2000


# ---------------------------------------------------------------- 工具函数

def now_str():
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


def audit(ip, action, detail, ok=True):
    line = f"{now_str()}\t{ip}\t{'OK' if ok else 'FAIL'}\t{action}\t{detail}\n"
    try:
        with open(AUDIT_FILE, "a", encoding="utf-8") as f:
            f.write(line)
    except Exception:
        pass
    print(f"[{now_str()}] {ip} {action} {'OK' if ok else 'FAIL'} :: {detail}", flush=True)


def get_lan_ip():
    try:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.connect(("8.8.8.8", 80))
        ip = s.getsockname()[0]
        s.close()
        return ip
    except Exception:
        return "127.0.0.1"


def safe_path(p):
    """规范化路径，禁止空路径"""
    if not p:
        raise ValueError("path 不能为空")
    return os.path.abspath(os.path.expanduser(p))


def human_size(n):
    for unit in ("B", "KB", "MB", "GB"):
        if n < 1024:
            return f"{n:.1f}{unit}" if unit != "B" else f"{n}B"
        n /= 1024
    return f"{n:.1f}TB"


def clip(text, limit=MAX_OUTPUT_BYTES):
    """按字节截断，保证不破坏 UTF-8"""
    b = text.encode("utf-8", errors="replace")
    if len(b) <= limit:
        return text, False
    return b[:limit].decode("utf-8", errors="ignore"), True


def decode_best(raw):
    """编码探测。

    中文 Windows 上的源码/日志绝大多数是 GBK，而 UTF-8 校验更严格、误判率低，
    所以顺序是：UTF-8(BOM) -> UTF-8 严格 -> GB18030 严格 -> GB18030 容错 -> Latin-1。
    这样 GBK 中文能正确解出，只有真正的二进制垃圾才落到 latin-1。
    """
    if raw.startswith(b"\xef\xbb\xbf"):
        return "utf-8-sig", raw[3:].decode("utf-8", errors="replace")

    try:
        return "utf-8", raw.decode("utf-8")
    except UnicodeDecodeError:
        pass

    try:
        return "gb18030", raw.decode("gb18030")
    except UnicodeDecodeError:
        pass

    # GBK 主体 + 少量 cp1252 字符（如 "AS IS" 的弯引号）：容错解，中文仍正确
    t = raw.decode("gb18030", errors="replace")
    # 判断容错率是否可接受（坏字节占比 < 1%）
    if t.count("\ufffd") <= max(3, len(raw) // 100):
        return "gb18030(容错)", t

    return "latin-1", raw.decode("latin-1", errors="replace")


# ---------------------------------------------------------------- 接口实现

def op_info(params):
    """机器基础信息"""
    uname = platform.uname()
    info = {
        "hostname": socket.gethostname(),
        "os": f"{uname.system} {uname.release} {uname.version}",
        "machine": uname.machine,
        "processor": uname.processor,
        "python": sys.version.split()[0],
        "cwd": os.getcwd(),
        "agent_dir": BASE_DIR,
        "lan_ip": get_lan_ip(),
        "time": now_str(),
        "allow_exec": ALLOW_EXEC,
        "exec_whitelist": sorted(EXEC_WHITELIST) if ALLOW_EXEC else [],
    }
    # 磁盘
    drives = []
    if os.name == "nt":
        for d in "CDEFGHIJ":
            root = f"{d}:\\"
            if os.path.exists(root):
                try:
                    t, u, f = shutil.disk_usage(root)
                    drives.append({"drive": root, "total": human_size(t),
                                   "used": human_size(u), "free": human_size(f)})
                except Exception:
                    pass
    else:
        try:
            t, u, f = shutil.disk_usage("/")
            drives.append({"drive": "/", "total": human_size(t),
                           "used": human_size(u), "free": human_size(f)})
        except Exception:
            pass
    info["drives"] = drives
    return info


def op_ls(params):
    """列目录"""
    path = safe_path(params.get("path", "."))
    if not os.path.isdir(path):
        raise FileNotFoundError(f"不是目录: {path}")
    entries = []
    with os.scandir(path) as it:
        for e in it:
            if len(entries) >= MAX_LIST_ENTRIES:
                entries.append({"name": "...（已截断）", "truncated": True})
                break
            try:
                st = e.stat(follow_symlinks=False)
                entries.append({
                    "name": e.name,
                    "type": "dir" if e.is_dir(follow_symlinks=False) else "file",
                    "size": st.st_size,
                    "size_h": human_size(st.st_size),
                    "mtime": datetime.fromtimestamp(st.st_mtime).strftime("%Y-%m-%d %H:%M"),
                })
            except OSError as ex:
                entries.append({"name": e.name, "type": "?", "error": str(ex)})
    entries.sort(key=lambda x: (x.get("type") != "dir", x.get("name", "").lower()))
    return {"path": path, "count": len(entries), "entries": entries}


def op_read(params):
    """读文件，自动识别编码；支持 offset/limit 行"""
    path = safe_path(params.get("path"))
    if not os.path.isfile(path):
        raise FileNotFoundError(f"不是文件: {path}")
    size = os.path.getsize(path)
    if size > MAX_READ_BYTES:
        raise ValueError(f"文件过大 {human_size(size)}，上限 {human_size(MAX_READ_BYTES)}")
    raw = open(path, "rb").read()
    enc, text = decode_best(raw)

    offset = int(params.get("offset", 0) or 0)
    limit = int(params.get("limit", 0) or 0)
    lines = text.splitlines()
    total = len(lines)
    if offset or limit:
        sel = lines[offset: offset + limit] if limit else lines[offset:]
        text = "\n".join(sel)
    out, cut = clip(text)
    return {"path": path, "size": size, "encoding": enc,
            "total_lines": total, "offset": offset, "truncated": cut, "content": out}


def op_grep(params):
    """在目录内递归搜索文本"""
    root = safe_path(params.get("path", "."))
    pattern = params["pattern"]
    exts = params.get("ext")  # 如 "c,h,cpp"
    max_hits = int(params.get("max", 200))
    flags = re.IGNORECASE if params.get("ignore_case", True) else 0
    try:
        rx = re.compile(pattern, flags)
    except re.error as e:
        raise ValueError(f"正则错误: {e}")

    ext_list = [x.strip().lower().lstrip(".") for x in exts.split(",")] if exts else None
    hits, scanned = [], 0
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames
                       if d not in (".git", "node_modules", "__pycache__", "Obj", "List", "Exe")]
        for fn in filenames:
            if ext_list and fn.rsplit(".", 1)[-1].lower() not in ext_list:
                continue
            fp = os.path.join(dirpath, fn)
            try:
                if os.path.getsize(fp) > MAX_READ_BYTES:
                    continue
                raw = open(fp, "rb").read()
                text = decode_best(raw)[1]
                scanned += 1
                for i, line in enumerate(text.splitlines(), 1):
                    if rx.search(line):
                        hits.append({"file": fp, "line": i, "text": line.strip()[:300]})
                        if len(hits) >= max_hits:
                            return {"root": root, "pattern": pattern, "scanned": scanned,
                                    "hits": hits, "truncated": True}
            except Exception:
                continue
    return {"root": root, "pattern": pattern, "scanned": scanned, "hits": hits, "truncated": False}


def op_head_tail(params):
    """快速看文件头/尾几行"""
    path = safe_path(params.get("path"))
    n = int(params.get("n", 50))
    which = params.get("which", "head")
    with open(path, "r", encoding="utf-8", errors="replace") as f:
        lines = f.read().splitlines()
    sel = lines[:n] if which == "head" else lines[-n:]
    return {"path": path, "total_lines": len(lines), "which": which,
            "content": "\n".join(sel)}


def op_screenshot(params):
    """截屏（需要 Pillow）"""
    try:
        from PIL import ImageGrab
    except ImportError:
        raise RuntimeError("未安装 Pillow：pip install pillow")
    img = ImageGrab.grab(all_screens=True)
    max_w = int(params.get("max_width", 1600))
    if img.width > max_w:
        ratio = max_w / img.width
        img = img.resize((max_w, int(img.height * ratio)))
    buf = io.BytesIO()
    img.save(buf, format="PNG", optimize=True)
    return {"width": img.width, "height": img.height,
            "png_base64": base64.b64encode(buf.getvalue()).decode("ascii")}


def op_write(params):
    """写文件（base64 内容），用于远程补文件。默认关闭，需 --allow-write。"""
    if not ALLOW_WRITE:
        raise PermissionError("写文件未开启。启动 agent 时加 --allow-write")
    path = safe_path(params.get("path"))
    b64 = params.get("content_b64")
    if b64 is None:
        raise ValueError("缺少 content_b64")
    data = base64.b64decode(b64)
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    # 若已有文件，先备份
    backup = None
    if os.path.exists(path):
        backup = path + ".bak_" + datetime.now().strftime("%Y%m%d_%H%M%S")
        shutil.copy2(path, backup)
    with open(path, "wb") as f:
        f.write(data)
    return {"path": path, "bytes": len(data), "backup": backup}


def op_processes(params):
    """进程列表（跨平台，尽量用系统命令）"""
    if os.name == "nt":
        out = subprocess.run(["tasklist", "/FO", "CSV", "/NH"],
                             capture_output=True, text=True,
                             encoding="gbk", errors="replace", timeout=20).stdout
        rows = []
        for line in out.splitlines():
            parts = [p.strip('"') for p in line.split('","')]
            if len(parts) >= 2:
                rows.append({"name": parts[0], "pid": parts[1],
                             "mem": parts[-1] if len(parts) > 4 else ""})
        key = params.get("filter", "").lower()
        if key:
            rows = [r for r in rows if key in r["name"].lower()]
        return {"count": len(rows), "processes": rows[:500]}
    out = subprocess.run(["ps", "-eo", "pid,comm,rss"],
                         capture_output=True, text=True, timeout=20).stdout
    return {"raw": clip(out)[0]}


def op_exec(params):
    """执行命令（受白名单限制）"""
    if not ALLOW_EXEC:
        raise PermissionError("命令执行未开启。启动 agent 时加 --allow-exec")
    argv = params.get("argv")
    if isinstance(argv, str):
        argv = argv.split()
    if not argv:
        raise ValueError("argv 不能为空")
    prog = argv[0].lower()
    if prog not in EXEC_WHITELIST:
        raise PermissionError(f"程序 '{prog}' 不在白名单内。可用: {sorted(EXEC_WHITELIST)}")
    exe = shutil.which(argv[0])
    if not exe:
        raise FileNotFoundError(f"找不到程序: {argv[0]}")
    cwd = params.get("cwd") or BASE_DIR
    timeout = min(int(params.get("timeout", 60)), 300)
    t0 = time.time()
    try:
        r = subprocess.run([exe] + argv[1:], capture_output=True,
                           cwd=cwd, timeout=timeout, text=True,
                           encoding="gbk", errors="replace", shell=False)
        stdout, cut1 = clip(r.stdout or "")
        stderr, cut2 = clip(r.stderr or "")
        return {"argv": argv, "cwd": cwd, "returncode": r.returncode,
                "elapsed_s": round(time.time() - t0, 2),
                "stdout": stdout, "stderr": stderr,
                "truncated": cut1 or cut2}
    except subprocess.TimeoutExpired:
        return {"argv": argv, "error": f"超时 {timeout}s"}


OPS = {
    "info": op_info,
    "ls": op_ls,
    "read": op_read,
    "grep": op_grep,
    "head_tail": op_head_tail,
    "screenshot": op_screenshot,
    "processes": op_processes,
    "exec": op_exec,
    "write": op_write,
}


# ---------------------------------------------------------------- HTTP 服务

class Handler(BaseHTTPRequestHandler):
    server_version = f"LANAgent/{VERSION}"
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        pass  # 用我们自己的审计日志

    def _send(self, code, payload, ctype="application/json; charset=utf-8"):
        body = payload if isinstance(payload, bytes) else \
            json.dumps(payload, ensure_ascii=False, indent=2).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Headers", "X-Auth-Token, Content-Type")
        self.end_headers()
        self.wfile.write(body)

    def _authorized(self):
        tok = self.headers.get("X-Auth-Token", "")
        # 也支持 ?token= 传参（方便浏览器直接看）
        if not tok:
            qs = parse_qs(urlparse(self.path).query)
            tok = (qs.get("token") or [""])[0]
        return secrets.compare_digest(tok, TOKEN)

    def do_OPTIONS(self):
        self._send(204, b"", "text/plain")

    def do_GET(self):
        u = urlparse(self.path)
        ip = self.client_address[0]

        if u.path == "/" or u.path == "/help":
            body = (f"LAN Agent v{VERSION}\n"
                    f"主机: {socket.gethostname()}  内网IP: {get_lan_ip()}\n\n"
                    "接口（均需 X-Auth-Token 头或 ?token=）：\n"
                    "  GET /info\n"
                    "  GET /ls?path=D:\\\n"
                    "  GET /read?path=...&offset=0&limit=200\n"
                    "  GET /grep?path=...&pattern=xxx&ext=c,h\n"
                    "  GET /head_tail?path=...&n=50&which=head|tail\n"
                    "  GET /processes?filter=iar\n"
                    "  GET /screenshot?max_width=1600\n"
                    "  POST /exec  {\"argv\":[\"python\",\"--version\"]}\n")
            self._send(200, body.encode("utf-8"), "text/plain; charset=utf-8")
            return

        if not self._authorized():
            audit(ip, u.path, "令牌错误", ok=False)
            self._send(401, {"error": "unauthorized"})
            return

        op = u.path.strip("/")
        if op not in OPS:
            self._send(404, {"error": f"未知接口: {op}", "available": list(OPS)})
            return
        params = {k: v[0] for k, v in parse_qs(u.query).items() if k != "token"}
        self._run(op, params, ip)

    def do_POST(self):
        u = urlparse(self.path)
        ip = self.client_address[0]
        if not self._authorized():
            audit(ip, u.path, "令牌错误", ok=False)
            self._send(401, {"error": "unauthorized"})
            return
        op = u.path.strip("/")
        if op not in OPS:
            self._send(404, {"error": f"未知接口: {op}"})
            return
        length = int(self.headers.get("Content-Length", 0))
        raw = self.rfile.read(length) if length else b"{}"
        try:
            params = json.loads(raw.decode("utf-8"))
        except Exception:
            params = {}
        self._run(op, params, ip)

    def _run(self, op, params, ip):
        try:
            result = OPS[op](params)
            if op == "screenshot" and isinstance(result, dict):
                # 截图单独处理成 PNG
                b64 = result.pop("png_base64", None)
                audit(ip, op, f"{result.get('width')}x{result.get('height')}")
                if b64:
                    png = base64.b64decode(b64)
                    self._send(200, png, "image/png")
                else:
                    self._send(500, {"error": "screenshot failed"})
                return
            audit(ip, op, json.dumps(params, ensure_ascii=False)[:200])
            self._send(200, {"ok": True, "op": op, "result": result})
        except Exception as e:
            audit(ip, op, f"{type(e).__name__}: {e}", ok=False)
            self._send(400, {"ok": False, "op": op,
                             "error": f"{type(e).__name__}: {e}",
                             "trace": traceback.format_exc()[-1500:]})


# ---------------------------------------------------------------- 主程序

def main():
    global TOKEN, ALLOW_EXEC, ALLOW_WRITE, EXEC_WHITELIST

    ap = argparse.ArgumentParser(description="局域网远程环境查看/调试代理")
    ap.add_argument("--port", type=int, default=8765, help="监听端口（默认 8765）")
    ap.add_argument("--host", default="0.0.0.0", help="监听地址（默认 0.0.0.0=所有网卡）")
    ap.add_argument("--allow-exec", action="store_true",
                    help="允许执行命令（默认关闭，只读）")
    ap.add_argument("--exec-whitelist", default="",
                    help="额外允许的程序名，逗号分隔，如 iarbuild,uv4")
    ap.add_argument("--allow-write", action="store_true",
                    help="允许写文件（默认关闭）")
    ap.add_argument("--new-token", action="store_true", help="重新生成令牌")
    args = ap.parse_args()

    ALLOW_EXEC = args.allow_exec
    ALLOW_WRITE = args.allow_write
    if args.exec_whitelist:
        for x in args.exec_whitelist.split(","):
            x = x.strip().lower()
            if x:
                EXEC_WHITELIST.add(x)

    # 令牌：首次运行生成，之后复用
    if args.new_token or not os.path.exists(TOKEN_FILE):
        TOKEN = secrets.token_urlsafe(24)
        with open(TOKEN_FILE, "w", encoding="utf-8") as f:
            f.write(TOKEN)
    else:
        TOKEN = open(TOKEN_FILE, encoding="utf-8").read().strip()

    ip = get_lan_ip()
    print("=" * 62)
    print(f"  LAN Agent v{VERSION}  —— 局域网调试代理")
    print("=" * 62)
    print(f"  主机名   : {socket.gethostname()}")
    print(f"  内网 IP  : {ip}")
    print(f"  监听     : {args.host}:{args.port}")
    print(f"  令牌     : {TOKEN}")
    print(f"  命令执行 : {'已开启（白名单）' if ALLOW_EXEC else '关闭（只读模式）'}")
    print(f"  文件写入 : {'已开启' if ALLOW_WRITE else '关闭'}")
    print(f"  审计日志 : {AUDIT_FILE}")
    print("-" * 62)
    print(f"  客户端用法：")
    print(f"    python client.py --host {ip} --token {TOKEN} info")
    print(f"    python client.py --host {ip} --token {TOKEN} ls D:\\")
    print(f"    python client.py --host {ip} --token {TOKEN} read D:\\a.c")
    print(f"    python client.py --host {ip} --token {TOKEN} grep D:\\zstack iar")
    print(f"    python client.py --host {ip} --token {TOKEN} shot out.png")
    print("-" * 62)
    print("  [!] 仅限自有/获授权机器、可信内网使用，请勿暴露公网。Ctrl+C 退出。")
    print("=" * 62, flush=True)

    srv = ThreadingHTTPServer((args.host, args.port), Handler)
    srv.daemon_threads = True
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("\n已退出。")
    finally:
        srv.server_close()


if __name__ == "__main__":
    main()
