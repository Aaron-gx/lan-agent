// ============================================================================
//  Agent.cs —— LAN Agent 服务端（C# 版，协议与 Python 版 1:1 兼容）
//
//  设计目标:
//    - 单文件 exe、零依赖（.NET 4.0 自带）、无需管理员权限
//    - 双击即用、删文件夹即彻底清除（不写注册表、不装服务）
//    - 体积小（<100 KB），避免杀软误报
//
//  编译:
//    csc /target:exe /out:LANAgent.exe Common.cs Agent.cs
//         /r:System.Drawing.dll /r:System.Windows.Forms.dll
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace LanAgent
{
    public class Agent
    {
        // ---------------------------------------------------------------- 常量
        const string VERSION = "2.0";           // C# 版版本号
        const int MAX_READ_BYTES = 2 * 1024 * 1024;   // 2 MiB
        const int MAX_OUTPUT_BYTES = 256 * 1024;      // 256 KiB
        const int MAX_LIST_ENTRIES = 2000;
        const int MAX_PROC_ROWS = 500;
        const int DEFAULT_PORT = 8765;

        static string BASE_DIR;
        static string TOKEN_FILE;
        static string AUDIT_FILE;
        static string TOKEN = "";
        static bool ALLOW_EXEC = false;
        static bool ALLOW_WRITE = false;

        // 命令白名单（与 Python 版一致）
        static readonly HashSet<string> WHITELIST = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "python", "python3", "py", "pip",
            "node", "npm",
            "git", "where", "dir", "type", "findstr", "tasklist", "systeminfo",
            "ipconfig", "ping", "netstat", "whoami", "ver", "set",
            "cmd", "powershell"
        };

        static readonly HashSet<string> SKIP_DIRS = new HashSet<string>(StringComparer.Ordinal)
        { ".git", "node_modules", "__pycache__", "Obj", "List", "Exe" };

        // ---------------------------------------------------------------- 入口
        public static void Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            BASE_DIR = AppDomain.CurrentDomain.BaseDirectory;
            TOKEN_FILE = Path.Combine(BASE_DIR, "agent_token.txt");
            AUDIT_FILE = Path.Combine(BASE_DIR, "agent_audit.log");

            int port = DEFAULT_PORT;
            string host = "0.0.0.0";
            bool newToken = false;
            bool openFw = false, delFw = false;
            string mode = "lan";
            string relayAddr = "", relayKey = "", agentName = "";
            var extraWhitelist = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--port": if (i + 1 < args.Length) port = int.Parse(args[++i]); break;
                    case "--host": if (i + 1 < args.Length) host = args[++i]; break;
                    case "--allow-exec": ALLOW_EXEC = true; break;
                    case "--allow-write": ALLOW_WRITE = true; break;
                    case "--allow-all": ALLOW_EXEC = true; ALLOW_WRITE = true; break;
                    case "--exec-whitelist":
                        if (i + 1 < args.Length)
                            foreach (var x in args[++i].Split(','))
                            {
                                var t = x.Trim().ToLowerInvariant();
                                if (t.Length > 0) extraWhitelist.Add(t);
                            }
                        break;
                    case "--new-token": newToken = true; break;
                    case "--open-firewall": openFw = true; break;
                    case "--delete-firewall": delFw = true; break;
                    case "--mode": if (i + 1 < args.Length) mode = args[++i]; break;
                    case "--relay": if (i + 1 < args.Length) relayAddr = args[++i]; break;
                    case "--relay-key": if (i + 1 < args.Length) relayKey = args[++i]; break;
                    case "--name": if (i + 1 < args.Length) agentName = args[++i]; break;
                    case "--help":
                    case "-h": ShowHelp(); return;
                }
            }
            foreach (var w in extraWhitelist) WHITELIST.Add(w);

            // ---- 防火墙操作（需管理员，做完即退出）----
            if (openFw) { DoFirewall(true, port); return; }
            if (delFw) { DoFirewall(false, port); return; }

            // ---- 令牌（两种模式都要）----
            LoadOrCreateToken(newToken);

            // ---- 公网反向模式 ----
            if (mode == "tunnel")
            {
                if (string.IsNullOrEmpty(relayAddr))
                {
                    Console.WriteLine("[错误] --mode tunnel 需要 --relay <中转服务器IP>");
                    Console.WriteLine("       例: LANAgent.exe --mode tunnel --relay <YOUR_SERVER_IP> --relay-key 密钥");
                    Console.Write("按回车退出..."); Console.ReadLine();
                    return;
                }
                if (string.IsNullOrEmpty(relayKey))
                {
                    Console.WriteLine("[错误] --mode tunnel 需要 --relay-key <共享密钥>");
                    Console.Write("按回车退出..."); Console.ReadLine();
                    return;
                }

                Console.WriteLine("==============================================================");
                Console.WriteLine("  LAN Agent " + VERSION + "  —— 公网反向模式");
                Console.WriteLine("==============================================================");
                Console.WriteLine("  主机名   : " + Environment.MachineName);
                Console.WriteLine("  内网 IP  : " + GetLanIp());
                Console.WriteLine("  中转服务器: " + relayAddr);
                Console.WriteLine("  令牌     : " + TOKEN);
                Console.WriteLine("  命令执行 : " + (ALLOW_EXEC ? "已开启（白名单）" : "关闭（只读模式）"));
                Console.WriteLine("  文件写入 : " + (ALLOW_WRITE ? "已开启" : "关闭"));
                Console.WriteLine("==============================================================");

                int rport = 8800;
                string addr = relayAddr;
                int colon = relayAddr.LastIndexOf(':');
                if (colon > 0)
                {
                    int.TryParse(relayAddr.Substring(colon + 1), out rport);
                    addr = relayAddr.Substring(0, colon);
                }
                if (rport <= 0) rport = 8800;

                Tunnel.Start(addr, rport, relayKey, agentName);
                return;
            }

            if (mode != "lan")
            {
                Console.WriteLine("[错误] 未知模式: " + mode + "（只支持 lan / tunnel）");
                Console.Write("按回车退出..."); Console.ReadLine();
                return;
            }

            // ---- 局域网模式 ----
            PrintBanner(host, port);

            TcpListener listener;
            try
            {
                IPAddress bind = host == "0.0.0.0"
                    ? IPAddress.Any
                    : IPAddress.Parse(host);
                listener = new TcpListener(bind, port);
                listener.Start();
            }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine("[错误] 启动失败: " + ex.Message);
                Console.WriteLine("  可能原因：端口 " + port + " 被占用，或需要更高权限。");
                Console.WriteLine("  试试换个端口：LANAgent.exe --port 8790");
                Console.WriteLine();
                Console.Write("按回车退出...");
                Console.ReadLine();
                return;
            }

            Console.WriteLine("[ready] 监听中... 按 Ctrl+C 停止");
            Console.WriteLine();

            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (Exception) { break; }   // listener 停止

                var th = new Thread(() => HandleClient(client));
                th.IsBackground = true;
                th.Start();
            }
        }

        static void ShowHelp()
        {
            Console.WriteLine("LAN Agent " + VERSION + " —— 局域网远程查看/调试代理");
            Console.WriteLine();
            Console.WriteLine("用法: LANAgent.exe [选项]");
            Console.WriteLine();
            Console.WriteLine("  --port <n>            监听端口（默认 8765）");
            Console.WriteLine("  --host <addr>         监听地址（默认 0.0.0.0）");
            Console.WriteLine("  --allow-exec          允许执行命令（白名单内）");
            Console.WriteLine("  --allow-write         允许写文件");
            Console.WriteLine("  --allow-all           同时开启执行+写入");
            Console.WriteLine("  --exec-whitelist a,b  追加允许的程序名");
            Console.WriteLine("  --new-token           重新生成访问令牌");
            Console.WriteLine("  --open-firewall       添加防火墙规则后退出（需管理员）");
            Console.WriteLine("  --delete-firewall     删除防火墙规则后退出（需管理员）");
            Console.WriteLine("  --mode lan|tunnel     运行模式（lan=局域网监听，tunnel=公网反向）");
            Console.WriteLine("  --relay <ip[:port]>   tunnel 模式的中转服务器（默认端口 8800）");
            Console.WriteLine("  --relay-key <key>     tunnel 模式的共享密钥");
            Console.WriteLine("  --name <name>         tunnel 模式的注册名（默认机器名）");
            Console.WriteLine("  --help                显示本帮助");
            Console.WriteLine();
            Console.WriteLine("退出即停止服务；删除本 exe 所在文件夹即彻底清除所有痕迹。");
        }

        // ---------------------------------------------------------------- 令牌
        static void LoadOrCreateToken(bool forceNew)
        {
            if (!forceNew && File.Exists(TOKEN_FILE))
            {
                TOKEN = File.ReadAllText(TOKEN_FILE, Encoding.UTF8).Trim();
            }
            if (forceNew || string.IsNullOrEmpty(TOKEN))
            {
                TOKEN = GenToken();
                try { File.WriteAllText(TOKEN_FILE, TOKEN, new UTF8Encoding(false)); }
                catch (Exception ex) { Console.WriteLine("[警告] 令牌写入失败: " + ex.Message); }
            }
        }

        static string GenToken()
        {
            // 24 字节 -> 32 字符 URL-safe base64（与 Python secrets.token_urlsafe(24) 等长）
            byte[] b = new byte[24];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            return Convert.ToBase64String(b)
                          .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        // ---------------------------------------------------------------- 横幅
        static void PrintBanner(string host, int port)
        {
            string line = new string('=', 62);
            string dash = new string('-', 62);
            Console.WriteLine(line);
            Console.WriteLine("  LAN Agent " + VERSION + "  —— 局域网调试代理 (C#)");
            Console.WriteLine(line);
            Console.WriteLine("  主机名   : " + Environment.MachineName);
            Console.WriteLine("  内网 IP  : " + GetLanIp());
            Console.WriteLine("  监听     : " + host + ":" + port);
            Console.WriteLine("  令牌     : " + TOKEN);
            Console.WriteLine("  命令执行 : " + (ALLOW_EXEC ? "已开启（白名单）" : "关闭（只读模式）"));
            Console.WriteLine("  文件写入 : " + (ALLOW_WRITE ? "已开启" : "关闭"));
            Console.WriteLine("  审计日志 : " + AUDIT_FILE);
            Console.WriteLine(dash);
            Console.WriteLine("  客户端用法:");
            Console.WriteLine("    LANClient.exe --host " + GetLanIp() + " --token " + TOKEN + " info");
            Console.WriteLine("    LANClient.exe --host " + GetLanIp() + " --token " + TOKEN + " ls D:\\");
            Console.WriteLine("    LANClient.exe --host " + GetLanIp() + " --token " + TOKEN + " read D:\\a.c");
            Console.WriteLine("    LANClient.exe --host " + GetLanIp() + " --token " + TOKEN + " shot out.png");
            Console.WriteLine(dash);
            Console.WriteLine("  [!] 仅限自有/获授权机器、可信网络使用。Ctrl+C 退出。");
            Console.WriteLine(line);
        }

        // ---------------------------------------------------------------- 防火墙
        static void DoFirewall(bool add, int port)
        {
            string ruleName = "LAN Agent " + port;
            string args = add
                ? string.Format("advfirewall firewall add rule name=\"{0}\" dir=in action=allow protocol=TCP localport={1}", ruleName, port)
                : string.Format("advfirewall firewall delete rule name=\"{0}\"", ruleName);

            var psi = new ProcessStartInfo("netsh", args);
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;

            try
            {
                var p = Process.Start(psi);
                string o = p.StandardOutput.ReadToEnd();
                string e = p.StandardError.ReadToEnd();
                p.WaitForExit(15000);

                if (p.ExitCode == 0)
                {
                    Console.WriteLine(add
                        ? "[OK] 防火墙规则已添加：允许 TCP " + port + " 入站"
                        : "[OK] 防火墙规则已删除");
                    Console.WriteLine("     规则名: " + ruleName);
                }
                else
                {
                    Console.WriteLine("[失败] netsh 返回 " + p.ExitCode);
                    if (!string.IsNullOrWhiteSpace(o)) Console.WriteLine(o.Trim());
                    if (!string.IsNullOrWhiteSpace(e)) Console.WriteLine(e.Trim());
                    Console.WriteLine();
                    Console.WriteLine("提示：请用【管理员身份】运行本程序再试。");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[失败] " + ex.Message);
                Console.WriteLine("提示：请用【管理员身份】运行本程序。");
            }

            Console.WriteLine();
            Console.Write("按回车退出...");
            Console.ReadLine();
        }

        // ---------------------------------------------------------------- 网络工具
        static string GetLanIp()
        {
            try
            {
                using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                {
                    s.Connect("8.8.8.8", 80);
                    return ((IPEndPoint)s.LocalEndPoint).Address.ToString();
                }
            }
            catch { return "127.0.0.1"; }
        }

        // ---------------------------------------------------------------- 审计
        static readonly object _auditLock = new object();

        static void Audit(string ip, string action, string detail, bool ok = true)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\t"
                        + ip + "\t" + (ok ? "OK" : "FAIL") + "\t"
                        + action + "\t" + detail;

            // 多线程并发写同一日志文件会互相占用，用锁串行化
            lock (_auditLock)
            {
                try { File.AppendAllText(AUDIT_FILE, line + "\r\n", new UTF8Encoding(false)); }
                catch { }
            }

            Console.WriteLine("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] "
                            + ip + " " + action + " " + (ok ? "OK" : "FAIL") + " :: " + detail);
        }

        // ================================================================
        //  HTTP 处理
        // ================================================================

        static void HandleClient(TcpClient client)
        {
            string remoteIp = "?";
            try
            {
                remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                client.ReceiveTimeout = 30000;
                client.SendTimeout = 30000;

                using (client)
                using (var stream = client.GetStream())
                {
                    // HTTP/1.1 默认 keep-alive；客户端显式发 Connection: close 时才断开
                    while (true)
                    {
                        var req = ReadRequest(stream);
                        if (req == null) break;

                        bool keepAlive = true;      // HTTP/1.1 默认保持
                        string conn;
                        if (req.Headers.TryGetValue("Connection", out conn))
                        {
                            if (conn.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0)
                                keepAlive = false;
                            else if (conn.IndexOf("keep-alive", StringComparison.OrdinalIgnoreCase) >= 0)
                                keepAlive = true;
                        }

                        Response res = Route(req, remoteIp);
                        if (!keepAlive) res.ExtraHeaders["Connection"] = "close";
                        WriteResponse(stream, res);

                        if (!keepAlive) break;
                    }
                }
            }
            catch (Exception ex)
            {
                // 单个连接出错不影响服务
                try
                {
                    Audit(remoteIp, "-", "连接异常: " + ex.GetType().Name + ": " + ex.Message, false);
                }
                catch { }
            }
        }

        /// <summary>从原始 HTTP 文本头 + body 构造 Request（供 tunnel 模式复用）</summary>
        public static Request ParseRequest(string headText, byte[] body)
        {
            if (string.IsNullOrEmpty(headText)) return null;

            string[] lines = headText.Replace("\r\n", "\n").Split('\n');
            if (lines.Length == 0) return null;

            string[] first = lines[0].Trim().Split(' ');
            if (first.Length < 2) return null;

            var req = new Request();
            req.Method = first[0].ToUpperInvariant();

            string target = first[1];
            int q = target.IndexOf('?');
            if (q >= 0)
            {
                req.Path = target.Substring(0, q);
                ParseQuery(target.Substring(q + 1), req.Query);
            }
            else req.Path = target;

            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) break;
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                req.Headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }

            req.Body = body ?? new byte[0];
            return req;
        }

        public class Request
        {
            public string Method = "GET";
            public string Path = "/";
            public Dictionary<string, string> Query = new Dictionary<string, string>(StringComparer.Ordinal);
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = new byte[0];
            public string BodyText { get { return Encoding.UTF8.GetString(Body); } }
        }

        public class Response
        {
            public int Status = 200;
            public string ContentType = "application/json; charset=utf-8";
            public byte[] Body = new byte[0];
            public Dictionary<string, string> ExtraHeaders = new Dictionary<string, string>();

            public static Response Json(int code, string json)
            {
                return new Response
                {
                    Status = code,
                    ContentType = "application/json; charset=utf-8",
                    Body = Encoding.UTF8.GetBytes(json)
                };
            }

            public static Response Text(int code, string text)
            {
                return new Response
                {
                    Status = code,
                    ContentType = "text/plain; charset=utf-8",
                    Body = Encoding.UTF8.GetBytes(text)
                };
            }

            public static Response Png(byte[] png)
            {
                return new Response { Status = 200, ContentType = "image/png", Body = png };
            }
        }

        /// <summary>读取一个完整的 HTTP 请求；连接关闭返回 null</summary>
        static Request ReadRequest(Stream s)
        {
            // ---- 头部（按行读到空行为止）----
            var headBuf = new MemoryStream();
            int b;
            int state = 0;   // 匹配 \r\n\r\n
            while ((b = s.ReadByte()) >= 0)
            {
                headBuf.WriteByte((byte)b);
                if (b == '\r' && (state == 0 || state == 2)) state++;
                else if (b == '\n' && (state == 1 || state == 3)) state++;
                else state = 0;
                if (state == 4) break;
                if (headBuf.Length > 64 * 1024) throw new Exception("请求头过大");
            }
            if (headBuf.Length == 0) return null;

            string head = Encoding.UTF8.GetString(headBuf.ToArray());
            string[] lines = head.Replace("\r\n", "\n").Split('\n');
            if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0])) return null;

            var req = new Request();
            string[] firstLine = lines[0].Trim().Split(' ');
            if (firstLine.Length >= 2)
            {
                req.Method = firstLine[0].ToUpperInvariant();
                string target = firstLine[1];
                int q = target.IndexOf('?');
                if (q >= 0)
                {
                    req.Path = target.Substring(0, q);
                    ParseQuery(target.Substring(q + 1), req.Query);
                }
                else req.Path = target;
            }

            for (int i = 1; i < lines.Length; i++)
            {
                string ln = lines[i];
                if (ln.Length == 0) break;
                int c = ln.IndexOf(':');
                if (c <= 0) continue;
                string k = ln.Substring(0, c).Trim();
                string v = ln.Substring(c + 1).Trim();
                req.Headers[k] = v;
            }

            // ---- body ----
            int clen = 0;
            string cl;
            if (req.Headers.TryGetValue("Content-Length", out cl))
                int.TryParse(cl, out clen);
            if (clen > 0)
            {
                if (clen > 32 * 1024 * 1024) throw new Exception("请求体过大");
                byte[] buf = new byte[clen];
                int got = 0;
                while (got < clen)
                {
                    int n = s.Read(buf, got, clen - got);
                    if (n <= 0) break;
                    got += n;
                }
                if (got == clen) req.Body = buf;
                else { byte[] part = new byte[got]; Array.Copy(buf, part, got); req.Body = part; }
            }
            return req;
        }

        /// <summary>query 解析（对齐 Python parse_qs: 丢弃空值、重复键取第一个）</summary>
        static void ParseQuery(string qs, Dictionary<string, string> into)
        {
            if (string.IsNullOrEmpty(qs)) return;
            foreach (string pair in qs.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                string k, v;
                if (eq < 0) { k = UrlDecode(pair); v = ""; }
                else { k = UrlDecode(pair.Substring(0, eq)); v = UrlDecode(pair.Substring(eq + 1)); }

                if (v.Length == 0) continue;          // 丢弃空值
                if (into.ContainsKey(k)) continue;    // 重复键取第一个
                into[k] = v;
            }
        }

        static string UrlDecode(string s)
        {
            return Uri.UnescapeDataString(s.Replace('+', ' '));
        }

        static void WriteResponse(Stream s, Response res)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(res.Status).Append(' ').Append(Reason(res.Status)).Append("\r\n");
            sb.Append("Server: LANAgent/").Append(VERSION).Append("\r\n");
            sb.Append("Date: ").Append(DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("Content-Type: ").Append(res.ContentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(res.Body.Length).Append("\r\n");
            sb.Append("Access-Control-Allow-Origin: *\r\n");
            sb.Append("Access-Control-Allow-Headers: X-Auth-Token, Content-Type\r\n");
            foreach (var kv in res.ExtraHeaders)
                sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            sb.Append("\r\n");

            byte[] head = Encoding.UTF8.GetBytes(sb.ToString());
            s.Write(head, 0, head.Length);
            if (res.Body.Length > 0) s.Write(res.Body, 0, res.Body.Length);
            s.Flush();
        }

        static string Reason(int code)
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

        // ---------------------------------------------------------------- 路由
        static readonly string[] VALID_OPS = {
            "info", "ls", "read", "grep", "head_tail",
            "screenshot", "processes", "exec", "write"
        };

        public static Response RoutePublic(Request req, string ip) { return Route(req, ip); }

        static Response Route(Request req, string ip)
        {
            if (req.Method == "OPTIONS")
                return new Response { Status = 204, ContentType = "text/plain", Body = new byte[0] };

            string path = req.Path.Trim('/');

            // ---- / 与 /help 不需要令牌 ----
            if (path.Length == 0 || path == "help")
            {
                return Response.Text(200, HelpText());
            }

            // ---- 令牌校验 ----
            string tok;
            if (!req.Headers.TryGetValue("X-Auth-Token", out tok) || string.IsNullOrEmpty(tok))
                req.Query.TryGetValue("token", out tok);

            if (!ConstTimeEquals(tok ?? "", TOKEN))
            {
                Audit(ip, req.Path, "令牌错误", false);
                return Response.Json(401, "{\n  \"error\": \"unauthorized\"\n}");
            }

            // ---- 未知接口 ----
            bool known = false;
            foreach (var op in VALID_OPS) if (op == path) { known = true; break; }
            if (!known)
            {
                if (req.Method == "GET")
                {
                    var jw404 = JsonWriter.Object();
                    jw404.Val("error", "未知接口: " + path);
                    jw404.Arr("available");
                    foreach (var op in VALID_OPS) jw404.Item(op);
                    jw404.EndArr();
                    jw404.EndObj();
                    return Response.Json(404, jw404.ToString());
                }
                return Response.Json(404, "{\"error\": \"未知接口: " + Escape(path) + "\"}");
            }

            // ---- 参数：GET 来自 query，POST 来自 JSON body ----
            Dictionary<string, object> p = new Dictionary<string, object>(StringComparer.Ordinal);
            if (req.Method == "POST")
            {
                try
                {
                    if (req.Body.Length > 0)
                    {
                        object parsed = JsonParser.Parse(req.BodyText);
                        var d = parsed as Dictionary<string, object>;
                        if (d != null) p = d;
                    }
                }
                catch { /* 解析失败 -> 空参数（对齐 Python） */ }
            }
            else
            {
                foreach (var kv in req.Query)
                    if (kv.Key != "token") p[kv.Key] = kv.Value;
            }

            // ---- 执行 ----
            try
            {
                if (path == "screenshot")
                {
                    byte[] png;
                    int w, h;
                    DoScreenshot(p, out png, out w, out h);
                    Audit(ip, "screenshot", w + "x" + h);
                    return Response.Png(png);
                }

                var jw = JsonWriter.Object();
                jw.Val("ok", true);
                jw.Val("op", path);
                jw.Obj("result");
                Dispatch(path, p, jw);       // 各 op 直接写入同一 writer，缩进自然正确
                jw.EndObj();                 // 关闭 result
                jw.EndObj();                 // 关闭顶层

                Audit(ip, path, Truncate(JsonOf(p), 200));
                return Response.Json(200, jw.ToString());
            }
            catch (Exception ex)
            {
                string errName = ex.GetType().Name;
                string msg = ex.Message;
                Audit(ip, path, errName + ": " + msg, false);

                var jw = JsonWriter.Object();
                jw.Val("ok", false);
                jw.Val("op", path);
                jw.Val("error", errName + ": " + msg);
                jw.Val("trace", Truncate(ex.ToString(), 1500));
                jw.EndObj();
                return Response.Json(400, jw.ToString());
            }
        }

        static bool ConstTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static string HelpText()
        {
            return "LAN Agent " + VERSION + "\n"
                 + "主机: " + Environment.MachineName + "  内网IP: " + GetLanIp() + "\n\n"
                 + "接口（均需 X-Auth-Token 头或 ?token=）：\n"
                 + "  GET /info\n"
                 + "  GET /ls?path=D:\\\n"
                 + "  GET /read?path=...&offset=0&limit=200\n"
                 + "  GET /grep?path=...&pattern=xxx&ext=c,h\n"
                 + "  GET /head_tail?path=...&n=50&which=head|tail\n"
                 + "  GET /processes?filter=iar\n"
                 + "  GET /screenshot?max_width=1600\n"
                 + "  POST /exec  {\"argv\":[\"python\",\"--version\"]}\n";
        }

        // ================================================================
        //  各接口实现
        // ================================================================

        static void Dispatch(string op, Dictionary<string, object> p, JsonWriter jw)
        {
            switch (op)
            {
                case "info": OpInfo(p, jw); return;
                case "ls": OpLs(p, jw); return;
                case "read": OpRead(p, jw); return;
                case "grep": OpGrep(p, jw); return;
                case "head_tail": OpHeadTail(p, jw); return;
                case "processes": OpProcesses(p, jw); return;
                case "exec": OpExec(p, jw); return;
                case "write": OpWrite(p, jw); return;
                default: throw new Exception("未知接口: " + op);
            }
        }

        // -------- /info --------
        static void OpInfo(Dictionary<string, object> p, JsonWriter jw)
        {
            jw.Val("hostname", Environment.MachineName);
            jw.Val("os", GetOsString());
            jw.Val("machine", Environment.Is64BitOperatingSystem ? "AMD64" : "x86");
            jw.Val("processor", GetCpuName());
            jw.Val("python", "N/A (C#)");          // C# 版无 Python
            jw.Val("cwd", Environment.CurrentDirectory);
            jw.Val("agent_dir", BASE_DIR);
            jw.Val("lan_ip", GetLanIp());
            jw.Val("time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            jw.Val("allow_exec", ALLOW_EXEC);

            jw.Arr("exec_whitelist");
            if (ALLOW_EXEC)
            {
                var list = new List<string>(WHITELIST);
                list.Sort(StringComparer.Ordinal);
                foreach (var w in list) jw.Item(w);
            }
            jw.EndArr();

            jw.Arr("drives");
            foreach (var d in EnumerateDrives())
            {
                jw.ItemObj();
                jw.Val("drive", d.Key);
                jw.Val("total", d.Value[0]);
                jw.Val("used", d.Value[1]);
                jw.Val("free", d.Value[2]);
                jw.EndObj();
            }
            jw.EndArr();

        }

        static string GetOsString()
        {
            var os = Environment.OSVersion;
            // 对齐 Python platform.uname().system/release/version 的粗略形式
            return os.Platform + " " + os.Version.ToString();
        }

        static string GetCpuName()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(
                    @"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (key != null)
                    {
                        object v = key.GetValue("ProcessorNameString");
                        if (v != null) return v.ToString().Trim();
                    }
                }
            }
            catch { }
            return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Unknown";
        }

        static List<KeyValuePair<string, string[]>> EnumerateDrives()
        {
            var list = new List<KeyValuePair<string, string[]>>();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    long total = d.TotalSize;
                    long free = d.AvailableFreeSpace;
                    long used = total - free;
                    list.Add(new KeyValuePair<string, string[]>(d.Name, new[]
                    {
                        HumanSize.Format(total),
                        HumanSize.Format(used),
                        HumanSize.Format(free)
                    }));
                }
                catch { }
            }
            return list;
        }

        // -------- /ls --------
        static void OpLs(Dictionary<string, object> p, JsonWriter jw)
        {
            string path = Text.SafePath(GetStr(p, "path", "."));
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException("不是目录: " + path);

            var entries = new List<EntryInfo>();
            bool truncated = false;
            foreach (var full in Directory.GetFileSystemEntries(path))
            {
                if (entries.Count >= MAX_LIST_ENTRIES) { truncated = true; break; }
                try
                {
                    var fi = new FileInfo(full);
                    bool isDir = Directory.Exists(full);
                    entries.Add(new EntryInfo
                    {
                        Name = Path.GetFileName(full),
                        IsDir = isDir,
                        Size = isDir ? 0 : fi.Length,
                        Mtime = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm")
                    });
                }
                catch (Exception ex)
                {
                    entries.Add(new EntryInfo { Name = Path.GetFileName(full), Type = "?", Error = ex.Message });
                }
            }

            // 排序：目录优先 + 名字小写升序
            entries.Sort((a, b) =>
            {
                int t = (a.Type == "?" ? 1 : (a.IsDir ? 0 : 1))
                      - (b.Type == "?" ? 1 : (b.IsDir ? 0 : 1));
                if (t != 0) return t;
                return string.Compare(a.Name.ToLowerInvariant(), b.Name.ToLowerInvariant(), StringComparison.Ordinal);
            });

            jw.Val("path", path);
            jw.Val("count", entries.Count + (truncated ? 1 : 0));
            jw.Arr("entries");
            foreach (var e in entries)
            {
                jw.ItemObj();
                jw.Val("name", e.Name);
                if (e.Type == "?")
                {
                    jw.Val("type", "?");
                    jw.Val("error", e.Error);
                }
                else
                {
                    jw.Val("type", e.IsDir ? "dir" : "file");
                    jw.Val("size", e.Size);
                    jw.Val("size_h", HumanSize.Format(e.Size));
                    jw.Val("mtime", e.Mtime);
                }
                jw.EndObj();
            }
            if (truncated)
            {
                jw.ItemObj();
                jw.Val("name", "...（已截断）");
                jw.Val("truncated", true);
                jw.EndObj();
            }
            jw.EndArr();
        }

        class EntryInfo
        {
            public string Name;
            public bool IsDir;
            public long Size;
            public string Mtime;
            public string Type = "ok";     // "?" 表示 stat 失败
            public string Error;
        }

        // -------- /read --------
        static void OpRead(Dictionary<string, object> p, JsonWriter jw)
        {
            string path = Text.SafePath(GetStr(p, "path", null));
            if (!File.Exists(path)) throw new FileNotFoundException("不是文件: " + path);

            var fi = new FileInfo(path);
            if (fi.Length > MAX_READ_BYTES)
                throw new ArgumentException("文件过大 " + HumanSize.Format(fi.Length)
                    + "，上限 " + HumanSize.Format(MAX_READ_BYTES));

            byte[] raw = File.ReadAllBytes(path);
            string enc, text;
            Decode.Best(raw, out enc, out text);

            int offset = GetInt(p, "offset", 0);
            int limit = GetInt(p, "limit", 0);

            var lines = Text.SplitLines(text);
            int total = lines.Count;

            string selected;
            if (offset != 0 || limit != 0)
            {
                int startIdx = offset < 0 ? Math.Max(0, total + offset) : Math.Min(offset, total);
                int count = limit == 0 ? (total - startIdx)
                          : (limit < 0 ? 0 : Math.Min(limit, total - startIdx));
                var sel = lines.GetRange(startIdx, Math.Max(0, count));
                selected = string.Join("\n", sel);
            }
            else selected = text;

            bool cut;
            string outp = Text.Clip(selected, MAX_OUTPUT_BYTES, out cut);

            jw.Val("path", path);
            jw.Val("size", fi.Length);
            jw.Val("encoding", enc);
            jw.Val("total_lines", total);
            jw.Val("offset", offset);
            jw.Val("truncated", cut);
            jw.Val("content", outp);
        }

        // -------- /grep --------
        static void OpGrep(Dictionary<string, object> p, JsonWriter jw)
        {
            string root = Text.SafePath(GetStr(p, "path", "."));
            string pattern = GetStr(p, "pattern", null);
            if (pattern == null) throw new KeyNotFoundException("pattern");

            string exts = GetStr(p, "ext", null);
            int maxHits = GetInt(p, "max", 200);
            bool ignoreCase = GetBool(p, "ignore_case", true);

            Regex rx;
            try
            {
                var opts = ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None;
                rx = new Regex(pattern, opts);
            }
            catch (Exception ex) { throw new ArgumentException("正则错误: " + ex.Message); }

            List<string> extList = null;
            if (!string.IsNullOrEmpty(exts))
            {
                extList = new List<string>();
                foreach (var x in exts.Split(','))
                {
                    string t = x.Trim().TrimStart('.').ToLowerInvariant();
                    if (t.Length > 0) extList.Add(t);
                }
            }

            var hits = new List<HitInfo>();
            int scanned = 0;
            bool truncated = false;

            WalkGrep(root, rx, extList, hits, ref scanned, maxHits, ref truncated);

            jw.Val("root", root);
            jw.Val("pattern", pattern);
            jw.Val("scanned", scanned);
            jw.Arr("hits");
            foreach (var h in hits)
            {
                jw.ItemObj();
                jw.Val("file", h.File);
                jw.Val("line", h.Line);
                jw.Val("text", h.Text);
                jw.EndObj();
            }
            jw.EndArr();
            jw.Val("truncated", truncated);
        }

        class HitInfo { public string File; public int Line; public string Text; }

        static void WalkGrep(string dir, Regex rx, List<string> exts,
                             List<HitInfo> hits, ref int scanned, int maxHits, ref bool truncated)
        {
            if (truncated) return;

            string[] files;
            string[] dirs;
            try
            {
                files = Directory.GetFiles(dir);
                dirs = Directory.GetDirectories(dir);
            }
            catch { return; }   // 无权限跳过

            foreach (var f in files)
            {
                if (hits.Count >= maxHits) { truncated = true; return; }

                if (exts != null)
                {
                    string ext = Path.GetExtension(f).TrimStart('.').ToLowerInvariant();
                    if (!exts.Contains(ext)) continue;
                }

                try
                {
                    var fi = new FileInfo(f);
                    if (fi.Length > MAX_READ_BYTES) continue;

                    byte[] raw = File.ReadAllBytes(f);
                    string enc, text;
                    Decode.Best(raw, out enc, out text);
                    scanned++;

                    var lines = Text.SplitLines(text);
                    for (int i = 0; i < lines.Count; i++)
                    {
                        if (rx.IsMatch(lines[i]))
                        {
                            hits.Add(new HitInfo
                            {
                                File = f,
                                Line = i + 1,
                                Text = Truncate(lines[i].Trim(), 300)
                            });
                            if (hits.Count >= maxHits) { truncated = true; return; }
                        }
                    }
                }
                catch { continue; }
            }

            foreach (var d in dirs)
            {
                if (truncated) return;
                string name = Path.GetFileName(d);
                if (SKIP_DIRS.Contains(name)) continue;
                WalkGrep(d, rx, exts, hits, ref scanned, maxHits, ref truncated);
            }
        }

        // -------- /head_tail --------
        static void OpHeadTail(Dictionary<string, object> p, JsonWriter jw)
        {
            string path = Text.SafePath(GetStr(p, "path", null));
            if (!File.Exists(path)) throw new FileNotFoundException("不是文件: " + path);

            int n = GetInt(p, "n", 50);
            string which = GetStr(p, "which", "head");

            // 对齐 Python: 固定 UTF-8 读取（errors=replace），不做 GBK 探测
            string text;
            using (var reader = new StreamReader(path, new UTF8Encoding(false), false))
                text = reader.ReadToEnd();

            var lines = Text.SplitLines(text);
            int total = lines.Count;

            IEnumerable<string> sel;
            if (which == "head")
                sel = lines.GetRange(0, Math.Min(Math.Max(n, 0), total));
            else
            {
                if (n <= 0) sel = lines;                 // Python lines[-0:] == 全部
                else sel = lines.GetRange(Math.Max(0, total - n), Math.Min(n, total));
            }

            jw.Val("path", path);
            jw.Val("total_lines", total);
            jw.Val("which", which);
            jw.Val("content", string.Join("\n", sel));
        }

        // -------- /processes --------
        static void OpProcesses(Dictionary<string, object> p, JsonWriter jw)
        {
            string filter = (GetStr(p, "filter", "") ?? "").ToLowerInvariant();

            var psi = new ProcessStartInfo("tasklist", "/FO CSV /NH");
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.CreateNoWindow = true;
            psi.StandardOutputEncoding = Decode.Gb18030;

            string output;
            using (var proc = Process.Start(psi))
            {
                output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(20000);
            }

            var rows = new List<ProcInfo>();
            foreach (var line in Text.SplitLines(output))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string[] parts = line.Split(new[] { "\",\"" }, StringSplitOptions.None);
                if (parts.Length < 2) continue;

                string name = parts[0].Trim('"').Trim();
                string pid = parts[1].Trim('"').Trim();
                string mem = parts.Length > 4 ? parts[parts.Length - 1].Replace("\"", "").Trim() : "";
                if (name.Length == 0) continue;

                rows.Add(new ProcInfo { Name = name, Pid = pid, Mem = mem });
            }

            if (filter.Length > 0)
                rows.RemoveAll(r => r.Name.ToLowerInvariant().IndexOf(filter, StringComparison.Ordinal) < 0);

            int count = rows.Count;
            if (rows.Count > MAX_PROC_ROWS) rows.RemoveRange(MAX_PROC_ROWS, rows.Count - MAX_PROC_ROWS);

            jw.Val("count", count);
            jw.Arr("processes");
            foreach (var r in rows)
            {
                jw.ItemObj();
                jw.Val("name", r.Name);
                jw.Val("pid", r.Pid);
                jw.Val("mem", r.Mem);
                jw.EndObj();
            }
            jw.EndArr();
        }

        class ProcInfo { public string Name, Pid, Mem; }

        // -------- /exec --------
        static void OpExec(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_EXEC) throw new UnauthorizedAccessException("命令执行未开启。启动 agent 时加 --allow-exec");

            List<string> argv = new List<string>();
            object rawArgv;
            if (p.TryGetValue("argv", out rawArgv) && rawArgv != null)
            {
                var arr = rawArgv as List<object>;
                if (arr != null)
                    foreach (var o in arr) argv.Add(o == null ? "" : o.ToString());
                else
                {
                    string s = rawArgv as string;
                    if (s != null) argv.AddRange(s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries));
                }
            }
            if (argv.Count == 0) throw new ArgumentException("argv 不能为空");

            string prog = argv[0].Trim().ToLowerInvariant();
            if (prog.EndsWith(".exe")) prog = prog.Substring(0, prog.Length - 4);

            if (!WHITELIST.Contains(prog))
            {
                var sorted = new List<string>(WHITELIST);
                sorted.Sort(StringComparer.Ordinal);
                throw new UnauthorizedAccessException("程序 '" + prog + "' 不在白名单内。可用: " + string.Join(", ", sorted));
            }

            string exe = FindExecutable(argv[0]);
            if (exe == null) throw new FileNotFoundException("找不到程序: " + argv[0]);

            string cwd = GetStr(p, "cwd", null);
            if (string.IsNullOrEmpty(cwd)) cwd = BASE_DIR;

            int timeout = Math.Min(GetInt(p, "timeout", 60), 300);

            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            for (int i = 1; i < argv.Count; i++) psi.Arguments += (i > 1 ? " " : "") + QuoteArg(argv[i]);
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = cwd;
            psi.StandardOutputEncoding = Decode.Gb18030;
            psi.StandardErrorEncoding = Decode.Gb18030;

            var sw = Stopwatch.StartNew();
            try
            {
                using (var proc = Process.Start(psi))
                {
                    var stdoutTask = System.Threading.Tasks.Task.Factory.StartNew(() => proc.StandardOutput.ReadToEnd());
                    var stderrTask = System.Threading.Tasks.Task.Factory.StartNew(() => proc.StandardError.ReadToEnd());

                    if (!proc.WaitForExit(timeout * 1000))
                    {
                        try { proc.Kill(); } catch { }
                            jw.Arr("argv");
                        foreach (var a in argv) jw.Item(a);
                        jw.EndArr();
                        jw.Val("error", "超时 " + timeout + "s");
                        return;
                    }

                    string stdout = stdoutTask.Result;
                    string stderr = stderrTask.Result;

                    bool c1, c2;
                    string o1 = Text.Clip(stdout, MAX_OUTPUT_BYTES, out c1);
                    string o2 = Text.Clip(stderr, MAX_OUTPUT_BYTES, out c2);

                            jw.Arr("argv");
                    foreach (var a in argv) jw.Item(a);
                    jw.EndArr();
                    jw.Val("cwd", cwd);
                    jw.Val("returncode", proc.ExitCode);
                    jw.Val("elapsed_s", Math.Round(sw.Elapsed.TotalSeconds, 2));
                    jw.Val("stdout", o1);
                    jw.Val("stderr", o2);
                    jw.Val("truncated", c1 || c2);
                }
            }
            catch (Exception ex)
            {
                throw new Exception("执行失败: " + ex.Message);
            }
        }

        static string QuoteArg(string s)
        {
            if (s.Length == 0) return "\"\"";
            if (s.IndexOf(' ') < 0 && s.IndexOf('"') < 0 && s.IndexOf('\t') < 0) return s;
            return "\"" + s.Replace("\"", "\\\"") + "\"";
        }

        /// <summary>解析可执行文件真实路径（对齐 shutil.which）</summary>
        static string FindExecutable(string name)
        {
            // 已带路径
            if (name.IndexOf('\\') >= 0 || name.IndexOf('/') >= 0)
                return File.Exists(name) ? name : null;

            string[] candidates = { name, name + ".exe", name + ".bat", name + ".cmd" };

            // 1. 当前目录
            foreach (var c in candidates)
            {
                string p = Path.Combine(Environment.CurrentDirectory, c);
                if (File.Exists(p)) return p;
            }

            // 2. PATH
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                foreach (var c in candidates)
                {
                    try
                    {
                        string p = Path.Combine(dir.Trim(), c);
                        if (File.Exists(p)) return p;
                    }
                    catch { }
                }
            }

            // 3. 系统目录兜底
            string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
            foreach (var c in candidates)
            {
                string p = Path.Combine(sys, c);
                if (File.Exists(p)) return p;
            }
            return null;
        }

        // -------- /write --------
        static void OpWrite(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_WRITE) throw new UnauthorizedAccessException("写文件未开启。启动 agent 时加 --allow-write");

            string path = Text.SafePath(GetStr(p, "path", null));
            string b64 = GetStr(p, "content_b64", null);
            if (b64 == null) throw new ArgumentException("缺少 content_b64");

            byte[] data;
            try { data = Convert.FromBase64String(b64); }
            catch (FormatException ex) { throw new ArgumentException("base64 解码失败: " + ex.Message); }

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string backup = null;
            if (File.Exists(path))
            {
                backup = path + ".bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                try { File.Copy(path, backup, true); } catch { backup = null; }
            }

            File.WriteAllBytes(path, data);

            jw.Val("path", path);
            jw.Val("bytes", data.Length);
            jw.Val("backup", backup);
        }

        // -------- /screenshot --------
        static void DoScreenshot(Dictionary<string, object> p, out byte[] png, out int w, out int h)
        {
            int maxWidth = GetInt(p, "max_width", 1600);

            Rectangle bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
            using (var bmp = new Bitmap(bounds.Width, bounds.Height))
            {
                using (var g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);

                Bitmap output = bmp;
                Bitmap resized = null;
                try
                {
                    if (bmp.Width > maxWidth)
                    {
                        double ratio = (double)maxWidth / bmp.Width;
                        int nh = (int)(bmp.Height * ratio);
                        if (nh < 1) nh = 1;
                        resized = new Bitmap(bmp, maxWidth, nh);
                        output = resized;
                    }

                    w = output.Width;
                    h = output.Height;

                    using (var ms = new MemoryStream())
                    {
                        output.Save(ms, ImageFormat.Png);
                        png = ms.ToArray();
                    }
                }
                finally
                {
                    if (resized != null) resized.Dispose();
                }
            }
        }

        // ================================================================
        //  参数取值辅助
        // ================================================================
        static string GetStr(Dictionary<string, object> p, string key, string def)
        {
            object v;
            if (p == null || !p.TryGetValue(key, out v) || v == null) return def;
            string s = v as string;
            if (s != null) return s;
            return v.ToString();
        }

        static int GetInt(Dictionary<string, object> p, string key, int def)
        {
            string s = GetStr(p, key, null);
            if (s == null) return def;
            int r;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out r)) return r;
            object v;
            if (p != null && p.TryGetValue(key, out v) && v is long) return (int)(long)v;
            return def;
        }

        static bool GetBool(Dictionary<string, object> p, string key, bool def)
        {
            object v;
            if (p == null || !p.TryGetValue(key, out v) || v == null) return def;
            if (v is bool) return (bool)v;
            string s = v.ToString();
            // 注意：Python 版 GET 时 "False" 字符串是真值 -> 永远忽略大小写；
            // 这里保持同样语义以兼容
            if (s.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            if (s.Equals("0", StringComparison.Ordinal)) return false;
            return true;
        }

        static string Truncate(string s, int max)
        {
            if (s == null) return "";
            return s.Length <= max ? s : s.Substring(0, max);
        }

        static string JsonOf(Dictionary<string, object> p)
        {
            // 审计里记录参数（单行，对齐 Python json.dumps(params)）
            var sb = new StringBuilder("{");
            bool first = true;
            if (p != null)
            {
                foreach (var kv in p)
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    sb.Append('"').Append(kv.Key).Append("\": ");

                    if (kv.Value is List<object>)
                    {
                        sb.Append('[');
                        bool f2 = true;
                        foreach (var o in (List<object>)kv.Value)
                        {
                            if (!f2) sb.Append(", ");
                            f2 = false;
                            if (o == null) sb.Append("null");
                            else sb.Append('"').Append(o.ToString()).Append('"');
                        }
                        sb.Append(']');
                    }
                    else if (kv.Value is bool) sb.Append((bool)kv.Value ? "true" : "false");
                    else if (kv.Value == null) sb.Append("null");
                    else sb.Append('"').Append(kv.Value.ToString().Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
                }
            }
            sb.Append('}');
            return sb.ToString();
        }

        static string Escape(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }
    }
}
