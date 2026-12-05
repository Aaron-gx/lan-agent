#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""relay.py v2.1 探活自测：正常空闲不掉线，进程死后幽灵条目自动清除"""
import json
import socket
import subprocess
import sys
import threading
import time
import urllib.request

PORT = 18812
KEY = "PINGKEY"
NAME = "p1"

ok = fail = 0


def check(name, cond, detail=""):
    global ok, fail
    if cond:
        ok += 1; print("  [PASS] %s" % name)
    else:
        fail += 1; print("  [FAIL] %s  %s" % (name, detail))


def http_get(path, timeout=8):
    try:
        with urllib.request.urlopen("http://127.0.0.1:%d%s" % (PORT, path), timeout=timeout) as r:
            return r.status, r.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8", "replace")
    except Exception as e:
        return -1, str(e)


class Stub(threading.Thread):
    def __init__(self):
        threading.Thread.__init__(self)
        self.daemon = True
        self.sock = None
        self.responsive = True
        self.pings = 0

    def run(self):
        s = socket.create_connection(("127.0.0.1", PORT))
        self.sock = s
        s.sendall(json.dumps({"key": KEY, "name": NAME, "version": "2.1", "caps": ["ping"]}).encode())
        s.recv(1024)
        buf = b""
        while True:
            try:
                chunk = s.recv(65536)
            except Exception:
                return
            if not chunk:
                return
            buf += chunk
            while b"\r\n\r\n" in buf:
                head, _, rest = buf.partition(b"\r\n\r\n")
                buf = rest
                first = head.decode("latin-1").split("\r\n")[0]
                if "/ping" in first:
                    self.pings += 1
                    if not self.responsive:
                        return          # 模拟卡死：不回包
                body = b'{"ok":true}'
                try:
                    s.sendall(b"HTTP/1.1 200 OK\r\nContent-Length: " + str(len(body)).encode()
                              + b"\r\nConnection: close\r\n\r\n" + body)
                except Exception:
                    return


def main():
    print("=" * 60)
    print(" relay 探活自测")
    print("=" * 60)

    proc = subprocess.Popen([sys.executable, "relay.py", "--port", str(PORT), "--key", KEY,
                             "--ping-idle", "2", "--ping-interval", "1", "--ping-timeout", "2"],
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    time.sleep(1.2)
    try:
        ag = Stub(); ag.start()
        time.sleep(0.6)
        code, body = http_get("/a/x?key=" + KEY)
        check("Agent 上线", NAME in body, body[:100])

        # 空闲 3 秒，期间应被探活且不掉线
        time.sleep(3.2)
        code, body = http_get("/a/x?key=" + KEY)
        check("空闲后仍在列表（探活成功）", NAME in body, body[:100])
        check("探活确实发了 /ping", ag.pings >= 1, "pings=%d" % ag.pings)

        # 模拟 Agent 卡死（不回包；socket 仍开着，这是真实的进程挂起场景）
        ag.responsive = False
        time.sleep(6.5)          # 空闲2s + 探活超时2s + 若干轮容错
        code, body = http_get("/a/x?key=" + KEY)
        check("卡死后幽灵条目被清除", '"count":0' in body.replace(" ", ""), body[:160])

        # 正常业务不受影响
        ag2 = Stub(); ag2.start()
        time.sleep(0.6)
        code, body = http_get("/a/p1/ping?token=x")
        check("重新上线后转发正常", code == 200, str(code))

        # 同名重连不应把新连接一起清掉
        ag3 = Stub(); ag3.start()
        time.sleep(0.8)
        code, body = http_get("/a/p1/ping?token=x")
        check("同名重连后仍可转发", code == 200, str(code))
        code, body = http_get("/a/x?key=" + KEY)
        check("同名重连后列表仍有 1 个", '"count":1' in body.replace(" ", ""), body[:160])
    finally:
        proc.terminate()
        try:
            out, _ = proc.communicate(timeout=5)
        except Exception:
            out = b""
        print("\n---- relay 日志 ----")
        for line in out.decode("utf-8", "replace").splitlines()[-10:]:
            print("  " + line)

    print("\n结果: %d 通过, %d 失败" % (ok, fail))
    return 0 if fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
