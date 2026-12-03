#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
LAN Agent 客户端 —— 用命令行远程查看/调试另一台机器

示例：
    python client.py --host 192.168.1.100 --token xxx info
    python client.py --host 192.168.1.100 --token xxx ls "D:\\"
    python client.py --host 192.168.1.100 --token xxx read "D:\\zstack\\a.c" --limit 80
    python client.py --host 192.168.1.100 --token xxx grep "D:\\zstack" "Network Formation" --ext c
    python client.py --host 192.168.1.100 --token xxx tail "D:\\build.log" -n 40
    python client.py --host 192.168.1.100 --token xxx ps iar
    python client.py --host 192.168.1.100 --token xxx shot screen.png
    python client.py --host 192.168.1.100 --token xxx sh python --version

令牌也可用环境变量 LAN_AGENT_TOKEN，或写到 client_token.txt 自动读取。
"""

import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

DEFAULT_PORT = 8765
HERE = os.path.dirname(os.path.abspath(__file__))
TOKEN_FILE = os.path.join(HERE, "client_token.txt")


def _fix_stdout():
    """Windows 控制台默认 GBK，中文/emoji 会乱码或抛异常，统一切到 UTF-8。"""
    for stream in (sys.stdout, sys.stderr):
        try:
            if hasattr(stream, "reconfigure"):
                stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass


_fix_stdout()


def resolve_token(cli_token):
    if cli_token:
        return cli_token
    env = os.environ.get("LAN_AGENT_TOKEN")
    if env:
        return env.strip()
    if os.path.exists(TOKEN_FILE):
        return open(TOKEN_FILE, encoding="utf-8").read().strip()
    return ""


def build_url(host, port, op, params, token):
    qs = dict(params or {})
    qs["token"] = token
    return f"http://{host}:{port}/{op}?{urllib.parse.urlencode(qs)}"


def request(host, port, op, params, token, method="GET", timeout=120):
    if method == "GET":
        url = build_url(host, port, op, params, token)
        req = urllib.request.Request(url, headers={"X-Auth-Token": token})
    else:
        url = f"http://{host}:{port}/{op}"
        data = json.dumps(params or {}).encode("utf-8")
        req = urllib.request.Request(url, data=data, method="POST",
                                     headers={"X-Auth-Token": token,
                                              "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return r.status, r.read(), r.headers.get("Content-Type", "")
    except urllib.error.HTTPError as e:
        return e.code, e.read(), e.headers.get("Content-Type", "")
    except urllib.error.URLError as e:
        print(f"[连接失败] {e.reason}\n  检查目标机器 agent 是否在运行、IP 端口是否正确、防火墙是否放行。",
              file=sys.stderr)
        sys.exit(2)


# ---------------------------------------------------------------- 输出美化

def print_info(res):
    print(f"主机名   : {res['hostname']}")
    print(f"系统     : {res['os']}")
    print(f"架构     : {res['machine']} / {res['processor']}")
    print(f"Python   : {res['python']}")
    print(f"内网 IP  : {res['lan_ip']}")
    print(f"当前目录 : {res['cwd']}")
    print(f"代理目录 : {res['agent_dir']}")
    print(f"服务器时间: {res['time']}")
    print(f"命令执行 : {'已开启' if res.get('allow_exec') else '关闭（只读）'}")
    if res.get("allow_exec"):
        print(f"白名单   : {', '.join(res.get('exec_whitelist') or [])}")
    print("\n磁盘：")
    for d in res.get("drives", []):
        print(f"  {d['drive']}  总 {d['total']}  已用 {d['used']}  可用 {d['free']}")


def print_ls(res):
    print(f"目录: {res['path']}  （{res['count']} 项）")
    print("-" * 78)
    for e in res["entries"]:
        if e.get("truncated"):
            print(e["name"])
            continue
        mark = "DIR " if e.get("type") == "dir" else "    "
        size = f"{e.get('size_h', ''):>9}" if e.get("type") == "file" else " " * 9
        print(f"{mark}{size}  {e.get('mtime', '')}  {e.get('name', '')}")


def print_read(res):
    print(f"文件: {res['path']}  ({res['size']} 字节, 编码 {res['encoding']}, "
          f"共 {res['total_lines']} 行)")
    print("-" * 78)
    print(res["content"])
    if res.get("truncated"):
        print("\n...（输出已截断）")


def print_grep(res):
    print(f"搜索: {res['pattern']}  于 {res['root']}  （扫描 {res['scanned']} 个文件）")
    print("-" * 78)
    for h in res["hits"]:
        print(f"{h['file']}:{h['line']}: {h['text']}")
    print(f"\n共 {len(res['hits'])} 处匹配" + ("（已截断）" if res.get("truncated") else ""))


def print_exec(res):
    print(f"$ {' '.join(res['argv'])}   (cwd={res.get('cwd')})")
    print("-" * 78)
    if res.get("stdout"):
        print(res["stdout"].rstrip())
    if res.get("stderr"):
        print("[stderr]", res["stderr"].rstrip())
    print("-" * 78)
    print(f"返回码 {res.get('returncode')}  耗时 {res.get('elapsed_s')}s")


# ---------------------------------------------------------------- 主程序

def main():
    ap = argparse.ArgumentParser(
        description="LAN Agent 客户端",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog=__doc__)
    ap.add_argument("--host", required=True, help="目标机器 IP")
    ap.add_argument("--port", type=int, default=DEFAULT_PORT)
    ap.add_argument("--token", default="", help="访问令牌（或用 LAN_AGENT_TOKEN / client_token.txt）")
    ap.add_argument("--raw", action="store_true", help="输出原始 JSON")
    ap.add_argument("--save", default="", help="把 JSON 结果保存到文件")

    sub = ap.add_subparsers(dest="cmd", required=True)

    sub.add_parser("info", help="机器基础信息")

    p = sub.add_parser("ls", help="列目录")
    p.add_argument("path", nargs="?", default=".")

    p = sub.add_parser("read", help="读文件")
    p.add_argument("path")
    p.add_argument("--offset", type=int, default=0)
    p.add_argument("--limit", type=int, default=0)

    p = sub.add_parser("grep", help="搜索文本")
    p.add_argument("path")
    p.add_argument("pattern")
    p.add_argument("--ext", default="", help="限定扩展名，如 c,h,cpp")
    p.add_argument("--max", type=int, default=200)
    p.add_argument("--case", action="store_true", help="大小写敏感")

    p = sub.add_parser("head", help="看文件前 N 行")
    p.add_argument("path")
    p.add_argument("-n", type=int, default=50)

    p = sub.add_parser("tail", help="看文件后 N 行")
    p.add_argument("path")
    p.add_argument("-n", type=int, default=50)

    p = sub.add_parser("ps", help="进程列表")
    p.add_argument("filter", nargs="?", default="")

    p = sub.add_parser("shot", help="截图并保存")
    p.add_argument("out", nargs="?", default="screen.png")
    p.add_argument("--width", type=int, default=1600)

    p = sub.add_parser("sh", help="执行命令（目标端需 --allow-exec）")
    p.add_argument("argv", nargs=argparse.REMAINDER)
    p.add_argument("--cwd", default="")
    p.add_argument("--timeout", type=int, default=120)

    args = ap.parse_args()
    token = resolve_token(args.token)
    if not token:
        print("缺少令牌：用 --token 传入，或设置 LAN_AGENT_TOKEN，"
              "或把令牌写入同目录 client_token.txt", file=sys.stderr)
        sys.exit(2)

    cmd = args.cmd

    if cmd == "info":
        st, body, _ = request(args.host, args.port, "info", {}, token)
        res = json.loads(body)
        if args.raw or args.save:
            dump(res, args)
        else:
            if res.get("ok"):
                print_info(res["result"])
            else:
                print("错误:", res.get("error"))
        return

    if cmd == "ls":
        st, body, _ = request(args.host, args.port, "ls", {"path": args.path}, token)
        res = json.loads(body)
        if args.raw or args.save:
            dump(res, args)
        else:
            print_ls(res["result"]) if res.get("ok") else print("错误:", res.get("error"))
        return

    if cmd == "read":
        params = {"path": args.path}
        if args.offset:
            params["offset"] = args.offset
        if args.limit:
            params["limit"] = args.limit
        st, body, _ = request(args.host, args.port, "read", params, token)
        res = json.loads(body)
        if args.raw or args.save:
            dump(res, args)
        else:
            print_read(res["result"]) if res.get("ok") else print("错误:", res.get("error"))
        return

    if cmd == "grep":
        params = {"path": args.path, "pattern": args.pattern,
                  "max": args.max, "ignore_case": not args.case}
        if args.ext:
            params["ext"] = args.ext
        st, body, _ = request(args.host, args.port, "grep", params, token)
        res = json.loads(body)
        if args.raw or args.save:
            dump(res, args)
        else:
            print_grep(res["result"]) if res.get("ok") else print("错误:", res.get("error"))
        return

    if cmd in ("head", "tail"):
        params = {"path": args.path, "n": args.n,
                  "which": "head" if cmd == "head" else "tail"}
        st, body, _ = request(args.host, args.port, "head_tail", params, token)
        res = json.loads(body)
        if res.get("ok"):
            print(f"{res['result']['path']}  (共 {res['result']['total_lines']} 行, "
                  f"{'前' if cmd == 'head' else '后'} {args.n} 行)")
            print("-" * 78)
            print(res["result"]["content"])
        else:
            print("错误:", res.get("error"))
        return

    if cmd == "ps":
        st, body, _ = request(args.host, args.port, "processes",
                              {"filter": args.filter}, token)
        res = json.loads(body)
        if res.get("ok"):
            r = res["result"]
            if "processes" in r:
                print(f"共 {r['count']} 个进程" + ("（最多显示 500）" if r["count"] > 500 else ""))
                print("-" * 78)
                for p_ in r["processes"]:
                    print(f"{p_.get('pid',''):>8}  {p_.get('mem',''):>12}  {p_.get('name','')}")
            else:
                print(r.get("raw", ""))
        else:
            print("错误:", res.get("error"))
        return

    if cmd == "shot":
        st, body, ctype = request(args.host, args.port, "screenshot",
                                  {"max_width": args.width}, token)
        if ctype.startswith("image/"):
            with open(args.out, "wb") as f:
                f.write(body)
            print(f"截图已保存: {args.out}  ({len(body)} 字节)")
        else:
            print("错误:", json.loads(body).get("error"))
        return

    if cmd == "sh":
        argv = [a for a in args.argv if a != "--"]
        params = {"argv": argv}
        if args.cwd:
            params["cwd"] = args.cwd
        if args.timeout:
            params["timeout"] = args.timeout
        st, body, _ = request(args.host, args.port, "exec", params, token, method="POST")
        res = json.loads(body)
        if res.get("ok"):
            print_exec(res["result"])
        else:
            print("错误:", res.get("error"))
        return


def dump(res, args):
    text = json.dumps(res, ensure_ascii=False, indent=2)
    if args.save:
        with open(args.save, "w", encoding="utf-8") as f:
            f.write(text)
        print(f"已保存到 {args.save}")
    if args.raw:
        print(text)


if __name__ == "__main__":
    main()
