// AI 运维工具箱 — Windows 单文件桌面工具
// Copyright (C) 2026 AI 运维工具箱 contributors
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("AI 运维工具箱")]
[assembly: AssemblyDescription("Pi / Pi Web / 飞书 CLI / 插件与技能的管理工具")]
[assembly: AssemblyProduct("AI 运维工具箱")]
[assembly: AssemblyCompany("")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]
[assembly: AssemblyInformationalVersion("1.2.0")]

namespace AiOps
{
    static class P
    {
        public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        public static readonly string NpmGlobal = Path.Combine(AppData, "npm", "node_modules");
        public static readonly string PiPlugins = Path.Combine(Home, ".pi", "agent", "npm", "node_modules");
        public static readonly string TrayExe = Path.Combine(LocalAppData, "Programs", "PiAgent", "PiAgentTray.exe");
        public static readonly string SkillsRoot = Path.Combine(Home, ".agents", "skills");
        public static readonly string SkillLock = Path.Combine(Home, ".agents", ".skill-lock.json");
        public const int WebPort = 30141;
        public const string SkillSearchApi = "https://skills.sh/api/search?q=";

        public static readonly string[] Plugins = new string[]
        {
            "pi-web-access",
            "@tintinweb/pi-subagents",
            "@narumitw/pi-btw",
            "@narumitw/pi-plan-mode",
            "@narumitw/pi-goal",
            "pi-mcp-adapter"
        };
    }

    class InstalledSkill
    {
        public string Name;
        public string Dir;
        public string Source;
        public string Description;
        public bool Enabled;
    }

    class RemoteSkill
    {
        public string Id;
        public string Source;
        public string SkillId;
        public string Name;
        public int Installs;
        public bool Installed;
    }

    static class Program
    {
        // 单实例：命名互斥体（Local\ 前缀 = 每个用户会话一个）
        const string MutexName = @"Local\AIOpsToolbox_SingleInstance";
        const int SW_RESTORE = 9;

        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [STAThread]
        static void Main(string[] args)
        {
            // 自动重启时带这个参数：新进程会等旧进程释放 Mutex（最多 6 秒）
            bool waitForRestart = false;
            foreach (string a in args)
            {
                if (string.Equals(a, "--wait-for-restart", StringComparison.OrdinalIgnoreCase))
                { waitForRestart = true; break; }
            }

            Mutex mutex = null;
            bool createdNew = false;
            int tries = waitForRestart ? 60 : 1;

            for (int i = 0; i < tries; i++)
            {
                try { mutex = new Mutex(true, MutexName, out createdNew); }
                catch { createdNew = false; }
                if (createdNew) break;

                if (mutex != null) { try { mutex.Dispose(); } catch { } mutex = null; }
                if (!waitForRestart) break;
                Thread.Sleep(100);
            }

            if (!createdNew)
            {
                // 已有实例在跑：把它的窗口叫到前面，然后本进程直接退出
                BringExistingToFront();
                return;
            }

            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
            finally
            {
                if (mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                    try { mutex.Dispose(); } catch { }
                }
            }
        }

        static void BringExistingToFront()
        {
            try
            {
                string self = Process.GetCurrentProcess().ProcessName;
                foreach (var p in Process.GetProcessesByName(self))
                {
                    if (p.Id == Process.GetCurrentProcess().Id) continue;
                    IntPtr h = p.MainWindowHandle;
                    if (h == IntPtr.Zero) continue;
                    ShowWindow(h, SW_RESTORE);   // 最小化时先还原
                    SetForegroundWindow(h);
                    return;
                }
            }
            catch { }
        }
    }

    public class MainForm : Form
    {
        RichTextBox _log;
        Label _verLine;
        StatusStrip _status;
        ToolStripStatusLabel _statusText;
        ToolStripButton _btnStop;
        TabControl _tabs;
        readonly List<Button> _actionButtons = new List<Button>();

        TextBox _searchBox;
        ListView _lvInstalled;
        ListView _lvSearch;
        Label _installedTitle;
        Button _btnInstallSel;
        readonly List<RemoteSkill> _searchResults = new List<RemoteSkill>();
        SplitContainer _splitSkills;
        RichTextBox _detailBox;
        InstalledSkill _lastSkill;
        RemoteSkill _lastRemote;
        bool _installedLoaded;

        readonly Dictionary<string, string> _descCache = new Dictionary<string, string>();
        readonly Dictionary<string, string> _transCache = new Dictionary<string, string>();

        // 中文 → 英文关键词（提升 skills.sh 召回）
        static readonly Dictionary<string, string[]> CnEn = new Dictionary<string, string[]>
        {
            {"文档", new string[]{"document","docs"}},
            {"表格", new string[]{"spreadsheet","excel"}},
            {"测试", new string[]{"test","testing","tdd"}},
            {"审查", new string[]{"review"}},
            {"代码", new string[]{"code","coding"}},
            {"重构", new string[]{"refactor"}},
            {"前端", new string[]{"frontend","react","ui"}},
            {"后端", new string[]{"backend","api","server"}},
            {"数据库", new string[]{"database","sql"}},
            {"部署", new string[]{"deploy","deployment","ci"}},
            {"翻译", new string[]{"translate","translation","i18n"}},
            {"图片", new string[]{"image","picture"}},
            {"设计", new string[]{"design","ui"}},
            {"幻灯片", new string[]{"slide","presentation"}},
            {"演示", new string[]{"presentation","deck"}},
            {"邮件", new string[]{"email","mail"}},
            {"日历", new string[]{"calendar"}},
            {"任务", new string[]{"task","todo"}},
            {"搜索", new string[]{"search"}},
            {"爬虫", new string[]{"scrape","crawler"}},
            {"数据", new string[]{"data"}},
            {"分析", new string[]{"analysis","analyze"}},
            {"安全", new string[]{"security"}},
            {"性能", new string[]{"performance","optimize"}},
            {"文档编写", new string[]{"documentation","writing"}},
            {"提交", new string[]{"commit","git"}},
            {"分支", new string[]{"branch","git"}},
            {"飞书", new string[]{"lark","feishu"}},
            {"微信", new string[]{"wechat"}},
            {"视频", new string[]{"video"}},
            {"音频", new string[]{"audio"}},
            {"总结", new string[]{"summary","summarize"}},
            {"写作", new string[]{"writing","writing"}},
            {"检查", new string[]{"lint","check"}},
            {"格式化", new string[]{"format"}},
            {"图", new string[]{"diagram","chart"}},
            {"数据库查询", new string[]{"sql","query"}}
        };

        Process _cur;
        bool _busy;
        bool _startMaximized;
        float _uiScale = 1f;
        bool _scaleComboReady;   // 窗体加载完成前不响应下拉框变化
        static readonly string WindowCfg = Path.Combine(P.LocalAppData, "AIOpsToolbox", "window.json");
        static readonly string UiCfg = Path.Combine(P.LocalAppData, "AIOpsToolbox", "ui.json");

        static readonly Color Ink = Color.FromArgb(45, 52, 62);
        static readonly Color Dim = Color.FromArgb(118, 126, 138);
        static readonly Color OkC = Color.FromArgb(0, 130, 60);
        static readonly Color ErrC = Color.FromArgb(190, 30, 30);
        static readonly Color WarnC = Color.FromArgb(176, 110, 0);
        static readonly Color HeadC = Color.FromArgb(40, 95, 175);
        static readonly Color Line = Color.FromArgb(228, 231, 235);

        public MainForm()
        {
            Text = "AI 运维工具箱";
            // 显式声明缩放基准：96 DPI 下设计，由 Dpi 模式按实际 DPI 等比放大。
            // 默认的 Font 模式会跟字体度量绑定，换字号/字体就变，且不同机器表现不一致。
            // 界面缩放：AutoScaleDimensions 设得比 96 小，WinForms 就按比例放大整个界面
            _uiScale = LoadUiScale();
            float scale = _uiScale;
            // AutoScaleDimensions 会被 WinForms 重置成当前 DPI，所以不用它做缩放基准；
            // 用户手动缩放靠 Font 和固定尺寸各乘 _uiScale 实现。
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Width = (int)(1020 * scale);
            Height = (int)(720 * scale);
            MinimumSize = new Size((int)(760 * scale), (int)(500 * scale));

            // 缩放后可能超出屏幕工作区（比如 150% 在 1080p 上），按 90% 收一下
            try
            {
                var wa = Screen.PrimaryScreen.WorkingArea;
                if (Width > wa.Width) Width = (int)(wa.Width * 0.9);
                if (Height > wa.Height) Height = (int)(wa.Height * 0.9);
            }
            catch { }
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f * _uiScale);
            BackColor = Color.FromArgb(243, 245, 247);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }

            BuildUi();
            LoadWindowState();
            FormClosing += delegate { SaveWindowState(); };

            Load += delegate
            {
                _scaleComboReady = true;
                if (_startMaximized)
                {
                    try { WindowState = FormWindowState.Maximized; } catch { }
                }
                LogHead("AI 运维工具箱 v1.2");
                LogDim(string.Format("界面缩放 {0:0.##}x   窗口 {1}x{2}   系统 DPI {3}   自缩放基准 {4}x{5}",
                    _uiScale, Width, Height, DeviceDpi, AutoScaleDimensions.Width, AutoScaleDimensions.Height));
                LogDim("「运维」标签页：检查更新、更新各组件、清理。");
                LogDim("「技能管理」标签页：查看/启停/删除已装技能，搜索 skills.sh 并安装。");
                LogDim("提示：技能和插件变更后，需要新开一个 Pi 会话才生效。");
                Log("");
                RefreshVersions();

                // 自检模式（仅供开发验证）：--selftest
                string[] argv = Environment.GetCommandLineArgs();
                if (argv.Length > 1 && argv[1] == "--selftest") RunSelfTest();
                else if (argv.Length > 1 && argv[1] == "--selftest-skills") RunSelfTestSkills();
            };
        }

        void RunSelfTestSkills()
        {
            string[] argv = Environment.GetCommandLineArgs();
            string query = argv.Length > 2 ? argv[2] : "文档";
            bool multi = argv.Length > 3 && argv[3] == "multi";

            var t = new System.Windows.Forms.Timer();
            t.Interval = 1200;
            t.Tick += delegate
            {
                t.Stop();
                _tabs.SelectedIndex = 1;
                _searchBox.Text = query;
                DoSearch();
                var t2 = new System.Windows.Forms.Timer();
                t2.Interval = 22000;
                t2.Tick += delegate
                {
                    t2.Stop();
                    if (_lvSearch.Items.Count == 0) return;
                    if (multi)
                    {
                        int n = Math.Min(3, _lvSearch.Items.Count);
                        for (int i = 0; i < n; i++) _lvSearch.Items[i].Selected = true;
                        _lvSearch.Focus();
                    }
                    else
                    {
                        _lvSearch.Items[0].Selected = true;
                        _lvSearch.Focus();
                    }
                };
                t2.Start();
            };
            t.Start();
        }

        void RunSelfTest()
        {
            var t = new System.Windows.Forms.Timer();
            t.Interval = 1500;
            t.Tick += delegate
            {
                t.Stop();
                var sb = new StringBuilder();
                try
                {
                    _tabs.SelectedIndex = 1;
                    var list = ScanInstalled();
                    sb.AppendLine("scan=" + list.Count);
                    if (list.Count > 0)
                    {
                        _lastSkill = list[0];
                        sb.AppendLine("lastSkill=" + _lastSkill.Name + " @ " + _lastSkill.Dir);
                        string on = Path.Combine(_lastSkill.Dir, "SKILL.md");
                        string off = on + ".disabled";
                        sb.AppendLine("before: on=" + File.Exists(on) + " off=" + File.Exists(off));
                        ToggleSkill(_lastSkill);
                        sb.AppendLine("after1: on=" + File.Exists(on) + " off=" + File.Exists(off));
                        ToggleSkill(_lastSkill);
                        sb.AppendLine("after2: on=" + File.Exists(on) + " off=" + File.Exists(off));
                    }
                    else sb.AppendLine("EMPTY LIST");
                }
                catch (Exception ex) { sb.AppendLine("EXCEPTION: " + ex.Message); }
                try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "aiops-selftest.txt"), sb.ToString()); }
                catch { }
            };
            t.Start();
        }

        static float LoadUiScale()
        {
            try
            {
                if (!File.Exists(UiCfg)) return 1f;
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(UiCfg));
                object v;
                if (d != null && d.TryGetValue("scale", out v) && v != null)
                {
                    float f = Convert.ToSingle(v);
                    if (f >= 1f && f <= 2f) return f;
                }
            }
            catch { }
            return 1f;
        }

        static void SaveUiScale(float scale)
        {
            try
            {
                string dir = Path.GetDirectoryName(UiCfg);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var d = new Dictionary<string, object>();
                d["scale"] = scale;
                File.WriteAllText(UiCfg, new JavaScriptSerializer().Serialize(d));
            }
            catch { }
        }

        void LoadWindowState()
        {
            try
            {
                if (!File.Exists(WindowCfg)) return;
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(WindowCfg));
                if (d == null) return;

                int w = 0, h = 0, x = 0, y = 0;
                object o;
                if (d.TryGetValue("width", out o) && o != null) w = Convert.ToInt32(o);
                if (d.TryGetValue("height", out o) && o != null) h = Convert.ToInt32(o);
                if (d.TryGetValue("x", out o) && o != null) x = Convert.ToInt32(o);
                if (d.TryGetValue("y", out o) && o != null) y = Convert.ToInt32(o);

                // 缩放档位变了就不沿用旧尺寸，否则会得到"字体变大但窗口没变大"
                float savedScale = 1f;
                if (d.TryGetValue("uiScale", out o) && o != null)
                {
                    try { savedScale = Convert.ToSingle(o); } catch { savedScale = 1f; }
                }
                bool scaleMatches = Math.Abs(savedScale - _uiScale) < 0.01f;

                if (scaleMatches && w >= MinimumSize.Width && h >= MinimumSize.Height)
                {
                    Width = w;
                    Height = h;
                }

                // 只有位置还在某个屏幕可见范围内才恢复，否则用居中
                bool visible = false;
                foreach (var sc in Screen.AllScreens)
                {
                    if (sc.WorkingArea.IntersectsWith(new Rectangle(x, y, Math.Max(w, 200), Math.Max(h, 200))))
                    { visible = true; break; }
                }
                if (visible)
                {
                    StartPosition = FormStartPosition.Manual;
                    Location = new Point(x, y);
                }

                if (d.TryGetValue("maximized", out o) && o != null) _startMaximized = Convert.ToBoolean(o);
            }
            catch { }
        }

        void SaveWindowState()
        {
            try
            {
                bool max = WindowState == FormWindowState.Maximized;
                Rectangle b = max ? RestoreBounds : Bounds;

                var d = new Dictionary<string, object>();
                d["width"] = b.Width;
                d["height"] = b.Height;
                d["x"] = b.X;
                d["y"] = b.Y;
                d["maximized"] = max;
                d["uiScale"] = _uiScale;

                string dir = Path.GetDirectoryName(WindowCfg);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(WindowCfg, new JavaScriptSerializer().Serialize(d));
            }
            catch { }
        }

        // ---------------- 界面 ----------------
        void BuildUi()
        {
            // 顶部栏用 TableLayoutPanel：左列自适应占满、右列 AutoSize 装按钮，
            // 不再靠"父容器宽度 - 常数"算坐标（布局完成前必然算错）
            var top = new TableLayoutPanel();
            top.Dock = DockStyle.Top;
            top.Height = (int)(78 * _uiScale);
            top.BackColor = Color.White;
            top.ColumnCount = 2;
            top.RowCount = 2;
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.RowStyles.Add(new RowStyle(SizeType.Percent, 58f));
            top.RowStyles.Add(new RowStyle(SizeType.Percent, 42f));
            top.Padding = new Padding(20, 8, 16, 6);
            top.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(Line)) e.Graphics.DrawLine(pen, 0, top.Height - 1, top.Width, top.Height - 1);
            };

            var title = new Label();
            title.Text = "AI 运维工具箱";
            title.Font = new Font("Microsoft YaHei UI", 15f * _uiScale, FontStyle.Bold);
            title.ForeColor = Color.FromArgb(32, 41, 54);
            title.Dock = DockStyle.Fill;
            title.TextAlign = ContentAlignment.BottomLeft;
            title.Margin = new Padding(0);
            top.Controls.Add(title, 0, 0);

            _verLine = new Label();
            _verLine.Text = "读取版本中 ...";
            _verLine.ForeColor = Dim;
            _verLine.Dock = DockStyle.Fill;
            _verLine.TextAlign = ContentAlignment.TopLeft;
            _verLine.Margin = new Padding(0);
            top.Controls.Add(_verLine, 0, 1);

            var btnHelp = SmallButton("使用说明");
            btnHelp.TabIndex = 1;
            btnHelp.Margin = new Padding(0, 0, 8, 0);
            btnHelp.Anchor = AnchorStyles.Right;
            btnHelp.Click += delegate { ShowHelp(); };

            var btnRefresh = SmallButton("刷新状态");
            btnRefresh.TabIndex = 0;
            btnRefresh.Margin = new Padding(0);
            btnRefresh.Anchor = AnchorStyles.Right;
            btnRefresh.Click += delegate { RefreshVersions(); };

            var cmbScale = new ComboBox();
            cmbScale.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbScale.Items.AddRange(new object[] { "100%", "125%", "150%", "175%" });
            cmbScale.Width = 76;
            cmbScale.Margin = new Padding(0, 0, 8, 0);
            cmbScale.Anchor = AnchorStyles.Right;
            cmbScale.AccessibleName = "界面缩放";
            cmbScale.AccessibleDescription = "放大或缩小整个界面，改完需要重启工具箱";
            int curIdx = (int)Math.Round((_uiScale - 1f) / 0.25f);
            if (curIdx < 0) curIdx = 0;
            if (curIdx >= cmbScale.Items.Count) curIdx = cmbScale.Items.Count - 1;
            cmbScale.SelectedIndex = curIdx;
            cmbScale.SelectedIndexChanged += delegate
            {
                // 控件句柄创建时可能把 SelectedIndex 重置一次，那时不该触发重启
                if (!_scaleComboReady) return;
                float want = 1f + cmbScale.SelectedIndex * 0.25f;
                if (Math.Abs(want - LoadUiScale()) < 0.01f) return;
                SaveUiScale(want);
                RestartSelf();   // 不弹确认，直接自动重启
            };

            var topBtns = new FlowLayoutPanel();
            topBtns.FlowDirection = FlowDirection.LeftToRight;
            topBtns.WrapContents = false;
            topBtns.AutoSize = true;
            topBtns.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            topBtns.Anchor = AnchorStyles.Right;
            topBtns.Margin = new Padding(0);
            topBtns.Controls.Add(cmbScale);
            topBtns.Controls.Add(btnHelp);
            topBtns.Controls.Add(btnRefresh);
            top.Controls.Add(topBtns, 1, 0);
            top.SetRowSpan(topBtns, 2);

            _tabs = new TabControl();
            _tabs.Dock = DockStyle.Fill;
            _tabs.Font = new Font("Microsoft YaHei UI", 9.5f * _uiScale);
            _tabs.Padding = new Point((int)(16 * _uiScale), (int)(4 * _uiScale));
            _tabs.Controls.Add(BuildOpsPage());
            _tabs.Controls.Add(BuildSkillsPage());
            _tabs.SelectedIndexChanged += delegate
            {
                if (_tabs.SelectedIndex != 1) return;
                if (!_installedLoaded) { _installedLoaded = true; RefreshInstalled(); }
                try { if (_splitSkills != null && _splitSkills.Width > 700) _splitSkills.SplitterDistance = 400; }
                catch { }
            };

            var logPanel = new Panel();
            logPanel.Dock = DockStyle.Bottom;
            logPanel.Height = (int)(210 * _uiScale);
            logPanel.Padding = new Padding(16, 4, 16, 8);
            logPanel.BackColor = Color.FromArgb(243, 245, 247);

            // 日志区也随窗口高度自适应（小窗口时别占太多）
            Resize += delegate
            {
                int h = Height / 4;
                if (h < 110) h = 110;
                if (h > 210) h = 210;
                if (logPanel.Height != h) logPanel.Height = h;
            };

            var logBorder = new Panel();
            logBorder.Dock = DockStyle.Fill;
            logBorder.BackColor = Line;
            logBorder.Padding = new Padding(1);
            logPanel.Controls.Add(logBorder);

            _log = new RichTextBox();
            _log.Dock = DockStyle.Fill;
            _log.ReadOnly = true;
            _log.BorderStyle = BorderStyle.None;
            _log.BackColor = Color.FromArgb(252, 253, 254);
            _log.Font = new Font("Consolas", 9.5f * _uiScale);
            _log.WordWrap = false;
            _log.HideSelection = false;
            _log.DetectUrls = false;
            _log.TabStop = false;
            _log.AccessibleName = "运行日志";
            _log.AccessibleDescription = "所有操作和命令输出的实时记录";
            logBorder.Controls.Add(_log);

            _status = new StatusStrip();
            _status.BackColor = Color.White;
            _status.SizingGrip = false;
            _statusText = new ToolStripStatusLabel("就绪");
            _statusText.ForeColor = Dim;
            _status.Items.Add(_statusText);

            _btnStop = new ToolStripButton("停止当前任务");
            _btnStop.Enabled = false;
            _btnStop.ForeColor = ErrC;
            _btnStop.Click += delegate { StopCurrent(); };
            _status.Items.Add(new ToolStripSeparator());
            _status.Items.Add(_btnStop);

            Controls.Add(_tabs);
            Controls.Add(logPanel);
            Controls.Add(top);
            Controls.Add(_status);
        }

        TabPage BuildOpsPage()
        {
            var page = new TabPage("运维");
            page.BackColor = Color.FromArgb(243, 245, 247);
            page.Padding = new Padding(0, 8, 0, 0);

            var grid = new FlowLayoutPanel();
            grid.Dock = DockStyle.Top;
            grid.Height = (int)(116 * _uiScale);
            grid.Padding = new Padding(12, 4, 12, 4);
            grid.BackColor = Color.FromArgb(243, 245, 247);
            grid.WrapContents = true;
            grid.AutoScroll = false;

            grid.Controls.Add(ActionButton("检查全部更新", true, delegate { CheckUpdates(); }));
            grid.Controls.Add(ActionButton("更新 Pi 本体", false, delegate { UpdatePi(); }));
            grid.Controls.Add(ActionButton("更新 Pi Web", false, delegate { UpdatePiWeb(); }));
            grid.Controls.Add(ActionButton("更新飞书 CLI + 技能", false, delegate { UpdateLark(); }));
            grid.Controls.Add(ActionButton("更新 Pi 插件", false, delegate { UpdatePlugins(); }));
            grid.Controls.Add(ActionButton("飞书登录 / 续期", false, delegate { LarkLogin(); }));
            grid.Controls.Add(ActionButton("清理临时文件和缓存", false, delegate { Cleanup(); }));
            grid.Controls.Add(ActionButton("版本一览", false, delegate { ShowVersions(); }));

            var hint = new Label();
            hint.Dock = DockStyle.Fill;
            hint.TextAlign = ContentAlignment.TopLeft;
            hint.Padding = new Padding(18, 10, 18, 0);
            hint.ForeColor = Dim;
            hint.Text = "常用运维操作。技能与插件更新后，需要新开一个 Pi 会话才生效。\n"
                       + "更新 Pi Web 时会短暂断开当前网页，属正常现象。";

            page.Controls.Add(hint);
            page.Controls.Add(grid);
            return page;
        }

        TabPage BuildSkillsPage()
        {
            var page = new TabPage("技能管理");
            page.BackColor = Color.FromArgb(243, 245, 247);
            page.Padding = new Padding(10, 8, 10, 6);

            var bar = new Panel();
            bar.Dock = DockStyle.Top;
            bar.Height = 42;
            bar.BackColor = Color.FromArgb(243, 245, 247);

            _searchBox = new TextBox();
            _searchBox.Location = new Point(4, 8);
            _searchBox.Width = 340;
            _searchBox.Font = new Font("Microsoft YaHei UI", 10f * _uiScale);
            _searchBox.AccessibleName = "技能搜索关键词";
            _searchBox.AccessibleDescription = "支持中文，例如「文档」「测试」「代码审查」";
            _searchBox.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; DoSearch(); }
            };
            bar.Controls.Add(_searchBox);

            var btnSearch = new Button();
            btnSearch.Text = "搜索 skills.sh";
            btnSearch.Location = new Point(352, 6);
            btnSearch.Size = new Size(130, 30);
            btnSearch.FlatStyle = FlatStyle.Flat;
            btnSearch.FlatAppearance.BorderColor = Color.FromArgb(40, 95, 175);
            btnSearch.BackColor = Color.FromArgb(40, 95, 175);
            btnSearch.ForeColor = Color.White;
            btnSearch.Cursor = Cursors.Hand;
            btnSearch.Click += delegate { DoSearch(); };
            _actionButtons.Add(btnSearch);
            bar.Controls.Add(btnSearch);

            var hint = new Label();
            hint.Text = "支持中文（如「文档」「测试」「代码审查」），选中右侧条目看介绍并自动翻译。";
            hint.AutoSize = true;
            hint.ForeColor = Dim;
            hint.Location = new Point(494, 13);
            bar.Controls.Add(hint);

            var split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.Orientation = Orientation.Vertical;
            split.BackColor = Color.FromArgb(243, 245, 247);
            _splitSkills = split;

            // 左：已安装
            // 标题 + 刷新按钮：两列百分比/AutoSize，不再固定 x 坐标
            var leftBar = new TableLayoutPanel();
            leftBar.Dock = DockStyle.Top;
            leftBar.Height = (int)(30 * _uiScale);
            leftBar.ColumnCount = 2;
            leftBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            leftBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            leftBar.Padding = new Padding(2, 0, 2, 0);

            _installedTitle = new Label();
            _installedTitle.Text = "已安装";
            _installedTitle.Font = new Font("Microsoft YaHei UI", 9.5f * _uiScale, FontStyle.Bold);
            _installedTitle.ForeColor = Ink;
            _installedTitle.Dock = DockStyle.Fill;
            _installedTitle.TextAlign = ContentAlignment.MiddleLeft;
            _installedTitle.Margin = new Padding(0);
            leftBar.Controls.Add(_installedTitle, 0, 0);

            var btnReload = new Button();
            btnReload.Text = "刷新";
            btnReload.Size = new Size((int)(56 * _uiScale), (int)(24 * _uiScale));
            btnReload.Margin = new Padding(0, 3, 0, 3);
            btnReload.Anchor = AnchorStyles.Right;
            btnReload.FlatStyle = FlatStyle.Flat;
            btnReload.FlatAppearance.BorderColor = Line;
            btnReload.BackColor = Color.White;
            btnReload.Click += delegate { RefreshInstalled(); };
            leftBar.Controls.Add(btnReload, 1, 0);

            _lvInstalled = MakeListView();
            _lvInstalled.Columns.Add("技能", 170);
            _lvInstalled.Columns.Add("来源", 150);
            _lvInstalled.Columns.Add("状态", 70);
            _lvInstalled.Dock = DockStyle.Fill;
            _lvInstalled.ShowItemToolTips = true;
            _lvInstalled.AccessibleName = "已安装技能列表";
            _lvInstalled.AccessibleDescription = "双击启用或禁用；右键查看更多操作；Delete 键删除";
            _lvInstalled.DoubleClick += delegate { ToggleSelectedSkill(); };
            _lvInstalled.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Delete && _lastSkill != null)
                {
                    e.Handled = true;
                    if (MessageBox.Show(this, "删除技能「" + _lastSkill.Name + "」？确认后不可撤销。",
                        "确认删除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
                        DeleteSkill(_lastSkill);
                }
            };
            _lvInstalled.MouseDown += delegate(object s, MouseEventArgs e)
            {
                var it = _lvInstalled.GetItemAt(e.X, e.Y);
                if (it != null) _lastSkill = it.Tag as InstalledSkill;
            };
            _lvInstalled.SelectedIndexChanged += delegate
            {
                if (_lvInstalled.SelectedItems.Count > 0)
                {
                    _lastSkill = _lvInstalled.SelectedItems[0].Tag as InstalledSkill;
                    if (_lastSkill != null) ShowInstalledDetail(_lastSkill);
                }
            };
            _lvInstalled.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Right) return;
                var it = _lvInstalled.GetItemAt(e.X, e.Y);
                if (it == null) return;
                it.Selected = true;
                ShowSkillMenu(e.Location);
            };

            split.Panel1.Controls.Add(_lvInstalled);

            // 三个操作按钮用 FlowLayoutPanel 自动排，窗口窄时不会挤出去
            var leftBtns = new FlowLayoutPanel();
            leftBtns.Dock = DockStyle.Bottom;
            leftBtns.Height = (int)(36 * _uiScale);
            leftBtns.FlowDirection = FlowDirection.LeftToRight;
            leftBtns.WrapContents = false;
            leftBtns.Padding = new Padding(2, 3, 2, 3);

            var btnToggle = new Button();
            btnToggle.Text = "启用 / 禁用";
            btnToggle.Margin = new Padding(0, 0, 8, 0);
            btnToggle.Size = new Size((int)(110 * _uiScale), (int)(28 * _uiScale));
            btnToggle.FlatStyle = FlatStyle.Flat;
            btnToggle.FlatAppearance.BorderColor = Line;
            btnToggle.BackColor = Color.White;
            btnToggle.Cursor = Cursors.Hand;
            btnToggle.Click += delegate { ToggleSelectedSkill(); };
            _actionButtons.Add(btnToggle);
            leftBtns.Controls.Add(btnToggle);

            var btnDel = new Button();
            btnDel.Text = "删除";
            btnDel.Margin = new Padding(0, 0, 8, 0);
            btnDel.Size = new Size((int)(70 * _uiScale), (int)(28 * _uiScale));
            btnDel.FlatStyle = FlatStyle.Flat;
            btnDel.FlatAppearance.BorderColor = Line;
            btnDel.BackColor = Color.White;
            btnDel.ForeColor = ErrC;
            btnDel.Cursor = Cursors.Hand;
            btnDel.Click += delegate
            {
                InstalledSkill sk = _lastSkill;
                if (sk == null && _lvInstalled.SelectedItems.Count > 0)
                    sk = _lvInstalled.SelectedItems[0].Tag as InstalledSkill;
                if (sk != null) DeleteSkill(sk);
                else LogWarn("先在左侧列表里点一下要删除的技能。");
            };
            _actionButtons.Add(btnDel);
            leftBtns.Controls.Add(btnDel);

            var btnCn = new Button();
            btnCn.Text = "描述中文化";
            btnCn.Margin = new Padding(0);
            btnCn.Size = new Size((int)(105 * _uiScale), (int)(28 * _uiScale));
            btnCn.FlatStyle = FlatStyle.Flat;
            btnCn.FlatAppearance.BorderColor = Line;
            btnCn.BackColor = Color.White;
            btnCn.Cursor = Cursors.Hand;
            btnCn.Click += delegate { LocalizeSkillDescs(); };
            _actionButtons.Add(btnCn);
            leftBtns.Controls.Add(btnCn);

            split.Panel1.Controls.Add(leftBtns);
            split.Panel1.Controls.Add(leftBar);
            split.Panel1.Padding = new Padding(2);

            // 右：搜索结果
            var rightBar = new TableLayoutPanel();
            rightBar.Dock = DockStyle.Top;
            rightBar.Height = (int)(30 * _uiScale);
            rightBar.ColumnCount = 2;
            rightBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            rightBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rightBar.Padding = new Padding(2, 0, 0, 0);

            var rightTitle = new Label();
            rightTitle.Text = "搜索结果（双击安装，右键查看）";
            rightTitle.Font = new Font("Microsoft YaHei UI", 9.5f * _uiScale, FontStyle.Bold);
            rightTitle.ForeColor = Ink;
            rightTitle.Dock = DockStyle.Fill;
            rightTitle.TextAlign = ContentAlignment.MiddleLeft;
            rightTitle.Margin = new Padding(0);
            rightBar.Controls.Add(rightTitle, 0, 0);

            _btnInstallSel = new Button();
            _btnInstallSel.Text = "安装选中 (0)";
            _btnInstallSel.AutoSize = false;
            _btnInstallSel.Size = new Size((int)(132 * _uiScale), (int)(26 * _uiScale));
            _btnInstallSel.Anchor = AnchorStyles.Right;
            _btnInstallSel.Margin = new Padding(0, 2, 0, 2);
            _btnInstallSel.Font = new Font("Microsoft YaHei UI", 9f * _uiScale);
            _btnInstallSel.TextAlign = ContentAlignment.MiddleCenter;
            _btnInstallSel.FlatStyle = FlatStyle.Flat;
            _btnInstallSel.FlatAppearance.BorderColor = Color.FromArgb(40, 95, 175);
            _btnInstallSel.BackColor = Color.White;
            _btnInstallSel.ForeColor = Color.FromArgb(40, 95, 175);
            _btnInstallSel.Enabled = false;
            _btnInstallSel.Cursor = Cursors.Hand;
            _btnInstallSel.Click += delegate { InstallSelectedSkills(); };
            _actionButtons.Add(_btnInstallSel);
            rightBar.Controls.Add(_btnInstallSel, 1, 0);

            _lvSearch = MakeListView();
            _lvSearch.MultiSelect = true;
            _lvSearch.Columns.Add("技能", 150);
            _lvSearch.Columns.Add("来源", 130);
            _lvSearch.Columns.Add("安装量", 72);
            _lvSearch.Columns.Add("状态", 64);
            _lvSearch.Dock = DockStyle.Fill;
            _lvSearch.ShowItemToolTips = true;
            _lvSearch.AccessibleName = "技能搜索结果";
            _lvSearch.AccessibleDescription = "Ctrl 多选后可批量安装；Enter 安装选中项";
            _lvSearch.DoubleClick += delegate { InstallSelectedSkill(); };
            _lvSearch.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.Handled = true; e.SuppressKeyPress = true; InstallSelectedSkills(); }
                else if (e.KeyCode == Keys.Space && e.Control) { e.Handled = true; InstallSelectedSkills(); }
            };
            _lvSearch.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Right) return;
                var it = _lvSearch.GetItemAt(e.X, e.Y);
                if (it == null) return;
                if (!it.Selected) { _lvSearch.SelectedItems.Clear(); it.Selected = true; }
                ShowRemoteMenu(e.Location);
            };
            _lvSearch.SelectedIndexChanged += delegate
            {
                int n = _lvSearch.SelectedItems.Count;
                if (_btnInstallSel != null)
                {
                    _btnInstallSel.Text = "安装选中 (" + n + ")";
                    _btnInstallSel.Enabled = n > 0 && !_busy;
                }
                if (n == 1)
                {
                    var rr = _lvSearch.SelectedItems[0].Tag as RemoteSkill;
                    if (rr != null) { _lastRemote = rr; ShowRemoteDetail(rr); }
                }
            };

            var detailPanel = new Panel();
            detailPanel.Dock = DockStyle.Bottom;
            detailPanel.Height = (int)(90 * _uiScale);
            detailPanel.BackColor = Color.White;
            detailPanel.Padding = new Padding(10, 6, 10, 6);

            _detailBox = new RichTextBox();
            _detailBox.Dock = DockStyle.Fill;
            _detailBox.ReadOnly = true;
            _detailBox.BorderStyle = BorderStyle.None;
            _detailBox.BackColor = Color.White;
            _detailBox.Font = new Font("Microsoft YaHei UI", 9f * _uiScale);
            _detailBox.WordWrap = true;
            _detailBox.ScrollBars = RichTextBoxScrollBars.Vertical;
            _detailBox.DetectUrls = true;
            _detailBox.LinkClicked += delegate(object s, LinkClickedEventArgs e)
            {
                try
                {
                    var psi = new ProcessStartInfo(e.LinkText);
                    psi.UseShellExecute = true;
                    Process.Start(psi);
                }
                catch (Exception ex) { LogErr("打开链接失败：" + ex.Message); }
            };
            _detailBox.TabStop = false;
            _detailBox.AccessibleName = "技能详情";
            _detailBox.AccessibleDescription = "显示技能介绍原文和中文翻译";
            _detailBox.Text = "选中左侧已装技能或右侧搜索结果，这里会显示它的介绍（英文会自动翻译）。";
            detailPanel.Controls.Add(_detailBox);

            split.Panel2.Controls.Add(_lvSearch);
            split.Panel2.Controls.Add(detailPanel);
            split.Panel2.Controls.Add(rightBar);
            split.Panel2.Padding = new Padding(2);

            // 详情面板高度随窗口自适应，避免小窗口时把列表挤没
            split.Panel2.Layout += delegate
            {
                try
                {
                    int h = split.Panel2.ClientSize.Height / 3;
                    if (h < 80) h = 80;
                    if (h > 190) h = 190;
                    if (detailPanel.Height != h) detailPanel.Height = h;
                }
                catch { }
            };

            page.Controls.Add(split);
            page.Controls.Add(bar);
            return page;
        }

        ListView MakeListView()
        {
            var lv = new ListView();
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.MultiSelect = false;
            lv.HideSelection = false;
            lv.GridLines = false;
            lv.BorderStyle = BorderStyle.FixedSingle;
            lv.BackColor = Color.White;
            lv.Font = new Font("Microsoft YaHei UI", 9f * _uiScale);
            return lv;
        }

        Button SmallButton(string text)
        {
            var b = new Button();
            b.Text = text;
            b.Size = new Size((int)(88 * _uiScale), (int)(30 * _uiScale));
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Line;
            b.BackColor = Color.White;
            b.ForeColor = Ink;
            b.Cursor = Cursors.Hand;
            return b;
        }

        Button ActionButton(string text, bool primary, EventHandler onClick)
        {
            var b = new Button();
            b.Text = text;
            b.Size = new Size((int)(160 * _uiScale), (int)(44 * _uiScale));
            b.Margin = new Padding(4);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = primary ? Color.FromArgb(40, 95, 175) : Line;
            b.BackColor = primary ? Color.FromArgb(40, 95, 175) : Color.White;
            b.ForeColor = primary ? Color.White : Ink;
            b.Font = new Font("Microsoft YaHei UI", 9.5f * _uiScale, FontStyle.Regular);
            b.Cursor = Cursors.Hand;
            b.Click += onClick;
            _actionButtons.Add(b);
            return b;
        }

        // ---------------- 日志 ----------------
        // 缓存字体重用：每次 Append 都 new Font 会泄漏 GDI+ 句柄
        Font _logFontRegular;
        Font _logFontBold;

        void Append(string text, Color color, bool bold)
        {
            if (_log.InvokeRequired) { _log.BeginInvoke(new Action(delegate { Append(text, color, bold); })); return; }
            if (_logFontRegular == null)
            {
                _logFontRegular = (Font)_log.Font.Clone();
                _logFontBold = new Font(_log.Font, FontStyle.Bold);
            }
            _log.SelectionStart = _log.TextLength;
            _log.SelectionLength = 0;
            _log.SelectionColor = color;
            _log.SelectionFont = bold ? _logFontBold : _logFontRegular;
            _log.AppendText(text + Environment.NewLine);
            _log.ScrollToCaret();
        }

        void Log(string s) { Append(s, Ink, false); }
        void LogDim(string s) { Append(s, Dim, false); }
        void LogOk(string s) { Append(s, OkC, false); }
        void LogErr(string s) { Append(s, ErrC, false); }
        void LogWarn(string s) { Append(s, WarnC, false); }
        void LogHead(string s) { Append("", Ink, false); Append("== " + s, HeadC, true); }

        void UI(Action a)
        {
            if (InvokeRequired) BeginInvoke(a);
            else a();
        }

        // ---------------- 忙碌 ----------------
        void BeginBusy(string name)
        {
            _busy = true;
            foreach (var b in _actionButtons) b.Enabled = false;
            _statusText.Text = "正在执行：" + name;
            _statusText.ForeColor = HeadC;
            _btnStop.Enabled = true;
        }

        void EndBusy()
        {
            _busy = false;
            foreach (var b in _actionButtons) b.Enabled = true;
            if (_btnInstallSel != null)
                _btnInstallSel.Enabled = _lvSearch != null && _lvSearch.SelectedItems.Count > 0;
            _statusText.Text = "就绪";
            _statusText.ForeColor = Dim;
            _btnStop.Enabled = false;
            _cur = null;
        }

        void StopCurrent()
        {
            if (_cur == null) return;
            try
            {
                var psi = new ProcessStartInfo("taskkill", "/T /F /PID " + _cur.Id);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
                LogErr("已请求停止当前任务。");
            }
            catch (Exception ex) { LogErr("停止失败：" + ex.Message); }
        }

        // ---------------- 进程 ----------------
        static string _proxy;
        static bool _proxyChecked;

        static string GetProxy()
        {
            if (_proxyChecked) return _proxy;
            _proxyChecked = true;
            int[] ports = new int[] { 7897, 7890, 10809, 1080, 10808 };
            foreach (int port in ports)
            {
                try
                {
                    using (var c = new TcpClient())
                    {
                        var ar = c.BeginConnect("127.0.0.1", port, null, null);
                        if (ar.AsyncWaitHandle.WaitOne(250))
                        {
                            c.EndConnect(ar);
                            _proxy = "http://127.0.0.1:" + port;
                            return _proxy;
                        }
                    }
                }
                catch { }
            }
            return _proxy;
        }

        static void ApplyProxy(ProcessStartInfo psi)
        {
            string px = GetProxy();
            if (px == null) return;
            try
            {
                psi.EnvironmentVariables["HTTP_PROXY"] = px;
                psi.EnvironmentVariables["HTTPS_PROXY"] = px;
                psi.EnvironmentVariables["http_proxy"] = px;
                psi.EnvironmentVariables["https_proxy"] = px;
            }
            catch { }
        }

        void RunShell(string cmd, Action<int> done)
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c chcp 65001 >nul & " + cmd);
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = P.Home;
            ApplyProxy(psi);

            var p = new Process();
            p.StartInfo = psi;
            p.EnableRaisingEvents = true;
            p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) Log(e.Data); };
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) LogDim(e.Data); };
            p.Exited += delegate
            {
                int code = -1;
                try { code = p.ExitCode; } catch { }
                UI(delegate { if (done != null) done(code); });
            };

            _cur = p;
            LogDim("> " + cmd);
            try
            {
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                LogErr("启动失败：" + ex.Message);
                UI(delegate { if (done != null) done(-1); });
            }
        }

        new string Capture(string cmd)
        {
            try
            {
                var psi = new ProcessStartInfo("cmd.exe", "/c chcp 65001 >nul & " + cmd);
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                psi.WorkingDirectory = P.Home;
                ApplyProxy(psi);
                var p = Process.Start(psi);
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit(180000);
                return o == null ? "" : o.Trim();
            }
            catch { return ""; }
        }

        static void StartDetached(string cmd)
        {
            try
            {
                var psi = new ProcessStartInfo("cmd.exe", "/c " + cmd);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
            }
            catch { }
        }

        // ---------------- 小工具 ----------------
        static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "?";
            int i = s.IndexOfAny(new char[] { '\r', '\n' });
            return (i < 0 ? s : s.Substring(0, i)).Trim();
        }

        static int DisplayWidth(string s)
        {
            int w = 0;
            foreach (char c in s) w += (c > 127 ? 2 : 1);
            return w;
        }

        static string Pad(string s, int width)
        {
            int w = DisplayWidth(s);
            if (w >= width) return s;
            return s + new string(' ', width - w);
        }

        static string TableRow(string a, string b, string c, string d)
        {
            return Pad(a, 34) + Pad(b, 14) + Pad(c, 14) + d;
        }

        static bool PortBusy(int port)
        {
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect("127.0.0.1", port, null, null);
                    bool ok = ar.AsyncWaitHandle.WaitOne(300);
                    if (!ok) return false;
                    c.EndConnect(ar);
                    return true;
                }
            }
            catch { return false; }
        }

        static long DirSize(string dir)
        {
            long s = 0;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { s += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
            return s;
        }

        static string InstalledVersion(string pkg)
        {
            try
            {
                string f = Path.Combine(P.PiPlugins, pkg.Replace('/', '\\'), "package.json");
                if (!File.Exists(f)) return "?";
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                object v;
                if (d.TryGetValue("version", out v)) return Convert.ToString(v);
            }
            catch { }
            return "?";
        }

        string LatestVersion(string pkg)
        {
            string o = Capture("npm view " + pkg + " version");
            if (string.IsNullOrEmpty(o)) return "";
            string[] lines = o.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return "";
            return lines[lines.Length - 1].Trim();
        }

        bool Confirm(string text)
        {
            return MessageBox.Show(this, text, "AI 运维工具箱", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
        }

        // ---------------- 版本 ----------------
        void RefreshVersions()
        {
            _verLine.Text = "读取版本中 ...";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string pi = FirstLine(Capture("pi --version"));
                string web = FirstLine(Capture("pi-web version"));
                string lark = Capture("lark-cli --version").Replace("lark-cli version", "").Trim();
                if (lark.IndexOf('\n') >= 0) lark = FirstLine(lark);
                UI(delegate
                {
                    _verLine.Text = string.Format("Pi {0}      |      Pi Web {1}      |      飞书 CLI {2}", pi, web, lark);
                });
            });
        }

        // ---------------- [1] 检查更新 ----------------
        void CheckUpdates()
        {
            BeginBusy("检查更新");
            LogHead("检查全部更新（只读，不改动）");
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Append(TableRow("组件", "当前", "最新", "状态"), HeadC, false);
                    Append(new string('-', 78), Dim, false);
                    CheckRow("Pi 本体", FirstLine(Capture("pi --version")), "@earendil-works/pi-coding-agent");
                    CheckRow("Pi Web", FirstLine(Capture("pi-web version")), "@agegr/pi-web");
                    string larkCur = Capture("lark-cli --version").Replace("lark-cli version", "").Trim();
                    if (larkCur.IndexOf('\n') >= 0) larkCur = FirstLine(larkCur);
                    CheckRow("飞书 CLI", larkCur, "@larksuite/cli");
                    foreach (string pkg in P.Plugins)
                    {
                        CheckRow("  插件 " + pkg, InstalledVersion(pkg), pkg);
                    }
                    Append("", Ink, false);
                    LogDim("技能(skills) 到「技能管理」标签页查看，或在运维页执行 [4]。");
                    LogDim("只有标记「可更新」的才需要执行对应更新项。");
                }
                finally { UI(EndBusy); }
            });
        }

        void CheckRow(string name, string cur, string pkg)
        {
            string lat = LatestVersion(pkg);
            if (string.IsNullOrEmpty(lat))
            {
                Append(TableRow(name, cur, "?", "查询失败"), ErrC, false);
                return;
            }
            if (cur == lat) Append(TableRow(name, cur, lat, "已最新"), OkC, false);
            else Append(TableRow(name, cur, lat, "可更新"), WarnC, false);
        }

        // ---------------- [2] 更新 Pi ----------------
        void UpdatePi()
        {
            BeginBusy("更新 Pi");
            LogHead("更新 Pi 本体");
            ThreadPool.QueueUserWorkItem(delegate
            {
                RunShell("pi update", delegate(int code)
                {
                    if (code == 0) LogOk("完成。当前版本：" + FirstLine(Capture("pi --version")));
                    else LogErr("更新失败，退出码 " + code);
                    RefreshVersions();
                    EndBusy();
                });
            });
        }

        // ---------------- [3] 更新 Pi Web ----------------
        void UpdatePiWeb()
        {
            if (!Confirm("Pi Web 由「自启守护 AutoGuard」托管，直接安装会因文件占用失败。\n\n将执行：\n  1) 退出托盘（连带停止 Pi Web 和 Desktop Commander）\n  2) 安装最新版\n  3) 重新启动托盘并验证\n\n期间当前网页会断开。继续？")) return;

            BeginBusy("更新 Pi Web");
            LogHead("更新 Pi Web");

            Log("步骤 1/5：退出托盘，等待端口 " + P.WebPort + " 释放 ...");
            foreach (var proc in Process.GetProcessesByName("PiAgentTray"))
            {
                try { proc.Kill(); proc.WaitForExit(3000); } catch { }
            }

            WaitPort(false, 40, delegate(bool free)
            {
                if (!free)
                {
                    LogErr("端口仍被占用。请打开托盘程序，右键 Pi Web → 停止，然后再试。");
                    EndBusy();
                    return;
                }
                LogOk("端口已释放");

                Log("步骤 2/5：安装最新版（可能需要几分钟）...");
                RunShell("npm install -g @agegr/pi-web@latest", delegate(int c1)
                {
                    if (c1 != 0)
                    {
                        LogErr("安装失败，退出码 " + c1 + "。请检查网络或代理。");
                        StartTray();
                        EndBusy();
                        return;
                    }

                    Log("步骤 3/5：准备终端依赖 ...");
                    string prepare = Path.Combine(P.AppData, "npm", "node_modules", "@agegr", "pi-web", "bin", "prepare-terminal.js");
                    RunShell("node \"" + prepare + "\"", delegate(int c2)
                    {
                        Log("步骤 4/5：重新启动托盘 ...");
                        StartTray();
                        WaitPort(true, 60, delegate(bool up)
                        {
                            Log("步骤 5/5：验证 ...");
                            RunShell("pi-web status", delegate(int c3)
                            {
                                if (up) LogOk("完成。Pi Web 版本：" + FirstLine(Capture("pi-web version")));
                                else LogErr("端口未起来。请打开托盘，右键 Pi Web → 启动。");
                                RefreshVersions();
                                EndBusy();
                            });
                        });
                    });
                });
            });
        }

        void WaitPort(bool wantUp, int seconds, Action<bool> done)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = false;
                for (int i = 0; i < seconds; i++)
                {
                    bool busy = PortBusy(P.WebPort);
                    if (wantUp == busy) { ok = true; break; }
                    Thread.Sleep(1000);
                }
                UI(delegate { done(ok); });
            });
        }

        void StartTray()
        {
            try
            {
                if (File.Exists(P.TrayExe))
                {
                    var psi = new ProcessStartInfo(P.TrayExe, "--tray");
                    psi.UseShellExecute = true;
                    psi.WorkingDirectory = Path.GetDirectoryName(P.TrayExe);
                    Process.Start(psi);
                }
                else
                {
                    StartDetached("start \"\" /min cmd /c \"pi-web --no-open -p " + P.WebPort + "\"");
                }
            }
            catch (Exception ex) { LogErr("启动托盘失败：" + ex.Message); }
        }

        // ---------------- [4] 更新飞书 ----------------
        void UpdateLark()
        {
            BeginBusy("更新飞书 CLI");
            LogHead("更新飞书 CLI + 技能");
            ThreadPool.QueueUserWorkItem(delegate
            {
                RunShell("lark-cli update", delegate(int c1)
                {
                    if (c1 != 0) { LogErr("lark-cli 更新失败，退出码 " + c1); EndBusy(); return; }
                    Log("");
                    Log("同步技能（需要访问 GitHub，可能较慢；失败请先开代理/TUN）...");
                    RunShell("npx --yes skills update -g -y", delegate(int c2)
                    {
                        if (c2 == 0)
                        {
                            LogOk("技能已同步。");
                            LogWarn("注意：技能更新后需要新开一个 Pi 会话才生效。");
                            RefreshInstalled();
                        }
                        else LogErr("技能同步失败，退出码 " + c2 + "（常见原因：连不上 GitHub）。");
                        RefreshVersions();
                        EndBusy();
                    });
                });
            });
        }

        // ---------------- [5] 更新插件 ----------------
        void UpdatePlugins()
        {
            BeginBusy("更新 Pi 插件");
            LogHead("更新 Pi 扩展插件");
            ThreadPool.QueueUserWorkItem(delegate
            {
                RunShell("pi update --extensions", delegate(int code)
                {
                    if (code == 0) LogOk("完成。");
                    else LogErr("更新失败，退出码 " + code);
                    Log("");
                    LogDim("当前插件版本：");
                    foreach (string pkg in P.Plugins) Log("  " + Pad(pkg, 30) + InstalledVersion(pkg));
                    LogWarn("插件更新后需要新开一个 Pi 会话才生效。");
                    EndBusy();
                });
            });
        }

        // ---------------- [6] 飞书登录 ----------------
        void LarkLogin()
        {
            BeginBusy("飞书登录");
            LogHead("飞书登录 / 续期");
            ThreadPool.QueueUserWorkItem(delegate
            {
                string statusJson = Capture("lark-cli auth status");
                string userStatus = "";
                try
                {
                    var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(statusJson);
                    object ids, user;
                    if (d.TryGetValue("identities", out ids))
                    {
                        var dd = ids as Dictionary<string, object>;
                        if (dd != null && dd.TryGetValue("user", out user))
                        {
                            var uu = user as Dictionary<string, object>;
                            if (uu != null)
                            {
                                object st, tk, nm;
                                if (uu.TryGetValue("status", out st)) userStatus = Convert.ToString(st);
                                if (uu.TryGetValue("tokenStatus", out tk)) userStatus += " / " + Convert.ToString(tk);
                                if (uu.TryGetValue("userName", out nm)) userStatus += " (" + Convert.ToString(nm) + ")";
                            }
                        }
                    }
                }
                catch { }
                if (userStatus.Length > 0) UI(delegate { Log("当前状态：" + userStatus); });

                string json = Capture("lark-cli auth login --no-wait --json");
                string deviceCode = null, url = null;
                try
                {
                    var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                    object a, b;
                    if (d.TryGetValue("device_code", out a)) deviceCode = Convert.ToString(a);
                    if (d.TryGetValue("verification_url", out b)) url = Convert.ToString(b);
                }
                catch { }

                if (string.IsNullOrEmpty(deviceCode) || string.IsNullOrEmpty(url))
                {
                    UI(delegate
                    {
                        LogErr("获取登录链接失败。原始输出：");
                        Log(json.Length > 800 ? json.Substring(0, 800) : json);
                        EndBusy();
                    });
                    return;
                }

                string png = Path.Combine(Path.GetTempPath(), "aiops-lark-qr.png");
                Capture("lark-cli auth qrcode \"" + url + "\" --output \"" + png + "\" --size 400");

                UI(delegate { ShowLoginDialog(url, png, deviceCode); });
            });
        }

        void ShowLoginDialog(string url, string png, string deviceCode)
        {
            Log("请用飞书扫码，或打开链接：");
            Log(url);

            var f = new Form();
            f.Text = "飞书登录";
            f.Size = new Size(500, 660);
            f.StartPosition = FormStartPosition.CenterParent;
            f.Font = Font;
            f.BackColor = Color.White;
            f.MinimizeBox = false;
            f.MaximizeBox = false;
            f.FormBorderStyle = FormBorderStyle.FixedDialog;

            var title = new Label();
            title.Text = "用飞书扫码登录";
            title.Font = new Font("Microsoft YaHei UI", 12f * _uiScale, FontStyle.Bold);
            title.AutoSize = true;
            title.Location = new Point(24, 18);
            f.Controls.Add(title);

            if (File.Exists(png))
            {
                MemoryStream imgStream = null;
                try
                {
                    // 不用 Image.FromFile：它会锁住文件，导致后面 File.Delete 失败
                    imgStream = new MemoryStream(File.ReadAllBytes(png));
                    var pic = new PictureBox();
                    pic.Image = Image.FromStream(imgStream);
                    pic.Tag = imgStream;
                    pic.SizeMode = PictureBoxSizeMode.Zoom;
                    pic.Location = new Point(70, 54);
                    pic.Size = new Size(360, 360);
                    f.Controls.Add(pic);
                }
                catch { }
            }

            var link = new TextBox();
            link.Text = url;
            link.ReadOnly = true;
            link.Location = new Point(24, 428);
            link.Width = 340;
            link.Font = new Font("Consolas", 8.5f * _uiScale);
            f.Controls.Add(link);

            var btnCopy = new Button();
            btnCopy.Text = "复制链接";
            btnCopy.Location = new Point(372, 426);
            btnCopy.Size = new Size(90, 28);
            btnCopy.FlatStyle = FlatStyle.Flat;
            btnCopy.FlatAppearance.BorderColor = Line;
            btnCopy.Click += delegate
            {
                try { Clipboard.SetText(url); btnCopy.Text = "已复制"; }
                catch { }
            };
            f.Controls.Add(btnCopy);

            var hint = new Label();
            hint.Text = "扫码并在浏览器里确认授权后，点下面的按钮完成登录。";
            hint.AutoSize = true;
            hint.ForeColor = Dim;
            hint.Location = new Point(24, 472);
            f.Controls.Add(hint);

            var btnDone = new Button();
            btnDone.Text = "我已完成授权";
            btnDone.Location = new Point(24, 504);
            btnDone.Size = new Size(160, 38);
            btnDone.FlatStyle = FlatStyle.Flat;
            btnDone.BackColor = Color.FromArgb(40, 95, 175);
            btnDone.ForeColor = Color.White;
            btnDone.Cursor = Cursors.Hand;
            f.Controls.Add(btnDone);

            var btnCancel = new Button();
            btnCancel.Text = "取消";
            btnCancel.Location = new Point(196, 504);
            btnCancel.Size = new Size(90, 38);
            btnCancel.FlatStyle = FlatStyle.Flat;
            btnCancel.FlatAppearance.BorderColor = Line;
            f.Controls.Add(btnCancel);

            bool authorized = false;

            btnDone.Click += delegate
            {
                authorized = true;
                btnDone.Enabled = false;
                btnDone.Text = "正在完成 ...";
                btnCancel.Enabled = false;
                f.Hide();
                RunShell("lark-cli auth login --device-code " + deviceCode, delegate(int code)
                {
                    if (code == 0)
                    {
                        LogOk("登录成功。");
                        LogDim("可以直接开始使用飞书功能了。");
                    }
                    else
                    {
                        LogErr("登录失败，退出码 " + code + "。二维码可能已过期（10 分钟），重新执行一次。");
                    }
                    RefreshVersions();
                    EndBusy();
                });
                f.Close();
            };

            btnCancel.Click += delegate { f.Close(); };
            f.FormClosed += delegate
            {
                try
                {
                    // 先释放图片和流，否则 png 被占用删不掉
                    foreach (Control c in f.Controls)
                    {
                        var pic = c as PictureBox;
                        if (pic == null) continue;
                        if (pic.Image != null) { pic.Image.Dispose(); pic.Image = null; }
                        var ms = pic.Tag as MemoryStream;
                        if (ms != null) { ms.Dispose(); pic.Tag = null; }
                    }
                    if (File.Exists(png)) File.Delete(png);
                }
                catch { }
                if (!authorized) EndBusy();
            };

            f.ShowDialog(this);
        }

        // ---------------- [7] 清理 ----------------
        void Cleanup()
        {
            BeginBusy("清理");
            LogHead("清理临时文件和缓存");
            try
            {
                string tmp = Path.GetTempPath();
                string[] patterns = new string[]
                {
                    "Clash Verge-*-updater-*", "pip-build-env-*", "playwright_chromiumdev_profile-*",
                    "lingchao-godot-skills-review-*", "node-compile-cache", "nsi*.tmp"
                };

                var targets = new List<string>();
                long total = 0;
                foreach (string pat in patterns)
                {
                    try
                    {
                        foreach (string d in Directory.GetDirectories(tmp, pat))
                        { targets.Add(d); total += DirSize(d); }
                    }
                    catch { }
                    try
                    {
                        foreach (string f in Directory.GetFiles(tmp, pat))
                        { targets.Add(f); total += new FileInfo(f).Length; }
                    }
                    catch { }
                }

                if (targets.Count == 0)
                {
                    LogOk("没有发现可清理的临时文件。");
                }
                else
                {
                    Log(string.Format("发现 {0} 项临时文件，共 {1:N1} MB：", targets.Count, total / 1048576.0));
                    foreach (string t in targets) LogDim("  " + Path.GetFileName(t));
                    if (Confirm(string.Format("删除以上 {0} 项临时文件？（占用中的会自动跳过）", targets.Count)))
                    {
                        int n = 0;
                        foreach (string t in targets)
                        {
                            try
                            {
                                if (Directory.Exists(t)) Directory.Delete(t, true);
                                else File.Delete(t);
                                n++;
                            }
                            catch { }
                        }
                        LogOk("已删除 " + n + " 项。");
                    }
                }

                string npmCache = Path.Combine(P.LocalAppData, "npm-cache");
                long nc = DirSize(npmCache);
                Log("");
                Log(string.Format("npm 缓存当前占用：{0:N0} MB", nc / 1048576.0));
                if (Confirm("清空 npm 缓存和 npx 包副本？\n\n下次用 npx 跑包时会重新下载。"))
                {
                    RunShell("npm cache clean --force", delegate(int code)
                    {
                        string npxDir = Path.Combine(npmCache, "_npx");
                        try { if (Directory.Exists(npxDir)) Directory.Delete(npxDir, true); } catch { }
                        long left = DirSize(npmCache);
                        LogOk(string.Format("清理后 npm 缓存：{0:N0} MB", left / 1048576.0));
                        EndBusy();
                    });
                    return;
                }
            }
            finally
            {
                if (_busy) EndBusy();
            }
        }

        // ---------------- [8] 版本一览 ----------------
        void ShowVersions()
        {
            BeginBusy("读取版本");
            LogHead("版本一览");
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Log("Pi 本体      : " + FirstLine(Capture("pi --version")));
                    Log("Pi Web       : " + FirstLine(Capture("pi-web version")));
                    string lark = Capture("lark-cli --version").Replace("lark-cli version", "").Trim();
                    Log("飞书 CLI     : " + (lark.IndexOf('\n') >= 0 ? FirstLine(lark) : lark));
                    Log("meegle CLI   : " + FirstLine(Capture("meegle --version")));
                    Log("");
                    LogDim("Pi 插件：");
                    foreach (string pkg in P.Plugins) Log("  " + Pad(pkg, 30) + InstalledVersion(pkg));
                    Log("");
                    LogDim("Pi Web 服务：");
                    Log(Capture("pi-web status"));
                }
                finally { UI(EndBusy); }
            });
        }

        // ================= 技能管理 =================

        static Dictionary<string, string> LoadSkillLock()
        {
            var map = new Dictionary<string, string>();
            try
            {
                if (!File.Exists(P.SkillLock)) return map;
                var ser = new JavaScriptSerializer();
                var root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(P.SkillLock));
                object skillsObj;
                if (!root.TryGetValue("skills", out skillsObj)) return map;
                var skills = skillsObj as Dictionary<string, object>;
                if (skills == null) return map;
                foreach (var kv in skills)
                {
                    var meta = kv.Value as Dictionary<string, object>;
                    if (meta == null) continue;
                    object src;
                    if (meta.TryGetValue("source", out src) && src != null) map[kv.Key] = Convert.ToString(src);
                }
            }
            catch { }
            return map;
        }

        static string ReadFrontmatterField(string file, string field)
        {
            try
            {
                int n = 0;
                foreach (string raw in File.ReadLines(file))
                {
                    if (n++ > 30) break;
                    string line = raw.TrimEnd();
                    if (line.StartsWith(field + ":"))
                    {
                        string v = line.Substring(field.Length + 1).Trim();
                        if (v.Length >= 2 && v[0] == '"' && v[v.Length - 1] == '"') v = v.Substring(1, v.Length - 2);
                        return v;
                    }
                    if (n > 1 && line == "---") break;
                }
            }
            catch { }
            return "";
        }

        static List<InstalledSkill> ScanInstalled()
        {
            var list = new List<InstalledSkill>();
            try
            {
                if (!Directory.Exists(P.SkillsRoot)) return list;
                var lockMap = LoadSkillLock();
                foreach (string dir in Directory.GetDirectories(P.SkillsRoot))
                {
                    string on = Path.Combine(dir, "SKILL.md");
                    string off = on + ".disabled";
                    string file = null;
                    bool enabled = false;
                    if (File.Exists(on)) { file = on; enabled = true; }
                    else if (File.Exists(off)) { file = off; enabled = false; }
                    if (file == null) continue;

                    string name = Path.GetFileName(dir);
                    string fmName = ReadFrontmatterField(file, "name");
                    if (!string.IsNullOrEmpty(fmName)) name = fmName;
                    string desc = ReadFrontmatterField(file, "description");
                    string src = lockMap.ContainsKey(Path.GetFileName(dir)) ? lockMap[Path.GetFileName(dir)] : "untracked";

                    var s = new InstalledSkill();
                    s.Name = name;
                    s.Dir = dir;
                    s.Source = src;
                    s.Description = desc;
                    s.Enabled = enabled;
                    list.Add(s);
                }
            }
            catch { }
            list.Sort(delegate(InstalledSkill a, InstalledSkill b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            return list;
        }

        void RefreshInstalled()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                var list = ScanInstalled();
                UI(delegate
                {
                    _lvInstalled.BeginUpdate();
                    _lvInstalled.Items.Clear();
                    foreach (var s in list)
                    {
                        var it = new ListViewItem(s.Name);
                        it.SubItems.Add(s.Source);
                        it.SubItems.Add(s.Enabled ? "启用" : "已禁用");
                        it.Tag = s;
                        it.ToolTipText = s.Name + "   来源：" + s.Source + "   目录：" + s.Dir;
                        it.ForeColor = s.Enabled ? Ink : Color.FromArgb(150, 155, 165);
                        _lvInstalled.Items.Add(it);
                    }
                    _lvInstalled.EndUpdate();
                    int on = 0;
                    foreach (var s in list) if (s.Enabled) on++;
                    _installedTitle.Text = string.Format("已安装 {0} 个（启用 {1}）", list.Count, on);
                });
            });
        }

        void ToggleSelectedSkill()
        {
            InstalledSkill s = _lastSkill;
            if (s == null && _lvInstalled.SelectedItems.Count > 0)
                s = _lvInstalled.SelectedItems[0].Tag as InstalledSkill;
            if (s == null)
            {
                LogWarn("先在左侧列表里点一下要操作的技能，再点按钮。");
                return;
            }
            ToggleSkill(s);
        }

        void ToggleSkill(InstalledSkill s)
        {
            string on = Path.Combine(s.Dir, "SKILL.md");
            string off = on + ".disabled";
            try
            {
                if (File.Exists(on))
                {
                    File.Move(on, off);
                    LogWarn("已禁用「" + s.Name + "」（新开 Pi 会话后不再加载）");
                }
                else if (File.Exists(off))
                {
                    File.Move(off, on);
                    LogOk("已启用「" + s.Name + "」（新开 Pi 会话后生效）");
                }
                else LogErr("找不到 SKILL.md");
                RefreshInstalled();
            }
            catch (Exception ex) { LogErr("操作失败：" + ex.Message); }
        }

        void ShowSkillMenu(Point at)
        {
            var s = _lvInstalled.SelectedItems[0].Tag as InstalledSkill;
            if (s == null) return;

            var menu = new ContextMenuStrip();
            menu.Font = Font;

            var miToggle = new ToolStripMenuItem(s.Enabled ? "禁用" : "启用");
            miToggle.Click += delegate { ToggleSkill(s); };
            menu.Items.Add(miToggle);

            var miOpen = new ToolStripMenuItem("打开所在文件夹");
            miOpen.Click += delegate
            {
                try { Process.Start("explorer.exe", "\"" + s.Dir + "\""); }
                catch { }
            };
            menu.Items.Add(miOpen);

            var miSite = new ToolStripMenuItem("在 skills.sh 查看");
            miSite.Click += delegate { OpenSkillSite(s.Source, s.Name); };
            menu.Items.Add(miSite);

            menu.Items.Add(new ToolStripSeparator());

            var miDelete = new ToolStripMenuItem("删除这个技能…");
            miDelete.ForeColor = ErrC;
            miDelete.Click += delegate { DeleteSkill(s); };
            menu.Items.Add(miDelete);

            menu.Show(_lvInstalled, at);
        }

        void DeleteSkill(InstalledSkill s)
        {
            string extra = "";
            if (s.Source != "untracked")
            {
                extra = "\n\n这个技能由「" + s.Source + "」管理，删除后可通过重新安装恢复。";
            }
            if (!Confirm("确定删除技能「" + s.Name + "」？\n\n目录：" + s.Dir + extra + "\n\n此操作不可撤销。")) return;
            try
            {
                Directory.Delete(s.Dir, true);
                LogOk("已删除「" + s.Name + "」。");
                RefreshInstalled();
            }
            catch (Exception ex) { LogErr("删除失败：" + ex.Message); }
        }

        // ---------------- 详情与翻译 ----------------
        void ShowSearchList(bool showList, string hint)
        {
            // 列表始终可见（切 Visible 会让 Dock 布局算错）；
            // 搜索中/空结果/失败时，把提示写到下方详情区。
            if (_lvSearch != null) _lvSearch.Visible = true;
            if (!showList && !string.IsNullOrEmpty(hint)) SetDetail(hint);
        }

        void SetDetail(string text)
        {
            if (_detailBox.InvokeRequired) { _detailBox.BeginInvoke(new Action(delegate { SetDetail(text); })); return; }
            _detailBox.Text = text;
        }

        static bool NeedsTranslation(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            bool hasAscii = false;
            foreach (char c in s)
            {
                if (c >= 0x4E00 && c <= 0x9FFF) return false;
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) hasAscii = true;
            }
            return hasAscii;
        }

        static string ParseFrontmatterField(string content, string field)
        {
            if (string.IsNullOrEmpty(content)) return "";
            string[] lines = content.Split(new char[] { '\n' });
            int n = 0;
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd('\r');
                if (n++ > 40) break;
                if (line.StartsWith(field + ":"))
                {
                    string v = line.Substring(field.Length + 1).Trim();
                    if (v.Length >= 2 && v[0] == '"' && v[v.Length - 1] == '"') v = v.Substring(1, v.Length - 2);
                    return v;
                }
            }
            return "";
        }

        static string ExtractMetaDescription(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            int i = html.IndexOf("<meta name=\"description\"", StringComparison.OrdinalIgnoreCase);
            if (i < 0) i = html.IndexOf("<meta property=\"og:description\"", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return "";
            int c = html.IndexOf("content=\"", i, StringComparison.OrdinalIgnoreCase);
            if (c < 0) return "";
            c += 9;
            int end = html.IndexOf('"', c);
            if (end < 0) return "";
            string v = html.Substring(c, end - c);
            try { v = WebUtility.HtmlDecode(v); } catch { }
            return v.Trim();
        }

        string HttpGet(string url, int timeoutMs)
        {
            using (var wc = new WebClient())
            {
                wc.Encoding = Encoding.UTF8;
                wc.Headers.Add("User-Agent", "Mozilla/5.0 AIOpsToolbox/1.2");
                wc.Headers.Add("Accept", "text/html,application/json");
                string px = GetProxy();
                if (px != null) wc.Proxy = new WebProxy(px);
                return wc.DownloadString(url);
            }
        }

        string FetchSkillDescription(string source, string skillId)
        {
            string key = source + "/" + skillId;
            if (_descCache.ContainsKey(key)) return _descCache[key];

            // 主方案：skills.sh 详情页的 meta description（对任何仓库结构都有效）
            try
            {
                string html = HttpGet("https://www.skills.sh/" + source + "/" + skillId, 20000);
                string desc = ExtractMetaDescription(html);
                if (!string.IsNullOrEmpty(desc))
                {
                    _descCache[key] = desc;
                    return desc;
                }
            }
            catch { }

            // 备选：GitHub raw 试几个常见路径
            string[] branches = new string[] { "main", "master" };
            string[] patterns = new string[] { "skills/{0}/SKILL.md", "{0}/SKILL.md", ".agents/skills/{0}/SKILL.md", ".claude/skills/{0}/SKILL.md", "SKILL.md" };

            foreach (string br in branches)
            {
                foreach (string pat in patterns)
                {
                    string path = string.Format(pat, skillId);
                    string url = "https://raw.githubusercontent.com/" + source + "/" + br + "/" + path;
                    try
                    {
                        string txt = HttpGet(url, 12000);
                        string desc = ParseFrontmatterField(txt, "description");
                        if (!string.IsNullOrEmpty(desc)) { _descCache[key] = desc; return desc; }
                    }
                    catch { }
                }
            }
            _descCache[key] = "";
            return "";
        }

        string Translate(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (!NeedsTranslation(text)) return "";

            string key = text.Length > 200 ? text.Substring(0, 200) : text;
            if (_transCache.ContainsKey(key)) return _transCache[key];

            string q = text.Length > 480 ? text.Substring(0, 480) : text;
            try
            {
                string url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(q) + "&langpair=en%7Czh-CN";
                using (var wc = new WebClient())
                {
                    wc.Encoding = Encoding.UTF8;
                    string px = GetProxy();
                    if (px != null) wc.Proxy = new WebProxy(px);
                    string json = wc.DownloadString(url);
                    var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                    object rd;
                    if (d != null && d.TryGetValue("responseData", out rd) && rd != null)
                    {
                        var m = rd as Dictionary<string, object>;
                        object tt;
                        if (m != null && m.TryGetValue("translatedText", out tt))
                        {
                            string zh = Convert.ToString(tt);
                            _transCache[key] = zh;
                            return zh;
                        }
                    }
                }
            }
            catch { }
            _transCache[key] = "";
            return "";
        }

        void ShowRemoteDetail(RemoteSkill r)
        {
            SetDetail(r.Name + "   \u00b7   " + r.Source + "   \u00b7   安装量 " + r.Installs.ToString("N0") + "\r\n\r\n正在获取介绍和翻译 ...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                string desc = FetchSkillDescription(r.Source, r.SkillId);
                string zh = desc.Length > 0 ? Translate(desc) : "";
                var sb = new StringBuilder();
                sb.AppendLine(r.Name + "   \u00b7   " + r.Source + "   \u00b7   安装量 " + r.Installs.ToString("N0"));
                sb.AppendLine();
                if (desc.Length == 0)
                {
                    sb.AppendLine("（没拿到介绍）");
                    sb.AppendLine();
                    sb.AppendLine("这个技能可能来自外部文档源（比如飞书官方），skills.sh 上没有它的详情页。");
                    sb.AppendLine("可以点下面的链接直接搜：");
                    sb.AppendLine("https://www.skills.sh/search?q=" + Uri.EscapeDataString(r.Name));
                    sb.AppendLine();
                    sb.AppendLine("也可以在左侧看已装的介绍（本地 SKILL.md）。");
                }
                else
                {
                    sb.AppendLine("【原文】");
                    sb.AppendLine(desc);
                    if (zh.Length > 0)
                    {
                        sb.AppendLine();
                        sb.AppendLine("【中文】");
                        sb.AppendLine(zh);
                    }
                }
                sb.AppendLine();
                sb.AppendLine("双击这一行或直接安装即可。");
                UI(delegate { SetDetail(sb.ToString()); });
            });
        }

        void ShowInstalledDetail(InstalledSkill s)
        {
            SetDetail("正在读取 ...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                string desc = s.Description;
                string zh = NeedsTranslation(desc) ? Translate(desc) : "";
                var sb = new StringBuilder();
                sb.AppendLine(s.Name + "   \u00b7   " + s.Source + "   \u00b7   " + (s.Enabled ? "启用中" : "已禁用"));
                sb.AppendLine("目录：" + s.Dir);
                sb.AppendLine();
                if (desc.Length == 0) sb.AppendLine("（这个技能没有写 description）");
                else
                {
                    sb.AppendLine("【原文】");
                    sb.AppendLine(desc.Length > 700 ? desc.Substring(0, 700) + "..." : desc);
                    if (zh.Length > 0)
                    {
                        sb.AppendLine();
                        sb.AppendLine("【中文】");
                        sb.AppendLine(zh);
                    }
                }
                UI(delegate { SetDetail(sb.ToString()); });
            });
        }

        // 中文关键词扩展：一个中文词可以带出多个英文查询
        static List<string> BuildQueries(string q)
        {
            var list = new List<string>();
            list.Add(q);
            foreach (var kv in CnEn)
            {
                if (q.IndexOf(kv.Key, StringComparison.Ordinal) >= 0)
                {
                    foreach (string en in kv.Value)
                    {
                        if (!list.Contains(en)) list.Add(en);
                    }
                }
            }
            return list;
        }

        void OpenUrl(string url)
        {
            try
            {
                var psi = new ProcessStartInfo(url);
                psi.UseShellExecute = true;
                Process.Start(psi);
                LogDim("已用浏览器打开：" + url);
            }
            catch (Exception ex) { LogErr("打开链接失败：" + ex.Message); }
        }

        void OpenSkillSite(string source, string skillId)
        {
            string url;
            if (string.IsNullOrEmpty(source) || source == "untracked")
                url = "https://www.skills.sh/search?q=" + Uri.EscapeDataString(skillId);
            else
                url = "https://www.skills.sh/" + source + "/" + skillId;
            OpenUrl(url);
        }

        void ShowRemoteMenu(Point at)
        {
            if (_lvSearch.SelectedItems.Count == 0) return;
            var r = _lvSearch.SelectedItems[0].Tag as RemoteSkill;
            if (r == null) return;

            var menu = new ContextMenuStrip();
            menu.Font = Font;

            var miSite = new ToolStripMenuItem("在 skills.sh 查看");
            miSite.Click += delegate { OpenSkillSite(r.Source, r.SkillId); };
            menu.Items.Add(miSite);

            int nSel = _lvSearch.SelectedItems.Count;
            var miInstall = new ToolStripMenuItem(nSel > 1 ? ("安装选中的 " + nSel + " 个技能") : "安装这个技能");
            miInstall.Click += delegate { InstallSelectedSkills(); };
            menu.Items.Add(miInstall);

            menu.Show(_lvSearch, at);
        }

        void LocalizeSkillDescs()
        {
            string[] candidates = new string[]
            {
                Path.Combine(Application.StartupPath, "tools", "localize-skills.py"),
                Path.Combine(P.Home, "Desktop", "tools", "localize-skills.py"),
                @"D:\PiAgent\AI运维工具箱\tools\localize-skills.py"
            };
            string script = null;
            foreach (string c in candidates)
            {
                if (File.Exists(c)) { script = c; break; }
            }
            if (script == null)
            {
                LogErr("找不到 localize-skills.py，它在 D:\\PiAgent\\AI运维工具箱\\tools\\ 下。");
                return;
            }

            BeginBusy("技能描述中文化");
            LogHead("技能描述中文化");
            LogDim("脚本：" + script);
            RunShell("python \"" + script + "\"", delegate(int code)
            {
                if (code == 0)
                {
                    LogOk("完成。新开一个 Pi 会话后，技能列表就会显示中文描述。");
                    LogDim("英文原文已备份为同目录的 SKILL.md.en.bak，可用 --revert 还原。");
                }
                else
                {
                    LogErr("执行失败，退出码 " + code + "（先确认装了 Python，命令是 python）。");
                }
                RefreshInstalled();
                EndBusy();
            });
        }

        // ---------------- 搜索 ----------------
        void DoSearch()
        {
            string q = _searchBox.Text.Trim();
            if (q.Length == 0) { LogWarn("先输入关键词，例如 pdf、git、文档、测试。"); return; }

            BeginBusy("搜索技能");
            LogHead("搜索 skills.sh：" + q);
            ShowSearchList(false, "搜索中 ...");
            var queries = BuildQueries(q);
            if (queries.Count > 1)
            {
                LogDim("中文关键词已扩展，将依次搜：" + string.Join(" / ", queries.ToArray()));
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                var merged = new Dictionary<string, RemoteSkill>();
                string err = "";
                bool anyOk = false;

                foreach (string query in queries)
                {
                    List<RemoteSkill> part = null;
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        try { part = SearchSkills(query); if (part != null) break; }
                        catch (Exception ex) { err = ex.Message; }
                        Thread.Sleep(700);
                    }
                    if (part == null) continue;
                    anyOk = true;
                    foreach (var r in part)
                    {
                        string key = string.IsNullOrEmpty(r.Id) ? (r.Source + "/" + r.SkillId) : r.Id;
                        if (!merged.ContainsKey(key)) merged[key] = r;
                    }
                    if (merged.Count >= 120) break;
                }

                var list = new List<RemoteSkill>(merged.Values);
                list.Sort(delegate(RemoteSkill a, RemoteSkill b) { return b.Installs.CompareTo(a.Installs); });
                if (list.Count > 120) list = list.GetRange(0, 120);

                UI(delegate
                {
                    _lvSearch.BeginUpdate();
                    _lvSearch.Items.Clear();
                    if (!anyOk)
                    {
                        _lvSearch.EndUpdate();
                        LogErr("搜索失败" + (err.Length > 0 ? "：" + err : "（接口暂时不可用，稍后重试）"));
                        ShowSearchList(false, "搜索失败，稍后重试");
                        EndBusy();
                        return;
                    }
                    foreach (var r in list)
                    {
                        var it = new ListViewItem(r.Name);
                        it.SubItems.Add(r.Source);
                        it.SubItems.Add(r.Installs.ToString("N0"));
                        it.SubItems.Add("");
                        it.UseItemStyleForSubItems = false;
                        it.Tag = r;
                        it.ToolTipText = r.Name + "   来源：" + r.Source + "   安装量：" + r.Installs.ToString("N0");
                        _lvSearch.Items.Add(it);
                    }
                    _lvSearch.EndUpdate();

                    _searchResults.Clear();
                    _searchResults.AddRange(list);
                    RefreshSearchStatus();

                    if (list.Count == 0)
                    {
                        LogWarn("没有搜到结果。可以换个关键词，或稍后重试（接口偶尔限流）。");
                        ShowSearchList(false, "没有搜到结果，换个关键词试试（支持中文，如「文档」「测试」）");
                    }
                    else
                    {
                        ShowSearchList(true, null);
                        LogOk(string.Format("找到 {0} 个结果。选中一行看介绍（英文会自动翻译），双击安装；Ctrl 多选可批量安装。", list.Count));
                    }
                    EndBusy();
                });
            });
        }

        List<RemoteSkill> SearchSkills(string query)
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
            catch { }

            string url = P.SkillSearchApi + Uri.EscapeDataString(query);
            string json;
            using (var wc = new WebClient())
            {
                wc.Encoding = Encoding.UTF8;
                wc.Headers.Add("User-Agent", "AIOpsToolbox/1.2");
                wc.Headers.Add("Accept", "application/json");
                string px = GetProxy();
                if (px != null) wc.Proxy = new WebProxy(px);
                json = wc.DownloadString(url);
            }

            var ser = new JavaScriptSerializer();
            var d = ser.Deserialize<Dictionary<string, object>>(json);
            if (d == null) return null;

            object errObj;
            if (d.TryGetValue("error", out errObj) && errObj != null && Convert.ToString(errObj).Length > 0)
            {
                string e = Convert.ToString(errObj);
                if (e == "temporarily_unavailable") return null;
            }

            object arrObj;
            if (!d.TryGetValue("skills", out arrObj) || arrObj == null) return new List<RemoteSkill>();

            // .NET Framework 4.0 的 JavaScriptSerializer 把 JSON 数组解成 ArrayList，不是 object[]
            System.Collections.IEnumerable seq = arrObj as System.Collections.IEnumerable;
            if (seq == null || arrObj is string) return new List<RemoteSkill>();

            var list = new List<RemoteSkill>();
            foreach (object o in seq)
            {
                var m = o as Dictionary<string, object>;
                if (m == null) continue;
                var r = new RemoteSkill();
                if (m.ContainsKey("id")) r.Id = Convert.ToString(m["id"]);
                if (m.ContainsKey("source")) r.Source = Convert.ToString(m["source"]);
                if (m.ContainsKey("skillId")) r.SkillId = Convert.ToString(m["skillId"]);
                if (m.ContainsKey("name")) r.Name = Convert.ToString(m["name"]);
                object iv;
                if (m.TryGetValue("installs", out iv) && iv != null)
                {
                    int n;
                    if (int.TryParse(Convert.ToString(iv), out n)) r.Installs = n;
                }
                if (string.IsNullOrEmpty(r.Name)) r.Name = r.SkillId;
                if (string.IsNullOrEmpty(r.Source) || string.IsNullOrEmpty(r.SkillId)) continue;
                list.Add(r);
            }
            list.Sort(delegate(RemoteSkill a, RemoteSkill b) { return b.Installs.CompareTo(a.Installs); });
            return list;
        }

        void InstallSelectedSkill()
        {
            if (_lvSearch.SelectedItems.Count == 0) return;
            if (_lvSearch.SelectedItems.Count > 1) { InstallSelectedSkills(); return; }
            var r = _lvSearch.SelectedItems[0].Tag as RemoteSkill;
            if (r == null) return;
            InstallSkill(r);
        }

        // 把已装状态回写到搜索结果（新增 + 已装变化后刷新）
        void RefreshSearchStatus()
        {
            if (_lvSearch == null || _lvSearch.Items.Count == 0) return;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in ScanInstalled())
            {
                names.Add(s.Name);
                names.Add(Path.GetFileName(s.Dir));
            }

            _lvSearch.BeginUpdate();
            foreach (ListViewItem it in _lvSearch.Items)
            {
                var r = it.Tag as RemoteSkill;
                if (r == null) continue;
                bool inst = names.Contains(r.Name) || names.Contains(r.SkillId);
                r.Installed = inst;
                if (it.SubItems.Count > 3)
                {
                    it.SubItems[3].Text = inst ? "已安装" : "";
                    it.SubItems[3].ForeColor = OkC;
                    it.ForeColor = inst ? OkC : Ink;
                }
                else
                {
                    it.ForeColor = inst ? OkC : Ink;
                }
            }
            _lvSearch.EndUpdate();
        }

        void InstallSelectedSkills()
        {
            var targets = new List<RemoteSkill>();
            var skipped = 0;
            foreach (ListViewItem it in _lvSearch.SelectedItems)
            {
                var r = it.Tag as RemoteSkill;
                if (r == null) continue;
                if (r.Installed) { skipped++; continue; }
                targets.Add(r);
            }

            if (targets.Count == 0)
            {
                LogWarn(skipped > 0 ? "选中的技能都已经装过了。" : "先在右侧选一个或多个结果。");
                return;
            }

            string names = "";
            for (int i = 0; i < targets.Count && i < 15; i++) names += "\n  · " + targets[i].Name;
            if (targets.Count > 15) names += "\n  · …等 " + targets.Count + " 个";

            if (!Confirm(string.Format("安装选中的 {0} 个技能？{1}{2}\n\n安装后需要新开 Pi 会话才生效。",
                targets.Count, names, skipped > 0 ? "\n\n（已装过的 " + skipped + " 个会自动跳过）" : ""))) return;

            InstallBatch(targets);
        }

        void InstallBatch(List<RemoteSkill> list)
        {
            BeginBusy("批量安装 " + list.Count + " 个");
            LogHead("批量安装 " + list.Count + " 个技能");

            string px = GetProxy();
            if (px != null) LogDim("检测到代理 " + px + "，安装会走代理。");

            int idx = 0, ok = 0, fail = 0;
            Action next = null;
            next = delegate
            {
                if (idx >= list.Count)
                {
                    Log("");
                    LogOk(string.Format("批量安装结束：成功 {0} 个，失败 {1} 个。", ok, fail));
                    if (_btnInstallSel != null) _btnInstallSel.Text = "安装选中 (" + _lvSearch.SelectedItems.Count + ")";
                    if (ok > 0) LogWarn("新开一个 Pi 会话后，这些技能才会加载。");
                    RefreshInstalled();
                    RefreshSearchStatus();
                    EndBusy();
                    return;
                }

                RemoteSkill r = list[idx];
                idx++;
                if (_btnInstallSel != null) _btnInstallSel.Text = string.Format("安装 {0}/{1} ...", idx, list.Count);
                LogDim(string.Format("[{0}/{1}] 安装 {2} ...", idx, list.Count, r.Name));

                RunShell("npx --yes skills add " + r.Source + " --skill " + r.SkillId + " -a pi -g -y", delegate(int code)
                {
                    if (code == 0) { ok++; LogOk("  成功：" + r.Name); r.Installed = true; }
                    else { fail++; LogErr("  失败：" + r.Name + "（退出码 " + code + "）"); }
                    next();
                });
            };
            next();
        }

        void InstallSkill(RemoteSkill r)
        {
            if (!Confirm("安装技能「" + r.Name + "」？\n\n来源：" + r.Source + "\n安装到：~/.agents/skills（全局）\n\n安装后需要新开一个 Pi 会话才能生效。")) return;

            BeginBusy("安装 " + r.Name);
            LogHead("安装技能：" + r.Name);
            string px = GetProxy();
            if (px != null) LogDim("检测到本地代理 " + px + "，安装会走代理。");
            else LogWarn("未检测到本地代理端口，如果安装失败请先开 Clash/TUN。");
            string cmd = "npx --yes skills add " + r.Source + " --skill " + r.SkillId + " -a pi -g -y";
            RunShell(cmd, delegate(int code)
            {
                if (code == 0)
                {
                    LogOk("已安装「" + r.Name + "」。");
                    LogWarn("需要新开一个 Pi 会话才会加载这个技能。");
                    RefreshInstalled();
                    RefreshSearchStatus();
                }
                else
                {
                    LogErr("安装失败，退出码 " + code + "。常见原因：连不上 GitHub（请开代理/TUN）、技能名不存在。");
                }
                EndBusy();
            });
        }

        void RestartSelf()
        {
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, "--wait-for-restart");
                psi.UseShellExecute = false;
                psi.WorkingDirectory = Application.StartupPath;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "启动新实例失败：" + ex.Message + "，请手动关闭后重新打开。",
                    "重启失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Application.Exit();
        }

        // ---------------- 帮助 ----------------
        void ShowHelp()
        {
            MessageBox.Show(this,
                "AI 运维工具箱 v1.1\n\n"
                + "【运维】标签页\n"
                + "  检查全部更新：对比本地与 npm 最新版，只读不改\n"
                + "  更新 Pi 本体 / Pi Web / 飞书 CLI / Pi 插件\n"
                + "  飞书登录 / 续期：扫码授权\n"
                + "  清理临时文件和缓存\n"
                + "  版本一览\n\n"
                + "【技能管理】标签页\n"
                + "  左侧：已装技能（双击启停，右键可删除/打开目录）\n"
                + "  右侧：搜索 skills.sh，双击安装\n"
                + "  禁用 = 把 SKILL.md 改名为 SKILL.md.disabled（可逆）\n\n"
                + "注意：\n"
                + "· 技能和插件变更后，需要新开一个 Pi 会话才生效\n"
                + "· 搜索与安装需要能访问 skills.sh / GitHub\n"
                + "· 更新 Pi Web 期间当前网页会断开，属正常现象",
                "使用说明", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}
