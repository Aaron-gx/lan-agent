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
        const string VERSION = "2.1";           // C# 版版本号
        const string PROTO = "2";               // 协议代次
        const int MAX_READ_BYTES = 2 * 1024 * 1024;   // /read 上限 2 MiB（文本接口）
        const int MAX_OUTPUT_BYTES = 256 * 1024;      // 256 KiB
        const int MAX_LIST_ENTRIES = 2000;
        const int MAX_PROC_ROWS = 500;
        const int DEFAULT_PORT = 8765;
        const int MAX_CHUNK = 16 * 1024 * 1024;       // 单次分块上限 16 MiB
        const int DEFAULT_CHUNK = 8 * 1024 * 1024;    // 默认分块 8 MiB
        const int MAX_BODY = 64 * 1024 * 1024;        // 请求体上限 64 MiB（/upload）
        const int MAX_EXEC_SYNC = 120;                // /exec 同步执行上限（秒）

        static readonly string[] CAPS = {
            "info", "ls", "read", "grep", "head_tail", "screenshot", "processes",
            "exec", "write", "download", "upload", "job", "jobs", "job_kill",
            "clipboard", "windows", "focus", "input", "paste", "hash", "mkdir", "net",
            "ping"
        };

        static string BASE_DIR;
        static string TOKEN_FILE;
        static string AUDIT_FILE;
        static string JOBS_DIR;
        static string TOKEN = "";
        static bool ALLOW_EXEC = false;
        static bool ALLOW_WRITE = false;
        static bool ALLOW_CONTROL = false;      // 剪贴板 / 窗口 / 鼠标键盘

        // ---- 安全事件统计（供 /info 暴露）----
        static readonly object _secLock = new object();
        static readonly Dictionary<string, int> _badTokens = new Dictionary<string, int>(StringComparer.Ordinal);
        static int _badTotal = 0;
        static string _lastBadIp = "";
        static string _lastBadTime = "";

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
            JOBS_DIR = Path.Combine(BASE_DIR, "jobs");
            JobManager.JobsDir = JOBS_DIR;
            try { Console.Title = "LAN Agent " + VERSION + " - " + Environment.MachineName; }
            catch { }

            int port = DEFAULT_PORT;
            string host = "0.0.0.0";
            bool newToken = false;
            bool openFw = false, delFw = false;
            string mode = "lan";
            string relayAddr = "", relayKey = "", agentName = "";
            string forcedToken = null;
            var extraWhitelist = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--port": if (i + 1 < args.Length) port = int.Parse(args[++i]); break;
                    case "--host": if (i + 1 < args.Length) host = args[++i]; break;
                    case "--allow-exec": ALLOW_EXEC = true; break;
                    case "--allow-write": ALLOW_WRITE = true; break;
                    case "--allow-control": ALLOW_CONTROL = true; break;
                    case "--allow-all": ALLOW_EXEC = true; ALLOW_WRITE = true; ALLOW_CONTROL = true; break;
                    case "--token":
                        if (i + 1 < args.Length) forcedToken = args[++i];
                        break;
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
            LoadOrCreateToken(newToken, forcedToken);

            // ---- 公网反向模式 ----
            if (mode == "tunnel")
            {
                if (string.IsNullOrEmpty(relayAddr))
                {
                    Console.WriteLine("[错误] --mode tunnel 需要 --relay <中转服务器IP>");
                    Console.WriteLine("       例: LANAgent.exe --mode tunnel --relay relay.example.com --relay-key 密钥");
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
                PrintNics("  ");
                Console.WriteLine("  中转服务器: " + relayAddr);
                Console.WriteLine("  令牌     : " + TOKEN);
                Console.WriteLine("  命令执行 : " + (ALLOW_EXEC ? "已开启（白名单）" : "关闭（只读模式）"));
                Console.WriteLine("  文件写入 : " + (ALLOW_WRITE ? "已开启" : "关闭"));
                Console.WriteLine("  鼠标键盘 : " + (ALLOW_CONTROL ? "已开启" : "关闭"));
                Console.WriteLine("  分块传输 : 已开启（单块 " + HumanSize.Format(DEFAULT_CHUNK) + "）");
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
            Console.WriteLine("LAN Agent " + VERSION + " —— 局域网/公网远程查看与控制代理");
            Console.WriteLine();
            Console.WriteLine("用法: LANAgent.exe [选项]");
            Console.WriteLine();
            Console.WriteLine("  --port <n>            监听端口（默认 8765）");
            Console.WriteLine("  --host <addr>         监听地址（默认 0.0.0.0）");
            Console.WriteLine("  --allow-exec          允许执行命令（白名单内）");
            Console.WriteLine("  --allow-write         允许写文件 / 上传");
            Console.WriteLine("  --allow-control       允许剪贴板、窗口、鼠标键盘");
            Console.WriteLine("  --allow-all           三者全开（= exec + write + control）");
            Console.WriteLine("  --exec-whitelist a,b  追加允许的程序名");
            Console.WriteLine("  --new-token           重新生成访问令牌");
            Console.WriteLine("  --token <str>         指定令牌（写回 agent_token.txt）");
            Console.WriteLine("  --open-firewall       添加防火墙规则后退出（需管理员）");
            Console.WriteLine("  --delete-firewall     删除防火墙规则后退出（需管理员）");
            Console.WriteLine("  --mode lan|tunnel     运行模式（lan=局域网监听，tunnel=公网反向）");
            Console.WriteLine("  --relay <ip[:port]>   tunnel 模式的中转服务器（默认端口 8800）");
            Console.WriteLine("  --relay-key <key>     tunnel 模式的共享密钥");
            Console.WriteLine("  --name <name>         tunnel 模式的注册名（默认机器名）");
            Console.WriteLine("  --help                显示本帮助");
            Console.WriteLine();
            Console.WriteLine("接口一览（v2.1）:");
            Console.WriteLine("  查询   info / ls / read / grep / head_tail / processes / hash / net");
            Console.WriteLine("  传输   download（分块下载） / upload（分块续传） / write（小文件）");
            Console.WriteLine("  执行   exec（同步≤" + MAX_EXEC_SYNC + "s） / job（异步） / jobs / job_kill");
            Console.WriteLine("  控制   screenshot / windows / focus / input / paste / clipboard");
            Console.WriteLine();
            Console.WriteLine("退出即停止服务；删除本 exe 所在文件夹即彻底清除所有痕迹。");
        }

        // ---------------------------------------------------------------- 令牌
        static void LoadOrCreateToken(bool forceNew, string forced)
        {
            string how = null;

            if (!string.IsNullOrEmpty(forced))
            {
                TOKEN = forced.Trim();
                Sec.Save(TOKEN_FILE, TOKEN, out how);
                return;
            }

            if (!forceNew)
            {
                string loaded = Sec.Load(TOKEN_FILE);
                if (!string.IsNullOrEmpty(loaded)) TOKEN = loaded;
                else if (File.Exists(TOKEN_FILE))
                {
                    // 常见原因：令牌文件从别的机器/别的 Windows 用户拷过来，DPAPI 解不开
                    Console.WriteLine("[提示] 令牌文件无法解密（可能来自另一台机器/另一个用户），将重新生成。");
                }
            }

            if (forceNew || string.IsNullOrEmpty(TOKEN))
            {
                TOKEN = Sec.GenerateToken();
                if (!Sec.Save(TOKEN_FILE, TOKEN, out how))
                    Console.WriteLine("[警告] 令牌写入失败，本次仅内存有效。");
            }
        }

        static string GenToken() { return Sec.GenerateToken(); }

        // ---------------------------------------------------------------- 横幅
        static void PrintBanner(string host, int port)
        {
            string line = new string('=', 62);
            string dash = new string('-', 62);
            Console.WriteLine(line);
            Console.WriteLine("  LAN Agent " + VERSION + "  —— 局域网调试代理 (C#)");
            Console.WriteLine(line);
            Console.WriteLine("  主机名   : " + Environment.MachineName);
            PrintNics("  ");
            Console.WriteLine("  监听     : " + host + ":" + port);
            Console.WriteLine("  令牌     : " + TOKEN);
            Console.WriteLine("  命令执行 : " + (ALLOW_EXEC ? "已开启（白名单）" : "关闭（只读模式）"));
            Console.WriteLine("  文件写入 : " + (ALLOW_WRITE ? "已开启" : "关闭"));
            Console.WriteLine("  鼠标键盘 : " + (ALLOW_CONTROL ? "已开启" : "关闭"));
            Console.WriteLine("  审计日志 : " + AUDIT_FILE);
            Console.WriteLine(dash);
            Console.WriteLine("  客户端用法:");
            Console.WriteLine("    LANClient.exe --host " + GetLanIp() + " --token " + TOKEN + " info");
            Console.WriteLine("    LANClient.exe --host " + GetLanIp() + " --token " + TOKEN + " ls D:\\");
            Console.WriteLine("    LANClient.exe --host " + GetLanIp() + " --token " + TOKEN + " get D:\\a.zip");
            Console.WriteLine("    LANClient.exe --host " + GetLanIp() + " --token " + TOKEN + " put a.zip D:\\a.zip");
            Console.WriteLine("    LANClient.exe --host " + GetLanIp() + " --token " + TOKEN + " shot out.png");
            Console.WriteLine(dash);
            Console.WriteLine("  [!] 仅限自有/获授权机器、可信网络使用。Ctrl+C 退出。");
            Console.WriteLine(line);
        }

        /// <summary>打印所有网卡，虚拟网卡（TUN/VMware/Clash）标注出来</summary>
        static void PrintNics(string indent)
        {
            List<NicInfo> nics = Net.List();
            if (nics.Count == 0)
            {
                Console.WriteLine(indent + "内网 IP  : " + GetLanIp() + "（未枚举到网卡）");
                return;
            }
            for (int i = 0; i < nics.Count; i++)
            {
                NicInfo n = nics[i];
                string label = i == 0 ? "内网 IP  : " : "           ";
                string tag = n.Virtual ? "  [虚拟网卡，勿用于直连]" : "";
                Console.WriteLine(indent + label + n.Ip + "  (" + n.Name + ", " + n.Type + ")" + tag);
            }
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
            // 优先用网卡枚举（能跳过 Clash/TUN 的 198.18.x 虚拟地址）
            try
            {
                string ip = Net.BestLanIp();
                if (!string.IsNullOrEmpty(ip) && ip != "127.0.0.1") return ip;
            }
            catch { }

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
                if (clen > MAX_BODY) throw new Exception("请求体过大（上限 " + HumanSize.Format(MAX_BODY) + "）");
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
        static readonly string[] VALID_OPS = CAPS;

        public static Response RoutePublic(Request req, string ip) { return Route(req, ip); }

        /// <summary>供 tunnel 注册帧上报能力列表</summary>
        public static string[] CapsPublic { get { return CAPS; } }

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

            // ---- /ping 免令牌：中转用它判断 Agent 是否还活着，只回最小信息 ----
            if (path == "ping")
            {
                return Response.Json(200, "{\n  \"ok\": true,\n  \"pong\": " + NowMs() + "\n}");
            }

            // ---- 令牌校验：优先 Authorization: Bearer，其次 X-Auth-Token，最后 ?token= ----
            string tok = null;
            string authHeader;
            if (req.Headers.TryGetValue("Authorization", out authHeader) && !string.IsNullOrEmpty(authHeader))
            {
                if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    tok = authHeader.Substring(7).Trim();
                else tok = authHeader.Trim();
            }
            if (string.IsNullOrEmpty(tok) && !req.Headers.TryGetValue("X-Auth-Token", out tok))
                tok = null;
            if (string.IsNullOrEmpty(tok))
                req.Query.TryGetValue("token", out tok);

            if (!ConstTimeEquals(tok ?? "", TOKEN))
            {
                OnBadToken(ip, req.Path);
                return Response.Json(401, "{\n  \"error\": \"unauthorized\",\n  \"hint\": \"令牌错误；用 --new-token 重新生成后可重置\"\n}");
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
            if (path == "upload")
            {
                // 二进制直传：请求体就是文件块，参数全部走 query
                foreach (var kv in req.Query)
                    if (kv.Key != "token") p[kv.Key] = kv.Value;
                p["__body"] = req.Body;
            }
            else if (req.Method == "POST")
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
                // POST 也可以把参数放在 query 上（便于 curl 少写 JSON）
                foreach (var kv in req.Query)
                    if (kv.Key != "token" && !p.ContainsKey(kv.Key)) p[kv.Key] = kv.Value;
            }
            else
            {
                foreach (var kv in req.Query)
                    if (kv.Key != "token") p[kv.Key] = kv.Value;
            }
            p["__method"] = req.Method;

            // ---- 执行 ----
            try
            {
                if (path == "download")
                    return DoDownload(p, ip);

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

        /// <summary>令牌错误：计数、告警、限速（防暴力猜解，也方便排障）</summary>
        static void OnBadToken(string ip, string path)
        {
            int n;
            lock (_secLock)
            {
                _badTotal++;
                if (!_badTokens.TryGetValue(ip, out n)) n = 0;
                n++;
                _badTokens[ip] = n;
                _lastBadIp = ip;
                _lastBadTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            }

            Audit(ip, path, "令牌错误（该 IP 第 " + n + " 次）", false);

            if (n == 3)
            {
                try
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("  [!] 同一来源连续 " + n + " 次令牌错误：" + ip
                        + " —— 若非你本人在调试，说明有人在猜令牌，建议 --new-token");
                    Console.ResetColor();
                }
                catch { }
            }

            // 递增延迟：1 次 200ms，最多 2s，显著降低爆破速率
            int delay = Math.Min(n * 200, 2000);
            Thread.Sleep(delay);
        }

        static string HelpText()
        {
            return "LAN Agent " + VERSION + "  (proto " + PROTO + ")\n"
                 + "主机: " + Environment.MachineName + "  内网IP: " + GetLanIp() + "\n"
                 + "权限: exec=" + (ALLOW_EXEC ? "on" : "off")
                 + " write=" + (ALLOW_WRITE ? "on" : "off")
                 + " control=" + (ALLOW_CONTROL ? "on" : "off") + "\n\n"
                 + "认证: Authorization: Bearer <token>  /  X-Auth-Token: <token>  /  ?token=<token>\n\n"
                 + "查看   GET  /info\n"
                 + "       GET  /ls?path=D:\\&filter=*.cs&depth=2&du=1\n"
                 + "       GET  /read?path=...&offset=0&limit=200\n"
                 + "       GET  /grep?path=...&pattern=xxx&ext=c,h&max=200\n"
                 + "       GET  /head_tail?path=...&n=50&which=head|tail\n"
                 + "       GET  /processes?filter=iar\n"
                 + "       GET  /hash?path=...&algo=sha1|md5|sha256\n"
                 + "       GET  /net\n"
                 + "传输   GET  /download?path=...&offset=0&len=8388608        （原始字节，断点续传）\n"
                 + "       POST /upload?path=...&offset=0&final=1               （body 为原始字节）\n"
                 + "       POST /write  {\"path\":\"...\",\"content_b64\":\"...\"}     （小文件）\n"
                 + "       POST /mkdir?path=...\n"
                 + "执行   POST /exec   {\"argv\":[...],\"timeout\":60}            （同步，≤" + MAX_EXEC_SYNC + "s）\n"
                 + "       POST /job    {\"cmd\":\"...\"} 或 {\"ps\":\"...\"} 或 {\"argv\":[...]}\n"
                 + "       GET  /job?id=<id>&offset=0&stderr=0                    （增量取输出）\n"
                 + "       GET  /jobs\n"
                 + "       POST /job_kill?id=<id>\n"
                 + "控制   GET  /screenshot?max_width=1600&hwnd=<可选>\n"
                 + "       GET  /windows?filter=记事本\n"
                 + "       POST /focus   {\"hwnd\":123} 或 {\"title\":\"记事本\"}\n"
                 + "       POST /input   {\"action\":\"click\",\"x\":100,\"y\":200}\n"
                 + "                     action: move|click|double|right|middle|wheel|key|type\n"
                 + "       GET  /clipboard     POST /clipboard {\"text\":\"...\"}\n"
                 + "       POST /paste   {\"text\":\"含中文也行\",\"restore\":true}\n";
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

                // ---- v2.1 ----
                case "download": throw new Exception("download 只支持 GET，由 Route 直接返回二进制流");
                case "upload": OpUpload(p, jw); return;
                case "hash": OpHash(p, jw); return;
                case "mkdir": OpMkdir(p, jw); return;
                case "net": OpNet(p, jw); return;
                case "job": OpJobStart(p, jw); return;
                case "jobs": OpJobs(p, jw); return;
                case "job_kill": OpJobKill(p, jw); return;
                case "clipboard": OpClipboard(p, jw); return;
                case "windows": OpWindows(p, jw); return;
                case "focus": OpFocus(p, jw); return;
                case "input": OpInput(p, jw); return;
                case "paste": OpPaste(p, jw); return;
                default: throw new Exception("未知接口: " + op);
            }
        }

        // -------- /info --------
        static void OpInfo(Dictionary<string, object> p, JsonWriter jw)
        {
            jw.Val("hostname", Environment.MachineName);
            jw.Val("version", VERSION);
            jw.Val("proto", PROTO);
            jw.Val("os", GetOsString());
            jw.Val("machine", Environment.Is64BitOperatingSystem ? "AMD64" : "x86");
            jw.Val("processor", GetCpuName());
            jw.Val("python", "N/A (C#)");
            jw.Val("user", Environment.UserName);
            jw.Val("admin", IsAdmin());
            jw.Val("cwd", Environment.CurrentDirectory);
            jw.Val("agent_dir", BASE_DIR);
            jw.Val("jobs_dir", JOBS_DIR);
            jw.Val("lan_ip", GetLanIp());
            jw.Val("time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            jw.Val("tz", TimeZoneInfo.Local.StandardName);

            jw.Val("allow_exec", ALLOW_EXEC);
            jw.Val("allow_write", ALLOW_WRITE);
            jw.Val("allow_control", ALLOW_CONTROL);

            jw.Val("max_chunk", MAX_CHUNK);
            jw.Val("max_body", MAX_BODY);
            jw.Val("max_exec_sync", MAX_EXEC_SYNC);

            jw.Arr("ops");
            foreach (var op in CAPS) jw.Item(op);
            jw.EndArr();

            jw.Obj("security");
            lock (_secLock)
            {
                jw.Val("bad_token_total", _badTotal);
                jw.Val("last_bad_ip", _lastBadIp);
                jw.Val("last_bad_time", _lastBadTime);
            }
            jw.EndObj();

            jw.Val("jobs_running", CountRunningJobs());

            jw.Arr("exec_whitelist");
            if (ALLOW_EXEC)
            {
                var list = new List<string>(WHITELIST);
                list.Sort(StringComparer.Ordinal);
                foreach (var w in list) jw.Item(w);
            }
            jw.EndArr();

            jw.Arr("network");
            foreach (var n in Net.List())
            {
                jw.ItemObj();
                jw.Val("name", n.Name);
                jw.Val("ip", n.Ip);
                jw.Val("type", n.Type);
                jw.Val("virtual", n.Virtual);
                jw.EndObj();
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

        static int CountRunningJobs()
        {
            int n = 0;
            foreach (var j in JobManager.All()) if (!j.Finished) n++;
            return n;
        }

        static bool IsAdmin()
        {
            try
            {
                var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                var pr = new System.Security.Principal.WindowsPrincipal(id);
                return pr.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        static long NowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        static string GetOsString()
        {            var os = Environment.OSVersion;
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

            int depth = GetInt(p, "depth", 0);
            if (depth < 0) depth = 0;
            if (depth > 6) depth = 6;
            bool du = GetBool(p, "du", false);
            string filter = GetStr(p, "filter", null);
            Regex rx = string.IsNullOrEmpty(filter) ? null : GlobToRegex(filter);

            int limit = GetInt(p, "limit", MAX_LIST_ENTRIES);
            if (limit <= 0 || limit > 50000) limit = MAX_LIST_ENTRIES;

            var entries = new List<EntryInfo>();
            bool truncated = false;
            Collect(path, "", depth, rx, du, entries, limit, ref truncated);

            entries.Sort((a, b) =>
            {
                int t = (a.Type == "?" ? 1 : (a.IsDir ? 0 : 1))
                      - (b.Type == "?" ? 1 : (b.IsDir ? 0 : 1));
                if (t != 0) return t;
                return string.Compare(a.Name.ToLowerInvariant(), b.Name.ToLowerInvariant(), StringComparison.Ordinal);
            });

            jw.Val("path", path);
            jw.Val("depth", depth);
            jw.Val("filter", filter);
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
                jw.Val("name", "...（已截断，请加 filter 或调小 limit）");
                jw.Val("truncated", true);
                jw.EndObj();
            }
            jw.EndArr();
        }

        static void Collect(string dir, string prefix, int depth, Regex rx, bool du,
                            List<EntryInfo> entries, int limit, ref bool truncated)
        {
            if (truncated) return;

            string[] all;
            try { all = Directory.GetFileSystemEntries(dir); }
            catch { return; }

            foreach (var full in all)
            {
                if (entries.Count >= limit) { truncated = true; return; }
                try
                {
                    bool isDir = Directory.Exists(full);
                    string name = Path.GetFileName(full);
                    string rel = prefix.Length == 0 ? name : prefix + "\\" + name;

                    if (isDir)
                    {
                        long size = du ? DirSize(full) : 0;
                        if (rx == null || rx.IsMatch(name))
                        {
                            entries.Add(new EntryInfo
                            {
                                Name = rel,
                                IsDir = true,
                                Size = size,
                                Mtime = LastWrite(full)
                            });
                        }
                        if (depth > 0)
                            Collect(full, rel, depth - 1, rx, du, entries, limit, ref truncated);
                    }
                    else
                    {
                        if (rx != null && !rx.IsMatch(name)) continue;
                        entries.Add(new EntryInfo
                        {
                            Name = rel,
                            IsDir = false,
                            Size = new FileInfo(full).Length,
                            Mtime = LastWrite(full)
                        });
                    }
                }
                catch (Exception ex)
                {
                    entries.Add(new EntryInfo { Name = Path.GetFileName(full), Type = "?", Error = ex.Message });
                }
            }
        }

        static string LastWrite(string path)
        {
            try { return File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm"); }
            catch { return ""; }
        }

        static long DirSize(string dir)
        {
            long total = 0;
            try
            {
                foreach (var f in Directory.GetFiles(dir))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
                foreach (var d in Directory.GetDirectories(dir))
                {
                    try { total += DirSize(d); } catch { }
                }
            }
            catch { }
            return total;
        }

        static Regex GlobToRegex(string glob)
        {
            var sb = new StringBuilder("^(");
            string[] parts = glob.Split(';');
            bool any = false;
            foreach (string rawPart in parts)
            {
                string g = rawPart.Trim();
                if (g.Length == 0) continue;
                if (any) sb.Append('|');
                any = true;
                foreach (char c in g)
                {
                    switch (c)
                    {
                        case '*': sb.Append("[^\\\\/]*"); break;
                        case '?': sb.Append('.'); break;
                        case '.': sb.Append("\\."); break;
                        default:
                            if ("\\+$^()[]{}|".IndexOf(c) >= 0) sb.Append('\\');
                            sb.Append(c);
                            break;
                    }
                }
            }
            if (!any) sb.Append(".*");
            sb.Append(")$");
            return new Regex(sb.ToString(), RegexOptions.IgnoreCase);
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

            List<string> argv = BuildArgv(p);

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

            int timeout = GetInt(p, "timeout", 60);
            if (timeout <= 0) timeout = 60;
            if (timeout > MAX_EXEC_SYNC) timeout = MAX_EXEC_SYNC;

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
                        jw.Val("hint", "长命令请用 /job（异步，不受超时限制）；同步 exec 上限 " + MAX_EXEC_SYNC + "s");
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

        // -------- /download（分块原始字节，支持断点续传） --------
        static Response DoDownload(Dictionary<string, object> p, string ip)
        {
            string path = Text.SafePath(GetStr(p, "path", null));
            if (!File.Exists(path)) throw new FileNotFoundException("不是文件: " + path);

            long total = new FileInfo(path).Length;
            long offset = GetLong(p, "offset", 0);
            int len = GetInt(p, "len", DEFAULT_CHUNK);

            if (len <= 0) len = DEFAULT_CHUNK;
            if (len > MAX_CHUNK) len = MAX_CHUNK;
            if (offset < 0) offset = 0;
            if (offset > total) offset = total;

            int n = (int)Math.Min((long)len, total - offset);
            byte[] buf = new byte[n];
            int got = 0;
            if (n > 0)
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                    while (got < n)
                    {
                        int r = fs.Read(buf, got, n - got);
                        if (r <= 0) break;
                        got += r;
                    }
                }
            }
            if (got != n)
            {
                byte[] t = new byte[got];
                Array.Copy(buf, t, got);
                buf = t;
            }

            var res = new Response();
            res.Status = 200;
            res.ContentType = "application/octet-stream";
            res.Body = buf;
            res.ExtraHeaders["X-Total-Size"] = total.ToString(CultureInfo.InvariantCulture);
            res.ExtraHeaders["X-Offset"] = offset.ToString(CultureInfo.InvariantCulture);
            res.ExtraHeaders["X-Data-Len"] = buf.Length.ToString(CultureInfo.InvariantCulture);
            res.ExtraHeaders["X-Eof"] = (offset + buf.Length >= total) ? "1" : "0";

            Audit(ip, "download", path + " @" + offset + "+" + buf.Length + "/" + total);
            return res;
        }

        // -------- /upload（分块续传，body 就是原始字节） --------
        static void OpUpload(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_WRITE) throw new UnauthorizedAccessException("上传未开启。启动 agent 时加 --allow-write");

            string path = Text.SafePath(GetStr(p, "path", null));

            byte[] data = null;
            object raw;
            if (p.TryGetValue("__body", out raw)) data = raw as byte[];
            if (data == null) throw new ArgumentException("请求体为空：上传需把文件块作为二进制 body");

            long offset = GetLong(p, "offset", 0);
            bool final = GetBool(p, "final", false);

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            // offset=0 视为新一轮上传，先备份旧文件
            if (offset == 0 && File.Exists(path))
            {
                try { File.Copy(path, path + ".bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"), true); }
                catch { }
            }

            using (var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            {
                if (offset < 0) offset = 0;
                fs.Seek(offset, SeekOrigin.Begin);
                fs.Write(data, 0, data.Length);
                fs.SetLength(offset + data.Length);
                fs.Flush();
            }

            long size = new FileInfo(path).Length;
            jw.Val("path", path);
            jw.Val("offset", offset);
            jw.Val("written", data.Length);
            jw.Val("size", size);
            jw.Val("final", final);
            if (final) jw.Val("sha1", HashUtil.OfFile(path, "sha1"));
        }

        // -------- /hash --------
        static void OpHash(Dictionary<string, object> p, JsonWriter jw)
        {
            string path = Text.SafePath(GetStr(p, "path", null));
            if (!File.Exists(path)) throw new FileNotFoundException("不是文件: " + path);
            string algo = GetStr(p, "algo", "sha1");
            jw.Val("path", path);
            jw.Val("algo", algo);
            jw.Val("size", new FileInfo(path).Length);
            jw.Val("hash", HashUtil.OfFile(path, algo));
        }

        // -------- /mkdir --------
        static void OpMkdir(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_WRITE) throw new UnauthorizedAccessException("写操作未开启。启动 agent 时加 --allow-write");
            string path = Text.SafePath(GetStr(p, "path", null));
            bool created = !Directory.Exists(path);
            if (created) Directory.CreateDirectory(path);
            jw.Val("path", path);
            jw.Val("created", created);
        }

        // -------- /net --------
        static void OpNet(Dictionary<string, object> p, JsonWriter jw)
        {
            jw.Val("best_ip", GetLanIp());
            jw.Arr("interfaces");
            foreach (var n in Net.List())
            {
                jw.ItemObj();
                jw.Val("name", n.Name);
                jw.Val("ip", n.Ip);
                jw.Val("mac", n.Mac);
                jw.Val("type", n.Type);
                jw.Val("virtual", n.Virtual);
                jw.Val("speed_mbps", n.SpeedMbps);
                jw.EndObj();
            }
            jw.EndArr();
        }

        // ================================================================
        //  后台作业（长命令不再被中转 120s 掐断）
        // ================================================================
        static List<string> BuildArgv(Dictionary<string, object> p)
        {
            var argv = new List<string>();

            string ps = GetStr(p, "ps", null);
            if (!string.IsNullOrEmpty(ps))
            {
                argv.Add("powershell");
                argv.Add("-NoProfile");
                argv.Add("-ExecutionPolicy");
                argv.Add("Bypass");
                argv.Add("-Command");
                argv.Add(ps);
                return argv;
            }

            string cmdS = GetStr(p, "cmd", null);
            if (!string.IsNullOrEmpty(cmdS))
            {
                argv.Add("cmd");
                argv.Add("/c");
                argv.Add(cmdS);
                return argv;
            }

            object rawArgv;
            if (p.TryGetValue("argv", out rawArgv) && rawArgv != null)
            {
                var arr = rawArgv as List<object>;
                if (arr != null)
                {
                    foreach (var o in arr) argv.Add(o == null ? "" : o.ToString());
                }
                else
                {
                    string s = rawArgv as string;
                    if (s != null)
                        argv.AddRange(s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries));
                }
            }
            if (argv.Count == 0) throw new ArgumentException("argv 不能为空");
            return argv;
        }

        static void OpJobStart(Dictionary<string, object> p, JsonWriter jw)
        {
            // 带 id 的请求视为"取输出"
            if (!string.IsNullOrEmpty(GetStr(p, "id", null)))
            {
                OpJobGet(p, jw);
                return;
            }

            if (!ALLOW_EXEC) throw new UnauthorizedAccessException("命令执行未开启。启动 agent 时加 --allow-exec");

            List<string> argv = BuildArgv(p);
            string cwd = GetStr(p, "cwd", null);
            if (string.IsNullOrEmpty(cwd)) cwd = BASE_DIR;

            int timeout = GetInt(p, "timeout", 0);      // 0 = 不限时
            if (timeout < 0) timeout = 0;

            string prog = argv[0].Trim().ToLowerInvariant();
            if (prog.EndsWith(".exe")) prog = prog.Substring(0, prog.Length - 4);
            if (!WHITELIST.Contains(prog))
            {
                var sorted = new List<string>(WHITELIST);
                sorted.Sort(StringComparer.Ordinal);
                throw new UnauthorizedAccessException("程序 '" + prog + "' 不在白名单内。可用: " + string.Join(", ", sorted.ToArray()));
            }

            string exe = FindExecutable(argv[0]);
            if (exe == null) throw new FileNotFoundException("找不到程序: " + argv[0]);

            var sbArgs = new StringBuilder();
            for (int i = 1; i < argv.Count; i++)
            {
                if (i > 1) sbArgs.Append(' ');
                sbArgs.Append(QuoteArg(argv[i]));
            }

            JobInfo job = JobManager.Start(exe, sbArgs.ToString(), cwd, timeout,
                                           string.Join(" ", argv.ToArray()));

            jw.Val("id", job.Id);
            jw.Val("pid", job.Pid);
            jw.Val("cwd", cwd);
            jw.Val("timeout", timeout);
            jw.Val("out", job.OutPath);
            jw.Val("err", job.ErrPath);
            jw.Val("hint", "用 GET /job?id=" + job.Id + "&offset=0 增量取输出");
        }

        static void OpJobGet(Dictionary<string, object> p, JsonWriter jw)
        {
            string id = GetStr(p, "id", null);
            JobInfo job = JobManager.Get(id);
            if (job == null) throw new KeyNotFoundException("没有这个作业: " + id);

            long off = GetLong(p, "offset", 0);
            bool stderr = GetBool(p, "stderr", false);
            int max = GetInt(p, "max", MAX_OUTPUT_BYTES);
            if (max <= 0 || max > MAX_OUTPUT_BYTES) max = MAX_OUTPUT_BYTES;

            long newOff;
            bool eof;
            string enc;
            string text = JobManager.ReadOutput(job, stderr, off, max, out newOff, out eof, out enc);

            jw.Val("id", job.Id);
            jw.Val("argv", job.ArgvText);
            jw.Val("running", !job.Finished);
            jw.Val("killed", job.Killed);
            jw.Val("timed_out", job.TimedOut);
            if (job.Finished) jw.Val("returncode", job.ReturnCode);
            jw.Val("elapsed_s", Math.Round((DateTime.Now - job.Start).TotalSeconds, 1));
            jw.Val("stream", stderr ? "stderr" : "stdout");
            jw.Val("offset", newOff);
            jw.Val("eof", eof);
            jw.Val("encoding", enc);
            jw.Val("content", text);
        }

        static void OpJobs(Dictionary<string, object> p, JsonWriter jw)
        {
            List<JobInfo> all = JobManager.All();
            jw.Val("count", all.Count);
            jw.Val("dir", JOBS_DIR);
            jw.Arr("jobs");
            foreach (var j in all)
            {
                jw.ItemObj();
                jw.Val("id", j.Id);
                jw.Val("pid", j.Pid);
                jw.Val("argv", j.ArgvText);
                jw.Val("cwd", j.Cwd);
                jw.Val("running", !j.Finished);
                jw.Val("killed", j.Killed);
                jw.Val("timed_out", j.TimedOut);
                if (j.Finished) jw.Val("returncode", j.ReturnCode);
                jw.Val("elapsed_s", Math.Round((DateTime.Now - j.Start).TotalSeconds, 1));
                jw.Val("stdout_bytes", JobManager.SizeOf(j, false));
                jw.Val("stderr_bytes", JobManager.SizeOf(j, true));
                jw.EndObj();
            }
            jw.EndArr();
        }

        static void OpJobKill(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_EXEC) throw new UnauthorizedAccessException("命令执行未开启。启动 agent 时加 --allow-exec");
            JobInfo job = JobManager.Get(GetStr(p, "id", null));
            if (job == null) throw new KeyNotFoundException("没有这个作业");
            JobManager.KillTree(job);
            jw.Val("id", job.Id);
            jw.Val("killed", true);
        }

        // ================================================================
        //  剪贴板 / 窗口 / 输入
        // ================================================================
        static void OpClipboard(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_CONTROL) throw new UnauthorizedAccessException("剪贴板未开启。启动 agent 时加 --allow-control");

            string method = GetStr(p, "__method", "GET");
            string text = GetStr(p, "text", null);

            if (method == "POST" || text != null)
            {
                bool ok = Clip.SetText(text ?? "");
                jw.Val("written", ok);
                jw.Val("length", (text ?? "").Length);
                return;
            }

            string cur = Clip.GetText();
            jw.Val("text", cur);
            jw.Val("length", cur == null ? 0 : cur.Length);
            jw.Val("empty", string.IsNullOrEmpty(cur));
        }

        static void OpWindows(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_CONTROL) throw new UnauthorizedAccessException("窗口控制未开启。启动 agent 时加 --allow-control");

            string filter = (GetStr(p, "filter", "") ?? "").ToLowerInvariant();
            List<WinInfo> list = Win32.ListWindows();

            int n = 0;
            jw.Arr("windows");
            foreach (var w in list)
            {
                if (filter.Length > 0 && w.Title.ToLowerInvariant().IndexOf(filter, StringComparison.Ordinal) < 0) continue;
                jw.ItemObj();
                jw.Val("hwnd", w.Hwnd.ToInt64());
                jw.Val("title", w.Title);
                jw.Val("class", w.Class);
                jw.Val("process", w.Process);
                jw.Val("pid", (int)w.Pid);
                jw.Val("x", w.X);
                jw.Val("y", w.Y);
                jw.Val("w", w.W);
                jw.Val("h", w.H);
                jw.Val("minimized", w.Minimized);
                jw.Val("foreground", w.Foreground);
                jw.EndObj();
                n++;
            }
            jw.EndArr();
            jw.Val("count", n);
        }

        static void OpFocus(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_CONTROL) throw new UnauthorizedAccessException("窗口控制未开启。启动 agent 时加 --allow-control");

            long hwndVal = GetLong(p, "hwnd", 0);
            string title = GetStr(p, "title", null);

            WinInfo target = null;
            if (hwndVal != 0)
            {
                target = new WinInfo();
                target.Hwnd = new IntPtr(hwndVal);
                target.Title = "";
            }
            else if (!string.IsNullOrEmpty(title)) target = Win32.FindByTitle(title);

            if (target == null) throw new ArgumentException("没找到窗口：请给 hwnd 或 title");
            bool ok = Win32.Focus(target.Hwnd);

            jw.Val("hwnd", target.Hwnd.ToInt64());
            jw.Val("title", target.Title);
            jw.Val("ok", ok);
        }

        static void OpInput(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_CONTROL) throw new UnauthorizedAccessException("鼠标键盘未开启。启动 agent 时加 --allow-control");

            string action = (GetStr(p, "action", "") ?? "").ToLowerInvariant();
            int x = GetInt(p, "x", 0);
            int y = GetInt(p, "y", 0);

            if (action == "move")
            {
                Win32.MoveMouse(x, y);
                jw.Val("action", "move");
                jw.Val("x", x);
                jw.Val("y", y);
                return;
            }

            if (action == "click" || action == "double" || action == "right" || action == "middle")
            {
                if (p.ContainsKey("x")) Win32.MoveMouse(x, y);
                string btn = action == "right" ? "right" : (action == "middle" ? "middle" : "left");
                int clicks = action == "double" ? 2 : GetInt(p, "clicks", 1);
                Win32.Click(btn, clicks);
                jw.Val("action", action);
                jw.Val("button", btn);
                jw.Val("clicks", clicks);
                return;
            }

            if (action == "wheel")
            {
                int delta = GetInt(p, "delta", -120);
                Win32.Wheel(delta);
                jw.Val("action", "wheel");
                jw.Val("delta", delta);
                return;
            }

            if (action == "key")
            {
                string err;
                byte[] keys = Win32.ParseCombo(GetStr(p, "keys", null), out err);
                if (keys == null) throw new ArgumentException(err);
                Win32.Hotkey(keys);
                jw.Val("action", "key");
                jw.Val("keys", GetStr(p, "keys", ""));
                return;
            }

            if (action == "type")
            {
                string text = GetStr(p, "text", "");
                if (!Win32.TypeAscii(text))
                    throw new ArgumentException("含非 ASCII 字符，改用 /paste（走剪贴板粘贴，支持中文）");
                jw.Val("action", "type");
                jw.Val("chars", text.Length);
                return;
            }

            throw new ArgumentException("未知 action: " + action + "（支持 move/click/double/right/middle/wheel/key/type）");
        }

        static void OpPaste(Dictionary<string, object> p, JsonWriter jw)
        {
            if (!ALLOW_CONTROL) throw new UnauthorizedAccessException("粘贴未开启。启动 agent 时加 --allow-control");

            string text = GetStr(p, "text", "") ?? "";
            string keep = Clip.GetText();          // 备份原剪贴板内容

            if (!Clip.SetText(text)) throw new Exception("写剪贴板失败");
            Thread.Sleep(150);
            Win32.Hotkey(new byte[] { Win32.VK_CONTROL, 0x56 });   // Ctrl+V
            Thread.Sleep(150);

            bool restore = GetBool(p, "restore", true);
            if (restore && keep != null) Clip.SetText(keep);

            jw.Val("ok", true);
            jw.Val("chars", text.Length);
            jw.Val("restored", restore);
        }

        // -------- /screenshot --------
        static void DoScreenshot(Dictionary<string, object> p, out byte[] png, out int w, out int h)
        {
            int maxWidth = GetInt(p, "max_width", 1600);
            if (maxWidth < 200) maxWidth = 200;
            if (maxWidth > 4000) maxWidth = 4000;

            // hwnd 有值 -> 只截那个窗口所在的屏幕区域（不调用 PrintWindow，避免黑屏/DWM 兼容问题）
            Rectangle bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
            long hwndVal = GetLong(p, "hwnd", 0);
            if (hwndVal != 0)
            {
                try
                {
                    var wi = new WinInfo();
                    wi.Hwnd = new IntPtr(hwndVal);
                    foreach (var x in Win32.ListWindows())
                    {
                        if (x.Hwnd == wi.Hwnd) { wi = x; break; }
                    }
                    if (wi.W > 4 && wi.H > 4)
                        bounds = new Rectangle(wi.X, wi.Y, wi.W, wi.H);
                }
                catch { }
            }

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

        static long GetLong(Dictionary<string, object> p, string key, long def)
        {
            string s = GetStr(p, key, null);
            if (s == null) return def;
            long r;
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out r)) return r;
            object v;
            if (p != null && p.TryGetValue(key, out v) && v != null)
            {
                if (v is long) return (long)v;
                if (v is int) return (int)v;
                if (v is double) return (long)(double)v;
            }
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
                    if (kv.Key.StartsWith("__", StringComparison.Ordinal)) continue;   // 内部字段（__body/__method）
                    if (!first) sb.Append(", ");
                    first = false;
                    sb.Append('"').Append(kv.Key).Append("\": ");

                    if (kv.Value is byte[])
                    {
                        sb.Append("\"<").Append(((byte[])kv.Value).Length).Append(" bytes>\"");
                    }
                    else if (kv.Value is List<object>)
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
