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
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Neon75ExtremeTool
{    // ============================ 设置窗口 ============================
    // 外壳只管四件事：顶栏状态、顶部两个选项、左右并排的两页、底部保存/取消。
    // 两个页面各自在 SettingsForm.Rules.cs / SettingsForm.Music.cs 里搭，
    // 装进 SlideHost 排成一条横向长条，切页时整条平移——所以两页同时存在，
    // 来回切不重建控件，表格选中行和正在改的输入都不会丢。
    internal sealed partial class SettingsForm : Form
    {
        private readonly Settings _settings;
        private readonly Func<LinkStatus> _status;
        private readonly Action<Color, int> _previewSide;
        private readonly CoverService _cover;
        // 当前实际停在哪个板载（侧灯预览要知道用第几号颜色）
        private readonly Func<int> _currentProfile;

        private HeadBar _head;

        // 只有自测参数会用到：--music 让窗口直接落在音乐页，方便单独截图核对
        internal static int StartIndex = 0;
        private System.Windows.Forms.Timer _headTimer;

        // 即时生效通道：音乐页 / 侧灯 / 默认档 / 开机自启这些“点一下就该有反应”的项，
        // 改完直接从这里出去落盘并下发，不走“保存”。参数 true 表示动到了封面跟色，
        // 需要把采集服务重启一次（那一步要 join 线程，约 100ms，能省就省）。
        internal Action<bool> Live;

        private void FireLive(bool touchCover)
        {
            if (Live != null) Live(touchCover);
        }

        // 把“即时生效那些项”的当前控件值写进配置对象。
        // Result 和即时下发都用它，免得两处各读一遍控件、迟早对不上。
        internal void ApplyLiveTo(Settings s)
        {
            if (s == null) return;
            s.DefaultProfile = _defaultProfile;
            s.SideLight = _chkSideLight != null && _chkSideLight.Checked;
            s.SideColors = _sideColors;
            s.SideBrightness = _sideBrightness;

            s.CoverEnabled = _chkCover != null && _chkCover.Checked;
            s.CoverRhythm = _chkRhythm != null && _chkRhythm.Checked;
            s.CoverLum = _lumPicker != null ? _lumPicker.SelectedIndex : _coverLum;
            s.RhythmBalance = _balancePicker != null ? _balancePicker.SelectedIndex : _rhythmBalance;
            s.CoverDevice = string.IsNullOrEmpty(_coverDevice) ? "auto" : _coverDevice;
        }

        // 底栏只剩「关闭」，页切换不需要再改按钮文案；
        // “表格没保存就关窗”这件事交给 OnFormClosing 弹三选。
        private bool _collecting;   // Collect 里置位：这时的关闭是“保存成功后的关闭”，别再弹提示

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_collecting && GridDirty())
            {
                DialogResult r = MessageBox.Show(this,
                    "表格里的改动还没保存。\n\n"
                    + "是：保存后关闭\n否：不保存，直接关闭（改动丢弃）\n取消：回到窗口继续编辑",
                    "表格还没保存", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button1);
                if (r == DialogResult.Yes)
                {
                    Collect();
                    // Collect 校验不过时会弹窗并停在原地，这里要把关闭拦下来
                    if (DialogResult != DialogResult.OK) e.Cancel = true;
                }
                else if (r == DialogResult.Cancel)
                {
                    e.Cancel = true;
                }
            }
            base.OnFormClosing(e);
        }

        private BigTabs _tab;
        private SlideHost _host;
        private Panel _pageRules;
        private Panel _pageMusic;

        // ---- 切换规则页 ----
        private DataGridView _grid;
        private ChoiceBox _defaultBox;
        private int _defaultProfile = -1;
        private readonly List<AppEntry> _current;
        private readonly bool _autoStartInit;
        private ToggleSwitch _chkAutoStart;
        private ToggleSwitch _chkSideLight;
        private Color[] _sideColors;
        private int _sideBrightness;

        // ---- 音乐播放页 ----
        private ToggleSwitch _chkCover;
        private ToggleSwitch _chkRhythm;
        private Segmented _lumPicker;
        private Segmented _balancePicker;
        private ChoiceBox _deviceBox;
        private ShotView _shot;
        private bool _coverEnabled;
        private bool _coverRhythm;
        private int _coverLum = 4;
        private int _rhythmBalance = 1;
        private string _coverDevice = "auto";
        private System.Windows.Forms.Timer _shotTimer;
        // 仅自测参数触发的定时器：窗口提前关掉时兜底停掉，别让 Tick 拴住窗体
        private readonly List<System.Windows.Forms.Timer> _selfTestTimers = new List<System.Windows.Forms.Timer>();
        // 预览读柱值用的缓冲：30Hz 重绘时不每拍都 new 一个数组
        private readonly byte[] _barsBuf = new byte[15];

        private FlatButton _btnOk;
        private FlatButton _btnCancel;

        public SettingsForm(Settings settings, Func<LinkStatus> status, bool autoStart)
            : this(settings, status, autoStart, null, null, null)
        {
        }

        public SettingsForm(Settings settings, Func<LinkStatus> status, bool autoStart,
                            Action<Color, int> previewSide, CoverService cover, Func<int> currentProfile)
        {
            _settings = settings;
            _status = status;
            _previewSide = previewSide;
            _cover = cover;
            _currentProfile = currentProfile;
            _autoStartInit = autoStart;

            _sideBrightness = settings.SideBrightness;
            _sideColors = new Color[4];
            for (int i = 0; i < 4; i++) _sideColors[i] = settings.SideColors[i];

            _coverEnabled = settings.CoverEnabled;
            _coverRhythm = settings.CoverRhythm;
            _coverLum = settings.CoverLum;
            _rhythmBalance = settings.RhythmBalance;
            _coverDevice = string.IsNullOrEmpty(settings.CoverDevice) ? "auto" : settings.CoverDevice;

            _current = new List<AppEntry>();
            for (int i = 0; i < settings.Apps.Count; i++)
            {
                AppEntry e = new AppEntry();
                e.Name = settings.Apps[i].Name;
                e.Exe = settings.Apps[i].Exe;
                e.Profile = settings.Apps[i].Profile;
                _current.Add(e);
            }

            SetupWindow();
            BuildShell(autoStart);
            StartHeadTimer();

            // 音乐页的实时预览：封面 / 屏幕色 / 灯色 / 15 段柱值，60ms 从正在跑的服务取一次（够跟得上律动）
            if (_cover != null)
            {
                _shotTimer = new System.Windows.Forms.Timer();
                _shotTimer.Interval = 33;   // ~30Hz，跟得上律动的段值刷新
                _shotTimer.Tick += delegate { RefreshShot(); };
                _shotTimer.Start();
            }
        }

        private void SetupWindow()
        {
            Text = "霓虹超竞版 键盘工具 · 设置";
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg;
            ClientSize = new Size(860, 640);
            // 最小高度不能低于初始高度：音乐页的内容刚好排满 640，
            // 再矮下去预览块会顶到设备下拉上。
            MinimumSize = new Size(860, 640);
            Font = new Font("Microsoft YaHei UI", 9f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { Icon = SystemIcons.Application; }
        }

        private HeadBar BuildHead()
        {
            HeadBar head = new HeadBar();
            head.Location = new Point(0, 0);
            head.Size = new Size(860, 48);
            _head = head;
            LinkStatus st0 = _status != null ? _status() : null;
            head.SetStatus(st0 != null ? st0.Text : "", st0 == null || st0.Ok);
            return head;
        }

        // 顶部选项 + 滑动宿主 + 底栏
        private void BuildShell(bool autoStart)
        {
            // 顶栏和选项条合成一个「Top 容器」，里面两条手工 SetBounds。
            // 这样窗口只剩 Top / Bottom / Fill 三层 Dock，不用再靠 Controls.Add 的先后
            // 去推断谁先占位——两个 Dock=Top 抢位置时，差一步就是整片布局错位。
            Panel topArea = new Panel();
            topArea.Dock = DockStyle.Top;
            topArea.Height = 104;                // 48 顶栏 + 56 大标签条
            topArea.BackColor = Theme.Bg;

            HeadBar head = BuildHead();
            topArea.Controls.Add(head);

            Panel tabBar = new Panel();
            tabBar.Location = new Point(0, 48);
            tabBar.Size = new Size(860, 56);
            tabBar.BackColor = Theme.Bg;

            // 两个等宽大按钮铺满整条，而不是挤在左侧的一小条胶囊
            _tab = new BigTabs();
            _tab.Items = new string[] { "自动切换板载", "增强音乐律动" };
            _tab.Dock = DockStyle.Fill;
            _tab.SelectionChanged += delegate
            {
                if (_host != null) _host.GoTo(_tab.SelectedIndex, true);
            };
            tabBar.Controls.Add(_tab);
            topArea.Controls.Add(tabBar);

            EventHandler placeTop = delegate
            {
                if (topArea.ClientSize.Width <= 0) return;
                head.SetBounds(0, 0, topArea.ClientSize.Width, UiScale.S(48));
                tabBar.SetBounds(0, head.Height, topArea.ClientSize.Width, UiScale.S(56));
            };
            topArea.Resize += placeTop;

            _host = new SlideHost();
            _host.Dock = DockStyle.Fill;

            _pageRules = new Panel();
            _pageRules.BackColor = Theme.Bg;
            BuildRulesPage(_pageRules);

            _pageMusic = new Panel();
            _pageMusic.BackColor = Theme.Bg;
            BuildMusicPage(_pageMusic);

            _host.AddPage(_pageRules);
            _host.AddPage(_pageMusic);

            // ---- 底栏：窗口级操作（不属于任何一页） ----
            Panel bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 60;
            bottom.BackColor = Theme.Card;
            bottom.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (Pen p = new Pen(Theme.Border)) pe.Graphics.DrawLine(p, 0, 0, bottom.Width, 0);
            };

            FlatButton btnCfg = new FlatButton();
            btnCfg.Text = "打开配置文件";
            btnCfg.Location = new Point(20, 14);
            btnCfg.Size = new Size(120, 32);
            btnCfg.Click += delegate
            {
                try { Process.Start("notepad.exe", Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini")); } catch { }
            };

            FlatButton btnDir = new FlatButton();
            btnDir.Text = "打开文件夹";
            btnDir.Location = new Point(148, 14);
            btnDir.Size = new Size(104, 32);
            btnDir.Click += delegate
            {
                try { Process.Start("explorer.exe", AppDomain.CurrentDomain.BaseDirectory); } catch { }
            };

            // 「保存」不在这儿：它只提交规则表，所以长在规则页的表格下面。
            // 底栏只留“关窗”和两个脱开窗口的入口。
            _btnCancel = new FlatButton();
            _btnCancel.Text = "关闭";
            _btnCancel.Size = new Size(88, 34);
            _btnCancel.Location = new Point(0, 13);
            _btnCancel.DialogResult = DialogResult.Cancel;

            bottom.Controls.Add(btnCfg);
            bottom.Controls.Add(btnDir);
            bottom.Controls.Add(_btnCancel);

            EventHandler placeRight = delegate
            {
                if (bottom.ClientSize.Width <= 0) return;
                _btnCancel.Left = bottom.ClientSize.Width - UiScale.S(20) - _btnCancel.Width;
            };
            bottom.Resize += placeRight;

            // Dock 顺序：Fill 先加、靠边的后加，靠边的才会先占位
            Controls.Add(_host);
            Controls.Add(bottom);
            Controls.Add(topArea);

            // 保存按钮长在规则页、外壳阶段还没建好；回车不绑它，点按钮即可。
            CancelButton = _btnCancel;

            // 高分屏下把整体几何放大（字体本来就按 DPI 渲染，这里只放大框）
            UiScale.Apply(this);
            ClientSize = new Size(UiScale.S(860), UiScale.S(640));
            MinimumSize = new Size(UiScale.S(860), UiScale.S(640));

            placeRight(null, EventArgs.Empty);
            // Apply 会把页的位置/尺寸也乘一遍，这里按真实客户区重新对齐
            _tab.Select(StartIndex, false);
            _host.GoTo(StartIndex, false);

            if (AnimTest) StartAnimTest();

            // 自测：1.2 秒后替用户"点一下"封面跟色开关，验证即时生效那条链路
            // （写内存 → 落盘 → 重启采集服务）有没有真的跑通。正常启动不生效。
            if (LiveTest)
            {
                System.Windows.Forms.Timer lt = new System.Windows.Forms.Timer();
                _selfTestTimers.Add(lt);
                lt.Interval = 1200;
                lt.Tick += delegate
                {
                    lt.Stop();
                    lt.Dispose();
                    if (_chkCover != null) _chkCover.Checked = !_chkCover.Checked;
                };
                lt.Start();
            }

            // 自测：按顺序替用户拨一遍音乐页的开关，验证每个开关都真的把帧发出去了
            // （关律动 → 亮度 1 → 开律动 → 亮度 4 → 关封面 → 开封面 → 退出）。
            if (MusicTest)
            {
                System.Windows.Forms.Timer mt = new System.Windows.Forms.Timer();
                _selfTestTimers.Add(mt);
                mt.Interval = 1600;
                int step = 0;
                mt.Tick += delegate
                {
                    step++;
                    switch (step)
                    {
                        case 1: Console.WriteLine("[自测] 关律动"); if (_chkRhythm != null) _chkRhythm.Checked = false; break;
                        case 2: Console.WriteLine("[自测] 亮度→1"); if (_lumPicker != null) _lumPicker.Select(1, false); break;
                        case 3: Console.WriteLine("[自测] 开律动"); if (_chkRhythm != null) _chkRhythm.Checked = true; break;
                        case 4: Console.WriteLine("[自测] 亮度→4"); if (_lumPicker != null) _lumPicker.Select(4, false); break;
                        case 5: Console.WriteLine("[自测] 关封面"); if (_chkCover != null) _chkCover.Checked = false; break;
                        case 6: Console.WriteLine("[自测] 开封面"); if (_chkCover != null) _chkCover.Checked = true; break;
                        case 7: Console.WriteLine("[自测] 两个开关都关，看主灯有没有还回原样");
                                if (_chkRhythm != null) _chkRhythm.Checked = false;
                                if (_chkCover != null) _chkCover.Checked = false; break;
                        default:
                            mt.Stop(); mt.Dispose();
                            Console.WriteLine("[自测] 序列结束，关闭窗口");
                            Close();
                            break;
                    }
                };
                mt.Start();
            }

            // 自测：1.5 秒后改一格表格再关窗，验证 OnFormClosing 的三选提示真的会弹
            if (CloseTest)
            {
                System.Windows.Forms.Timer ct = new System.Windows.Forms.Timer();
                _selfTestTimers.Add(ct);
                ct.Interval = 1500;
                ct.Tick += delegate
                {
                    ct.Stop();
                    ct.Dispose();
                    try { if (_grid != null && _grid.Rows.Count > 0) _grid.Rows[0].Cells[0].Value = (_grid.Rows[0].Cells[0].Value ?? "") + "改"; } catch (Exception ex) { Console.WriteLine("[自测] 改表格失败：" + ex.Message); }
                    Console.WriteLine("[自测] 已改一格表格，现在关窗，等着看三选提示");
                    Close();
                };
                ct.Start();
            }
        }

        // ---- 自测：来回切页，量滑动实际跑到多少帧 ----
        // 只有 --anim-test 会进来；正常运行时这里是空的，不会多花一分钱
        internal static bool AnimTest = false;
        // 对照实验用：滑动前把表格藏起来，看空档是不是它造成的
        internal static bool AnimTestNoGrid = false;
        // 每 250ms 就切一次，故意让后一次动画打断前一次，测中途改道跟不跟手
        internal static bool AnimTestFast = false;
        // 自测：一进窗口就替你点一次封面开关，验证即时生效链路
        internal static bool LiveTest = false;
    internal static bool CloseTest = false;
    // 自测：按顺序拨一遍音乐页开关（律动/亮度/封面），用来确认每个开关都真的下发
    internal static bool MusicTest = false;

        private void StartAnimTest()
        {
            if (AnimTestNoGrid && _grid != null) _grid.Visible = false;
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            _selfTestTimers.Add(t);
            t.Interval = AnimTestFast ? 250 : 1200;
            int n = 0;
            t.Tick += delegate
            {
                n++;
                int idx = n % 2;
                _tab.Select(idx, true);
                _host.GoTo(idx, true);
                if (n >= 10)
                {
                    t.Stop();
                    t.Dispose();
                }
            };
            t.Start();
        }

        private void StartHeadTimer()
        {
            // 顶栏跟着真实状态走：键盘开关机后不用把窗口关掉重开
            if (_status == null) return;
            _headTimer = new System.Windows.Forms.Timer();
            _headTimer.Interval = 2000;
            _headTimer.Tick += delegate { RefreshHead(); };
            _headTimer.Start();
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

        public Settings Result
        {
            get
            {
                Settings s = new Settings();
                ApplyLiveTo(s);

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
            get { return _chkAutoStart != null && _chkAutoStart.Checked; }
        }

        // 定时器是自己 new 出来的，不在任何容器里，窗口关了不会自动释放；
        // 而 Tick 又持有 this，会把这个窗体一起拴住不回收。
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_headTimer != null)
                {
                    try { _headTimer.Stop(); _headTimer.Dispose(); } catch { }
                    _headTimer = null;
                }
                if (_shotTimer != null)
                {
                    try { _shotTimer.Stop(); _shotTimer.Dispose(); } catch { }
                    _shotTimer = null;
                }
                foreach (var st in _selfTestTimers)
                {
                    try { st.Stop(); st.Dispose(); } catch { }
                }
                _selfTestTimers.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
