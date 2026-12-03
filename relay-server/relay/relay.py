#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
LAN Agent Relay v2 —— 公网中转（单端口模式）

协议（Agent <-> Relay 长连接）:
    1. 注册:   Agent 直接发 JSON（无长度头），Relay 靠首字节 '{' 区分
    2. 请求:   Relay 发裸 HTTP 请求字节（头 + Content-Length body）
    3. 响应:   Agent 回裸 HTTP 响应字节

Client <-> Relay:
    GET/POST http://<server>:8800/a/<agent名>/<操作>?参数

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

VERSION = "2.0"
MAX_SIZE = 64 * 1024 * 1024
LOG_FILE = "/var/log/lanrelay.log"
RELAY_KEY = ""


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
    def __init__(self, stream, name, peer):
        self.stream = stream
        self.name = name
        self.peer = peer
        self.last_seen = time.time()
        self.lock = threading.Lock()
        self.alive = True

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
            return resp

    def close(self):
        self.alive = False
        try:
            self.stream.close()
        except Exception:
            pass


AGENTS = {}
AGENTS_LOCK = threading.Lock()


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
        sock.settimeout(120)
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

        entry = AgentEntry(stream, name, peer)
        with AGENTS_LOCK:
            old = AGENTS.get(name)
            if old:
                old.close()
            AGENTS[name] = entry

        log("[上线] %s  name=%s" % (peer, name))
        sock.sendall(b'{"ok":true,"name":"' + name.encode("utf-8") + b'"}')

        # 保持连接：请求的读取全部由 forward() 在 HTTP 线程完成，
        # 这里【绝不 recv】，否则会与 forward() 抢数据导致延迟/丢帧。
        # 连接活性由 TCP 本身维护（Agent 断开时 forward() 会读到 EOF 并置 alive=False）。
        while entry.alive:
            time.sleep(1)

    # ---------------- HTTP 请求 ----------------

    # ---------------- HTTP 请求 ----------------
    def handle_http(self, sock, peer, first_byte):
        sock.settimeout(30)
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
        if "/" not in rest:
            self.send_json(sock, 200, {
                "ok": True,
                "agents": list(AGENTS.keys()),
                "usage": "GET /a/<agent名>/<操作>?参数"
            })
            return

        agent_name, op = rest.split("/", 1)
        with AGENTS_LOCK:
            entry = AGENTS.get(agent_name)

        if not entry or not entry.alive:
            self.send_json(sock, 503, {
                "error": "Agent 不在线: " + agent_name,
                "online": list(AGENTS.keys())
            })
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

        try:
            resp = entry.forward(bytes(out))
        except Exception as e:
            self.send_error(sock, 502, "Agent 转发失败: %s" % e)
            return

        log("[计时] %s 转发完成 %d字节 -> 回传客户端" % (peer, len(resp)))
        sock.sendall(resp)

    @staticmethod
    def send_json(sock, code, obj):
        body = json.dumps(obj, ensure_ascii=False, indent=2).encode("utf-8")
        head = ("HTTP/1.1 %d X\r\nContent-Type: application/json; charset=utf-8\r\n"
                "Content-Length: %d\r\nConnection: close\r\n\r\n" % (code, len(body)))
        sock.sendall(head.encode("latin-1") + body)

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
        except Exception:
            pass
        return sock, addr


def main():
    global RELAY_KEY

    ap = argparse.ArgumentParser(description="LAN Agent Relay - 单端口公网中转")
    ap.add_argument("--port", type=int, default=8800)
    ap.add_argument("--agent-port", type=int, default=8801,
                    help="(已废弃，单端口模式共用 --port)")
    ap.add_argument("--key", default="", help="共享密钥")
    args = ap.parse_args()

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
    print("  Client : http://<IP>:%d/a/<agent名>/<操作>" % args.port)
    print("  Agent  : LANAgent.exe --mode tunnel --relay <IP>:%d --relay-key <key>" % args.port)
    print("=" * 62, flush=True)

    srv = ThreadedTCPServer(("0.0.0.0", args.port), SmartHandler)
    log("[启动] 单端口:%d" % args.port)

    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        log("[退出]")
        srv.shutdown()


if __name__ == "__main__":
    main()
