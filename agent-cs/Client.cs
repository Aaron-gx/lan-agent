// ============================================================================
//  Client.cs —— LAN Agent 命令行客户端（C# 版）
//
//  与 Python 版 client.py 输出格式逐字对齐，方便直接替换。
//  用法:
//    LANClient.exe --host 10.7.80.21 --token xxx info
//    LANClient.exe --host 10.7.80.21 --token xxx ls "D:\"
//    LANClient.exe --host 10.7.80.21 --token xxx read "D:\a.c" --limit 50
//    LANClient.exe --host 10.7.80.21 --token xxx grep "D:\" pattern --ext c
//    LANClient.exe --host 10.7.80.21 --token xxx tail "D:\build.log" -n 40
//    LANClient.exe --host 10.7.80.21 --token xxx ps iar
//    LANClient.exe --host 10.7.80.21 --token xxx shot screen.png
//    LANClient.exe --host 10.7.80.21 --token xxx sh python --version
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace LanAgent
{
    public class Client
    {
        const int DEFAULT_PORT = 8765;
        static readonly string SEP = new string('-', 78);

        static string EXE_DIR
        {
            get { return Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location); }
        }

        public static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            // ---- 全局参数 ----
            string host = null, token = "", savePath = "", agent = null;
            int port = DEFAULT_PORT;
            bool raw = false;

            int i = 0;
            for (; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--host" && i + 1 < args.Length) { host = args[++i]; continue; }
                if (a == "--port" && i + 1 < args.Length) { port = int.Parse(args[++i]); continue; }
                if (a == "--token" && i + 1 < args.Length) { token = args[++i]; continue; }
                if ((a == "--agent" || a == "--name") && i + 1 < args.Length) { agent = args[++i]; continue; }
                if (a == "--raw") { raw = true; continue; }
                if (a == "--save" && i + 1 < args.Length) { savePath = args[++i]; continue; }
                if (a == "--help" || a == "-h") { Usage(); return 0; }
                break;   // 全局参数结束，后面是子命令
            }

            if (host == null) { Console.Error.WriteLine("错误: 缺少 --host"); Usage(); return 2; }
            if (i >= args.Length) { Console.Error.WriteLine("错误: 缺少子命令"); Usage(); return 2; }

            // 公网模式：--host 填 relay 地址，--agent 填目标机注册名
            if (!string.IsNullOrEmpty(agent))
                HttpUtil.Prefix = "/a/" + Uri.EscapeDataString(agent);

            string cmd = args[i++].ToLowerInvariant();

            token = ResolveToken(token);
            if (string.IsNullOrEmpty(token))
            {
                Console.Error.WriteLine("缺少令牌：用 --token 传入，或设置 LAN_AGENT_TOKEN，"
                                      + "或把令牌写入同目录 client_token.txt");
                return 2;
            }

            try
            {
                switch (cmd)
                {
                    case "info": return CmdInfo(host, port, token, raw, savePath);
                    case "ls": return CmdLs(host, port, token, args, i, raw, savePath);
                    case "read": return CmdRead(host, port, token, args, i, raw, savePath);
                    case "grep": return CmdGrep(host, port, token, args, i, raw, savePath);
                    case "head": return CmdHeadTail(host, port, token, args, i, "head");
                    case "tail": return CmdHeadTail(host, port, token, args, i, "tail");
                    case "ps": return CmdPs(host, port, token, args, i);
                    case "shot": return CmdShot(host, port, token, args, i);
                    case "sh": return CmdSh(host, port, token, args, i);

                    // ---- v2.1 ----
                    case "get": return CmdGet(host, port, token, args, i);
                    case "put": return CmdPut(host, port, token, args, i);
                    case "job": return CmdJob(host, port, token, args, i);
                    case "jobout": return CmdJobOut(host, port, token, args, i);
                    case "jobs": return CmdJobs(host, port, token);
                    case "kill": return CmdKill(host, port, token, args, i);
                    case "clip": return CmdClip(host, port, token, args, i);
                    case "win": return CmdWin(host, port, token, args, i);
                    case "focus": return CmdFocus(host, port, token, args, i);
                    case "mouse": return CmdMouse(host, port, token, args, i);
                    case "type": return CmdType(host, port, token, args, i);
                    case "paste": return CmdPaste(host, port, token, args, i);
                    case "hash": return CmdHash(host, port, token, args, i);
                    case "net": return CmdNet(host, port, token);
                    default:
                        Console.Error.WriteLine("未知子命令: " + cmd);
                        Usage();
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[错误] " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        static void Usage()
        {
            Console.WriteLine("LAN Agent 客户端");
            Console.WriteLine();
            Console.WriteLine("全局参数:");
            Console.WriteLine("  --host <ip>      目标机器 IP（必填）");
            Console.WriteLine("  --port <n>       端口（默认 8765）");
            Console.WriteLine("  --agent <name>   公网模式：填 relay 地址 + 目标机注册名");
            Console.WriteLine("                   例: --host relay.example.com --port 8800 --agent j504-18");
            Console.WriteLine("  --token <t>      访问令牌（或 LAN_AGENT_TOKEN / client_token.txt）");
            Console.WriteLine("  --raw            输出原始 JSON");
            Console.WriteLine("  --save <file>    把 JSON 保存到文件");
            Console.WriteLine();
            Console.WriteLine("子命令:");
            Console.WriteLine("  info                         机器基础信息");
            Console.WriteLine("  ls [path]                    列目录");
            Console.WriteLine("  read <path> [--offset N] [--limit N]");
            Console.WriteLine("  grep <path> <pattern> [--ext c,h] [--max 200] [--case]");
            Console.WriteLine("  head <path> [-n 50]");
            Console.WriteLine("  tail <path> [-n 50]");
            Console.WriteLine("  ps [filter]                  进程列表");
            Console.WriteLine("  shot [out.png] [--width 1600]");
            Console.WriteLine("  sh <命令...> [--cwd dir] [--timeout 120]");
            Console.WriteLine();
            Console.WriteLine("v2.1 新增:");
            Console.WriteLine("  get <远端路径> [本地文件] [--resume]     分块下载（断点续传）");
            Console.WriteLine("  put <本地文件> <远端路径> [--resume]     分块上传（断点续传）");
            Console.WriteLine("  hash <远端路径> [--algo sha1|md5|sha256]");
            Console.WriteLine("  net                                     网卡列表（标注虚拟网卡）");
            Console.WriteLine("  job <命令...>                           异步启动（不受 120s 限制）");
            Console.WriteLine("  jobout <id> [--stderr]                  边跑边看输出");
            Console.WriteLine("  jobs                                    作业列表");
            Console.WriteLine("  kill <id>                               终止作业（整棵进程树）");
            Console.WriteLine("  clip [文本]                             读/写远端剪贴板");
            Console.WriteLine("  win [关键字]                            窗口列表");
            Console.WriteLine("  focus <标题关键字> | --hwnd <N>          切换前台窗口");
            Console.WriteLine("  mouse <x> <y> [--click|--double|--right]");
            Console.WriteLine("  type <文本>                             仅 ASCII");
            Console.WriteLine("  paste <文本>                            支持中文（走剪贴板）");
        }

        // ---------------------------------------------------------------- 令牌
        static string ResolveToken(string cliToken)
        {
            if (!string.IsNullOrEmpty(cliToken)) return cliToken.Trim();

            string env = Environment.GetEnvironmentVariable("LAN_AGENT_TOKEN");
            if (!string.IsNullOrEmpty(env)) return env.Trim();

            // C# 版修复: 在 exe 所在目录找（Python 版打包后在临时目录，是 bug）
            string tf = Path.Combine(EXE_DIR, "client_token.txt");
            if (File.Exists(tf)) return File.ReadAllText(tf, Encoding.UTF8).Trim();

            return "";
        }

        // ---------------------------------------------------------------- 输出工具
        static void PrintErr(Dictionary<string, object> res)
        {
            Console.WriteLine("错误: " + J.Str(res, "error", "None"));
        }

        static void Dump(Dictionary<string, object> res, bool raw, string savePath)
        {
            // 用本地 JsonWriter 重新序列化（保持一致的缩进）
            string text = JsonUtil.Pretty(res);
            if (!string.IsNullOrEmpty(savePath))
            {
                File.WriteAllText(savePath, text, new UTF8Encoding(false));
                Console.WriteLine("已保存到 " + savePath);
            }
            if (raw) Console.WriteLine(text);
        }

        // ---------------------------------------------------------------- info
        static int CmdInfo(string host, int port, string token, bool raw, string savePath)
        {
            var r = HttpUtil.Get(host, port, "info", null, token);
            var res = HttpUtil.ParseEnvelope(r);

            if (raw || savePath.Length > 0) { Dump(res, raw, savePath); return 0; }
            if (!J.Bool(res, "ok")) { PrintErr(res); return 0; }

            var d = J.Obj(res["result"]);
            Console.WriteLine("主机名   : " + J.Str(d, "hostname"));
            Console.WriteLine("系统     : " + J.Str(d, "os"));
            Console.WriteLine("架构     : " + J.Str(d, "machine") + " / " + J.Str(d, "processor"));
            Console.WriteLine("Python   : " + J.Str(d, "python"));
            Console.WriteLine("内网 IP  : " + J.Str(d, "lan_ip"));
            Console.WriteLine("当前目录 : " + J.Str(d, "cwd"));
            Console.WriteLine("代理目录 : " + J.Str(d, "agent_dir"));
            Console.WriteLine("服务器时间: " + J.Str(d, "time"));
            Console.WriteLine("命令执行 : " + (J.Bool(d, "allow_exec") ? "已开启" : "关闭（只读）"));

            object wlObj;
            if (d.TryGetValue("exec_whitelist", out wlObj) && wlObj is List<object> && ((List<object>)wlObj).Count > 0)
            {
                var names = new List<string>();
                foreach (var o in (List<object>)wlObj) names.Add(o.ToString());
                Console.WriteLine("白名单   : " + string.Join(", ", names.ToArray()));
            }

            Console.WriteLine();
            Console.WriteLine("磁盘：");
            object drvObj;
            if (d.TryGetValue("drives", out drvObj) && drvObj is List<object>)
            {
                foreach (var o in (List<object>)drvObj)
                {
                    var dr = J.Obj(o);
                    Console.WriteLine("  " + J.Str(dr, "drive")
                        + "  总 " + J.Str(dr, "total")
                        + "  已用 " + J.Str(dr, "used")
                        + "  可用 " + J.Str(dr, "free"));
                }
            }
            return 0;
        }

        // ---------------------------------------------------------------- ls
        static int CmdLs(string host, int port, string token, string[] args, int i,
                         bool raw, string savePath)
        {
            string path = (i < args.Length && !args[i].StartsWith("--")) ? args[i] : ".";

            var prm = new Dictionary<string, string> { { "path", path } };
            var r = HttpUtil.Get(host, port, "ls", prm, token);
            var res = HttpUtil.ParseEnvelope(r);

            if (raw || savePath.Length > 0) { Dump(res, raw, savePath); return 0; }
            if (!J.Bool(res, "ok")) { PrintErr(res); return 0; }

            var d = J.Obj(res["result"]);
            Console.WriteLine("目录: " + J.Str(d, "path") + "  （" + J.Int(d, "count") + " 项）");
            Console.WriteLine(SEP);

            object entObj;
            if (d.TryGetValue("entries", out entObj) && entObj is List<object>)
            {
                foreach (var o in (List<object>)entObj)
                {
                    var e = J.Obj(o);
                    if (J.Bool(e, "truncated")) { Console.WriteLine(J.Str(e, "name")); continue; }

                    string type = J.Str(e, "type", "");
                    string mark = type == "dir" ? "DIR " : "    ";
                    string size = type == "file"
                        ? J.Str(e, "size_h", "").PadLeft(9)
                        : new string(' ', 9);
                    Console.WriteLine(mark + size + "  " + J.Str(e, "mtime", "") + "  " + J.Str(e, "name", ""));
                }
            }
            return 0;
        }

        // ---------------------------------------------------------------- read
        static int CmdRead(string host, int port, string token, string[] args, int i,
                           bool raw, string savePath)
        {
            if (i >= args.Length) { Console.Error.WriteLine("错误: read 需要文件路径"); return 2; }
            string path = args[i++];

            int offset = 0, limit = 0;
            for (; i < args.Length; i++)
            {
                if (args[i] == "--offset" && i + 1 < args.Length) offset = int.Parse(args[++i]);
                else if (args[i] == "--limit" && i + 1 < args.Length) limit = int.Parse(args[++i]);
            }

            var prm = new Dictionary<string, string> { { "path", path } };
            if (offset != 0) prm["offset"] = offset.ToString();
            if (limit != 0) prm["limit"] = limit.ToString();

            var r = HttpUtil.Get(host, port, "read", prm, token);
            var res = HttpUtil.ParseEnvelope(r);

            if (raw || savePath.Length > 0) { Dump(res, raw, savePath); return 0; }
            if (!J.Bool(res, "ok")) { PrintErr(res); return 0; }

            var d = J.Obj(res["result"]);
            Console.WriteLine("文件: " + J.Str(d, "path") + "  (" + J.Int(d, "size") + " 字节, 编码 "
                            + J.Str(d, "encoding") + ", 共 " + J.Int(d, "total_lines") + " 行)");
            Console.WriteLine(SEP);
            Console.Write(J.Str(d, "content", ""));
            if (J.Bool(d, "truncated")) Console.WriteLine("\n...（输出已截断）");
            else Console.WriteLine();
            return 0;
        }

        // ---------------------------------------------------------------- grep
        static int CmdGrep(string host, int port, string token, string[] args, int i,
                           bool raw, string savePath)
        {
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine("错误: grep 需要 <path> <pattern>");
                return 2;
            }
            string path = args[i++];
            string pattern = args[i++];

            string ext = "";
            int max = 200;
            bool ignoreCase = true;
            for (; i < args.Length; i++)
            {
                if (args[i] == "--ext" && i + 1 < args.Length) ext = args[++i];
                else if (args[i] == "--max" && i + 1 < args.Length) max = int.Parse(args[++i]);
                else if (args[i] == "--case") ignoreCase = false;
            }

            var prm = new Dictionary<string, string>
            {
                { "path", path }, { "pattern", pattern }, { "max", max.ToString() },
                { "ignore_case", ignoreCase ? "true" : "false" }
            };
            if (ext.Length > 0) prm["ext"] = ext;

            var r = HttpUtil.Get(host, port, "grep", prm, token);
            var res = HttpUtil.ParseEnvelope(r);

            if (raw || savePath.Length > 0) { Dump(res, raw, savePath); return 0; }
            if (!J.Bool(res, "ok")) { PrintErr(res); return 0; }

            var d = J.Obj(res["result"]);
            Console.WriteLine("搜索: " + J.Str(d, "pattern") + "  于 " + J.Str(d, "root")
                            + "  （扫描 " + J.Int(d, "scanned") + " 个文件）");
            Console.WriteLine(SEP);

            int count = 0;
            object hitObj;
            if (d.TryGetValue("hits", out hitObj) && hitObj is List<object>)
            {
                foreach (var o in (List<object>)hitObj)
                {
                    var h = J.Obj(o);
                    Console.WriteLine(J.Str(h, "file") + ":" + J.Int(h, "line") + ": " + J.Str(h, "text"));
                    count++;
                }
            }

            Console.WriteLine();
            Console.Write("共 " + count + " 处匹配");
            if (J.Bool(d, "truncated")) Console.Write("（已截断）");
            Console.WriteLine();
            return 0;
        }

        // ---------------------------------------------------------------- head/tail
        static int CmdHeadTail(string host, int port, string token, string[] args, int i, string which)
        {
            if (i >= args.Length) { Console.Error.WriteLine("错误: " + which + " 需要文件路径"); return 2; }
            string path = args[i++];

            int n = 50;
            for (; i < args.Length; i++)
                if (args[i] == "-n" && i + 1 < args.Length) n = int.Parse(args[++i]);

            var prm = new Dictionary<string, string>
            {
                { "path", path }, { "n", n.ToString() }, { "which", which }
            };
            var r = HttpUtil.Get(host, port, "head_tail", prm, token);
            var res = HttpUtil.ParseEnvelope(r);

            if (!J.Bool(res, "ok")) { PrintErr(res); return 0; }

            var d = J.Obj(res["result"]);
            Console.WriteLine(J.Str(d, "path") + "  (共 " + J.Int(d, "total_lines") + " 行, "
                            + (which == "head" ? "前" : "后") + " " + n + " 行)");
            Console.WriteLine(SEP);
            Console.Write(J.Str(d, "content", ""));
            Console.WriteLine();
            return 0;
        }

        // ---------------------------------------------------------------- ps
        static int CmdPs(string host, int port, string token, string[] args, int i)
        {
            string filter = (i < args.Length && !args[i].StartsWith("--")) ? args[i] : "";

            var prm = new Dictionary<string, string> { { "filter", filter } };
            var r = HttpUtil.Get(host, port, "processes", prm, token);
            var res = HttpUtil.ParseEnvelope(r);

            if (!J.Bool(res, "ok")) { PrintErr(res); return 0; }

            var d = J.Obj(res["result"]);
            object procObj;
            if (d.TryGetValue("processes", out procObj) && procObj is List<object>)
            {
                int count = J.Int(d, "count");
                Console.Write("共 " + count + " 个进程");
                if (count > 500) Console.Write("（最多显示 500）");
                Console.WriteLine();
                Console.WriteLine(SEP);

                foreach (var o in (List<object>)procObj)
                {
                    var p = J.Obj(o);
                    Console.WriteLine(J.Str(p, "pid", "").PadLeft(8) + "  "
                                    + J.Str(p, "mem", "").PadLeft(12) + "  "
                                    + J.Str(p, "name", ""));
                }
            }
            else Console.WriteLine(J.Str(d, "raw", ""));
            return 0;
        }

        // ---------------------------------------------------------------- shot
        static int CmdShot(string host, int port, string token, string[] args, int i)
        {
            string outFile = (i < args.Length && !args[i].StartsWith("--")) ? args[i] : "screen.png";
            if (i < args.Length && !args[i].StartsWith("--")) i++;

            int width = 1600;
            for (; i < args.Length; i++)
                if (args[i] == "--width" && i + 1 < args.Length) width = int.Parse(args[++i]);

            var prm = new Dictionary<string, string> { { "max_width", width.ToString() } };
            var r = HttpUtil.Get(host, port, "screenshot", prm, token);

            if (r.IsImage)
            {
                File.WriteAllBytes(outFile, r.Body);
                Console.WriteLine("截图已保存: " + outFile + "  (" + r.Body.Length + " 字节)");
            }
            else
            {
                try
                {
                    var res = HttpUtil.ParseEnvelope(r);
                    PrintErr(res);
                }
                catch { Console.WriteLine("错误: 无法解析响应"); }
            }
            return 0;
        }

        // ---------------------------------------------------------------- sh
        static int CmdSh(string host, int port, string token, string[] args, int i)
        {
            var argv = new List<string>();
            string cwd = "";
            int timeout = 120;

            for (; i < args.Length; i++)
            {
                if (args[i] == "--") continue;
                if (args[i] == "--cwd" && i + 1 < args.Length) { cwd = args[++i]; continue; }
                if (args[i] == "--timeout" && i + 1 < args.Length) { timeout = int.Parse(args[++i]); continue; }
                argv.Add(args[i]);
            }

            if (argv.Count == 0) { Console.Error.WriteLine("错误: sh 需要命令"); return 2; }

            var jw = JsonWriter.Object();
            jw.Arr("argv");
            foreach (var a in argv) jw.Item(a);
            jw.EndArr();
            if (cwd.Length > 0) jw.Val("cwd", cwd);
            jw.Val("timeout", timeout);
            jw.EndObj();

            var r = HttpUtil.Post(host, port, "exec", jw.ToString(), token);
            var res = HttpUtil.ParseEnvelope(r);

            if (!J.Bool(res, "ok")) { PrintErr(res); return 0; }

            var d = J.Obj(res["result"]);
            string shownCwd = J.Str(d, "cwd", null);
            Console.WriteLine("$ " + string.Join(" ", argv.ToArray()) + "   (cwd=" + shownCwd + ")");
            Console.WriteLine(SEP);

            string so = J.Str(d, "stdout", "");
            string se = J.Str(d, "stderr", "");
            if (so.Length > 0) Console.WriteLine(so.TrimEnd());
            if (se.Length > 0) Console.WriteLine("[stderr] " + se.TrimEnd());

            Console.WriteLine(SEP);
            if (J.Has(d, "returncode"))
                Console.WriteLine("返回码 " + J.Int(d, "returncode") + "  耗时 " + J.Str(d, "elapsed_s") + "s");
            else
                Console.WriteLine(J.Str(d, "error", "未知错误"));
            return 0;
        }

        // ================================================================
        //  v2.1 新增子命令
        // ================================================================
        static Dictionary<string, object> GetEnv(string host, int port, string token,
                                                 string op, Dictionary<string, string> prm)
        {
            return HttpUtil.ParseEnvelope(HttpUtil.Get(host, port, op, prm, token));
        }

        static Dictionary<string, object> PostJson(string host, int port, string token,
                                                   string op, string json)
        {
            return HttpUtil.ParseEnvelope(HttpUtil.Post(host, port, op, json, token));
        }

        static long StrToLong(string s, long def)
        {
            long r;
            return long.TryParse(s, out r) ? r : def;
        }

        // ---------------------------------------------------------------- get
        static int CmdGet(string host, int port, string token, string[] args, int i)
        {
            if (i >= args.Length) { Console.Error.WriteLine("错误: get 需要远端路径"); return 2; }
            string remote = args[i++];
            string local = (i < args.Length && !args[i].StartsWith("--")) ? args[i++] : null;

            bool resume = false;
            for (; i < args.Length; i++) if (args[i] == "--resume") resume = true;

            if (string.IsNullOrEmpty(local)) local = Path.GetFileName(remote.Replace('/', '\\'));
            if (string.IsNullOrEmpty(local)) local = "download.bin";

            long start = 0;
            if (resume && File.Exists(local)) start = new FileInfo(local).Length;

            long offset = start, total = -1;
            var fs = new FileStream(local, start > 0 ? FileMode.Append : FileMode.Create,
                                    FileAccess.Write, FileShare.None);
            try
            {
                while (true)
                {
                    var prm = new Dictionary<string, string>();
                    prm["path"] = remote;
                    prm["offset"] = offset.ToString();

                    var r = HttpUtil.Get(host, port, "download", prm, token, 600000);
                    if (r.Status != 200)
                    {
                        Console.Error.WriteLine("下载失败 HTTP " + r.Status + ": " + r.Text.Trim());
                        return 1;
                    }

                    total = r.HeaderLong("X-Total-Size", total);
                    string eof = r.Header("X-Eof");

                    if (r.Body.Length > 0) fs.Write(r.Body, 0, r.Body.Length);
                    offset += r.Body.Length;

                    if (total > 0)
                        Console.Write("\r  " + HumanSize.Format(offset) + " / " + HumanSize.Format(total)
                            + "  " + (offset * 100 / total) + "%          ");

                    if (eof == "1" || r.Body.Length == 0) break;
                }
            }
            finally { fs.Close(); }

            Console.WriteLine();
            Console.WriteLine("已保存 " + local + "  " + HumanSize.Format(offset));

            try
            {
                var h = GetEnv(host, port, token, "hash", new Dictionary<string, string> { { "path", remote } });
                if (J.Bool(h, "ok"))
                    Console.WriteLine("远端 SHA1 " + J.Str(J.Obj(h["result"]), "hash", ""));
            }
            catch { }
            return 0;
        }

        // ---------------------------------------------------------------- put
        static int CmdPut(string host, int port, string token, string[] args, int i)
        {
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine("错误: put <本地文件> <远端路径> [--resume]");
                return 2;
            }
            string local = args[i++];
            string remote = args[i++];
            bool resume = false;
            for (; i < args.Length; i++) if (args[i] == "--resume") resume = true;

            if (!File.Exists(local)) { Console.Error.WriteLine("本地文件不存在: " + local); return 2; }

            long size = new FileInfo(local).Length;
            long offset = 0;

            if (resume)
            {
                try
                {
                    var h = GetEnv(host, port, token, "hash",
                                   new Dictionary<string, string> { { "path", remote } });
                    if (J.Bool(h, "ok"))
                        offset = StrToLong(J.Str(J.Obj(h["result"]), "size", "0"), 0);
                }
                catch { }
                if (offset > size) offset = 0;
                if (offset > 0) Console.WriteLine("续传：从 " + HumanSize.Format(offset) + " 开始");
            }

            const int CHUNK = 4 * 1024 * 1024;
            byte[] buf = new byte[CHUNK];

            using (var fs = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                while (offset < size)
                {
                    int n = (int)Math.Min((long)CHUNK, size - offset);
                    int got = 0;
                    while (got < n)
                    {
                        int r = fs.Read(buf, got, n - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    if (got <= 0) break;

                    byte[] chunk = new byte[got];
                    Array.Copy(buf, chunk, got);

                    bool final = offset + got >= size;
                    var prm = new Dictionary<string, string>();
                    prm["path"] = remote;
                    prm["offset"] = offset.ToString();
                    prm["final"] = final ? "1" : "0";

                    var r2 = HttpUtil.PostRaw(host, port, "upload", prm, chunk, token);
                    if (r2.Status != 200)
                    {
                        Console.Error.WriteLine();
                        Console.Error.WriteLine("上传失败 HTTP " + r2.Status + ": " + r2.Text.Trim());
                        return 1;
                    }

                    offset += got;
                    Console.Write("\r  " + HumanSize.Format(offset) + " / " + HumanSize.Format(size)
                        + "  " + (size == 0 ? 100 : offset * 100 / size) + "%          ");
                    if (final) break;
                }
            }

            Console.WriteLine();
            Console.WriteLine("已上传 " + remote + "  " + HumanSize.Format(offset));

            try
            {
                var h = GetEnv(host, port, token, "hash", new Dictionary<string, string> { { "path", remote } });
                if (J.Bool(h, "ok"))
                    Console.WriteLine("远端 SHA1 " + J.Str(J.Obj(h["result"]), "hash", ""));
                Console.WriteLine("本地 SHA1 " + HashUtil.OfFile(local, "sha1"));
            }
            catch { }
            return 0;
        }

        // ---------------------------------------------------------------- job / jobs / jobout / kill
        static int CmdJob(string host, int port, string token, string[] args, int i)
        {
            var parts = new List<string>();
            for (; i < args.Length; i++) parts.Add(args[i]);
            if (parts.Count == 0) { Console.Error.WriteLine("错误: job 需要命令"); return 2; }

            var jw = JsonWriter.Object();
            jw.Val("cmd", string.Join(" ", parts.ToArray()));
            jw.EndObj();

            var res = PostJson(host, port, token, "job", jw.ToString());
            if (!J.Bool(res, "ok")) { PrintErr(res); return 1; }

            var d = J.Obj(res["result"]);
            string id = J.Str(d, "id");
            Console.WriteLine("作业已启动  id=" + id + "  pid=" + J.Int(d, "pid"));
            Console.WriteLine("查看输出: jobout " + id);
            return 0;
        }

        static int CmdJobOut(string host, int port, string token, string[] args, int i)
        {
            if (i >= args.Length) { Console.Error.WriteLine("错误: jobout <id> [--stderr]"); return 2; }
            string id = args[i++];
            bool stderr = false;
            for (; i < args.Length; i++) if (args[i] == "--stderr") stderr = true;

            long off = 0;
            int guard = 0;
            while (true)
            {
                var prm = new Dictionary<string, string>();
                prm["id"] = id;
                prm["offset"] = off.ToString();
                prm["stderr"] = stderr ? "1" : "0";

                var res = GetEnv(host, port, token, "job", prm);
                if (!J.Bool(res, "ok")) { PrintErr(res); return 1; }
                var d = J.Obj(res["result"]);

                string content = J.Str(d, "content", "");
                if (content.Length > 0) Console.Write(content);

                off = StrToLong(J.Str(d, "offset", "0"), off);

                bool running = J.Bool(d, "running");
                bool eof = J.Bool(d, "eof");
                if (!running && eof) break;
                if (!running && content.Length == 0) break;
                if (++guard > 7200) break;

                System.Threading.Thread.Sleep(running ? 800 : 200);
            }
            Console.WriteLine();
            return 0;
        }

        static int CmdJobs(string host, int port, string token)
        {
            var res = GetEnv(host, port, token, "jobs", null);
            if (!J.Bool(res, "ok")) { PrintErr(res); return 1; }
            var d = J.Obj(res["result"]);

            Console.WriteLine("作业目录: " + J.Str(d, "dir", "") + "  共 " + J.Int(d, "count") + " 个");
            Console.WriteLine(SEP);
            object arr;
            if (d.TryGetValue("jobs", out arr) && arr is List<object>)
            {
                foreach (var o in (List<object>)arr)
                {
                    var j = J.Obj(o);
                    string state = J.Bool(j, "running") ? "运行中"
                                 : (J.Bool(j, "killed") ? "已杀" : "已结束(" + J.Str(j, "returncode", "?") + ")");
                    Console.WriteLine(J.Str(j, "id") + "  " + state + "  " + J.Str(j, "elapsed_s") + "s  "
                        + J.Str(j, "argv", ""));
                }
            }
            return 0;
        }

        static int CmdKill(string host, int port, string token, string[] args, int i)
        {
            if (i >= args.Length) { Console.Error.WriteLine("错误: kill <id>"); return 2; }
            var jw = JsonWriter.Object();
            jw.Val("id", args[i]);
            jw.EndObj();
            var res = PostJson(host, port, token, "job_kill", jw.ToString());
            if (!J.Bool(res, "ok")) { PrintErr(res); return 1; }
            Console.WriteLine("已终止 " + args[i]);
            return 0;
        }

        // ---------------------------------------------------------------- 控制类
        static int CmdClip(string host, int port, string token, string[] args, int i)
        {
            if (i < args.Length)
            {
                var jw = JsonWriter.Object();
                jw.Val("text", string.Join(" ", args, i, args.Length - i));
                jw.EndObj();
                var r1 = PostJson(host, port, token, "clipboard", jw.ToString());
                if (!J.Bool(r1, "ok")) { PrintErr(r1); return 1; }
                Console.WriteLine("已写入剪贴板 " + J.Int(J.Obj(r1["result"]), "length") + " 字符");
                return 0;
            }

            var r = GetEnv(host, port, token, "clipboard", null);
            if (!J.Bool(r, "ok")) { PrintErr(r); return 1; }
            var d = J.Obj(r["result"]);
            Console.WriteLine("剪贴板（" + J.Int(d, "length") + " 字符）:");
            Console.WriteLine(SEP);
            Console.WriteLine(J.Str(d, "text", ""));
            return 0;
        }

        static int CmdWin(string host, int port, string token, string[] args, int i)
        {
            var prm = new Dictionary<string, string>();
            if (i < args.Length) prm["filter"] = args[i];

            var r = GetEnv(host, port, token, "windows", prm);
            if (!J.Bool(r, "ok")) { PrintErr(r); return 1; }
            var d = J.Obj(r["result"]);

            Console.WriteLine("窗口（" + J.Int(d, "count") + " 个）");
            Console.WriteLine(SEP);
            object arr;
            if (d.TryGetValue("windows", out arr) && arr is List<object>)
            {
                foreach (var o in (List<object>)arr)
                {
                    var w = J.Obj(o);
                    Console.WriteLine((J.Bool(w, "foreground") ? "* " : "  ")
                        + J.Str(w, "hwnd") + "  " + J.Str(w, "process", "").PadRight(16)
                        + J.Str(w, "title", ""));
                }
            }
            return 0;
        }

        static int CmdFocus(string host, int port, string token, string[] args, int i)
        {
            if (i >= args.Length) { Console.Error.WriteLine("错误: focus <窗口标题关键字> 或 --hwnd N"); return 2; }
            var jw = JsonWriter.Object();
            if (args[i] == "--hwnd" && i + 1 < args.Length) jw.Val("hwnd", long.Parse(args[i + 1]));
            else jw.Val("title", string.Join(" ", args, i, args.Length - i));
            jw.EndObj();

            var res = PostJson(host, port, token, "focus", jw.ToString());
            if (!J.Bool(res, "ok")) { PrintErr(res); return 1; }
            var d = J.Obj(res["result"]);
            Console.WriteLine("已聚焦: " + J.Str(d, "title", "") + "  (hwnd " + J.Str(d, "hwnd") + ")");
            return 0;
        }

        static int CmdMouse(string host, int port, string token, string[] args, int i)
        {
            if (i + 1 >= args.Length) { Console.Error.WriteLine("错误: mouse <x> <y> [--click|--double|--right]"); return 2; }
            int x = int.Parse(args[i++]);
            int y = int.Parse(args[i++]);
            string action = "move";
            for (; i < args.Length; i++)
            {
                if (args[i] == "--click") action = "click";
                else if (args[i] == "--double") action = "double";
                else if (args[i] == "--right") action = "right";
            }

            var jw = JsonWriter.Object();
            jw.Val("action", action);
            jw.Val("x", x);
            jw.Val("y", y);
            jw.EndObj();

            var res = PostJson(host, port, token, "input", jw.ToString());
            if (!J.Bool(res, "ok")) { PrintErr(res); return 1; }
            Console.WriteLine("已执行 " + action + " @ " + x + "," + y);
            return 0;
        }

        static int CmdType(string host, int port, string token, string[] args, int i)
        {
            if (i >= args.Length) { Console.Error.WriteLine("错误: type <文本>"); return 2; }
            string text = string.Join(" ", args, i, args.Length - i);

            var jw = JsonWriter.Object();
            jw.Val("action", "type");
            jw.Val("text", text);
            jw.EndObj();

            var res = PostJson(host, port, token, "input", jw.ToString());
            if (!J.Bool(res, "ok")) { PrintErr(res); return 1; }
            Console.WriteLine("已输入 " + text.Length + " 字符");
            return 0;
        }

        static int CmdPaste(string host, int port, string token, string[] args, int i)
        {
            if (i >= args.Length) { Console.Error.WriteLine("错误: paste <文本>"); return 2; }
            string text = string.Join(" ", args, i, args.Length - i);

            var jw = JsonWriter.Object();
            jw.Val("text", text);
            jw.EndObj();

            var res = PostJson(host, port, token, "paste", jw.ToString());
            if (!J.Bool(res, "ok")) { PrintErr(res); return 1; }
            Console.WriteLine("已粘贴 " + text.Length + " 字符");
            return 0;
        }

        static int CmdHash(string host, int port, string token, string[] args, int i)
        {
            if (i >= args.Length) { Console.Error.WriteLine("错误: hash <远端路径> [--algo sha1|md5|sha256]"); return 2; }
            string path = args[i++];
            string algo = "sha1";
            for (; i < args.Length; i++) if (args[i] == "--algo" && i + 1 < args.Length) algo = args[++i];

            var prm = new Dictionary<string, string>();
            prm["path"] = path;
            prm["algo"] = algo;

            var r = GetEnv(host, port, token, "hash", prm);
            if (!J.Bool(r, "ok")) { PrintErr(r); return 1; }
            var d = J.Obj(r["result"]);
            Console.WriteLine(J.Str(d, "algo").ToUpperInvariant() + "  " + J.Str(d, "hash"));
            Console.WriteLine("大小  " + J.Str(d, "size"));
            return 0;
        }

        static int CmdNet(string host, int port, string token)
        {
            var r = GetEnv(host, port, token, "net", null);
            if (!J.Bool(r, "ok")) { PrintErr(r); return 1; }
            var d = J.Obj(r["result"]);

            Console.WriteLine("推荐 IP: " + J.Str(d, "best_ip"));
            Console.WriteLine(SEP);
            object arr;
            if (d.TryGetValue("interfaces", out arr) && arr is List<object>)
            {
                foreach (var o in (List<object>)arr)
                {
                    var n = J.Obj(o);
                    Console.WriteLine(J.Str(n, "ip").PadRight(16)
                        + J.Str(n, "type", "").PadRight(10)
                        + (J.Bool(n, "virtual") ? "[虚拟]" : "      ")
                        + "  " + J.Str(n, "name", ""));
                }
            }
            return 0;
        }
    }

    // ========================================================================
    //  JsonUtil —— 把解析后的 Dictionary 重新格式化为缩进 JSON
    //  用于 --raw / --save（保持与 Python 版输出一致）
    // ========================================================================
    public static class JsonUtil
    {
        public static string Pretty(object value)
        {
            var sb = new StringBuilder();
            Write(sb, value, 0);
            return sb.ToString();
        }

        private static void Write(StringBuilder sb, object v, int depth)
        {
            if (v == null) { sb.Append("null"); return; }

            var d = v as Dictionary<string, object>;
            if (d != null) { WriteObject(sb, d, depth); return; }

            var l = v as List<object>;
            if (l != null) { WriteArray(sb, l, depth); return; }

            if (v is string) { sb.Append(Quote((string)v)); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            if (v is long) { sb.Append(((long)v).ToString(CultureInfo.InvariantCulture)); return; }
            if (v is double)
            {
                sb.Append(((double)v).ToString("0.####", CultureInfo.InvariantCulture));
                return;
            }
            sb.Append(Quote(v.ToString()));
        }

        private static void WriteObject(StringBuilder sb, Dictionary<string, object> d, int depth)
        {
            if (d.Count == 0) { sb.Append("{}"); return; }
            sb.Append('{');
            bool first = true;
            foreach (var kv in d)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('\n').Append(' ', (depth + 1) * 2);
                sb.Append(Quote(kv.Key)).Append(": ");
                Write(sb, kv.Value, depth + 1);
            }
            sb.Append('\n').Append(' ', depth * 2).Append('}');
        }

        private static void WriteArray(StringBuilder sb, List<object> l, int depth)
        {
            if (l.Count == 0) { sb.Append("[]"); return; }
            sb.Append('[');
            bool first = true;
            foreach (var o in l)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('\n').Append(' ', (depth + 1) * 2);
                Write(sb, o, depth + 1);
            }
            sb.Append('\n').Append(' ', depth * 2).Append(']');
        }

        private static string Quote(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}
