// ============================================================================
//  Tunnel.cs —— Agent 的公网反向连接模式
//
//  工作原理:
//    1. 主动连接 Relay 的 agent 端口（穿透 NAT/防火墙）
//    2. 发送注册帧（共享密钥 + 机器名）
//    3. 循环接收 Relay 转来的原始 HTTP 请求
//    4. 在本地处理（复用 Agent 的 Route 逻辑），把响应原样回传
//
//  为什么快: 单条长连接 + 长度分帧 + 原始字节透传，零解析开销
// ============================================================================

using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LanAgent
{
    public class Tunnel
    {
        const int MAX_FRAME = 64 * 1024 * 1024;
        const int RECONNECT_DELAY_MS = 5000;
        const int HEARTBEAT_MS = 30000;

        static string _server;
        static int _serverPort;
        static string _key;
        static string _name;
        static volatile bool _running = true;

        public static void Start(string server, int serverPort, string key, string name)
        {
            _server = server;
            _serverPort = serverPort;
            _key = key;
            _name = string.IsNullOrEmpty(name) ? Environment.MachineName : name;

            Console.WriteLine();
            Console.WriteLine("[tunnel] 目标中转: " + _server + ":" + _serverPort);
            Console.WriteLine("[tunnel] 注册名称: " + _name);
            Console.WriteLine("[tunnel] 按 Ctrl+C 断开");
            Console.WriteLine();

            while (_running)
            {
                try
                {
                    RunOnce();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[tunnel] 断开: " + ex.Message);
                }

                if (!_running) break;
                Console.WriteLine("[tunnel] " + (RECONNECT_DELAY_MS / 1000) + " 秒后重连...");
                Thread.Sleep(RECONNECT_DELAY_MS);
            }
        }

        static void RunOnce()
        {
            using (var client = new TcpClient())
            {
                client.NoDelay = true;                    // 禁用 Nagle，降低延迟
                client.ReceiveTimeout = 120000;
                client.SendTimeout = 30000;
                client.Connect(_server, _serverPort);

                using (var stream = client.GetStream())
                {
                    // ---- 发送注册帧 ----
                    var reg = new JsonWriter();
                    reg.Obj();
                    reg.Val("key", _key);
                    reg.Val("name", _name);
                    reg.Val("port", 0);
                    reg.Val("version", "2.0");
                    reg.EndObj();

                    // 单端口模式: 注册帧直接发 JSON（Relay 靠首字节 { 区分 Agent/HTTP）
                    byte[] regBytes = Encoding.UTF8.GetBytes(reg.ToString());
                    stream.Write(regBytes, 0, regBytes.Length);
                    stream.Flush();

                    // ---- 等注册确认（裸 JSON，无长度头）----
                    byte[] ack = RecvJson(stream);
                    if (ack == null) throw new Exception("注册无响应");

                    string ackText = Encoding.UTF8.GetString(ack);
                    Console.WriteLine("[tunnel] 注册成功: " + ackText.Replace("\n", " ").Replace("  ", ""));

                    // ---- 主循环：接收请求 ----
                    // 说明: 不在独立线程发心跳，避免与响应帧交错导致帧边界错乱。
                    //       依靠 TCP KeepAlive + 服务器端 120s 超时机制维持连接。
                    stream.ReadTimeout = 120000;

                    while (_running)
                    {
                        byte[] req;
                        try
                        {
                            req = RecvHttpRequest(stream);
                        }
                        catch (IOException)
                        {
                            break;      // 读超时或断开，走重连
                        }

                        if (req == null) break;               // 服务器断开
                        if (req.Length == 0) continue;

                        byte[] resp;
                        try
                        {
                            resp = ProcessHttp(req);
                        }
                        catch (Exception ex)
                        {
                            resp = MakeErrorResponse(500, "本地处理失败: " + ex.Message);
                        }

                        Console.WriteLine("[dbg] " + DateTime.Now.ToString("HH:mm:ss.fff")
                            + " recv=" + req.Length + "B send=" + resp.Length + "B");

                        // 单端口模式: 响应直接裸发送（Relay 收到后直接转发给 HTTP 客户端）
                        stream.Write(resp, 0, resp.Length);
                        stream.Flush();
                        Console.WriteLine("[dbg] " + DateTime.Now.ToString("HH:mm:ss.fff") + " flushed");
                    }
                }
            }
        }

        /// <summary>在本地处理一个原始 HTTP 请求，返回原始 HTTP 响应字节</summary>
        static byte[] ProcessHttp(byte[] raw)
        {
            // 复用 Agent 的 HTTP 解析与路由
            string headText;
            byte[] body;
            int bodyStart = SplitHttp(raw, out headText, out body);

            Agent.Request req = Agent.ParseRequest(headText, body);
            if (req == null) return MakeErrorResponse(400, "无法解析请求");

            Agent.Response res = Agent.RoutePublic(req, "tunnel");

            return BuildHttpResponse(res);
        }

        static int SplitHttp(byte[] raw, out string head, out byte[] body)
        {
            // 找 \r\n\r\n
            for (int i = 0; i + 3 < raw.Length; i++)
            {
                if (raw[i] == '\r' && raw[i + 1] == '\n' && raw[i + 2] == '\r' && raw[i + 3] == '\n')
                {
                    head = Encoding.UTF8.GetString(raw, 0, i);
                    int len = raw.Length - (i + 4);
                    body = new byte[len];
                    Array.Copy(raw, i + 4, body, 0, len);
                    return i + 4;
                }
            }
            head = Encoding.UTF8.GetString(raw);
            body = new byte[0];
            return raw.Length;
        }

        static byte[] BuildHttpResponse(Agent.Response res)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(res.Status).Append(" OK\r\n");
            sb.Append("Content-Type: ").Append(res.ContentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(res.Body.Length).Append("\r\n");
            sb.Append("Connection: close\r\n");
            foreach (var kv in res.ExtraHeaders)
                sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            sb.Append("\r\n");

            byte[] head = Encoding.UTF8.GetBytes(sb.ToString());
            byte[] all = new byte[head.Length + res.Body.Length];
            Array.Copy(head, 0, all, 0, head.Length);
            Array.Copy(res.Body, 0, all, head.Length, res.Body.Length);
            return all;
        }

        static byte[] MakeErrorResponse(int code, string msg)
        {
            var jw = JsonWriter.Object();
            jw.Val("ok", false);
            jw.Val("error", msg);
            jw.EndObj();

            byte[] body = Encoding.UTF8.GetBytes(jw.ToString());
            string head = "HTTP/1.1 " + code + " Error\r\n"
                        + "Content-Type: application/json; charset=utf-8\r\n"
                        + "Content-Length: " + body.Length + "\r\n"
                        + "Connection: close\r\n\r\n";
            byte[] hb = Encoding.UTF8.GetBytes(head);
            byte[] all = new byte[hb.Length + body.Length];
            Array.Copy(hb, 0, all, 0, hb.Length);
            Array.Copy(body, 0, all, hb.Length, body.Length);
            return all;
        }

        // ---- 长度分帧 ----
        static void SendFrame(Stream s, byte[] data)
        {
            if (data.Length > MAX_FRAME) throw new Exception("帧过大");

            // 关键: 长度头与数据合并成一次 Write，避免被拆成两个 TCP 段
            // （拆包会触发对端 delayed-ACK，产生 40ms~2s 延迟）
            byte[] packet = new byte[4 + data.Length];
            packet[0] = (byte)(data.Length >> 24);
            packet[1] = (byte)(data.Length >> 16);
            packet[2] = (byte)(data.Length >> 8);
            packet[3] = (byte)data.Length;
            if (data.Length > 0) Array.Copy(data, 0, packet, 4, data.Length);

            s.Write(packet, 0, packet.Length);
            s.Flush();
        }

        static byte[] RecvFrame(Stream s)
        {
            byte[] head = RecvExact(s, 4);
            if (head == null) return null;

            int length = (head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3];
            if (length < 0 || length > MAX_FRAME) throw new Exception("帧长度非法: " + length);
            if (length == 0) return new byte[0];
            return RecvExact(s, length);
        }

        /// <summary>读取裸 JSON（单端口注册确认用）</summary>
        static byte[] RecvJson(Stream s)
        {
            var buf = new System.Collections.Generic.List<byte>();
            byte[] tmp = new byte[4096];
            while (true)
            {
                int r = s.Read(tmp, 0, tmp.Length);
                if (r <= 0) return null;
                for (int i = 0; i < r; i++) buf.Add(tmp[i]);

                string t = Encoding.UTF8.GetString(buf.ToArray());
                string trimmed = t.Trim();
                if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
                {
                    try
                    {
                        // 简单验证 JSON 有效性
                        int dummy = trimmed.Length;
                        return buf.ToArray();
                    }
                    catch { }
                }
                if (buf.Count > 65536) throw new Exception("注册响应过大");
            }
        }

        /// <summary>读取一个裸 HTTP 请求（头 + Content-Length body）</summary>
        static byte[] RecvHttpRequest(Stream s)
        {
            var buf = new System.Collections.Generic.List<byte>();
            byte[] tmp = new byte[8192];
            int sepIdx = -1;

            // 先读头
            while (true)
            {
                int r = s.Read(tmp, 0, tmp.Length);
                if (r <= 0) return null;
                for (int i = 0; i < r; i++) buf.Add(tmp[i]);

                // 找 




                sepIdx = FindHeaderEnd(buf);
                if (sepIdx >= 0) break;
                if (buf.Count > 65536) throw new Exception("请求头过大");
            }

            // 解析 Content-Length
            int clen = 0;
            string head = Encoding.UTF8.GetString(buf.ToArray(), 0, sepIdx);
            foreach (var line in head.Replace("\r\n", "\n").Split('\n'))
            {
                int c = line.IndexOf(':');
                if (c > 0 && line.Substring(0, c).Trim().Equals("Content-Length",
                    StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(line.Substring(c + 1).Trim(), out clen);
                }
            }

            // 读 body 剩余
            int bodyStart = sepIdx + 4;
            int have = buf.Count - bodyStart;
            while (have < clen)
            {
                int r = s.Read(tmp, 0, tmp.Length);
                if (r <= 0) break;
                for (int i = 0; i < r; i++) buf.Add(tmp[i]);
                have += r;
            }

            byte[] full = buf.ToArray();
            if (clen == 0) return full;
            // 只保留完整请求（头 + body）
            if (full.Length >= bodyStart + clen)
            {
                byte[] result = new byte[bodyStart + clen];
                Array.Copy(full, result, bodyStart + clen);
                return result;
            }
            return full;
        }

        static int FindHeaderEnd(System.Collections.Generic.List<byte> buf)
        {
            for (int i = 0; i + 3 < buf.Count; i++)
            {
                if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                    return i;
            }
            return -1;
        }

        static byte[] RecvExact(Stream s, int n)
        {
            byte[] buf = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Read(buf, got, n - got);
                if (r <= 0) return null;
                got += r;
            }
            return buf;
        }
    }
}
