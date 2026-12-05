// LAN Agent 极简版（C#）—— 用于对比技术方案，验证可行性
// 编译：C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:exe /out:LANAgentCs.exe LANAgentCs.cs
// 特点：无任何第三方依赖、不需要 Python、单文件几十 KB

using System;
using System.IO;
using System.Net;
using System.Text;
using System.Diagnostics;
using System.Collections.Generic;

class LANAgentCs
{
    static string Token = "";
    static string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
    static bool AllowExec = false;

    static void Main(string[] args)
    {
        int port = 8765;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length) port = int.Parse(args[++i]);
            if (args[i] == "--allow-exec") AllowExec = true;
        }

        // 令牌：首次生成，之后复用
        string tokenFile = Path.Combine(BaseDir, "agent_token.txt");
        if (File.Exists(tokenFile)) Token = File.ReadAllText(tokenFile).Trim();
        if (Token.Length == 0)
        {
            Token = Guid.NewGuid().ToString("N");
            File.WriteAllText(tokenFile, Token);
        }

        string ip = GetLanIp();
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("============================================================");
        Console.WriteLine("  LAN Agent (C#)  —— 局域网调试代理");
        Console.WriteLine("============================================================");
        Console.WriteLine("  主机名   : " + Environment.MachineName);
        Console.WriteLine("  内网 IP  : " + ip);
        Console.WriteLine("  监听     : 0.0.0.0:" + port);
        Console.WriteLine("  令牌     : " + Token);
        Console.WriteLine("  命令执行 : " + (AllowExec ? "已开启" : "关闭（只读）"));
        Console.WriteLine("------------------------------------------------------------");
        Console.WriteLine("  Ctrl+C 退出");
        Console.WriteLine("============================================================");

        HttpListener listener = new HttpListener();
        listener.Prefixes.Add("http://+:" + port + "/");
        listener.Start();
        Console.WriteLine("[ready] 监听中...");

        while (true)
        {
            HttpListenerContext ctx = listener.GetContext();
            try { Handle(ctx); }
            catch (Exception ex)
            {
                try {
                    byte[] err = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}");
                    ctx.Response.StatusCode = 500;
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    ctx.Response.OutputStream.Write(err, 0, err.Length);
                } catch { }
            }
            finally { try { ctx.Response.Close(); } catch { } }
        }
    }

    static void Handle(HttpListenerContext ctx)
    {
        string ip = ctx.Request.RemoteEndPoint.Address.ToString();
        string path = ctx.Request.Url.AbsolutePath.Trim('/').ToLower();

        // 令牌校验
        string tok = ctx.Request.Headers["X-Auth-Token"] ?? ctx.Request.QueryString["token"];
        if (tok != Token)
        {
            WriteJson(ctx, 401, "{\"error\":\"unauthorized\"}");
            Log(ip, path, "FAIL 令牌错误");
            return;
        }

        var q = ctx.Request.QueryString;

        switch (path)
        {
            case "info":
                {
                    var sb = new StringBuilder();
                    sb.Append("{\"ok\":true,\"result\":{");
                    sb.Append("\"hostname\":\"" + Escape(Environment.MachineName) + "\",");
                    sb.Append("\"os\":\"" + Escape(Environment.OSVersion.ToString()) + "\",");
                    sb.Append("\"ip\":\"" + GetLanIp() + "\",");
                    sb.Append("\"cwd\":\"" + Escape(Environment.CurrentDirectory) + "\",");
                    sb.Append("\"agent_dir\":\"" + Escape(BaseDir) + "\",");
                    sb.Append("\"time\":\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\",");
                    sb.Append("\"allow_exec\":" + (AllowExec ? "true" : "false") + ",");
                    sb.Append("\"drives\":[");
                    bool first = true;
                    foreach (var d in DriveInfo.GetDrives())
                    {
                        try {
                            if (!d.IsReady) continue;
                            if (!first) sb.Append(",");
                            sb.Append("{\"drive\":\"" + Escape(d.Name) + "\",");
                            sb.Append("\"total_gb\":" + (d.TotalSize / 1073741824) + ",");
                            sb.Append("\"free_gb\":" + (d.AvailableFreeSpace / 1073741824) + "}");
                            first = false;
                        } catch { }
                    }
                    sb.Append("]}}");
                    WriteJson(ctx, 200, sb.ToString());
                    Log(ip, "info", "OK");
                }
                break;

            case "ls":
                {
                    string p = q["path"] ?? ".";
                    if (!Directory.Exists(p))
                    {
                        WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"不是目录\"}");
                        return;
                    }
                    var sb = new StringBuilder("{\"ok\":true,\"result\":{\"path\":\"" + Escape(Path.GetFullPath(p)) + "\",\"entries\":[");
                    bool first = true;
                    foreach (var e in Directory.GetFileSystemEntries(p))
                    {
                        if (!first) sb.Append(",");
                        var fi = new FileInfo(e);
                        sb.Append("{\"name\":\"" + Escape(Path.GetFileName(e)) + "\",");
                        sb.Append("\"type\":\"" + (Directory.Exists(e) ? "dir" : "file") + "\",");
                        sb.Append("\"size\":" + (Directory.Exists(e) ? 0 : fi.Length) + "}");
                        first = false;
                    }
                    sb.Append("]}}");
                    WriteJson(ctx, 200, sb.ToString());
                    Log(ip, "ls", p);
                }
                break;

            case "read":
                {
                    string p = q["path"];
                    if (p == null || !File.Exists(p))
                    {
                        WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"文件不存在\"}");
                        return;
                    }
                    var fi = new FileInfo(p);
                    if (fi.Length > 2 * 1024 * 1024)
                    {
                        WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"文件过大\"}");
                        return;
                    }
                    string text = File.ReadAllText(p, Encoding.GetEncoding(936));
                    WriteJson(ctx, 200, "{\"ok\":true,\"result\":{\"path\":\"" + Escape(fi.FullName)
                        + "\",\"size\":" + fi.Length + ",\"content\":\"" + Escape(text) + "\"}}");
                    Log(ip, "read", p);
                }
                break;

            case "exec":
                {
                    if (!AllowExec)
                    {
                        WriteJson(ctx, 403, "{\"ok\":false,\"error\":\"命令执行未开启\"}");
                        return;
                    }
                    // GET: ?argv=python&argv=--version 或 ?cmd=python --version
                    string cmd = q["cmd"];
                    if (cmd == null)
                    {
                        WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"缺少 cmd 参数\"}");
                        return;
                    }
                    var psi = new ProcessStartInfo("cmd.exe", "/c " + cmd);
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.StandardOutputEncoding = Encoding.GetEncoding(936);
                    psi.StandardErrorEncoding = Encoding.GetEncoding(936);

                    var proc = Process.Start(psi);
                    string stdout = proc.StandardOutput.ReadToEnd();
                    string stderr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit(60000);

                    WriteJson(ctx, 200, "{\"ok\":true,\"result\":{\"returncode\":" + proc.ExitCode
                        + ",\"stdout\":\"" + Escape(stdout) + "\",\"stderr\":\"" + Escape(stderr) + "\"}}");
                    Log(ip, "exec", cmd);
                }
                break;

            default:
                WriteJson(ctx, 404, "{\"error\":\"未知接口\",\"available\":[\"info\",\"ls\",\"read\",\"exec\"]}");
                break;
        }
    }

    static void WriteJson(HttpListenerContext ctx, int code, string json)
    {
        byte[] buf = Encoding.UTF8.GetBytes(json);
        ctx.Response.StatusCode = code;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = buf.Length;
        ctx.Response.OutputStream.Write(buf, 0, buf.Length);
    }

    static void Log(string ip, string op, string detail)
    {
        string line = DateTime.Now.ToString("HH:mm:ss") + "\t" + ip + "\t" + op + "\t" + detail;
        Console.WriteLine(line);
        try {
            File.AppendAllText(Path.Combine(BaseDir, "agent_audit.log"), line + "\r\n", Encoding.UTF8);
        } catch { }
    }

    static string Escape(string s)
    {
        if (s == null) return "";
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 32) sb.Append("\\u" + ((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    static string GetLanIp()
    {
        try
        {
            using (var s = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Dgram, 0))
            {
                s.Connect("8.8.8.8", 80);
                return ((IPEndPoint)s.LocalEndPoint).Address.ToString();
            }
        }
        catch { return "127.0.0.1"; }
    }
}
