// ============================================================================
//  Common.cs —— LAN Agent 共用层
//  目标: .NET 4.0 / C# 5（Windows 7+ 自带，无需安装任何运行时）
//
//  内容:
//    1. Json      —— 极简 JSON 序列化 + 解析（不依赖 Newtonsoft）
//    2. HttpUtil  —— HTTP 请求封装（客户端用）
//    3. HumanSize —— 人类可读文件大小
//    4. Decode    —— 编码探测（UTF-8 / GB18030 / Latin-1）
//    5. Text      —— 文本截断、路径规范化
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LanAgent
{
    // ========================================================================
    //  JSON 序列化（输出格式对齐 Python json.dumps(ensure_ascii=False, indent=2)）
    //  结构: {                                   depth=0
    //          "k": {                            depth=1 -> 缩进 2
    //            "k2": 1                         depth=2 -> 缩进 4
    //          }
    //        }
    // ========================================================================
    public class JsonWriter
    {
        private readonly StringBuilder _sb = new StringBuilder();
        private int _depth;          // 当前容器嵌套层数（0 = 顶层）
        private bool _first;         // 当前容器内是否还没有元素

        public override string ToString() { return _sb.ToString(); }

        private void Indent()
        {
            _sb.Append('\n');
            _sb.Append(' ', _depth * 2);
        }

        private void BeforeItem()
        {
            if (!_first) _sb.Append(',');
            _first = false;
            Indent();
        }

        /// <summary>开始一个 JSON 对象；key 不为 null 时作为当前容器的键</summary>
        public JsonWriter Obj(string key = null)
        {
            if (key != null) WriteKey(key);
            else if (_depth > 0) BeforeItem();

            _sb.Append('{');
            _depth++;
            _first = true;
            return this;
        }

        public JsonWriter Arr(string key = null)
        {
            if (key != null) WriteKey(key);
            else if (_depth > 0) BeforeItem();

            _sb.Append('[');
            _depth++;
            _first = true;
            return this;
        }

        public JsonWriter EndObj()
        {
            _depth--;
            if (_depth < 0) _depth = 0;
            if (!_first) Indent();     // 空容器不换行（对齐 Python {} / []）
            _sb.Append('}');
            _first = false;
            return this;
        }

        public JsonWriter EndArr()
        {
            _depth--;
            if (_depth < 0) _depth = 0;
            if (!_first) Indent();
            _sb.Append(']');
            _first = false;
            return this;
        }

        private void WriteKey(string key)
        {
            BeforeItem();
            AppendString(key);
            _sb.Append(": ");
        }

        // -------- 键值 --------
        public JsonWriter Val(string key, string v)
        {
            WriteKey(key);
            if (v == null) _sb.Append("null");
            else AppendString(v);
            return this;
        }

        public JsonWriter Val(string key, int v) { WriteKey(key); _sb.Append(v.ToString(CultureInfo.InvariantCulture)); return this; }
        public JsonWriter Val(string key, long v) { WriteKey(key); _sb.Append(v.ToString(CultureInfo.InvariantCulture)); return this; }
        public JsonWriter Val(string key, double v) { WriteKey(key); _sb.Append(v.ToString("0.####", CultureInfo.InvariantCulture)); return this; }
        public JsonWriter Val(string key, bool v) { WriteKey(key); _sb.Append(v ? "true" : "false"); return this; }

        public JsonWriter Raw(string key, string rawJson)
        {
            WriteKey(key);
            _sb.Append(rawJson ?? "null");
            return this;
        }

        // -------- 数组元素 --------
        public JsonWriter Item(string v)
        {
            BeforeItem();
            if (v == null) _sb.Append("null");
            else AppendString(v);
            return this;
        }

        public JsonWriter Item(int v) { BeforeItem(); _sb.Append(v.ToString(CultureInfo.InvariantCulture)); return this; }
        public JsonWriter Item(long v) { BeforeItem(); _sb.Append(v.ToString(CultureInfo.InvariantCulture)); return this; }
        public JsonWriter Item(bool v) { BeforeItem(); _sb.Append(v ? "true" : "false"); return this; }

        public JsonWriter ItemObj() { BeforeItem(); _sb.Append('{'); _depth++; _first = true; return this; }
        public JsonWriter ItemArr() { BeforeItem(); _sb.Append('['); _depth++; _first = true; return this; }

        // 顶层便捷入口：等价于 depth=0 时开始一个对象
        public static JsonWriter Object()
        {
            var w = new JsonWriter();
            w._sb.Append('{');
            w._depth = 1;      // 已进入第一层容器
            w._first = true;
            return w;
        }

        // -------- 字符串转义（严格对齐 Python）--------
        private void AppendString(string s)
        {
            _sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': _sb.Append("\\\""); break;
                    case '\\': _sb.Append("\\\\"); break;
                    case '\n': _sb.Append("\\n"); break;
                    case '\r': _sb.Append("\\r"); break;
                    case '\t': _sb.Append("\\t"); break;
                    case '\b': _sb.Append("\\b"); break;
                    case '\f': _sb.Append("\\f"); break;
                    default:
                        if (c < 0x20)
                            _sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            _sb.Append(c);   // 非 ASCII 原样输出（ensure_ascii=False）
                        break;
                }
            }
            _sb.Append('"');
        }
    }

    // ========================================================================
    //  JSON 解析（只解析我们需要的：object / array / string / number / bool / null）
    // ========================================================================
    public class JsonParser
    {
        private readonly string _s;
        private int _i;

        private JsonParser(string s) { _s = s; _i = 0; }

        public static object Parse(string json)
        {
            var p = new JsonParser(json);
            p.SkipWs();
            object v = p.ParseValue();
            return v;
        }

        private void SkipWs()
        {
            while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
        }

        private object ParseValue()
        {
            SkipWs();
            if (_i >= _s.Length) throw new FormatException("JSON 意外结束");
            char c = _s[_i];
            switch (c)
            {
                case '{': return ParseObject();
                case '[': return ParseArray();
                case '"': return ParseString();
                case 't': Expect("true"); return true;
                case 'f': Expect("false"); return false;
                case 'n': Expect("null"); return null;
                default: return ParseNumber();
            }
        }

        private void Expect(string lit)
        {
            if (string.CompareOrdinal(_s, _i, lit, 0, lit.Length) != 0)
                throw new FormatException("JSON 期望 " + lit);
            _i += lit.Length;
        }

        private Dictionary<string, object> ParseObject()
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            _i++; // {
            SkipWs();
            if (_i < _s.Length && _s[_i] == '}') { _i++; return d; }
            while (true)
            {
                SkipWs();
                if (_i >= _s.Length || _s[_i] != '"') throw new FormatException("JSON 期望键");
                string k = ParseString();
                SkipWs();
                if (_i >= _s.Length || _s[_i] != ':') throw new FormatException("JSON 期望冒号");
                _i++;
                object v = ParseValue();
                d[k] = v;
                SkipWs();
                if (_i >= _s.Length) throw new FormatException("JSON 对象未闭合");
                if (_s[_i] == ',') { _i++; continue; }
                if (_s[_i] == '}') { _i++; break; }
                throw new FormatException("JSON 期望逗号或右括号");
            }
            return d;
        }

        private List<object> ParseArray()
        {
            var list = new List<object>();
            _i++; // [
            SkipWs();
            if (_i < _s.Length && _s[_i] == ']') { _i++; return list; }
            while (true)
            {
                list.Add(ParseValue());
                SkipWs();
                if (_i >= _s.Length) throw new FormatException("JSON 数组未闭合");
                if (_s[_i] == ',') { _i++; continue; }
                if (_s[_i] == ']') { _i++; break; }
                throw new FormatException("JSON 期望逗号或右括号");
            }
            return list;
        }

        private string ParseString()
        {
            _i++; // "
            var sb = new StringBuilder();
            while (_i < _s.Length)
            {
                char c = _s[_i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }

                if (_i >= _s.Length) throw new FormatException("JSON 转义未完成");
                char e = _s[_i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (_i + 4 > _s.Length) throw new FormatException("JSON \\u 不完整");
                        sb.Append((char)int.Parse(_s.Substring(_i, 4), NumberStyles.HexNumber));
                        _i += 4;
                        break;
                    default: throw new FormatException("JSON 未知转义 \\" + e);
                }
            }
            throw new FormatException("JSON 字符串未闭合");
        }

        private object ParseNumber()
        {
            int start = _i;
            if (_i < _s.Length && (_s[_i] == '-' || _s[_i] == '+')) _i++;
            while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.' ||
                                      _s[_i] == 'e' || _s[_i] == 'E' ||
                                      _s[_i] == '-' || _s[_i] == '+')) _i++;
            string num = _s.Substring(start, _i - start);
            if (num.IndexOf('.') >= 0 || num.IndexOf('e') >= 0 || num.IndexOf('E') >= 0)
                return double.Parse(num, CultureInfo.InvariantCulture);
            long l;
            if (long.TryParse(num, out l)) return l;
            return double.Parse(num, CultureInfo.InvariantCulture);
        }
    }

    // ========================================================================
    //  便捷取值（解析后的 Dictionary 读取）
    // ========================================================================
    public static class J
    {
        public static Dictionary<string, object> Obj(object o)
        {
            var d = o as Dictionary<string, object>;
            if (d == null) throw new FormatException("期望 JSON 对象");
            return d;
        }

        public static List<object> Arr(object o)
        {
            var l = o as List<object>;
            if (l == null) throw new FormatException("期望 JSON 数组");
            return l;
        }

        public static string Str(Dictionary<string, object> d, string key, string def)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            return v as string ?? v.ToString();
        }

        public static string Str(Dictionary<string, object> d, string key)
        {
            return Str(d, key, null);
        }

        public static int Int(Dictionary<string, object> d, string key, int def)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            if (v is long) return (int)(long)v;
            if (v is double) return (int)(double)v;
            int r;
            return int.TryParse(v.ToString(), out r) ? r : def;
        }

        public static int Int(Dictionary<string, object> d, string key)
        {
            return Int(d, key, 0);
        }

        public static bool Bool(Dictionary<string, object> d, string key, bool def)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            if (v is bool) return (bool)v;
            return string.Equals(v.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        public static bool Bool(Dictionary<string, object> d, string key)
        {
            return Bool(d, key, false);
        }

        public static bool Has(Dictionary<string, object> d, string key)
        {
            return d != null && d.ContainsKey(key) && d[key] != null;
        }
    }

    // ========================================================================
    //  人类可读大小（对齐 Python human_size）
    // ========================================================================
    public static class HumanSize
    {
        public static string Format(long n)
        {
            string[] units = { "B", "KB", "MB", "GB" };
            double v = n;
            foreach (string u in units)
            {
                if (v < 1024)
                {
                    if (u == "B") return ((long)v).ToString(CultureInfo.InvariantCulture) + "B";
                    return v.ToString("0.0", CultureInfo.InvariantCulture) + u;
                }
                v /= 1024.0;
            }
            return v.ToString("0.0", CultureInfo.InvariantCulture) + "TB";
        }
    }

    // ========================================================================
    //  编码探测（对齐 Python decode_best）
    //  优先级: UTF-8 BOM -> UTF-8 严格 -> GB18030 严格 -> GB18030 容错 -> Latin-1
    // ========================================================================
    public static class Decode
    {
        private static Encoding _gb18030;
        public static Encoding Gb18030
        {
            get
            {
                if (_gb18030 == null)
                {
                    try { _gb18030 = Encoding.GetEncoding(936); }
                    catch { _gb18030 = Encoding.Default; }
                }
                return _gb18030;
            }
        }

        /// <summary>返回 (标签, 文本)；标签与 Python 版逐字一致</summary>
        public static void Best(byte[] raw, out string label, out string text)
        {
            // 1. UTF-8 BOM
            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            {
                label = "utf-8-sig";
                text = Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
                return;
            }

            // 2. UTF-8 严格
            try
            {
                var strictUtf8 = new UTF8Encoding(false, true);
                text = strictUtf8.GetString(raw);
                label = "utf-8";
                return;
            }
            catch (DecoderFallbackException) { }

            // 3. GB18030 严格
            try
            {
                var gb = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback,
                                              DecoderFallback.ExceptionFallback);
                text = gb.GetString(raw);
                label = "gb18030";
                return;
            }
            catch (Exception) { }

            // 4. GB18030 容错：坏字符 <= max(3, len/100) 视为可接受
            string tolerant = Gb18030.GetString(raw);
            int bad = CountReplacement(tolerant);
            int threshold = Math.Max(3, raw.Length / 100);
            if (bad <= threshold)
            {
                label = "gb18030(容错)";
                text = tolerant;
                return;
            }

            // 5. Latin-1 兜底
            var latin1 = Encoding.GetEncoding(28591);
            label = "latin-1";
            text = latin1.GetString(raw);
        }

        private static int CountReplacement(string s)
        {
            int n = 0;
            foreach (char c in s) if (c == '\uFFFD') n++;
            return n;
        }
    }

    // ========================================================================
    //  文本工具
    // ========================================================================
    public static class Text
    {
        public const int MaxOutputBytes = 256 * 1024;

        /// <summary>按字节截断（不破坏 UTF-8）</summary>
        public static string Clip(string s, int limit, out bool cut)
        {
            if (s == null) { cut = false; return ""; }
            byte[] b = Encoding.UTF8.GetBytes(s);
            if (b.Length <= limit) { cut = false; return s; }
            cut = true;

            // 回退到合法的 UTF-8 边界
            int end = limit;
            while (end > 0 && (b[end] & 0xC0) == 0x80) end--;
            return Encoding.UTF8.GetString(b, 0, end);
        }

        public static string Clip(string s)
        {
            bool _;
            return Clip(s, MaxOutputBytes, out _);
        }

        /// <summary>拆行（对 \r\n / \r / \n 都按 Python splitlines 处理）</summary>
        public static List<string> SplitLines(string s)
        {
            var list = new List<string>();
            int start = 0;
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\r')
                {
                    list.Add(s.Substring(start, i - start));
                    if (i + 1 < s.Length && s[i + 1] == '\n') i++;
                    i++;
                    start = i;
                }
                else if (c == '\n')
                {
                    list.Add(s.Substring(start, i - start));
                    i++;
                    start = i;
                }
                else if (c == '\u000B' || c == '\u000C' || c == '\u0085' ||
                         c == '\u2028' || c == '\u2029')
                {
                    list.Add(s.Substring(start, i - start));
                    i++;
                    start = i;
                }
                else i++;
            }
            if (start < s.Length) list.Add(s.Substring(start));
            return list;
        }

        /// <summary>路径规范化（展开环境变量、转绝对路径）</summary>
        public static string SafePath(string p)
        {
            if (string.IsNullOrEmpty(p)) throw new ArgumentException("path 不能为空");
            p = Environment.ExpandEnvironmentVariables(p);
            try { return Path.GetFullPath(p); }
            catch { return p; }
        }
    }

    // ========================================================================
    //  HTTP 客户端（供 LANClient / LANGui 使用）
    // ========================================================================
    public class HttpResult
    {
        public int Status;
        public byte[] Body;
        public string ContentType;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public bool IsImage { get { return ContentType != null && ContentType.StartsWith("image/"); } }
        public string Text { get { return Encoding.UTF8.GetString(Body ?? new byte[0]); } }

        public string Header(string name)
        {
            string v;
            return Headers.TryGetValue(name, out v) ? v : null;
        }

        public long HeaderLong(string name, long def)
        {
            string v = Header(name);
            long r;
            if (v != null && long.TryParse(v, out r)) return r;
            return def;
        }
    }

    public static class HttpUtil
    {
        /// <summary>
        /// URL 前缀。局域网模式为空；公网（relay）模式设为 "/a/&lt;注册名&gt;"，
        /// 这样所有子命令无需改动就能走中转。Agent.exe 永远不会改它。
        /// </summary>
        public static string Prefix = "";

        public static HttpResult Get(string host, int port, string op,
                                     Dictionary<string, string> args, string token, int timeoutMs = 120000)
        {
            return Send(BuildUrl(host, port, op, args, token), "GET", null, token, timeoutMs);
        }

        /// <summary>拼 URL（token 统一放 query，兼容老中转；同时也发 header）</summary>
        public static string BuildUrl(string host, int port, string op,
                                      Dictionary<string, string> args, string token)
        {
            var sb = new StringBuilder();
            sb.Append("http://").Append(host).Append(':').Append(port)
              .Append(Prefix ?? "").Append('/').Append(op);
            sb.Append('?');
            bool first = true;
            if (args != null)
            {
                foreach (var kv in args)
                {
                    if (kv.Value == null) continue;
                    if (!first) sb.Append('&');
                    sb.Append(Uri.EscapeDataString(kv.Key)).Append('=')
                      .Append(Uri.EscapeDataString(kv.Value));
                    first = false;
                }
            }
            if (!first) sb.Append('&');
            sb.Append("token=").Append(Uri.EscapeDataString(token ?? ""));
            return sb.ToString();
        }

        public static HttpResult Post(string host, int port, string op,
                                      string jsonBody, string token, int timeoutMs = 120000)
        {
            string url = "http://" + host + ":" + port + "/" + op;
            return Send(url, "POST", jsonBody, token, timeoutMs);
        }

        /// <summary>POST 原始字节（/upload 用），参数走 query</summary>
        public static HttpResult PostRaw(string host, int port, string op,
                                         Dictionary<string, string> args, byte[] body,
                                         string token, int timeoutMs = 600000)
        {
            string url = BuildUrl(host, port, op, args, token);
            return SendBytes(url, body, token, timeoutMs);
        }

        private static HttpResult Send(string url, string method, string body, string token, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.KeepAlive = false;
            req.AllowAutoRedirect = false;
            // 避免每次请求都走代理（内网直连）
            req.Proxy = null;
            if (!string.IsNullOrEmpty(token))
                req.Headers["X-Auth-Token"] = token;

            if (body != null)
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                req.ContentType = "application/json";
                req.ContentLength = data.Length;
                using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
            }

            return Receive(req);
        }

        /// <summary>POST 原始字节体（上传分块）</summary>
        private static HttpResult SendBytes(string url, byte[] body, string token, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.KeepAlive = false;
            req.AllowAutoRedirect = false;
            req.Proxy = null;
            req.ContentType = "application/octet-stream";
            if (!string.IsNullOrEmpty(token))
                req.Headers["X-Auth-Token"] = token;

            req.ContentLength = body.Length;
            using (var s = req.GetRequestStream())
            {
                const int CHUNK = 1 << 20;
                int off = 0;
                while (off < body.Length)
                {
                    int n = Math.Min(CHUNK, body.Length - off);
                    s.Write(body, off, n);
                    off += n;
                }
            }
            return Receive(req);
        }

        private static HttpResult Receive(HttpWebRequest req)
        {
            var res = new HttpResult();
            try
            {
                using (var r = (HttpWebResponse)req.GetResponse())
                {
                    Fill(res, r);
                }
            }
            catch (WebException ex)
            {
                var hr = ex.Response as HttpWebResponse;
                if (hr == null) throw new Exception("连接失败: " + ex.Message);
                using (hr)
                {
                    Fill(res, hr);
                }
            }
            return res;
        }

        private static void Fill(HttpResult res, HttpWebResponse r)
        {
            res.Status = (int)r.StatusCode;
            res.ContentType = r.ContentType;
            foreach (string k in r.Headers.AllKeys)
            {
                if (k == null) continue;
                res.Headers[k] = r.Headers[k];
            }
            using (var ms = new MemoryStream())
            {
                using (var s = r.GetResponseStream()) CopyTo(s, ms);
                res.Body = ms.ToArray();
            }
        }

        private static void CopyTo(Stream src, Stream dst)
        {
            byte[] buf = new byte[8192];
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0) dst.Write(buf, 0, n);
        }

        /// <summary>解析 {"ok":true,"result":{...}} 外壳</summary>
        public static Dictionary<string, object> ParseEnvelope(HttpResult r)
        {
            object o = JsonParser.Parse(r.Text);
            return J.Obj(o);
        }
    }
}
