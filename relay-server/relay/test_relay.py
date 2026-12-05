#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""relay.py v2.1 端到端自测：假 Agent + HTTP 客户端"""
import json
import socket
import subprocess
import sys
import threading
import time
import urllib.request

PORT = 18811
KEY = "TESTKEY123"
AGENT_NAME = "t1"

ok = 0
fail = 0


def check(name, cond, detail=""):
    global ok, fail
    if cond:
        ok += 1
        print("  [PASS] %s" % name)
    else:
        fail += 1
        print("  [FAIL] %s  %s" % (name, detail))


def http_get(path, timeout=10):
    try:
        with urllib.request.urlopen("http://127.0.0.1:%d%s" % (PORT, path), timeout=timeout) as r:
            return r.status, r.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8", "replace")
    except Exception as e:
        return -1, str(e)


class StubAgent(threading.Thread):
    """假 Agent：注册 + 回应任意 HTTP 请求"""

    def __init__(self):
        threading.Thread.__init__(self)
        self.daemon = True
        self.sock = None
        self.requests = []
        self.stop = False

    def run(self):
        s = socket.create_connection(("127.0.0.1", PORT))
        self.sock = s
        reg = json.dumps({"key": KEY, "name": AGENT_NAME, "version": "2.1",
                          "proto": 2, "caps": ["info", "ping", "download"]}).encode()
        s.sendall(reg)
        ack = s.recv(4096)
        print("  假 Agent 注册回应: %s" % ack.decode("utf-8", "replace").strip())

        buf = b""
        while not self.stop:
            try:
                chunk = s.recv(65536)
            except Exception:
                break
            if not chunk:
                break
            buf += chunk
            while b"\r\n\r\n" in buf:
                head, _, rest = buf.partition(b"\r\n\r\n")
                clen = 0
                for line in head.decode("latin-1").split("\r\n")[1:]:
                    if line.lower().startswith("content-length:"):
                        clen = int(line.split(":", 1)[1].strip())
                if len(rest) < clen:
                    break
                body = rest[:clen]
                buf = rest[clen:]

                first = head.decode("latin-1").split("\r\n")[0]
                self.requests.append((first, body))

                if "/ping" in first:
                    payload = b'{"ok":true,"pong":1}'
                elif "/info" in first:
                    payload = json.dumps({"ok": True, "op": "info",
                                          "result": {"hostname": "STUB-PC", "version": "2.1"}}).encode()
                else:
                    payload = b'{"ok":true}'

                resp = (b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n"
                        b"Content-Length: " + str(len(payload)).encode() + b"\r\n"
                        b"Connection: close\r\n\r\n" + payload)
                s.sendall(resp)


def main():
    print("=" * 60)
    print(" relay.py v2.1 自测")
    print("=" * 60)

    proc = subprocess.Popen(
        [sys.executable, "relay.py", "--port", str(PORT), "--key", KEY],
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    time.sleep(1.2)

    try:
        # ---- 1. 列表未鉴权 ----
        code, body = http_get("/a/x")
        check("未带 key 时只返回数量", code == 200 and '"count"' in body and "t1" not in body, body[:120])

        # ---- 2. 假 Agent 上线 ----
        ag = StubAgent()
        ag.start()
        time.sleep(0.8)

        code, body = http_get("/a/x?key=" + KEY)
        check("带 key 能看到 Agent 名", code == 200 and AGENT_NAME in body, body[:160])
        code, body = http_get("/a/x?key=WRONG")
        check("错误 key 看不到名字", "t1" not in body, body[:120])

        # ---- 3. 转发 ----
        code, body = http_get("/a/t1/info?token=abc")
        check("转发 /info 成功", code == 200 and "STUB-PC" in body, body[:200])

        code, body = http_get("/a/nosuch/info?token=abc")
        check("Agent 不在线返回 503", code == 503, str(code))

        # ---- 4. POST 透传（含 body）----
        req = urllib.request.Request(
            "http://127.0.0.1:%d/a/t1/upload?token=abc&offset=0" % PORT,
            data=b"hello-bytes", method="POST",
            headers={"Content-Type": "application/octet-stream"})
        try:
            with urllib.request.urlopen(req, timeout=10) as r:
                code = r.status
        except Exception as e:
            code = -1
        check("POST 二进制体透传", code == 200, str(code))
        if ag.requests:
            last = ag.requests[-1]
            check("Agent 收到的 body 完整", b"hello-bytes" in last[1], str(last[1][:40]))

        # ---- 5. 管理接口 ----
        code, body = http_get("/a/_admin/stats?key=" + KEY)
        check("stats 需要鉴权且可用", code == 200 and "relay_version" in body, body[:160])
        code, body = http_get("/a/_admin/stats?key=BAD")
        check("stats 错误 key 被拒", code == 403, str(code))

        code, body = http_get("/a/_admin/kick?key=%s&name=%s" % (KEY, AGENT_NAME))
        check("kick 成功", code == 200 and "kicked" in body, body[:120])

        time.sleep(0.4)
        code, body = http_get("/a/x?key=" + KEY)
        check("kick 后列表为空", '"count":0' in body.replace(" ", ""), body[:160])

    finally:
        proc.terminate()
        try:
            out, _ = proc.communicate(timeout=5)
        except Exception:
            out = b""
        print()
        print("---- relay 日志（尾 12 行）----")
        for line in out.decode("utf-8", "replace").splitlines()[-12:]:
            print("  " + line)

    print()
    print("结果: %d 通过, %d 失败" % (ok, fail))
    return 0 if fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
