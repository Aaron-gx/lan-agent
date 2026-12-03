// ============================================================================
//  Gui.cs —— LAN Agent 图形界面（C# WinForms，.NET 4.0）
//
//  给不熟悉命令行的使用者：填 IP/令牌，点按钮即可看目录、读文件、截图。
//  所有操作走同一套 HTTP 接口，与命令行客户端等价。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace LanAgent
{
    public class GuiForm : Form
    {
        // ---- 连接参数 ----
        TextBox txtHost, txtPort, txtToken;
        Button btnConnect;

        // ---- 操作区 ----
        TabControl tabs;

        // 浏览页
        TextBox txtPath;
        Button btnGo, btnUp;
        ListView listFiles;

        // 预览页
        TextBox txtContent;

        // 搜索页
        TextBox txtSearchPath, txtSearchPattern, txtSearchExt;
        Button btnSearch;
        ListView listHits;

        // 进程页
        TextBox txtPsFilter;
        Button btnPs;
        ListView listProcs;

        // 命令页
        TextBox txtCmd;
        Button btnRun;
        RichTextBox txtCmdOut;

        // 截图
        Button btnShot;

        // ---- 状态 ----
        StatusStrip status;
        ToolStripStatusLabel statusLabel;
        string _tokenCache = "";
        const string CFG = "gui_last.txt";

        public GuiForm()
        {
            InitUi();
            LoadLast();
        }

        // ---------------------------------------------------------------- UI 构建
        void InitUi()
        {
            Text = "LAN Agent 控制台";
            Width = 1000;
            Height = 720;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);
            Icon = null;

            // ===== 顶部：连接栏 =====
            var top = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 44,
                ColumnCount = 8,
                Padding = new Padding(8, 8, 8, 4)
            };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 50));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));

            top.Controls.Add(Label("IP:"), 0, 0);
            txtHost = new TextBox { Dock = DockStyle.Fill, Text = "127.0.0.1" };
            top.Controls.Add(txtHost, 1, 0);

            top.Controls.Add(Label("端口:"), 2, 0);
            txtPort = new TextBox { Dock = DockStyle.Fill, Text = "8765" };
            top.Controls.Add(txtPort, 3, 0);

            top.Controls.Add(Label("令牌:"), 4, 0);
            txtToken = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = false };
            top.Controls.Add(txtToken, 5, 0);

            btnConnect = new Button { Text = "连接", Dock = DockStyle.Fill };
            btnConnect.Click += delegate { DoConnect(); };
            top.Controls.Add(btnConnect, 6, 0);

            btnShot = new Button { Text = "截图", Dock = DockStyle.Fill };
            btnShot.Click += delegate { DoScreenshot(); };
            top.Controls.Add(btnShot, 7, 0);

            Controls.Add(top);

            // ===== 主体：Tab =====
            tabs = new TabControl { Dock = DockStyle.Fill };
            tabs.TabPages.Add(BuildBrowsePage());
            tabs.TabPages.Add(BuildPreviewPage());
            tabs.TabPages.Add(BuildSearchPage());
            tabs.TabPages.Add(BuildProcPage());
            tabs.TabPages.Add(BuildCmdPage());
            Controls.Add(tabs);
            tabs.BringToFront();

            // ===== 底部：状态栏 =====
            status = new StatusStrip();
            statusLabel = new ToolStripStatusLabel("未连接");
            status.Items.Add(statusLabel);
            Controls.Add(status);
        }

        static Label Label(string t) { return new Label { Text = t, TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }; }

        TabPage BuildBrowsePage()
        {
            var page = new TabPage("浏览文件");
            var bar = new TableLayoutPanel
            {
                Dock = DockStyle.Top, Height = 36, ColumnCount = 3,
                Padding = new Padding(6, 6, 6, 2)
            };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 50));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));

            btnUp = new Button { Text = "上级", Dock = DockStyle.Fill };
            btnUp.Click += delegate { GoUp(); };
            bar.Controls.Add(btnUp, 0, 0);

            txtPath = new TextBox { Dock = DockStyle.Fill, Text = "D:\\" };
            txtPath.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) DoList(); };
            bar.Controls.Add(txtPath, 1, 0);

            btnGo = new Button { Text = "打开", Dock = DockStyle.Fill };
            btnGo.Click += delegate { DoList(); };
            bar.Controls.Add(btnGo, 2, 0);

            page.Controls.Add(bar);

            listFiles = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                MultiSelect = false
            };
            listFiles.Columns.Add("名称", 380);
            listFiles.Columns.Add("类型", 70);
            listFiles.Columns.Add("大小", 100);
            listFiles.Columns.Add("修改时间", 140);
            listFiles.DoubleClick += delegate { OnFileActivate(); };
            page.Controls.Add(listFiles);
            listFiles.BringToFront();

            return page;
        }

        TabPage BuildPreviewPage()
        {
            var page = new TabPage("文件内容");
            txtContent = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                ReadOnly = true,
                Font = new Font("Consolas", 9.5f)
            };
            page.Controls.Add(txtContent);
            return page;
        }

        TabPage BuildSearchPage()
        {
            var page = new TabPage("搜索");
            var bar = new TableLayoutPanel
            {
                Dock = DockStyle.Top, Height = 36, ColumnCount = 6,
                Padding = new Padding(6, 6, 6, 2)
            };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 50));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 50));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));

            bar.Controls.Add(Label("目录:"), 0, 0);
            txtSearchPath = new TextBox { Dock = DockStyle.Fill, Text = "D:\\" };
            bar.Controls.Add(txtSearchPath, 1, 0);
            bar.Controls.Add(Label("关键词:"), 2, 0);
            txtSearchPattern = new TextBox { Dock = DockStyle.Fill };
            txtSearchPattern.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) DoSearch(); };
            bar.Controls.Add(txtSearchPattern, 3, 0);
            bar.Controls.Add(Label("扩展名:"), 4, 0);
            txtSearchExt = new TextBox { Dock = DockStyle.Fill, Text = "c,h" };
            bar.Controls.Add(txtSearchExt, 5, 0);

            var btnBar = new Panel { Dock = DockStyle.Top, Height = 34 };
            btnSearch = new Button { Text = "开始搜索", Width = 100, Left = 6, Top = 4 };
            btnSearch.Click += delegate { DoSearch(); };
            btnBar.Controls.Add(btnSearch);

            page.Controls.Add(bar);
            page.Controls.Add(btnBar);
            btnBar.BringToFront();

            listHits = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true
            };
            listHits.Columns.Add("文件", 500);
            listHits.Columns.Add("行", 60);
            listHits.Columns.Add("内容", 400);
            listHits.DoubleClick += delegate { OpenHit(); };
            page.Controls.Add(listHits);
            listHits.BringToFront();

            return page;
        }

        TabPage BuildProcPage()
        {
            var page = new TabPage("进程");
            var bar = new Panel { Dock = DockStyle.Top, Height = 34 };
            bar.Controls.Add(new Label { Text = "过滤:", Left = 6, Top = 9, Width = 40 });
            txtPsFilter = new TextBox { Left = 50, Top = 6, Width = 200 };
            txtPsFilter.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) DoPs(); };
            bar.Controls.Add(txtPsFilter);

            btnPs = new Button { Text = "刷新", Left = 260, Top = 4, Width = 80 };
            btnPs.Click += delegate { DoPs(); };
            bar.Controls.Add(btnPs);

            page.Controls.Add(bar);

            listProcs = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true
            };
            listProcs.Columns.Add("PID", 80);
            listProcs.Columns.Add("内存", 120);
            listProcs.Columns.Add("名称", 500);
            page.Controls.Add(listProcs);
            listProcs.BringToFront();

            return page;
        }

        TabPage BuildCmdPage()
        {
            var page = new TabPage("执行命令");
            var bar = new TableLayoutPanel
            {
                Dock = DockStyle.Top, Height = 36, ColumnCount = 2,
                Padding = new Padding(6, 6, 6, 2)
            };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));

            txtCmd = new TextBox { Dock = DockStyle.Fill, Font = new Font("Consolas", 9.5f) };
            txtCmd.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) DoRunCmd(); };
            bar.Controls.Add(txtCmd, 0, 0);

            btnRun = new Button { Text = "执行", Dock = DockStyle.Fill };
            btnRun.Click += delegate { DoRunCmd(); };
            bar.Controls.Add(btnRun, 1, 0);

            page.Controls.Add(bar);

            txtCmdOut = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                Font = new Font("Consolas", 9.5f),
                BackColor = Color.FromArgb(30, 30, 30),
                ForeColor = Color.FromArgb(220, 220, 220),
                WordWrap = false
            };
            page.Controls.Add(txtCmdOut);
            txtCmdOut.BringToFront();

            return page;
        }

        // ---------------------------------------------------------------- 配置持久化
        void LoadLast()
        {
            try
            {
                string cfg = Path.Combine(ExeDir(), CFG);
                if (!File.Exists(cfg)) return;
                string[] lines = File.ReadAllLines(cfg, Encoding.UTF8);
                if (lines.Length >= 3)
                {
                    txtHost.Text = lines[0];
                    txtPort.Text = lines[1];
                    txtToken.Text = lines[2];
                }
            }
            catch { }
        }

        void SaveLast()
        {
            try
            {
                File.WriteAllLines(Path.Combine(ExeDir(), CFG),
                    new[] { txtHost.Text, txtPort.Text, txtToken.Text },
                    new UTF8Encoding(false));
            }
            catch { }
        }

        static string ExeDir()
        {
            return Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
        }

        // ---------------------------------------------------------------- 连接
        string Host { get { return txtHost.Text.Trim(); } }
        int Port
        {
            get
            {
                int p;
                return int.TryParse(txtPort.Text.Trim(), out p) ? p : 8765;
            }
        }
        string Token { get { return txtToken.Text.Trim(); } }

        void DoConnect()
        {
            try
            {
                SetStatus("连接中...");
                var r = HttpUtil.Get(Host, Port, "info", null, Token);
                var res = HttpUtil.ParseEnvelope(r);

                if (!J.Bool(res, "ok"))
                {
                    MessageBox.Show("连接失败: " + J.Str(res, "error", "未知错误"),
                                    "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    SetStatus("连接失败");
                    return;
                }

                var d = J.Obj(res["result"]);
                _tokenCache = Token;
                SaveLast();
                SetStatus("已连接 " + J.Str(d, "hostname") + " (" + J.Str(d, "lan_ip") + ")"
                        + (J.Bool(d, "allow_exec") ? " [可执行命令]" : " [只读]"));

                // 默认浏览 C 盘
                if (txtPath.Text == "D:\\") { }
                DoList();
                DoPs();
            }
            catch (Exception ex)
            {
                MessageBox.Show("连接失败: " + ex.Message, "错误",
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
                SetStatus("连接失败");
            }
        }

        void EnsureToken()
        {
            if (_tokenCache.Length == 0 && Token.Length > 0) _tokenCache = Token;
        }

        // ---------------------------------------------------------------- 浏览
        void DoList()
        {
            EnsureToken();
            try
            {
                var prm = new Dictionary<string, string> { { "path", txtPath.Text } };
                var r = HttpUtil.Get(Host, Port, "ls", prm, Token);
                var res = HttpUtil.ParseEnvelope(r);

                if (!J.Bool(res, "ok"))
                {
                    MessageBox.Show(J.Str(res, "error", "列目录失败"), "错误",
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                var d = J.Obj(res["result"]);
                txtPath.Text = J.Str(d, "path");
                listFiles.Items.Clear();

                object entObj;
                if (d.TryGetValue("entries", out entObj) && entObj is List<object>)
                {
                    foreach (var o in (List<object>)entObj)
                    {
                        var e = J.Obj(o);
                        if (J.Bool(e, "truncated"))
                        {
                            listFiles.Items.Add(new ListViewItem(new[] { J.Str(e, "name"), "", "", "" }));
                            continue;
                        }
                        string type = J.Str(e, "type", "");
                        var item = new ListViewItem(new[]
                        {
                            J.Str(e, "name", ""),
                            type == "dir" ? "文件夹" : "文件",
                            J.Str(e, "size_h", ""),
                            J.Str(e, "mtime", "")
                        });
                        item.Tag = new FileEntry
                        {
                            FullPath = Path.Combine(J.Str(d, "path"), J.Str(e, "name", "")),
                            IsDir = type == "dir"
                        };
                        listFiles.Items.Add(item);
                    }
                }
                SetStatus("目录: " + J.Str(d, "path") + "  (" + J.Int(d, "count") + " 项)");
            }
            catch (Exception ex) { SetStatus("错误: " + ex.Message); }
        }

        class FileEntry { public string FullPath; public bool IsDir; }

        void GoUp()
        {
            try
            {
                string p = txtPath.Text.TrimEnd('\\');
                int idx = p.LastIndexOf('\\');
                if (idx > 0)
                {
                    string up = p.Substring(0, idx);
                    if (up.Length == 2 && up[1] == ':') up += "\\";
                    txtPath.Text = up;
                    DoList();
                }
            }
            catch { }
        }

        void OnFileActivate()
        {
            if (listFiles.SelectedItems.Count == 0) return;
            var fe = listFiles.SelectedItems[0].Tag as FileEntry;
            if (fe == null) return;

            if (fe.IsDir) { txtPath.Text = fe.FullPath; DoList(); }
            else DoPreview(fe.FullPath);
        }

        void DoPreview(string path)
        {
            try
            {
                var prm = new Dictionary<string, string> { { "path", path }, { "limit", "3000" } };
                var r = HttpUtil.Get(Host, Port, "read", prm, Token);
                var res = HttpUtil.ParseEnvelope(r);

                if (!J.Bool(res, "ok"))
                {
                    MessageBox.Show(J.Str(res, "error", "读取失败"), "错误",
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                var d = J.Obj(res["result"]);
                txtContent.Text = "// " + J.Str(d, "path") + "\r\n"
                                + "// " + J.Int(d, "size") + " 字节, 编码 " + J.Str(d, "encoding")
                                + ", 共 " + J.Int(d, "total_lines") + " 行\r\n"
                                + new string('-', 78) + "\r\n"
                                + J.Str(d, "content", "");

                tabs.SelectedIndex = 1;
                SetStatus("已读取: " + J.Str(d, "path"));
            }
            catch (Exception ex) { SetStatus("错误: " + ex.Message); }
        }

        // ---------------------------------------------------------------- 搜索
        void DoSearch()
        {
            string pattern = txtSearchPattern.Text.Trim();
            if (pattern.Length == 0) { MessageBox.Show("请输入搜索关键词"); return; }

            try
            {
                SetStatus("搜索中...");
                var prm = new Dictionary<string, string>
                {
                    { "path", txtSearchPath.Text },
                    { "pattern", pattern },
                    { "max", "500" }
                };
                if (txtSearchExt.Text.Trim().Length > 0) prm["ext"] = txtSearchExt.Text.Trim();

                var r = HttpUtil.Get(Host, Port, "grep", prm, Token);
                var res = HttpUtil.ParseEnvelope(r);

                if (!J.Bool(res, "ok"))
                {
                    MessageBox.Show(J.Str(res, "error", "搜索失败"), "错误",
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                var d = J.Obj(res["result"]);
                listHits.Items.Clear();

                object hitObj;
                if (d.TryGetValue("hits", out hitObj) && hitObj is List<object>)
                {
                    foreach (var o in (List<object>)hitObj)
                    {
                        var h = J.Obj(o);
                        var item = new ListViewItem(new[]
                        {
                            J.Str(h, "file"), J.Int(h, "line").ToString(), J.Str(h, "text")
                        });
                        item.Tag = J.Str(h, "file");
                        listHits.Items.Add(item);
                    }
                }
                SetStatus("扫描 " + J.Int(d, "scanned") + " 个文件，"
                        + listHits.Items.Count + " 处匹配"
                        + (J.Bool(d, "truncated") ? "（已截断）" : ""));
            }
            catch (Exception ex) { SetStatus("错误: " + ex.Message); }
        }

        void OpenHit()
        {
            if (listHits.SelectedItems.Count == 0) return;
            string file = listHits.SelectedItems[0].Tag as string;
            if (file != null) DoPreview(file);
        }

        // ---------------------------------------------------------------- 进程
        void DoPs()
        {
            try
            {
                var prm = new Dictionary<string, string> { { "filter", txtPsFilter.Text.Trim() } };
                var r = HttpUtil.Get(Host, Port, "processes", prm, Token);
                var res = HttpUtil.ParseEnvelope(r);

                if (!J.Bool(res, "ok")) { SetStatus("获取进程失败"); return; }

                var d = J.Obj(res["result"]);
                listProcs.Items.Clear();

                object procObj;
                if (d.TryGetValue("processes", out procObj) && procObj is List<object>)
                {
                    foreach (var o in (List<object>)procObj)
                    {
                        var p = J.Obj(o);
                        listProcs.Items.Add(new ListViewItem(new[]
                        {
                            J.Str(p, "pid", ""), J.Str(p, "mem", ""), J.Str(p, "name", "")
                        }));
                    }
                }
            }
            catch (Exception ex) { SetStatus("错误: " + ex.Message); }
        }

        // ---------------------------------------------------------------- 命令
        void DoRunCmd()
        {
            string line = txtCmd.Text.Trim();
            if (line.Length == 0) return;

            try
            {
                var argv = SplitArgs(line);
                if (argv.Count == 0) return;

                var jw = JsonWriter.Object();
                jw.Arr("argv");
                foreach (var a in argv) jw.Item(a);
                jw.EndArr();
                jw.Val("timeout", 120);
                jw.EndObj();

                txtCmdOut.AppendText("$ " + line + "\r\n");

                var r = HttpUtil.Post(Host, Port, "exec", jw.ToString(), Token);
                var res = HttpUtil.ParseEnvelope(r);

                if (!J.Bool(res, "ok"))
                {
                    txtCmdOut.AppendText("[错误] " + J.Str(res, "error", "") + "\r\n\r\n");
                    return;
                }

                var d = J.Obj(res["result"]);
                string so = J.Str(d, "stdout", "");
                string se = J.Str(d, "stderr", "");
                if (so.Length > 0) txtCmdOut.AppendText(so.Replace("\n", "\r\n") + "\r\n");
                if (se.Length > 0) txtCmdOut.AppendText("[stderr] " + se.Replace("\n", "\r\n") + "\r\n");

                if (J.Has(d, "returncode"))
                    txtCmdOut.AppendText("--- 返回码 " + J.Int(d, "returncode")
                                       + "  耗时 " + J.Str(d, "elapsed_s") + "s ---\r\n\r\n");
                else
                    txtCmdOut.AppendText("--- " + J.Str(d, "error", "") + " ---\r\n\r\n");

                txtCmdOut.SelectionStart = txtCmdOut.TextLength;
                txtCmdOut.ScrollToCaret();
            }
            catch (Exception ex)
            {
                txtCmdOut.AppendText("[异常] " + ex.Message + "\r\n\r\n");
            }
        }

        /// <summary>按空白拆分命令行（支持双引号包裹）</summary>
        static List<string> SplitArgs(string line)
        {
            var list = new List<string>();
            var cur = new StringBuilder();
            bool inQuote = false;

            foreach (char c in line)
            {
                if (c == '"') { inQuote = !inQuote; continue; }
                if (!inQuote && (c == ' ' || c == '\t'))
                {
                    if (cur.Length > 0) { list.Add(cur.ToString()); cur.Length = 0; }
                    continue;
                }
                cur.Append(c);
            }
            if (cur.Length > 0) list.Add(cur.ToString());
            return list;
        }

        // ---------------------------------------------------------------- 截图
        void DoScreenshot()
        {
            try
            {
                SetStatus("截图中...");
                var prm = new Dictionary<string, string> { { "max_width", "1600" } };
                var r = HttpUtil.Get(Host, Port, "screenshot", prm, Token);

                if (!r.IsImage)
                {
                    MessageBox.Show("截图失败: 响应不是图片", "错误");
                    SetStatus("截图失败");
                    return;
                }

                string dir = Path.Combine(ExeDir(), "shots");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "shot_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png");
                File.WriteAllBytes(file, r.Body);

                SetStatus("截图已保存: " + file);

                // 直接用系统看图器打开
                try { System.Diagnostics.Process.Start(file); } catch { }
            }
            catch (Exception ex)
            {
                MessageBox.Show("截图失败: " + ex.Message, "错误");
                SetStatus("截图失败");
            }
        }

        // ---------------------------------------------------------------- 状态
        void SetStatus(string msg)
        {
            if (statusLabel != null) statusLabel.Text = msg;
        }
    }
}
