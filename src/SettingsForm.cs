using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Neon75ExtremeAutoProfile
{    // ============================ 设置窗口 ============================
    internal sealed class SettingsForm : Form
    {
        private readonly DataGridView _grid;
        private readonly ChoiceBox _defaultBox;
        private int _defaultProfile = -1;
        private readonly Settings _settings;
        private readonly List<AppEntry> _current;
        private readonly CheckBox _chkPause;
        private readonly CheckBox _chkAutoStart;
        private readonly CheckBox _chkSideLight;
        private Color[] _sideColors;
        private int _sideBrightness = 3;
        private readonly Action<Color, int> _previewSide;
        private readonly Func<LinkStatus> _status;
        private readonly HeadBar _head;
        private System.Windows.Forms.Timer _headTimer;

        public SettingsForm(Settings settings, Func<LinkStatus> status, bool autoStart)
            : this(settings, status, autoStart, null)
        {
        }

        public SettingsForm(Settings settings, Func<LinkStatus> status, bool autoStart, Action<Color, int> previewSide)
        {
            _settings = settings;
            _status = status;
            _previewSide = previewSide;
            _sideBrightness = settings.SideBrightness;
            _current = new List<AppEntry>();
            for (int i = 0; i < settings.Apps.Count; i++)
            {
                AppEntry e = new AppEntry();
                e.Name = settings.Apps[i].Name;
                e.Exe = settings.Apps[i].Exe;
                e.Profile = settings.Apps[i].Profile;
                _current.Add(e);
            }

            Text = "霓虹超竞版 板载自动切换 · 设置";
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg;
            ClientSize = new Size(800, 600);
            MinimumSize = new Size(800, 540);
            Font = new Font("Microsoft YaHei UI", 9f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { Icon = SystemIcons.Application; }

            HeadBar head = new HeadBar();
            head.Height = 48;
            _head = head;
            LinkStatus st0 = status != null ? status() : null;
            head.SetStatus(st0 != null ? st0.Text : "", st0 == null || st0.Ok);

            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            body.BackColor = Theme.Bg;
            body.Padding = new Padding(16, 12, 16, 10);

            _grid = new DataGridView();
            _grid.Dock = DockStyle.Fill;
            _grid.AllowUserToAddRows = true;
            _grid.AllowUserToDeleteRows = true;
            _grid.AllowUserToResizeRows = false;
            _grid.RowHeadersVisible = false;
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _grid.BackgroundColor = Theme.Card;
            _grid.GridColor = Color.FromArgb(240, 241, 244);
            _grid.BorderStyle = BorderStyle.None;
            _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            _grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            _grid.EnableHeadersVisualStyles = false;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.MultiSelect = true;
            _grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
            _grid.RowTemplate.Height = UiScale.S(32);
            _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            _grid.ColumnHeadersHeight = UiScale.S(36);
            _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(247, 248, 250);
            _grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.TextSub;
            _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(247, 248, 250);
            _grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Theme.TextSub;
            _grid.ColumnHeadersDefaultCellStyle.Font = new Font("Microsoft YaHei UI", 9f);
            _grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(UiScale.S(8), 0, 0, 0);
            _grid.DefaultCellStyle.BackColor = Theme.Card;
            _grid.DefaultCellStyle.ForeColor = Theme.Text;
            _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(232, 240, 254);
            _grid.DefaultCellStyle.SelectionForeColor = Theme.Text;
            _grid.DefaultCellStyle.Padding = new Padding(UiScale.S(8), 0, 0, 0);
            _grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(251, 251, 253);
            _grid.AlternatingRowsDefaultCellStyle.SelectionBackColor = Color.FromArgb(232, 240, 254);
            _grid.AlternatingRowsDefaultCellStyle.SelectionForeColor = Theme.Text;

            DataGridViewTextBoxColumn cName = new DataGridViewTextBoxColumn();
            cName.HeaderText = "游戏或应用";
            cName.Name = "name";
            cName.FillWeight = 45;
            _grid.Columns.Add(cName);

            DataGridViewTextBoxColumn cExe = new DataGridViewTextBoxColumn();
            cExe.HeaderText = "进程名";
            cExe.Name = "exe";
            cExe.FillWeight = 35;
            _grid.Columns.Add(cExe);

            DataGridViewTextBoxColumn cProf = new DataGridViewTextBoxColumn();
            cProf.HeaderText = "板载";
            cProf.Name = "profile";
            cProf.FillWeight = 20;
            cProf.ReadOnly = true;
            _grid.Columns.Add(cProf);

            for (int i = 0; i < _current.Count; i++)
            {
                int idx = _grid.Rows.Add();
                _grid.Rows[idx].Cells[0].Value = _current[i].Name;
                _grid.Rows[idx].Cells[1].Value = _current[i].Exe;
                _grid.Rows[idx].Cells[2].Value = ProfileText(_current[i].Profile);
            }

            // 列表操作条：这些按钮作用在表格上，就贴着表格放，别和“全局设置”混在底栏
            Panel tools = new Panel();
            tools.Dock = DockStyle.Top;
            tools.Height = 48;
            tools.BackColor = Theme.Bg;

            Panel bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 202;
            bottom.BackColor = Theme.Card;
            bottom.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (Pen p = new Pen(Theme.Border)) pe.Graphics.DrawLine(p, 0, 0, bottom.Width, 0);
                // 设置项和底部操作之间拉一条淡线：保存/取消是“结束编辑”，不是又一个设置项
                using (Pen p2 = new Pen(Color.FromArgb(229, 231, 237)))
                    pe.Graphics.DrawLine(p2, UiScale.S(20), UiScale.S(150), bottom.Width - UiScale.S(20), UiScale.S(150));
            };

            Label defLabel = new Label();
            defLabel.Text = "没匹配到游戏或应用时：";
            defLabel.AutoSize = true;
            defLabel.ForeColor = Theme.Text;
            defLabel.Location = new Point(20, 24);

            _defaultBox = new ChoiceBox();
            // 按标签实际宽度摆放，避免文案变长后压到下拉框
            int defLabelW = (int)(TextRenderer.MeasureText(defLabel.Text, Font).Width / UiScale.F);
            int defBoxX = 20 + defLabelW + 8;
            _defaultBox.Location = new Point(defBoxX, 16);
            _defaultBox.Size = new Size(200, 32);
            _defaultProfile = settings.DefaultProfile;
            _defaultBox.SetValue(ProfileText(_defaultProfile));
            _defaultBox.Menu = ProfileMenu(_defaultProfile, delegate(int p)
            {
                _defaultProfile = p;
                _defaultBox.SetValue(ProfileText(p));
            });

            FlatButton btnRun = new FlatButton();
            btnRun.Text = "从运行中的程序选…";
            btnRun.Location = new Point(0, 4);
            btnRun.Size = new Size(156, 32);
            btnRun.Click += delegate { PickRunning(); };

            FlatButton btnSteam = new FlatButton();
            btnSteam.Text = "扫描 Steam";
            btnSteam.Location = new Point(312, 4);
            btnSteam.Size = new Size(100, 32);
            btnSteam.Click += delegate { AddScanned(GameScanner.ScanSteam(), "Steam"); };

            FlatButton btnEpic = new FlatButton();
            btnEpic.Text = "扫描 Epic";
            btnEpic.Location = new Point(420, 4);
            btnEpic.Size = new Size(88, 32);
            btnEpic.Click += delegate { AddScanned(GameScanner.ScanEpic(), "Epic"); };

            FlatButton btnWeGame = new FlatButton();
            btnWeGame.Text = "扫描 WeGame";
            btnWeGame.Location = new Point(516, 4);
            btnWeGame.Size = new Size(112, 32);
            btnWeGame.Click += delegate { AddScanned(GameScanner.ScanWeGame(), "WeGame"); };

            FlatButton btnBrowse = new FlatButton();
            btnBrowse.Text = "选择 exe 文件…";
            btnBrowse.Location = new Point(164, 4);
            btnBrowse.Size = new Size(140, 32);
            btnBrowse.Click += delegate { AddByBrowse(); };

            // 删除放在操作条最右端：它只作用于表格里的那一行，和左边的“加进来”分开
            FlatButton btnDel = new FlatButton();
            btnDel.Text = "删除选中行";
            btnDel.DangerStyle = true;
            btnDel.Location = new Point(664, 4);
            btnDel.Size = new Size(104, 32);
            btnDel.Click += delegate { DeleteSelected(); };

            FlatButton btnCfg = new FlatButton();
            btnCfg.Text = "打开配置文件";
            btnCfg.Location = new Point(548, 16);
            btnCfg.Size = new Size(120, 32);
            btnCfg.Click += delegate
            {
                try { Process.Start("notepad.exe", Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini")); } catch { }
            };

            FlatButton btnDir = new FlatButton();
            btnDir.Text = "打开文件夹";
            btnDir.Location = new Point(676, 16);
            btnDir.Size = new Size(104, 32);
            btnDir.Click += delegate
            {
                try { Process.Start("explorer.exe", AppDomain.CurrentDomain.BaseDirectory); } catch { }
            };

            // 底栏：
            //   1 默认档
            //   2 三个开关竖着排在左列（暂停 / 侧灯 + 颜色 / 开机自启），右列是两个“打开…”
            //   3 保存 / 取消
            const int RIGHT = 780;   // 设计宽度 800 减去右边距 20

            _chkPause = new CheckBox();
            _chkPause.Text = "在官方驱动里手动改档后，自动暂停切换";
            _chkPause.AutoSize = true;
            _chkPause.ForeColor = Theme.Text;
            _chkPause.Location = new Point(20, 62);
            _chkPause.Checked = settings.PauseOnManual;

            _chkSideLight = new CheckBox();
            _chkSideLight.Text = "切换档位时，用侧灯颜色显示当前板载";
            _chkSideLight.AutoSize = true;
            _chkSideLight.ForeColor = Theme.Text;
            _chkSideLight.Location = new Point(20, 90);
            _chkSideLight.Checked = settings.SideLight;

            _sideColors = new Color[4];
            for (int i = 0; i < 4; i++) _sideColors[i] = settings.SideColors[i];

            _chkAutoStart = new CheckBox();
            _chkAutoStart.Text = "开机时自动启动";
            _chkAutoStart.AutoSize = true;
            _chkAutoStart.ForeColor = Theme.Text;
            _chkAutoStart.Location = new Point(20, 118);
            _chkAutoStart.Checked = autoStart;

            // 这一排本来全是文字，塞个按钮会显得又重又难对齐：颜色入口做成文字链接
            Label lnkColor = new Label();
            lnkColor.Text = "自定义颜色";
            lnkColor.AutoSize = true;
            lnkColor.ForeColor = Theme.Accent;
            lnkColor.BackColor = Theme.Card;
            lnkColor.Font = new Font(Font, FontStyle.Underline);
            lnkColor.Cursor = Cursors.Hand;
            lnkColor.Location = new Point(20 + PrefW(_chkSideLight) + 14, 91);
            lnkColor.MouseEnter += delegate { lnkColor.ForeColor = Theme.AccentDark; };
            lnkColor.MouseLeave += delegate { lnkColor.ForeColor = Theme.Accent; };
            lnkColor.Click += delegate
            {
                using (SideColorForm f = new SideColorForm(_sideColors, _sideBrightness, _previewSide))
                {
                    if (f.ShowDialog(this) != DialogResult.OK) return;
                    for (int i = 0; i < 4; i++) _sideColors[i] = f.Result[i];
                    _sideBrightness = f.ResultBrightness;
                    _grid.Invalidate();   // 表格里的板载列也跟着换色
                }
            };

            FlatButton btnOk = new FlatButton();
            btnOk.Text = "保存";
            btnOk.Primary = true;
            btnOk.Location = new Point(RIGHT - 88 - 8 - 90, 158);
            btnOk.Size = new Size(90, 34);
            btnOk.DialogResult = DialogResult.OK;
            btnOk.Click += delegate { Collect(); };

            FlatButton btnCancel = new FlatButton();
            btnCancel.Text = "取消";
            btnCancel.Location = new Point(RIGHT - 88, 158);
            btnCancel.Size = new Size(88, 34);
            btnCancel.DialogResult = DialogResult.Cancel;

            bottom.Controls.Add(defLabel);
            bottom.Controls.Add(_defaultBox);
            bottom.Controls.Add(_chkPause);
            bottom.Controls.Add(_chkAutoStart);
            bottom.Controls.Add(_chkSideLight);
            bottom.Controls.Add(lnkColor);
            bottom.Controls.Add(btnCfg);
            bottom.Controls.Add(btnDir);
            bottom.Controls.Add(btnOk);
            bottom.Controls.Add(btnCancel);

            tools.Controls.Add(btnRun);
            tools.Controls.Add(btnSteam);
            tools.Controls.Add(btnEpic);
            tools.Controls.Add(btnWeGame);
            tools.Controls.Add(btnBrowse);
            tools.Controls.Add(btnDel);

            Controls.Add(body);
            body.Controls.Add(_grid);
            body.Controls.Add(tools);
            Controls.Add(bottom);
            Controls.Add(head);
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            // 第一行右侧的两个“打开…”和右下角的保存/取消跟着窗口宽度走，拉宽时贴着右边
            EventHandler placeRight = delegate
            {
                int r = bottom.ClientSize.Width - UiScale.S(20);
                btnDir.Left = r - btnDir.Width;
                btnCfg.Left = btnDir.Left - UiScale.S(8) - btnCfg.Width;
                btnCancel.Left = r - btnCancel.Width;
                btnOk.Left = btnCancel.Left - UiScale.S(8) - btnOk.Width;
            };
            bottom.Resize += placeRight;

            EventHandler placeDel = delegate
            {
                btnDel.Left = tools.ClientSize.Width - btnDel.Width;
            };
            tools.Resize += placeDel;

            _grid.DataError += delegate { };
            // 板载列按档位染色，扫一眼就知道哪个游戏用哪档
            _grid.CellFormatting += delegate(object s, DataGridViewCellFormattingEventArgs ce)
            {
                if (ce.ColumnIndex == 2 && ce.Value != null)
                {
                    int pi = ProfileIndex(ce.Value);
                    // 板载列的颜色跟侧灯的自定义颜色走（浅色会先压暗保证看得清）；
                    // 选中行也要保留颜色，不然整行高亮时这一格的配色就没了
                    Color pc = pi < 0 ? Theme.TextSub : Theme.ReadableOn(_sideColors[pi]);
                    ce.CellStyle.ForeColor = pc;
                    ce.CellStyle.SelectionForeColor = pc;
                }
            };

            // 板载列右侧画一个小三角，提示这一格是可以点开选的
            _grid.CellPainting += delegate(object s, DataGridViewCellPaintingEventArgs pe)
            {
                if (pe.ColumnIndex != 2 || pe.RowIndex < 0 || pe.Graphics == null) return;
                if (pe.RowIndex == _grid.Rows.Count - 1 && _grid.Rows[pe.RowIndex].IsNewRow) return;
                pe.Paint(pe.ClipBounds, DataGridViewPaintParts.All);
                int tw = UiScale.S(8);
                int th = UiScale.S(5);
                int right = pe.CellBounds.Right - UiScale.S(10);
                int cy = pe.CellBounds.Top + pe.CellBounds.Height / 2;
                Point[] tri = new Point[]
                {
                    new Point(right - tw, cy - th / 2),
                    new Point(right, cy - th / 2),
                    new Point(right - tw / 2, cy + th / 2 + UiScale.S(1))
                };
                using (SolidBrush b = new SolidBrush(Theme.TextSub)) pe.Graphics.FillPolygon(b, tri);
                pe.Handled = true;
            };

            _grid.CellClick += delegate(object s, DataGridViewCellEventArgs ce)
            {
                if (ce.RowIndex < 0 || ce.ColumnIndex != 2) return;
                if (_grid.Rows[ce.RowIndex].IsNewRow) return;
                ShowProfileMenu(ce.RowIndex);
            };

            // 高分屏下把整体几何放大（字体本来就按 DPI 渲染，这里只放大框）
            UiScale.Apply(this);
            ClientSize = new Size(UiScale.S(800), UiScale.S(600));
            MinimumSize = new Size(UiScale.S(800), UiScale.S(540));

            // 顶栏跟着真实状态走：键盘开关机后不用把窗口关掉重开
            if (status != null)
            {
                _headTimer = new System.Windows.Forms.Timer();
                _headTimer.Interval = 2000;
                _headTimer.Tick += delegate { RefreshHead(); };
                _headTimer.Start();
            }
        }

        private void RefreshHead()
        {
            if (_status == null || _head == null || _head.IsDisposed) return;
            try
            {
                LinkStatus s = _status();
                if (s == null) return;
                _head.SetStatus(s.Text, s.Ok);
            }
            catch { }
        }

        // 控件的实测宽度是物理像素，而 Location 之后还会被 UiScale 再乘一次，所以先除回去
        private static int PrefW(Control c)
        {
            return (int)(c.PreferredSize.Width / UiScale.F);
        }

        private static string ProfileText(int p)
        {
            if (p < 0) return "不切换";
            if (p > 3) return "板载配置4";
            return "板载配置" + (p + 1);
        }

        private static int ProfileIndex(object v)
        {
            string s = v as string;
            if (string.IsNullOrEmpty(s)) return -1;
            if (s == "不切换") return -1;
            char last = s[s.Length - 1];
            if (last >= '1' && last <= '4') return last - '1';
            return -1;
        }

        // 统一的档位菜单（不切换 / 板载1-4），勾选当前项
        private static ContextMenuStrip ProfileMenu(int cur, Action<int> onPick)
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Renderer = new MenuTheme();
            m.ShowImageMargin = true;
            m.Font = new Font("Microsoft YaHei UI", 9f);
            m.Padding = new Padding(0, UiScale.S(4), 0, UiScale.S(4));
            for (int p = -1; p < 4; p++)
            {
                int pp = p;
                ToolStripMenuItem it = new ToolStripMenuItem(p < 0 ? "不切换" : "板载配置" + (p + 1));
                it.Checked = (cur == p);
                it.Padding = new Padding(UiScale.S(4), UiScale.S(3), UiScale.S(18), UiScale.S(3));
                it.Click += delegate { if (onPick != null) onPick(pp); };
                m.Items.Add(it);
            }
            m.MinimumSize = new Size(UiScale.S(150), 0);
            return m;
        }

        // 点一下「板载」格子，弹出档位选择
        private void ShowProfileMenu(int rowIndex)
        {
            DataGridViewRow row = _grid.Rows[rowIndex];
            int cur = ProfileIndex(row.Cells[2].Value);
            ContextMenuStrip m = ProfileMenu(cur, delegate(int p)
            {
                row.Cells[2].Value = ProfileText(p);
                _grid.InvalidateRow(rowIndex);
            });
            Rectangle cell = _grid.GetCellDisplayRectangle(2, rowIndex, false);
            m.Show(_grid, new Point(cell.Left, cell.Bottom));
        }

        public Settings Result
        {
            get
            {
                Settings s = new Settings();
                s.DefaultProfile = _defaultProfile;
                s.PauseOnManual = _chkPause.Checked;
                s.SideLight = _chkSideLight.Checked;
                s.SideColors = _sideColors;
                s.SideBrightness = _sideBrightness;
                for (int i = 0; i < _current.Count; i++)
                {
                    if (string.IsNullOrEmpty(_current[i].Exe)) continue;
                    s.Apps.Add(_current[i]);
                }
                return s;
            }
        }

        public bool WantAutoStart
        {
            get { return _chkAutoStart.Checked; }
        }

        private void Collect()
        {
            _current.Clear();
            for (int i = 0; i < _grid.Rows.Count; i++)
            {
                DataGridViewRow row = _grid.Rows[i];
                if (row.IsNewRow) continue;
                object nameVal = row.Cells[0].Value;
                object exeVal = row.Cells[1].Value;
                object profVal = row.Cells[2].Value;
                string exe = Settings.NormalizeExe(exeVal == null ? "" : exeVal.ToString());
                if (exe.Length == 0) continue;
                AppEntry e = new AppEntry();
                e.Exe = exe;
                e.Name = nameVal == null ? "" : nameVal.ToString().Trim();
                e.Profile = ProfileIndex(profVal);
                _current.Add(e);
            }
        }

        private void DeleteSelected()
        {
            List<DataGridViewRow> rows = new List<DataGridViewRow>();
            foreach (DataGridViewRow r in _grid.SelectedRows) rows.Add(r);
            for (int i = 0; i < rows.Count; i++)
            {
                if (!rows[i].IsNewRow) _grid.Rows.Remove(rows[i]);
            }
        }

        private HashSet<string> ExistingExes()
        {
            HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _grid.Rows.Count; i++)
            {
                DataGridViewRow row = _grid.Rows[i];
                if (row.IsNewRow) continue;
                object v = row.Cells[1].Value;
                if (v != null) set.Add(Settings.NormalizeExe(v.ToString()));
            }
            return set;
        }

        private void AppendEntries(List<AppEntry> list, string source, HashSet<string> seenNames)
        {
            int added = 0;
            HashSet<string> existing = ExistingExes();
            int defProfile = -1;   // 扫出来的一律先设成"不切换"，由用户自己选档
            for (int i = 0; i < list.Count; i++)
            {
                AppEntry e = list[i];
                if (existing.Contains(e.Exe)) continue;
                int idx = _grid.Rows.Add();
                _grid.Rows[idx].Cells[0].Value = e.Name;
                _grid.Rows[idx].Cells[1].Value = e.Exe;
                _grid.Rows[idx].Cells[2].Value = ProfileText(defProfile);
                existing.Add(e.Exe);
                added++;
            }
            MessageBox.Show(this, source + "：新增 " + added + " 个条目。", "扫描完成",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void AddScanned(List<AppEntry> list, string source)
        {
            if (list.Count == 0)
            {
                MessageBox.Show(this, "没扫描到" + source + "游戏。", "扫描完成",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            AppendEntries(list, source, null);
        }

        private sealed class ProcItem
        {
            public string Exe = "";
            public string Title = "";
            public override string ToString()
            {
                if (string.IsNullOrEmpty(Title)) return Exe;
                return Title + "    (" + Exe + ")";
            }
        }

        private void PickRunning()
        {
            List<ProcItem> all = new List<ProcItem>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero) continue;
                    if (string.Equals(p.ProcessName, Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase)) continue;
                    string exe = Settings.NormalizeExe(p.ProcessName);
                    if (exe.Length == 0 || !seen.Add(exe)) continue;
                    string title = p.MainWindowTitle;
                    if (title == null) title = "";
                    if (title.Length > 70) title = title.Substring(0, 70);
                    ProcItem it = new ProcItem();
                    it.Exe = exe;
                    it.Title = title;
                    all.Add(it);
                }
                catch { }
            }
            if (all.Count == 0)
            {
                MessageBox.Show(this, "当前没有带窗口的进程。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            all.Sort(delegate (ProcItem a, ProcItem b) { return string.Compare(a.Exe, b.Exe, StringComparison.OrdinalIgnoreCase); });

            HashSet<string> existing = ExistingExes();
            List<ProcItem> result = new List<ProcItem>();

            using (Form f = new Form())
            {
                f.Text = "从运行中的程序里挑";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.MinimizeBox = false;
                f.MaximizeBox = false;
                f.ClientSize = new Size(460, 430);
                f.Font = new Font("Microsoft YaHei UI", 9f);

                Label tip = new Label();
                tip.Text = "只加你选中的（Ctrl / Shift 多选，双击直接加）：";
                tip.Location = new Point(12, 10);
                tip.Size = new Size(436, 20);

                TextBox filter = new TextBox();
                filter.Location = new Point(12, 34);
                filter.Size = new Size(436, 24);
                filter.ForeColor = Color.Gray;
                filter.Text = "筛选：输入游戏或应用名 / 进程名…";

                ListBox lb = new ListBox();
                lb.Location = new Point(12, 64);
                lb.Size = new Size(436, 310);
                lb.IntegralHeight = false;
                lb.SelectionMode = SelectionMode.MultiExtended;

                for (int i = 0; i < all.Count; i++) lb.Items.Add(all[i]);

                Button ok = new Button();
                ok.Text = "添加选中";
                ok.Location = new Point(268, 384);
                ok.Size = new Size(90, 30);
                ok.DialogResult = DialogResult.OK;

                Button cancel = new Button();
                cancel.Text = "取消";
                cancel.Location = new Point(364, 384);
                cancel.Size = new Size(84, 30);
                cancel.DialogResult = DialogResult.Cancel;

                // 筛选框：有输入就按内容过滤，取消焦点时恢复提示文字
                bool placeholder = true;
                filter.GotFocus += delegate
                {
                    if (placeholder) { placeholder = false; filter.Text = ""; filter.ForeColor = Color.Black; }
                };
                filter.LostFocus += delegate
                {
                    if (filter.Text.Length == 0) { placeholder = true; filter.Text = "筛选：输入游戏或应用名 / 进程名…"; filter.ForeColor = Color.Gray; }
                };
                filter.TextChanged += delegate
                {
                    if (placeholder) return;
                    string q = filter.Text.Trim();
                    lb.BeginUpdate();
                    lb.Items.Clear();
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (q.Length == 0
                            || all[i].Exe.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                            || all[i].Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                            lb.Items.Add(all[i]);
                    }
                    lb.EndUpdate();
                };

                lb.DoubleClick += delegate
                {
                    if (lb.SelectedItem == null) return;
                    result.Add((ProcItem)lb.SelectedItem);
                    f.DialogResult = DialogResult.OK;
                    f.Close();
                };

                f.Controls.Add(tip);
                f.Controls.Add(filter);
                f.Controls.Add(lb);
                f.Controls.Add(ok);
                f.Controls.Add(cancel);
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                UiScale.Apply(f);
                f.ClientSize = new Size(UiScale.S(460), UiScale.S(430));

                if (f.ShowDialog(this) != DialogResult.OK) return;
                for (int i = 0; i < lb.SelectedItems.Count; i++) result.Add((ProcItem)lb.SelectedItems[i]);
            }

            if (result.Count == 0) return;

            int prof = -1;   // 新加进来的先"不切换"，由用户自己选
            int added = 0;
            for (int i = 0; i < result.Count; i++)
            {
                if (existing.Contains(result[i].Exe)) continue;
                int idx = _grid.Rows.Add();
                _grid.Rows[idx].Cells[0].Value = result[i].Title.Length > 0 ? result[i].Title : result[i].Exe;
                _grid.Rows[idx].Cells[1].Value = result[i].Exe;
                _grid.Rows[idx].Cells[2].Value = ProfileText(prof);
                existing.Add(result[i].Exe);
                added++;
            }
            if (added == 0)
                MessageBox.Show(this, "选中的程序都已在列表里了。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void AddByBrowse()
        {
            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Filter = "程序 (*.exe)|*.exe";
            dlg.Multiselect = true;
            dlg.Title = "选择游戏或应用";
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            List<AppEntry> list = new List<AppEntry>();
            for (int i = 0; i < dlg.FileNames.Length; i++)
            {
                AppEntry e = new AppEntry();
                e.Exe = Settings.NormalizeExe(Path.GetFileName(dlg.FileNames[i]));
                e.Name = Path.GetFileNameWithoutExtension(dlg.FileNames[i]);
                list.Add(e);
            }
            AppendEntries(list, "手动选择", null);
        }
    }

}
