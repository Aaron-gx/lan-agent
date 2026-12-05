// ============================================================================
//  Extra.cs —— v2.1 新增能力层（令牌/哈希/剪贴板/窗口输入/后台作业）
//
//  设计约束:
//    - .NET 4.0 / C# 4 语法（Windows 自带，无 NuGet 依赖）
//    - DPAPI 用反射调用，缺失时自动降级为明文，不影响编译
//    - 所有 P/Invoke 只用最稳定的 user32 老接口（不用 SendInput 的联合体）
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LanAgent
{
    // ========================================================================
    //  令牌：无歧义字符集 + DPAPI 加密存储
    // ========================================================================
    public static class Sec
    {
        // Crockford Base32：去掉 I / L / O / U 与 0 / 1，肉眼不会认错
        const string ALPHABET = "ABCDEFGHJKMNPQRSTVWXYZ23456789";
        const string DPAPI_PREFIX = "dpapi:";

        /// <summary>生成 24 字符令牌（120 bit）；256/32 整除，无取模偏差</summary>
        public static string GenerateToken()
        {
            byte[] b = new byte[24];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            var sb = new StringBuilder(24);
            for (int i = 0; i < b.Length; i++) sb.Append(ALPHABET[b[i] % 32]);
            return sb.ToString();
        }

        /// <summary>读令牌文件；兼容老版本明文</summary>
        public static string Load(string file)
        {
            try
            {
                if (!File.Exists(file)) return null;
                string raw = File.ReadAllText(file, Encoding.UTF8).Trim();
                if (raw.Length == 0) return null;
                if (raw.StartsWith(DPAPI_PREFIX, StringComparison.Ordinal))
                {
                    string plain = Unprotect(raw.Substring(DPAPI_PREFIX.Length));
                    return plain;          // 解不开返回 null，由调用方重新生成
                }
                return raw;                // 旧版明文
            }
            catch { return null; }
        }

        /// <summary>写令牌文件：能用 DPAPI 就加密（绑定当前 Windows 用户）</summary>
        public static bool Save(string file, string token, out string how)
        {
            try
            {
                string enc = Protect(token);
                if (enc != null)
                {
                    File.WriteAllText(file, DPAPI_PREFIX + enc, new UTF8Encoding(false));
                    how = "DPAPI（绑定当前 Windows 用户）";
                }
                else
                {
                    File.WriteAllText(file, token, new UTF8Encoding(false));
                    how = "明文（DPAPI 不可用，已降级）";
                }
                return true;
            }
            catch (Exception ex) { how = "失败: " + ex.Message; return false; }
        }

        // ---- DPAPI 反射（不硬依赖 System.Security.dll）----
        static Type _pdType;
        static bool _pdProbed;

        static Type PdType()
        {
            if (!_pdProbed)
            {
                _pdProbed = true;
                try { _pdType = Type.GetType("System.Security.Cryptography.ProtectedData, System.Security", false); }
                catch { _pdType = null; }
            }
            return _pdType;
        }

        static object Scope()
        {
            Type t = Type.GetType("System.Security.Cryptography.DataProtectionScope, System.Security", false);
            if (t == null) throw new NotSupportedException("no DataProtectionScope");
            return Enum.ToObject(t, 1);     // CurrentUser
        }

        static string Protect(string s)
        {
            try
            {
                Type t = PdType();
                if (t == null) return null;
                var m = t.GetMethod("Protect", new[] { typeof(byte[]), typeof(byte[]), Scope().GetType() });
                if (m == null) return null;
                object r = m.Invoke(null, new object[] { Encoding.UTF8.GetBytes(s), null, Scope() });
                return Convert.ToBase64String((byte[])r);
            }
            catch { return null; }
        }

        static string Unprotect(string b64)
        {
            try
            {
                Type t = PdType();
                if (t == null) return null;
                var m = t.GetMethod("Unprotect", new[] { typeof(byte[]), typeof(byte[]), Scope().GetType() });
                if (m == null) return null;
                object r = m.Invoke(null, new object[] { Convert.FromBase64String(b64), null, Scope() });
                return Encoding.UTF8.GetString((byte[])r);
            }
            catch { return null; }
        }
    }

    // ========================================================================
    //  哈希（流式，不占内存）
    // ========================================================================
    public static class HashUtil
    {
        public static string OfFile(string path, string algo)
        {
            HashAlgorithm h = Create(algo);
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                           FileShare.ReadWrite, 1 << 20))
            {
                byte[] buf = new byte[1 << 20];
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    h.TransformBlock(buf, 0, n, null, 0);
                h.TransformFinalBlock(new byte[0], 0, 0);
            }
            return Hex(h.Hash);
        }

        public static string OfBytes(byte[] data, string algo)
        {
            HashAlgorithm h = Create(algo);
            return Hex(h.ComputeHash(data));
        }

        static HashAlgorithm Create(string algo)
        {
            string a = (algo ?? "sha1").Trim().ToLowerInvariant();
            switch (a)
            {
                case "md5": return MD5.Create();
                case "sha256": return SHA256.Create();
                case "sha1":
                default: return SHA1.Create();
            }
        }

        static string Hex(byte[] b)
        {
            if (b == null) return "";
            var sb = new StringBuilder(b.Length * 2);
            for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    // ========================================================================
    //  剪贴板（必须 STA 线程）
    // ========================================================================
    public static class Clip
    {
        public static string GetText()
        {
            string r = null;
            var th = new Thread(delegate()
            {
                try
                {
                    if (System.Windows.Forms.Clipboard.ContainsText())
                        r = System.Windows.Forms.Clipboard.GetText();
                }
                catch { }
            });
            th.SetApartmentState(ApartmentState.STA);
            th.IsBackground = true;
            th.Start();
            th.Join(3000);
            return r;
        }

        public static bool SetText(string text)
        {
            bool ok = false;
            var th = new Thread(delegate()
            {
                try
                {
                    if (text == null || text.Length == 0)
                        System.Windows.Forms.Clipboard.Clear();
                    else
                        System.Windows.Forms.Clipboard.SetText(text);
                    ok = true;
                }
                catch { }
            });
            th.SetApartmentState(ApartmentState.STA);
            th.IsBackground = true;
            th.Start();
            th.Join(3000);
            return ok;
        }
    }

    // ========================================================================
    //  窗口与输入（user32 老接口，避开 SendInput 联合体的对齐坑）
    // ========================================================================
    public class WinInfo
    {
        public IntPtr Hwnd;
        public string Title;
        public string Class;
        public uint Pid;
        public string Process;
        public int X, Y, W, H;
        public bool Visible;
        public bool Minimized;
        public bool Foreground;
    }

    public static class Win32
    {
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")]
        static extern void mouse_event(uint flags, uint dx, uint dy, int data, UIntPtr extra);
        [DllImport("user32.dll")]
        static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern short VkKeyScanW(char ch);

        const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        const uint MOUSEEVENTF_LEFTUP = 0x0004;
        const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        const uint MOUSEEVENTF_WHEEL = 0x0800;
        const uint KEYEVENTF_KEYUP = 0x0002;

        public const byte VK_CONTROL = 0x11;
        public const byte VK_SHIFT = 0x10;
        public const byte VK_MENU = 0x12;     // Alt
        public const byte VK_LWIN = 0x5B;

        public static List<WinInfo> ListWindows()
        {
            var list = new List<WinInfo>();
            IntPtr fg = GetForegroundWindow();
            try
            {
                EnumWindows(delegate(IntPtr h, IntPtr lp)
                {
                    try
                    {
                        if (!IsWindowVisible(h)) return true;

                        var sb = new StringBuilder(512);
                        GetWindowTextW(h, sb, sb.Capacity);
                        string title = sb.ToString();
                        if (title.Length == 0) return true;      // 无标题的多是隐藏壳窗口

                        var cb = new StringBuilder(256);
                        GetClassNameW(h, cb, cb.Capacity);

                        uint pid;
                        GetWindowThreadProcessId(h, out pid);

                        RECT r;
                        GetWindowRect(h, out r);

                        var w = new WinInfo();
                        w.Hwnd = h;
                        w.Title = title;
                        w.Class = cb.ToString();
                        w.Pid = pid;
                        w.X = r.Left; w.Y = r.Top;
                        w.W = r.Right - r.Left; w.H = r.Bottom - r.Top;
                        w.Visible = true;
                        w.Minimized = IsIconic(h);
                        w.Foreground = (h == fg);
                        w.Process = "";
                        try { w.Process = Process.GetProcessById((int)pid).ProcessName; }
                        catch { }
                        list.Add(w);
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return list;
        }

        public static bool Focus(IntPtr h)
        {
            try
            {
                if (IsIconic(h)) ShowWindow(h, 9);        // SW_RESTORE
                else ShowWindow(h, 5);                    // SW_SHOW
                return SetForegroundWindow(h);
            }
            catch { return false; }
        }

        /// <summary>按标题子串找窗口（不区分大小写），优先前台/非最小化</summary>
        public static WinInfo FindByTitle(string keyword)
        {
            if (string.IsNullOrEmpty(keyword)) return null;
            string k = keyword.ToLowerInvariant();
            List<WinInfo> all = ListWindows();
            WinInfo fallback = null;
            foreach (var w in all)
            {
                if (w.Title.ToLowerInvariant().IndexOf(k, StringComparison.Ordinal) < 0) continue;
                if (w.Foreground) return w;
                if (fallback == null && !w.Minimized) fallback = w;
                if (fallback == null) fallback = w;
            }
            return fallback;
        }

        public static void MoveMouse(int x, int y) { SetCursorPos(x, y); }

        public static void Click(string button, int clicks)
        {
            uint down, up;
            switch ((button ?? "left").ToLowerInvariant())
            {
                case "right": down = MOUSEEVENTF_RIGHTDOWN; up = MOUSEEVENTF_RIGHTUP; break;
                case "middle": down = MOUSEEVENTF_MIDDLEDOWN; up = MOUSEEVENTF_MIDDLEUP; break;
                default: down = MOUSEEVENTF_LEFTDOWN; up = MOUSEEVENTF_LEFTUP; break;
            }
            if (clicks < 1) clicks = 1;
            if (clicks > 3) clicks = 3;
            for (int i = 0; i < clicks; i++)
            {
                mouse_event(down, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(30);
                mouse_event(up, 0, 0, 0, UIntPtr.Zero);
                if (i + 1 < clicks) Thread.Sleep(80);
            }
        }

        public static void Wheel(int delta)
        {
            mouse_event(MOUSEEVENTF_WHEEL, 0, 0, delta, UIntPtr.Zero);
        }

        public static void KeyDown(byte vk) { keybd_event(vk, 0, 0, UIntPtr.Zero); }
        public static void KeyUp(byte vk) { keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero); }

        public static void Hotkey(byte[] keys)
        {
            if (keys == null || keys.Length == 0) return;
            for (int i = 0; i < keys.Length; i++) { KeyDown(keys[i]); Thread.Sleep(20); }
            for (int i = keys.Length - 1; i >= 0; i--) { KeyUp(keys[i]); Thread.Sleep(20); }
        }

        /// <summary>ASCII 直接敲键；遇到非 ASCII 返回 false，由调用方改用剪贴板粘贴</summary>
        public static bool TypeAscii(string text)
        {
            if (text == null) return true;
            foreach (char c in text)
            {
                if (c > 126 || c < 32)
                {
                    if (c == '\n') { Hotkey(new byte[] { 0x0D }); continue; }   // Enter
                    if (c == '\t') { Hotkey(new byte[] { 0x09 }); continue; }
                    return false;
                }
                short vk = VkKeyScanW(c);
                if (vk == -1) return false;
                byte key = (byte)(vk & 0xFF);
                bool shift = ((vk >> 8) & 1) != 0;
                bool ctrl = ((vk >> 8) & 2) != 0;
                bool alt = ((vk >> 8) & 4) != 0;
                if (shift) KeyDown(VK_SHIFT);
                if (ctrl) KeyDown(VK_CONTROL);
                if (alt) KeyDown(VK_MENU);
                KeyDown(key); Thread.Sleep(8); KeyUp(key);
                if (alt) KeyUp(VK_MENU);
                if (ctrl) KeyUp(VK_CONTROL);
                if (shift) KeyUp(VK_SHIFT);
                Thread.Sleep(6);
            }
            return true;
        }

        /// <summary>把 VK 名字映射成字节，支持 "ctrl+s" 这种组合</summary>
        public static byte[] ParseCombo(string combo, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(combo)) { error = "组合键为空"; return null; }
            var list = new List<byte>();
            foreach (string part in combo.Split('+'))
            {
                string p = part.Trim().ToLowerInvariant();
                if (p.Length == 0) continue;
                switch (p)
                {
                    case "ctrl": case "control": list.Add(VK_CONTROL); continue;
                    case "shift": list.Add(VK_SHIFT); continue;
                    case "alt": list.Add(VK_MENU); continue;
                    case "win": case "meta": list.Add(VK_LWIN); continue;
                    case "enter": case "return": list.Add(0x0D); continue;
                    case "tab": list.Add(0x09); continue;
                    case "esc": case "escape": list.Add(0x1B); continue;
                    case "space": list.Add(0x20); continue;
                    case "backspace": list.Add(0x08); continue;
                    case "delete": case "del": list.Add(0x2E); continue;
                    case "up": list.Add(0x26); continue;
                    case "down": list.Add(0x28); continue;
                    case "left": list.Add(0x25); continue;
                    case "right": list.Add(0x27); continue;
                    case "home": list.Add(0x24); continue;
                    case "end": list.Add(0x23); continue;
                    case "pageup": list.Add(0x21); continue;
                    case "pagedown": list.Add(0x22); continue;
                }
                if (p.Length == 1)
                {
                    short vk = VkKeyScanW(p[0]);
                    if (vk == -1) { error = "无法识别的按键: " + p; return null; }
                    list.Add((byte)(vk & 0xFF));
                    continue;
                }
                if (p.Length >= 2 && p[0] == 'f')
                {
                    int n;
                    if (int.TryParse(p.Substring(1), out n) && n >= 1 && n <= 12)
                    {
                        list.Add((byte)(0x70 + n - 1));      // F1=0x70
                        continue;
                    }
                }
                error = "无法识别的按键: " + p;
                return null;
            }
            if (list.Count == 0) { error = "组合键为空"; return null; }
            return list.ToArray();
        }
    }

    // ========================================================================
    //  后台作业：进程 + 输出落盘 + 按字节偏移增量读取
    // ========================================================================
    public class JobInfo
    {
        public string Id;
        public string ArgvText;
        public string Cwd;
        public string OutPath;
        public string ErrPath;
        public DateTime Start = DateTime.Now;
        public Process Proc;
        public int ReturnCode = int.MinValue;
        public volatile bool Finished;
        public volatile bool TimedOut;
        public volatile bool Killed;
        public int TimeoutSec;
        public int Pid { get { try { return Proc == null ? 0 : Proc.Id; } catch { return 0; } } }
    }

    public static class JobManager
    {
        static readonly Dictionary<string, JobInfo> _jobs = new Dictionary<string, JobInfo>(StringComparer.Ordinal);
        static readonly object _lock = new object();
        static int _seq;
        public static string JobsDir = "";

        public static List<JobInfo> All()
        {
            lock (_lock)
            {
                var list = new List<JobInfo>(_jobs.Values);
                list.Sort(delegate(JobInfo a, JobInfo b) { return string.CompareOrdinal(b.Id, a.Id); });
                return list;
            }
        }

        public static JobInfo Get(string id)
        {
            lock (_lock)
            {
                JobInfo j;
                return _jobs.TryGetValue(id ?? "", out j) ? j : null;
            }
        }

        public static JobInfo Start(string exe, string arguments, string cwd, int timeoutSec, string argvText)
        {
            if (string.IsNullOrEmpty(JobsDir)) throw new Exception("JobsDir 未初始化");
            if (!Directory.Exists(JobsDir)) Directory.CreateDirectory(JobsDir);

            string id = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + (++_seq).ToString("00");

            var job = new JobInfo();
            job.Id = id;
            job.ArgvText = argvText;
            job.Cwd = cwd;
            job.OutPath = Path.Combine(JobsDir, id + ".out");
            job.ErrPath = Path.Combine(JobsDir, id + ".err");
            job.TimeoutSec = timeoutSec;

            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = arguments ?? "";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            if (!string.IsNullOrEmpty(cwd) && Directory.Exists(cwd)) psi.WorkingDirectory = cwd;

            var proc = Process.Start(psi);
            job.Proc = proc;

            lock (_lock) { _jobs[id] = job; }

            var tOut = new Thread(delegate() { Pump(proc.StandardOutput.BaseStream, job.OutPath); });
            tOut.IsBackground = true;
            var tErr = new Thread(delegate() { Pump(proc.StandardError.BaseStream, job.ErrPath); });
            tErr.IsBackground = true;
            tOut.Start();
            tErr.Start();

            var waiter = new Thread(delegate() { Wait(job, tOut, tErr); });
            waiter.IsBackground = true;
            waiter.Start();

            PruneOld();
            return job;
        }

        static void Wait(JobInfo job, Thread tOut, Thread tErr)
        {
            try
            {
                int ms = job.TimeoutSec > 0 ? job.TimeoutSec * 1000 : Timeout.Infinite;
                if (!job.Proc.WaitForExit(ms))
                {
                    job.TimedOut = true;
                    KillTree(job);
                }
                else
                {
                    job.ReturnCode = job.Proc.ExitCode;
                }
            }
            catch { }
            finally
            {
                // 等输出线程收尾，避免最后几行读不到
                try { tOut.Join(2000); } catch { }
                try { tErr.Join(2000); } catch { }
                job.Finished = true;
            }
        }

        public static void KillTree(JobInfo job)
        {
            try
            {
                if (job == null || job.Proc == null) return;
                job.Killed = true;
                int pid = job.Proc.Id;
                var psi = new ProcessStartInfo("taskkill",
                    "/pid " + pid + " /T /F");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (var p = Process.Start(psi)) { p.WaitForExit(5000); }
            }
            catch { }
        }

        static void Pump(Stream src, string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write,
                                               FileShare.ReadWrite))
                {
                    byte[] buf = new byte[16384];
                    int n;
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        fs.Write(buf, 0, n);
                        fs.Flush();
                    }
                }
            }
            catch { }
        }

        /// <summary>按字节偏移读输出；返回新偏移与是否已结束</summary>
        public static string ReadOutput(JobInfo job, bool stderr, long offset,
                                        int maxBytes, out long newOffset, out bool eof, out string encoding)
        {
            newOffset = offset;
            eof = false;
            encoding = "utf-8";
            string path = stderr ? job.ErrPath : job.OutPath;
            if (!File.Exists(path)) return "";

            byte[] data;
            int want = maxBytes <= 0 ? 256 * 1024 : Math.Min(maxBytes, 8 * 1024 * 1024);

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                           FileShare.ReadWrite))
            {
                long len = fs.Length;
                if (offset > len) offset = len;
                int n = (int)Math.Min(want, len - offset);
                fs.Seek(offset, SeekOrigin.Begin);
                data = new byte[n];
                int got = 0;
                while (got < n)
                {
                    int r = fs.Read(data, got, n - got);
                    if (r <= 0) break;
                    got += r;
                }
                if (got != n) { byte[] t = new byte[got]; Array.Copy(data, t, got); data = t; }
                newOffset = offset + data.Length;
                eof = job.Finished && newOffset >= len;
            }

            string text;
            Decode.Best(data, out encoding, out text);
            return text;
        }

        public static long SizeOf(JobInfo job, bool stderr)
        {
            try
            {
                string p = stderr ? job.ErrPath : job.OutPath;
                return File.Exists(p) ? new FileInfo(p).Length : 0;
            }
            catch { return 0; }
        }

        public static void Prune(int keep)
        {
            try
            {
                List<JobInfo> all = All();
                if (all.Count <= keep) return;
                for (int i = keep; i < all.Count; i++)
                {
                    JobInfo j = all[i];
                    if (!j.Finished) continue;
                    lock (_lock) { _jobs.Remove(j.Id); }
                    try { File.Delete(j.OutPath); } catch { }
                    try { File.Delete(j.ErrPath); } catch { }
                }
            }
            catch { }
        }

        static void PruneOld() { Prune(40); }
    }

    // ========================================================================
    //  网卡枚举（能识别 TUN / 虚拟机网卡，避免把 198.18.x 当成内网 IP）
    // ========================================================================
    public class NicInfo
    {
        public string Name;
        public string Ip;
        public string Mac;
        public bool Virtual;
        public string Type;      // Ethernet / Wireless / Other
        public long SpeedMbps;
    }

    public static class Net
    {
        static readonly string[] VIRTUAL_HINTS = {
            "vethernet", "vmware", "virtualbox", "hyper-v", "loopback", "tun", "tap",
            "clash", "wintun", "tailscale", "zerotier", "wireguard", "openvpn",
            "hamachi", "npcap", "vpn", "docker", "wsl", "default switch"
        };

        public static List<NicInfo> List()
        {
            var list = new List<NicInfo>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    try
                    {
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;

                        IPInterfaceProperties props = ni.GetIPProperties();
                        string ip = null;
                        foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                            string s = ua.Address.ToString();
                            if (s.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                            ip = s; break;
                        }
                        if (ip == null) continue;

                        var nic = new NicInfo();
                        nic.Name = ni.Name;
                        nic.Ip = ip;
                        nic.Mac = FormatMac(ni.GetPhysicalAddress());
                        nic.Type = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                                 ? "Wireless" : "Ethernet";
                        nic.Virtual = IsVirtual(ni);
                        try { nic.SpeedMbps = ni.Speed / 1000000; } catch { }
                        list.Add(nic);
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        static bool IsVirtual(NetworkInterface ni)
        {
            string text = (ni.Name + " " + ni.Description).ToLowerInvariant();
            foreach (string h in VIRTUAL_HINTS)
                if (text.IndexOf(h, StringComparison.Ordinal) >= 0) return true;
            // 198.18.0.0/15 是 RFC2544 保留段，被 Clash/Surge 的 TUN 大量占用
            try
            {
                IPInterfaceProperties props = ni.GetIPProperties();
                foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;
                }
            }
            catch { }
            return false;
        }

        static string FormatMac(PhysicalAddress pa)
        {
            if (pa == null) return "";
            byte[] b = pa.GetAddressBytes();
            if (b.Length == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < b.Length; i++)
            {
                if (i > 0) sb.Append('-');
                sb.Append(b[i].ToString("X2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        /// <summary>挑一个最像"真实内网"的 IPv4；都没有则返回 127.0.0.1</summary>
        public static string BestLanIp()
        {
            List<NicInfo> all = List();
            foreach (var n in all)
                if (!n.Virtual && n.Type == "Ethernet") return n.Ip;
            foreach (var n in all)
                if (!n.Virtual) return n.Ip;
            foreach (var n in all)
                return n.Ip;
            return "127.0.0.1";
        }
    }
}
