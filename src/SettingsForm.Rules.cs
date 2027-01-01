using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Neon75ExtremeTool
{
    internal sealed partial class SettingsForm
    {
        // ======================= 切换规则页 =======================
        // 上：一句话说明；再上：列表操作条；中：规则表格；下：全局设置（默认档 / 侧灯 / 开机自启）。
        // 保存和“打开配置文件”属于整个窗口，放在外壳的底栏，不在这页里。
        private void BuildRulesPage(Panel page)
        {
            page.Padding = new Padding(16, 12, 16, 0);

            // 这段说明原来挂在顶栏的状态文字尾巴上，和“连上没有”挤在同一行。
            // 顶栏只留连接情况，用法说明搬到这里，跟着内容一起左右滑。
            Label hint = new Label();
            hint.Text = "给每一个游戏或应用选一个板载配置，切到它时自动切换。表格改完点“保存”一起提交；下面那几项改完立刻生效。";
            hint.Dock = DockStyle.Top;
            hint.Height = 32;
            hint.ForeColor = Theme.TextSub;
            hint.TextAlign = ContentAlignment.MiddleLeft;
            hint.AutoEllipsis = true;

            Panel tools = new Panel();
            tools.Dock = DockStyle.Top;
            tools.Height = 44;
            tools.BackColor = Theme.Bg;

            Panel cfg = new Panel();
            cfg.Dock = DockStyle.Bottom;
            cfg.Height = 104;
            cfg.BackColor = Theme.Bg;
            cfg.Paint += delegate(object s, PaintEventArgs pe)
            {
                // 表格是白底、这里是灰底，交界处拉一条淡线，别让两块糊在一起
                using (Pen p = new Pen(Theme.Border)) pe.Graphics.DrawLine(p, 0, 0, cfg.Width, 0);
            };

            ConfigureGrid();
            BuildColumns();

            // ---- 列表操作条 ----
            FlatButton btnRun = new FlatButton();
            btnRun.Text = "从运行中的程序选…";
            btnRun.Location = new Point(0, 6);
            btnRun.Size = new Size(156, 32);
            btnRun.Click += delegate { PickRunning(); };

            FlatButton btnBrowse = new FlatButton();
            btnBrowse.Text = "选择 exe 文件…";
            btnBrowse.Location = new Point(164, 6);
            btnBrowse.Size = new Size(140, 32);
            btnBrowse.Click += delegate { AddByBrowse(); };

            FlatButton btnSteam = new FlatButton();
            btnSteam.Text = "扫描 Steam";
            btnSteam.Location = new Point(312, 6);
            btnSteam.Size = new Size(100, 32);
            btnSteam.Click += delegate { AddScanned(GameScanner.ScanSteam(), "Steam"); };

            FlatButton btnEpic = new FlatButton();
            btnEpic.Text = "扫描 Epic";
            btnEpic.Location = new Point(420, 6);
            btnEpic.Size = new Size(88, 32);
            btnEpic.Click += delegate { AddScanned(GameScanner.ScanEpic(), "Epic"); };

            FlatButton btnWeGame = new FlatButton();
            btnWeGame.Text = "扫描 WeGame";
            btnWeGame.Location = new Point(516, 6);
            btnWeGame.Size = new Size(112, 32);
            btnWeGame.Click += delegate { AddScanned(GameScanner.ScanWeGame(), "WeGame"); };

            // 删除放在最右端：它只作用于表格里的那一行，和左边的“加进来”分开
            FlatButton btnDel = new FlatButton();
            btnDel.Text = "删除选中行";
            btnDel.DangerStyle = true;
            btnDel.Location = new Point(0, 6);
            btnDel.Size = new Size(104, 32);
            btnDel.Click += delegate { DeleteSelected(); };

            tools.Controls.Add(btnRun);
            tools.Controls.Add(btnBrowse);
            tools.Controls.Add(btnSteam);
            tools.Controls.Add(btnEpic);
            tools.Controls.Add(btnWeGame);
            tools.Controls.Add(btnDel);

            EventHandler placeDel = delegate
            {
                if (tools.ClientSize.Width <= 0) return;
                btnDel.Left = tools.ClientSize.Width - btnDel.Width;
            };
            tools.Resize += placeDel;

            // ---- 页内全局设置 ----
            Label defLabel = new Label();
            defLabel.Text = "没匹配到游戏或应用时：";
            defLabel.AutoSize = true;
            defLabel.ForeColor = Theme.Text;
            defLabel.Location = new Point(0, 21);

            _defaultBox = new ChoiceBox();
            // 按标签实际宽度摆放，避免文案变长后压到下拉框
            int defLabelW = (int)(TextRenderer.MeasureText(defLabel.Text, Font).Width / UiScale.F);
            _defaultBox.Location = new Point(defLabelW + 8, 16);
            _defaultBox.Size = new Size(180, 32);
            _defaultProfile = _settings.DefaultProfile;
            _defaultBox.SetValue(ProfileText(_defaultProfile));
            _defaultBox.Menu = ProfileMenu(_defaultProfile, delegate(int p)
            {
                _defaultProfile = p;
                _defaultBox.SetValue(ProfileText(p));
                FireLive(false);
            });

            _chkSideLight = new ToggleSwitch();
            _chkSideLight.Text = "切换档位时，用侧灯颜色显示当前板载";
            _chkSideLight.Location = new Point(0, 62);
            _chkSideLight.SetCheckedSilently(_settings.SideLight);
            _chkSideLight.CheckedChanged += delegate { FireLive(false); };

            // 这一排本来全是文字，塞个按钮会显得又重又难对齐：颜色入口做成文字链接
            Label lnkColor = new Label();
            lnkColor.Text = "自定义颜色";
            lnkColor.AutoSize = true;
            lnkColor.ForeColor = Theme.Accent;
            lnkColor.BackColor = Theme.Bg;
            lnkColor.Font = new Font(Font, FontStyle.Underline);
            lnkColor.Cursor = Cursors.Hand;
            lnkColor.Location = new Point(0, 65);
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
                    FireLive(false);
                }
            };

            _chkAutoStart = new ToggleSwitch();
            _chkAutoStart.Text = "开机时自动启动";
            _chkAutoStart.Location = new Point(0, 62);
            _chkAutoStart.SetCheckedSilently(_autoStartInit);
            _chkAutoStart.CheckedChanged += delegate { FireLive(false); };

            cfg.Controls.Add(defLabel);
            cfg.Controls.Add(_defaultBox);
            cfg.Controls.Add(_chkSideLight);
            cfg.Controls.Add(lnkColor);
            cfg.Controls.Add(_chkAutoStart);

            cfg.Resize += delegate
            {
                if (cfg.ClientSize.Width <= 0) return;
                // 颜色链接紧跟在开关文字后面
                lnkColor.Left = _chkSideLight.Left + _chkSideLight.Width + UiScale.S(8);
                // 开机自启靠右
                _chkAutoStart.Left = cfg.ClientSize.Width - _chkAutoStart.Width;
            };

            // 「保存」贴着表格：它提交的就是这张表，放在窗口底栏会让人以为它管所有设置
            Panel saveBar = new Panel();
            saveBar.Dock = DockStyle.Bottom;
            saveBar.Height = 44;
            saveBar.BackColor = Theme.Bg;
            saveBar.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (Pen p = new Pen(Theme.Border)) pe.Graphics.DrawLine(p, 0, 0, saveBar.Width, 0);
            };

            _btnOk = new FlatButton();
            _btnOk.Text = "保存表格";
            _btnOk.Primary = true;
            _btnOk.Size = new Size(96, 32);
            _btnOk.Location = new Point(0, 6);
            _btnOk.Click += delegate { Collect(); };
            saveBar.Controls.Add(_btnOk);
            saveBar.Resize += delegate
            {
                if (saveBar.ClientSize.Width > 0) _btnOk.Left = saveBar.ClientSize.Width - _btnOk.Width;
            };

            page.Controls.Add(_grid);
            page.Controls.Add(saveBar);
            page.Controls.Add(cfg);
            page.Controls.Add(tools);
            page.Controls.Add(hint);

            WireGridEvents();
        }

        // 表格跟已保存的内容比一遍：名字、进程名、板载编号任一项不同就算改过。
        // 用它来判断“关窗时要不要问一句保存”，比在编辑事件里挂一个脏标志稳——
        // 删行、改档位、粘名字都盖不到。
        private bool GridDirty()
        {
            if (_grid == null || _grid.IsDisposed) return false;
            List<string> now = new List<string>();
            for (int i = 0; i < _grid.Rows.Count; i++)
            {
                DataGridViewRow row = _grid.Rows[i];
                if (row.IsNewRow) continue;
                string name = row.Cells[0].Value == null ? "" : row.Cells[0].Value.ToString().Trim();
                string exe = Settings.NormalizeExe(row.Cells[1].Value == null ? "" : row.Cells[1].Value.ToString());
                if (exe.Length == 0 && name.Length == 0) continue;
                now.Add(exe + "|" + name + "|" + ProfileIndex(row.Cells[2].Value));
            }

            List<string> saved = new List<string>();
            for (int i = 0; i < _current.Count; i++)
                saved.Add(_current[i].Exe + "|" + _current[i].Name + "|" + _current[i].Profile);

            if (now.Count != saved.Count) return true;
            for (int i = 0; i < now.Count; i++)
                if (now[i] != saved[i]) return true;
            return false;
        }

        // 表格的整体外观（配色、行高、表头样式、编辑方式），一次性配好
        private void ConfigureGrid()
        {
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
        }

        // 表格的三列：游戏或应用 / 进程名 / 板载（板载列只读，点开才改）
        private void BuildColumns()
        {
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
        }

        // 板载列的两件小事：按档位染色（跟侧灯自定义色走）+ 右侧画个小三角提示可点
        private void WireGridEvents()
        {
            _grid.DataError += delegate { };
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
        }

        // 控件的实测宽度是物理像素，而 Location 之后还会被 UiScale 再乘一次，所以先除回去
        private static int PrefW(Control c)
        {
            ToggleSwitch t = c as ToggleSwitch;
            if (t != null) return (int)Math.Round(t.Width / UiScale.F);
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

        private void Collect()
        {
            string msg;
            if (!Validate(out msg))
            {
                MessageBox.Show(this, msg, "还不能保存", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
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
            _collecting = true;
            DialogResult = DialogResult.OK;
        }

        // 保存前校验。两条都是"界面看不出来、存下去却会失效"的情况：
        //   1 同一进程名出现多行 —— 配置读回来时按第一行匹配，后面那行等于白写；
        //   2 填了名字却没填进程名 —— 会被静默跳过，用户以为加进去了。
        private bool Validate(out string msg)
        {
            msg = "";
            Color warn = Color.FromArgb(255, 236, 234);
            Dictionary<string, int> firstRow = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            List<string> dup = new List<string>();
            List<int> noExe = new List<int>();

            for (int i = 0; i < _grid.Rows.Count; i++)
            {
                DataGridViewRow row = _grid.Rows[i];
                if (row.IsNewRow) continue;
                for (int c = 0; c < 3; c++) row.Cells[c].Style.BackColor = Color.Empty;
                string name = row.Cells[0].Value == null ? "" : row.Cells[0].Value.ToString().Trim();
                string exe = Settings.NormalizeExe(row.Cells[1].Value == null ? "" : row.Cells[1].Value.ToString());
                if (exe.Length == 0)
                {
                    if (name.Length > 0)
                    {
                        noExe.Add(i + 1);
                        row.Cells[1].Style.BackColor = warn;
                    }
                    continue;
                }
                if (firstRow.ContainsKey(exe))
                {
                    dup.Add(exe + "（第 " + (i + 1) + " 行，第一次出现在第 " + (firstRow[exe] + 1) + " 行）");
                    row.Cells[1].Style.BackColor = warn;
                }
                else
                {
                    firstRow.Add(exe, i);
                }
            }

            if (dup.Count == 0 && noExe.Count == 0) return true;

            StringBuilder sb = new StringBuilder();
            if (dup.Count > 0)
            {
                sb.AppendLine("下面这些进程名重复了，重复的那几行不会生效（读配置时只认第一行）：");
                for (int i = 0; i < dup.Count; i++) sb.AppendLine("  · " + dup[i]);
                sb.AppendLine();
            }
            if (noExe.Count > 0)
            {
                sb.AppendLine("下面这些行填了名字但没有进程名，会被跳过：");
                sb.Append("  · 第 " + string.Join("、", noExe.ConvertAll(delegate(int v) { return v.ToString(); }).ToArray()) + " 行");
            }
            msg = sb.ToString().TrimEnd();
            return false;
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

        private void AppendEntries(List<AppEntry> list, string source)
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
            AppendEntries(list, source);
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
                finally { p.Dispose(); }
            }
            if (all.Count == 0)
            {
                MessageBox.Show(this, "当前没有带窗口的进程。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            all.Sort(delegate(ProcItem a, ProcItem b) { return string.Compare(a.Exe, b.Exe, StringComparison.OrdinalIgnoreCase); });

            HashSet<string> existing = ExistingExes();
            List<ProcItem> result = new List<ProcItem>();

            ShowPickDialog(all, result);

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

        // 从运行中的程序里挑一个或多个：带筛选框，双击直接加
        private void ShowPickDialog(List<ProcItem> all, List<ProcItem> result)
        {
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
            AppendEntries(list, "手动选择");
        }
    }
}
