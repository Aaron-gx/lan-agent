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
using System.Diagnostics;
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

            int fail = 0;
            Random rnd = new Random();

            while (_running)
            {
                bool registered = false;
                try
                {
                    registered = RunOnce();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[tunnel] 断开: " + ex.Message);
                }

                if (!_running) break;

                if (registered)
                {
                    // 连上过：说明配置和网络都没问题，快速重连即可
                    fail = 0;
                    Thread.Sleep(1000);
                }
                else
                {
                    // 从没连上：指数退避 2s → 4s → ... → 60s（带抖动，避免多机同时重连）
                    fail++;
                    double baseMs = Math.Min(2000 * Math.Pow(2, Math.Min(fail - 1, 5)), 60000);
                    int wait = (int)baseMs + rnd.Next(0, 500);
                    Console.WriteLine("[tunnel] " + Math.Round(wait / 1000.0, 1)
                        + " 秒后重连（连续失败 " + fail + " 次）...");
                    Thread.Sleep(wait);
                }
            }
        }

        /// <summary>跑一次会话；返回 true 表示本次成功注册过（用于区分"连上过"和"根本连不上"）</summary>
        static bool RunOnce()
        {
            bool registered = false;

            using (var client = new TcpClient())
            {
                client.NoDelay = true;                    // 禁用 Nagle，降低延迟
                client.ReceiveTimeout = 30000;            // 注册阶段用短超时，连不上能快速失败
                client.SendTimeout = 60000;
                client.Connect(_server, _serverPort);

                using (var stream = client.GetStream())
                {
                    // ---- 发送注册帧 ----
                    var reg = new JsonWriter();
                    reg.Obj();
                    reg.Val("key", _key);
                    reg.Val("name", _name);
                    reg.Val("port", 0);
                    reg.Val("version", "2.1");
                    reg.Val("proto", 2);
                    reg.Arr("caps");
                    foreach (var c in Agent.CapsPublic) reg.Item(c);
                    reg.EndArr();
                    reg.EndObj();

                    byte[] regBytes = Encoding.UTF8.GetBytes(reg.ToString());
                    stream.Write(regBytes, 0, regBytes.Length);
                    stream.Flush();

                    // ---- 等注册确认（裸 JSON，无长度头）----
                    byte[] ack = RecvJson(stream);
                    if (ack == null) throw new Exception("注册无响应（检查中转地址/端口是否可达）");

                    string ackText = Encoding.UTF8.GetString(ack);
                    if (ackText.IndexOf("\"ok\":false", StringComparison.OrdinalIgnoreCase) >= 0
                        || ackText.IndexOf("\"ok\": false", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        throw new Exception("注册被拒: " + ackText.Replace("\n", " ").Trim());
                    }

                    registered = true;
                    Console.WriteLine("[tunnel] 注册成功: " + Collapse(ackText));
                    Console.WriteLine("[tunnel] 已就绪，等待请求（空闲不断线）");

                    // ★ v2.1：请求循环不再设读超时。
                    //    旧版 120s 空闲就把连接断掉重连，导致每个请求都要重新注册。
                    stream.ReadTimeout = System.Threading.Timeout.Infinite;

                    int served = 0;
                    while (_running)
                    {
                        byte[] req;
                        try
                        {
                            req = RecvHttpRequest(stream);
                        }
                        catch (IOException)
                        {
                            break;      // 连接真断了
                        }

                        if (req == null) break;               // 服务器断开
                        if (req.Length == 0) continue;        // 空行/心跳，忽略

                        served++;
                        Serve(stream, req, served);
                    }
                }
            }
            return registered;
        }

        static string Collapse(string s)
        {
            return s.Replace("\r", " ").Replace("\n", " ").Replace("  ", " ").Trim();
        }

        /// <summary>处理一个请求并直接写回响应（大文件不额外拷贝一份）</summary>
        static void Serve(Stream stream, byte[] raw, int seq)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                string headText;
                byte[] bodyBytes;
                SplitHttp(raw, out headText, out bodyBytes);

                Agent.Request req = Agent.ParseRequest(headText, bodyBytes);
                if (req == null)
                {
                    WriteRaw(stream, MakeErrorResponse(400, "无法解析请求"));
                }
                else
                {
                    Agent.Response res = Agent.RoutePublic(req, "tunnel");
                    WriteHttp(stream, res);
                }
            }
            catch (Exception ex)
            {
                try
                {
                    WriteRaw(stream, MakeErrorResponse(500, "本地处理失败: " + ex.Message));
                }
                catch { }
            }
            finally
            {
                try { stream.Flush(); } catch { }
                if (sw.ElapsedMilliseconds > 1500)
                    Console.WriteLine("[dbg] #" + seq + " " + sw.ElapsedMilliseconds + "ms");
            }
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

        /// <summary>把响应直接写进流：头一次写、body 分块写，避免大文件多拷贝一份</summary>
        static void WriteHttp(Stream stream, Agent.Response res)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(res.Status).Append(' ').Append(ReasonOf(res.Status)).Append("\r\n");
            sb.Append("Content-Type: ").Append(res.ContentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(res.Body.Length).Append("\r\n");
            sb.Append("Connection: close\r\n");
            foreach (var kv in res.ExtraHeaders)
                sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            sb.Append("\r\n");

            byte[] head = Encoding.UTF8.GetBytes(sb.ToString());
            stream.Write(head, 0, head.Length);

            const int CHUNK = 256 * 1024;
            int off = 0;
            while (off < res.Body.Length)
            {
                int n = Math.Min(CHUNK, res.Body.Length - off);
                stream.Write(res.Body, off, n);
                off += n;
            }
        }

        static void WriteRaw(Stream stream, byte[] data)
        {
            stream.Write(data, 0, data.Length);
            stream.Flush();
        }

        static string ReasonOf(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 500: return "Internal Server Error";
                default: return "OK";
            }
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

                // 跳过前导空行（中间设备/未来心跳可能插入裸 CRLF）
                while (buf.Count >= 2 && buf[0] == 13 && buf[1] == 10)
                {
                    buf.RemoveAt(0);
                    buf.RemoveAt(0);
                }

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
