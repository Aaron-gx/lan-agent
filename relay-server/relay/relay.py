#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
LAN Agent Relay v2.1 —— 公网中转（单端口模式）

协议（Agent <-> Relay 长连接）:
    1. 注册:   Agent 直接发 JSON（无长度头），Relay 靠首字节 '{' 区分
    2. 请求:   Relay 发裸 HTTP 请求字节（头 + Content-Length body）
    3. 响应:   Agent 回裸 HTTP 响应字节
    4. 存活:   Relay 对空闲 >180s 的 Agent 发 GET /ping 探活，失败即从列表移除

Client <-> Relay:
    GET/POST http://<server>:8800/a/<agent名>/<操作>?参数&token=<agent令牌>
    GET      http://<server>:8800/a/x?key=<共享密钥>          在线列表
    GET      http://<server>:8800/a/_admin/stats?key=<密钥>    统计
    GET      http://<server>:8800/a/_admin/kick?key=<密钥>&name=<名>  踢下线

v2.1 变更:
    - /a/x 需要共享密钥（以前裸奔，任何人可枚举在线机器名）
    - 空闲 Agent 探活，幽灵条目自动清理
    - 大文件下载/上传的客户端超时 30s → 600s
    - 日志带耗时与字节数

部署:
    /opt/lanrelay/relay.py
    systemctl restart lanrelay
"""
import argparse
import hashlib
import hmac
import json
import os
import socket
import socketserver
import sys
import threading
import time
from datetime import datetime

VERSION = "2.1"
MAX_SIZE = 64 * 1024 * 1024
LOG_FILE = "/var/log/lanrelay.log"
RELAY_KEY = ""

AGENT_READ_TIMEOUT = 180      # Agent 长连接读超时（秒）
CLIENT_READ_TIMEOUT = 60      # 客户端请求读取超时
CLIENT_SEND_TIMEOUT = 600     # 客户端响应发送超时（大文件）
PING_IDLE = 180               # 空闲多久开始探活
PING_INTERVAL = 60            # 探活线程间隔
PING_TIMEOUT = 10             # 单次探活等待回包的超时（秒）


def log(msg):
    line = datetime.now().strftime("%Y-%m-%d %H:%M:%S") + "  " + msg
    print(line, flush=True)
    try:
        with open(LOG_FILE, "a", encoding="utf-8") as f:
            f.write(line + "\n")
    except Exception:
        pass


# ---------------------------------------------------------------- 通用 IO
def recv_until(stream, marker, max_size):
    buf = bytearray()
    while marker not in buf:
        chunk = stream.recv(8192)
        if not chunk:
            return None
        buf.extend(chunk)
        if len(buf) > max_size:
            raise ValueError("数据过大")
    return bytes(buf)


def read_json(stream, max_size=65536):
    buf = bytearray()
    while True:
        chunk = stream.recv(4096)
        if not chunk:
            return None
        buf.extend(chunk)
        if len(buf) > max_size:
            raise ValueError("JSON 过大")
        if buf.startswith(b"{") and buf.rstrip().endswith(b"}"):
            try:
                json.loads(bytes(buf).decode("utf-8"))
                return bytes(buf)
            except Exception:
                pass


def parse_http_head(head_bytes):
    try:
        head = head_bytes.decode("latin-1")
    except Exception:
        head = ""
    lines = head.replace("\r\n", "\n").split("\n")
    first = lines[0].split(" ") if lines else []
    if len(first) < 2:
        return None

    method, target = first[0], first[1]
    path = target.split("?")[0]
    query = target.split("?", 1)[1] if "?" in target else ""

    headers = {}
    for ln in lines[1:]:
        if ":" in ln:
            k, v = ln.split(":", 1)
            headers[k.strip().lower()] = v.strip()
    return method, path, query, headers


def query_get(query, key, default=""):
    """从 a=1&b=2 里取一个值（已 URL 解码）"""
    for pair in query.split("&"):
        if not pair:
            continue
        k, _, v = pair.partition("=")
        if unquote(k) == key:
            return unquote(v)
    return default


def unquote(s):
    try:
        from urllib.parse import unquote as _u
        return _u(s, encoding="utf-8", errors="replace")
    except Exception:
        return s


def recv_http(stream):
    """读取完整 HTTP 报文（头 + Content-Length body），请求响应通用"""
    head = recv_until(stream, b"\r\n\r\n", 65536)
    if head is None:
        return None

    sep = head.rindex(b"\r\n\r\n") + 4
    parsed = parse_http_head(head[:sep])
    if parsed is None:
        return None
    _, _, _, headers = parsed

    try:
        clen = int(headers.get("content-length", "0") or 0)
    except Exception:
        clen = 0

    buf = bytearray(head)
    while len(buf) < sep + clen:
        chunk = stream.recv(min(sep + clen - len(buf), 65536))
        if not chunk:
            break
        buf.extend(chunk)
    return bytes(buf)


# ---------------------------------------------------------------- Agent 注册表
class AgentEntry:
    def __init__(self, stream, name, peer, info=None):
        self.stream = stream
        self.name = name
        self.peer = peer
        self.last_seen = time.time()
        self.registered_at = time.time()
        self.lock = threading.Lock()
        self.alive = True
        self.reqs = 0
        self.bytes_out = 0
        self.bytes_in = 0
        info = info or {}
        self.version = str(info.get("version", "?"))
        self.caps = info.get("caps") or []

    def forward(self, http_bytes):
        with self.lock:
            if not self.alive:
                raise IOError("Agent 已断开")
            self.stream.sendall(http_bytes)
            resp = recv_http(self.stream)
            if resp is None:
                self.alive = False
                raise IOError("Agent 无响应")
            self.last_seen = time.time()
            self.reqs += 1
            self.bytes_out += len(http_bytes)
            self.bytes_in += len(resp)
            return resp

    def close(self):
        self.alive = False
        try:
            self.stream.close()
        except Exception:
            pass


AGENTS = {}
AGENTS_LOCK = threading.Lock()
START_AT = time.time()


# ---------------------------------------------------------------- 探活线程
def drop_agent(name, entry, why):
    """摘除条目。必须确认要摘的还是同一个对象，避免把刚重连上来的新连接误删。"""
    with AGENTS_LOCK:
        if AGENTS.get(name) is not entry:
            return False
        AGENTS.pop(name, None)
    entry.close()
    log("[清理] %s %s，移出列表" % (name, why))
    return True


def reaper():
    while True:
        time.sleep(PING_INTERVAL)
        now = time.time()
        for name, e in list(AGENTS.items()):
            if not e.alive:
                drop_agent(name, e, "已断开")
                continue

            if now - e.last_seen < PING_IDLE:
                continue

            # 有请求在跑就跳过（不阻塞业务）
            if not e.lock.acquire(False):
                continue
            try:
                # 探活只给 PING_TIMEOUT，绝不能用 AGENT_READ_TIMEOUT，
                # 否则一个卡死的 Agent 会把整个探活线程堵 3 分钟。
                old_to = e.stream.settimeout(PING_TIMEOUT)
                try:
                    e.stream.sendall(b"GET /ping HTTP/1.1\r\nHost: relay\r\nConnection: close\r\n\r\n")
                    resp = recv_http(e.stream)
                finally:
                    try:
                        e.stream.settimeout(old_to if old_to else AGENT_READ_TIMEOUT)
                    except Exception:
                        pass
                if resp is None:
                    raise IOError("探活无响应")
                e.last_seen = time.time()
            except Exception as ex:
                e.alive = False
                drop_agent(name, e, "探活失败: %s" % ex)
            finally:
                e.lock.release()


# ---------------------------------------------------------------- 处理器
class SmartHandler(socketserver.BaseRequestHandler):
    def handle(self):
        sock = self.request
        peer = "%s:%d" % self.client_address[:2]

        try:
            first = sock.recv(1)
            if not first:
                return
            if first == b"{":
                self.handle_agent(sock, peer, first)
            else:
                self.handle_http(sock, peer, first)
        except socket.timeout:
            log("[超时] %s" % peer)
        except Exception as e:
            log("[异常] %s %s: %s" % (peer, type(e).__name__, e))
        finally:
            try:
                sock.close()
            except Exception:
                pass

    # ---------------- Agent 连接 ----------------
    def handle_agent(self, sock, peer, first_byte):
        sock.settimeout(AGENT_READ_TIMEOUT)
        stream = _PrependStream(sock, first_byte)

        reg_raw = read_json(stream)
        if reg_raw is None:
            log("[拒绝] %s 注册超时" % peer)
            return
        try:
            info = json.loads(reg_raw.decode("utf-8"))
        except Exception:
            log("[拒绝] %s 注册帧非法" % peer)
            return

        key = info.get("key", "")
        name = info.get("name") or ("agent_" + hashlib.md5(peer.encode()).hexdigest()[:8])

        if not hmac.compare_digest(str(key), RELAY_KEY):
            log("[拒绝] %s 密钥错误 (name=%s)" % (peer, name))
            sock.sendall(b'{"ok":false,"error":"invalid key"}')
            return

        entry = AgentEntry(stream, name, peer, info)
        with AGENTS_LOCK:
            old = AGENTS.get(name)
            AGENTS[name] = entry
        if old:
            old.close()          # 同名重连：踢掉旧连接（旧连接的循环会自己退出）
            log("[顶替] %s 旧连接 %s 被新连接 %s 替换" % (name, old.peer, peer))

        log("[上线] %s  name=%s  v=%s  caps=%d"
            % (peer, name, entry.version, len(entry.caps)))
        sock.sendall(b'{"ok":true,"name":"' + name.encode("utf-8") + b'"}')

        # 保持连接：请求的读取全部由 forward() 在 HTTP 线程完成，
        # 这里绝不 recv，否则会与 forward() 抢数据导致延迟/丢帧。
        while entry.alive:
            time.sleep(0.5)

        with AGENTS_LOCK:
            still_mine = AGENTS.get(name) is entry
            if still_mine:
                AGENTS.pop(name, None)
        if still_mine:
            log("[下线] name=%s" % name)

    # ---------------- HTTP 请求 ----------------
    def handle_http(self, sock, peer, first_byte):
        sock.settimeout(CLIENT_READ_TIMEOUT)
        stream = _PrependStream(sock, first_byte)

        req = recv_http(stream)
        if req is None:
            return

        sep = req.index(b"\r\n\r\n") + 4
        parsed = parse_http_head(req[:sep])
        if parsed is None:
            self.send_error(sock, 400, "无效请求")
            return
        method, path, query, headers = parsed

        if not path.startswith("/a/"):
            self.send_error(sock, 400, "路径格式应为 /a/<agent名>/<操作>")
            return

        rest = path[3:]

        # ---- 在线列表（需共享密钥）----
        if rest in ("x", ""):
            key = query_get(query, "key")
            with AGENTS_LOCK:
                alive = [n for n, e in AGENTS.items() if e.alive]
            if not hmac.compare_digest(key, RELAY_KEY):
                self.send_json(sock, 200, {
                    "ok": True,
                    "count": len(alive),
                    "hint": "加 ?key=<共享密钥> 才能看到名字"
                })
                return
            self.send_json(sock, 200, {
                "ok": True,
                "count": len(alive),
                "agents": alive,
                "usage": "GET /a/<agent名>/<操作>?参数&token=<令牌>"
            })
            return

        # ---- 管理接口 ----
        if rest.startswith("_admin/"):
            self.handle_admin(sock, rest[7:], query)
            return

        if "/" not in rest:
            self.send_json(sock, 400, {"error": "缺少操作名: /a/<agent名>/<op>"})
            return

        agent_name, op = rest.split("/", 1)
        with AGENTS_LOCK:
            entry = AGENTS.get(agent_name)

        if not entry or not entry.alive:
            with AGENTS_LOCK:
                online = [n for n, e in AGENTS.items() if e.alive]
            self.send_json(sock, 503, {"error": "Agent 不在线: " + agent_name, "online": online})
            return

        body = req[sep:]
        out = (method + " /" + op + ("?" + query if query else "") + " HTTP/1.1\r\n").encode("latin-1")
        skip = {"host", "connection", "keep-alive", "content-length", "transfer-encoding"}
        for k, v in headers.items():
            if k in skip:
                continue
            out += (k.title() + ": " + v + "\r\n").encode("latin-1")
        out += b"Connection: close\r\n"
        if body:
            out += ("Content-Length: %d\r\n" % len(body)).encode("latin-1")
        out += b"\r\n"
        if body:
            out += body

        t0 = time.time()
        try:
            resp = entry.forward(bytes(out))
        except Exception as e:
            self.send_error(sock, 502, "Agent 转发失败: %s" % e)
            return

        ms = int((time.time() - t0) * 1000)
        try:
            sock.settimeout(CLIENT_SEND_TIMEOUT)
            sock.sendall(resp)
        except Exception as e:
            log("[发送失败] %s %s" % (peer, e))
            return
        log("[转发] %s /%s %dms %d字节" % (agent_name, op, ms, len(resp)))

    # ---------------- 管理 ----------------
    def handle_admin(self, sock, action, query):
        key = query_get(query, "key")
        if not hmac.compare_digest(key, RELAY_KEY):
            self.send_json(sock, 403, {"error": "需要 key 参数"})
            return

        if action == "stats":
            with AGENTS_LOCK:
                items = []
                for n, e in AGENTS.items():
                    items.append({
                        "name": n,
                        "peer": e.peer,
                        "version": e.version,
                        "caps": len(e.caps),
                        "alive": e.alive,
                        "reqs": e.reqs,
                        "idle_s": int(time.time() - e.last_seen),
                        "uptime_s": int(time.time() - e.registered_at),
                        "in_bytes": e.bytes_in,
                        "out_bytes": e.bytes_out,
                    })
            self.send_json(sock, 200, {
                "ok": True,
                "relay_version": VERSION,
                "uptime_s": int(time.time() - START_AT),
                "agents": items,
            })
            return

        if action == "kick":
            name = query_get(query, "name")
            with AGENTS_LOCK:
                e = AGENTS.pop(name, None)
            if not e:
                self.send_json(sock, 404, {"error": "没有这个 Agent: " + name})
                return
            e.close()
            log("[踢下线] %s" % name)
            self.send_json(sock, 200, {"ok": True, "kicked": name})
            return

        self.send_json(sock, 404, {"error": "未知管理操作: " + action})

    # ---------------- 输出 ----------------
    @staticmethod
    def send_json(sock, code, obj):
        body = json.dumps(obj, ensure_ascii=False, indent=2).encode("utf-8")
        head = ("HTTP/1.1 %d X\r\nContent-Type: application/json; charset=utf-8\r\n"
                "Content-Length: %d\r\nConnection: close\r\n\r\n" % (code, len(body)))
        try:
            sock.sendall(head.encode("latin-1") + body)
        except Exception:
            pass

    def send_error(self, sock, code, msg):
        self.send_json(sock, code, {"error": msg})


class _PrependStream:
    def __init__(self, sock, first_byte):
        self.sock = sock
        self.first = first_byte

    def recv(self, n):
        if self.first:
            b = self.first
            self.first = None
            return b
        return self.sock.recv(n)

    def sendall(self, data):
        self.sock.sendall(data)

    def settimeout(self, t):
        try:
            self.sock.settimeout(t)
        except Exception:
            pass
        return None

    def close(self):
        try:
            self.sock.close()
        except Exception:
            pass


# ---------------------------------------------------------------- 服务
class ThreadedTCPServer(socketserver.ThreadingMixIn, socketserver.TCPServer):
    allow_reuse_address = True
    daemon_threads = True

    def get_request(self):
        sock, addr = self.socket.accept()
        try:
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
            # Linux: 打开快速探活，让死连接在几分钟内暴露
            if hasattr(socket, "TCP_KEEPIDLE"):
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPIDLE, 60)
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPINTVL, 15)
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPCNT, 4)
        except Exception:
            pass
        return sock, addr


def main():
    global RELAY_KEY, PING_IDLE, PING_INTERVAL, PING_TIMEOUT

    ap = argparse.ArgumentParser(description="LAN Agent Relay - 单端口公网中转")
    ap.add_argument("--port", type=int, default=8800)
    ap.add_argument("--key", default="", help="共享密钥")
    ap.add_argument("--ping-idle", type=int, default=PING_IDLE,
                    help="空闲多少秒后开始探活（默认 %d）" % PING_IDLE)
    ap.add_argument("--ping-interval", type=int, default=PING_INTERVAL,
                    help="探活线程间隔秒数（默认 %d）" % PING_INTERVAL)
    ap.add_argument("--ping-timeout", type=int, default=PING_TIMEOUT,
                    help="单次探活等待回包秒数（默认 %d）" % PING_TIMEOUT)
    args = ap.parse_args()

    PING_IDLE = max(2, args.ping_idle)
    PING_INTERVAL = max(1, args.ping_interval)
    PING_TIMEOUT = max(1, args.ping_timeout)

    RELAY_KEY = args.key or os.environ.get("LAN_RELAY_KEY", "")
    if not RELAY_KEY:
        print("[错误] 必须提供 --key 或 LAN_RELAY_KEY")
        sys.exit(1)

    print("=" * 62)
    print("  LAN Agent Relay v%s  (单端口)" % VERSION)
    print("=" * 62)
    print("  监听 : 0.0.0.0:%d" % args.port)
    print("  密钥 : %s..." % RELAY_KEY[:8])
    print("-" * 62)
    print("  Client : http://<IP>:%d/a/<agent名>/<操作>?token=<令牌>" % args.port)
    print("  列表   : http://<IP>:%d/a/x?key=<共享密钥>" % args.port)
    print("  Agent  : LANAgent.exe --mode tunnel --relay <IP>:%d --relay-key <key>" % args.port)
    print("=" * 62, flush=True)

    t = threading.Thread(target=reaper)
    t.daemon = True
    t.start()

    srv = ThreadedTCPServer(("0.0.0.0", args.port), SmartHandler)
    log("[启动] 单端口:%d  探活:%ds/间隔%ds/超时%ds  客户端发送超时:%ds"
        % (args.port, PING_IDLE, PING_INTERVAL, PING_TIMEOUT, CLIENT_SEND_TIMEOUT))

    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        log("[退出]")
        srv.shutdown()


if __name__ == "__main__":
    main()
