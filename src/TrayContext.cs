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
{    // ============================ 托盘 + 主循环 ============================
    internal sealed class TrayContext : ApplicationContext
    {
        private readonly string _exeDir;
        private readonly string _configPath;
        private readonly string _logPath;
        private readonly System.Windows.Forms.Timer _timerTick;
        private readonly NotifyIcon _tray;
        private readonly ToolStripMenuItem _statusItem;
        private ContextMenuStrip _menu;
        private Form _menuOwner;
        private readonly bool _menuTest;
        private System.Windows.Forms.Timer _watchdog;

        // 只在 --menu-test 下用：点中任意菜单项后 3 秒自动退出，方便自动化验证
        internal void StartWatchdogExit()
        {
            if (_watchdog != null) return;
            _watchdog = new System.Windows.Forms.Timer();
            _watchdog.Interval = 3000;
            _watchdog.Tick += delegate { _watchdog.Stop(); Log("菜单测试：已收到点击，退出"); ExitThread(); };
            _watchdog.Start();
        }
        private readonly HidKeyboard _kb = new HidKeyboard();

        private Settings _settings;
        private DateTime _settingsStamp = DateTime.MinValue;

        // “现在谁在管档位”只用一个字段回答，不再用 一个 bool + 一个字符串 拼。
        // Auto = 自动切换在工作；其余三种都是暂停，区别只在于为什么停的。
        private enum RunState { Auto, PausedManual, PausedByUser, PausedBusy }
        private RunState _state = RunState.Auto;
        private bool Enabled { get { return _state == RunState.Auto; } }

        private bool _devicePresent = true;
        // 官方驱动（VGN VHUB）在前台时先完全让路，让用户在驱动里安稳改板载
        private bool _driverFront;
        // 让路截止时刻：驱动窗口一出现就往后推 10 秒，避免它自己的焦点抖动把让路打断
        private long _yieldUntil;
        // 连续读不到键盘的次数：攒够了就认定设备被别人占着，主动暂停
        private int _readFailStreak;
        // 浏览器里开着网页版驱动（Web HUB）的标签页
        private bool _webDriverOpen;
        // 官方升级/校准工具（ry_upgrade 等）在跑：刷机或磁轴校准期间它要独占设备
        private bool _upgraderRunning;
        private int _applied = int.MinValue;
        private int _actual = -1;
        private int _pollCount;
        private int _iconIndex = int.MinValue;
        // 侧灯当前被写成哪一档的颜色（int.MinValue = 还没写过 / 不知道）
        private int _sideApplied = int.MinValue;
        private int _sideFailFor = int.MinValue;
        private string _lastProc = "";
        private string _lastUsefulProc = "";
        private string _lastProcName = "";
        // 子菜单里标“当前档”用，缓存一份避免每次展开都 new Font 漏 GDI 句柄
        private Font _fontMenuBold;

        // 后台读档相关（读档耗时可能几百毫秒到两秒，绝不放在界面线程）
        private bool _readBusy;
        private bool _readPending;
        private bool _readPresent = true;
        private int _readResult = int.MinValue;
        private int _readSkip;
        private int _pendingApply = -1;
        private bool _pendingByUser;      // 挂起的这次切档是用户点的，还是自动判定出来的
        private int _pendingTries;
        private bool _readFailNoted;
        private bool _kbAwake = true;

        // 写入是否真的生效：写完约 0.9 秒复核一次；读数变化先复核再采信；
        // 短时间被改回去（写丢帧 / 驱动抢档位）就自动重写，最多三次
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private bool _readIsConfirm;
        private bool _confirming;
        private int _confirmValue = int.MinValue;
        private long _confirmAt;
        private int _verifyFor = -1;
        private long _verifyAt;
        private int _verifyTries;
        private int _retryLeft;
        private long _retryAt;
        private long _lastWriteAt = -100000;
        // 前台候选：要稳定一会儿才真的切档
        private string _candProc = "";
        private int _candTarget = int.MinValue;
        private long _candSince;
        // 当前这个档位是由哪个程序切出来的（用来判断“这次是从绑定的程序往外走”）
        private string _appliedProc = "";
        private static readonly string SelfExe = Settings.NormalizeExe(Process.GetCurrentProcess().ProcessName);

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "Neon75-Extreme-Auto-Profile";

        public TrayContext(bool openSettingsAtStart, bool menuTest, int switchTest)
        {
            _menuTest = menuTest;
            _exeDir = AppDomain.CurrentDomain.BaseDirectory;
            _configPath = Path.Combine(_exeDir, "settings.ini");
            _logPath = Path.Combine(_exeDir, "run.log");
            _settings = Settings.Load(_configPath);
            try { _settingsStamp = File.GetLastWriteTime(_configPath); } catch { }

            _statusItem = MakeItem("当前：待命");
            _statusItem.Enabled = false;

            ToolStripMenuItem settingsItem = MakeItem("设置…");
            settingsItem.Click += delegate { Log("托盘菜单：打开设置"); ShowSettings(); };

            // 官方驱动的网页版：桌面版适配不了的型号/system 上用它改板载。
            // 放这里当个快捷入口，顺便省得每次去翻书签。
            ToolStripMenuItem webHubItem = MakeItem("打开网页版驱动");
            webHubItem.Click += delegate
            {
                Log("托盘菜单：打开网页版驱动");
                try { Process.Start("https://drive.vgnlab.com.cn/#/"); }
                catch (Exception ex) { Log("打开网页版驱动失败：" + ex.Message); }
            };

            ToolStripMenuItem bindItem = MakeItem("把当前程序绑定到…");
            ToolStripMenuItem bind1 = MakeItem("板载配置1");
            ToolStripMenuItem bind2 = MakeItem("板载配置2");
            ToolStripMenuItem bind3 = MakeItem("板载配置3");
            ToolStripMenuItem bind4 = MakeItem("板载配置4");
            bind1.Click += delegate { BindForeground(0); };
            bind2.Click += delegate { BindForeground(1); };
            bind3.Click += delegate { BindForeground(2); };
            bind4.Click += delegate { BindForeground(3); };
            bindItem.DropDownItems.Add(bind1);
            bindItem.DropDownItems.Add(bind2);
            bindItem.DropDownItems.Add(bind3);
            bindItem.DropDownItems.Add(bind4);
            bindItem.DropDownOpening += delegate
            {
                string p = TargetProc();
                if (p.Length == 0)
                {
                    bindItem.Text = "绑定板载…（点开选程序）";
                }
                else
                {
                    string s = p;
                    if (s.Length > 26) s = s.Substring(0, 24) + "…";
                    bindItem.Text = "把 " + s + " 绑定到…";
                }
            };

            ToolStripMenuItem manualItem = MakeItem("手动切换板载");
            ToolStripMenuItem[] manualItems = new ToolStripMenuItem[4];
            for (int i = 0; i < 4; i++)
            {
                int p = i;
                manualItems[i] = MakeItem("板载配置" + (i + 1));
                manualItems[i].Click += delegate { ManualSwitch(p); };
                manualItem.DropDownItems.Add(manualItems[i]);
            }
            manualItem.DropDownOpening += delegate
            {
                // 不用勾：勾会占掉左侧一整列，而菜单里只有这一处需要标记。
                // 改成在文字后面标“（当前）”并加粗，既有标记又不留空列。
                for (int i = 0; i < 4; i++)
                {
                    bool cur = (_actual == i);
                    manualItems[i].Checked = false;
                    manualItems[i].Text = "板载配置" + (i + 1) + (cur ? "（当前）" : "");
                    manualItems[i].Font = (cur && _fontMenuBold != null) ? _fontMenuBold : manualItem.Font;
                }
            };

            // 不带勾的开关：文字直接说“点下去会做什么”，状态放在顶部状态行
            ToolStripMenuItem pauseItem = MakeItem("暂停自动切换");
            pauseItem.Click += delegate
            {
                Log("托盘菜单：点了暂停/继续");
                if (Enabled) Pause(RunState.PausedByUser, null, null, null);
                else Resume("托盘菜单：恢复自动切换");
                RefreshPauseItem(pauseItem);
                UpdateTip();
                if (_menuTest) { StartWatchdogExit(); }
            };

            ToolStripMenuItem quit = MakeItem("退出");
            quit.Click += delegate { ExitThread(); };

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Renderer = new MenuTheme();
            menu.Font = new Font("Microsoft YaHei UI", 9f);
            _fontMenuBold = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            menu.Padding = new Padding(0, UiScale.S(4), 0, UiScale.S(4));
            // 不画左侧图标/勾选列：菜单里没有任何图标，留那一条只会是一片空白
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = false;
            // 二级菜单是独立的 ToolStripDropDownMenu，不跟着主菜单的设置走，得单独关
            StripMargin(manualItem);
            StripMargin(bindItem);
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(pauseItem);
            menu.Items.Add(manualItem);
            menu.Items.Add(bindItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(settingsItem);
            menu.Items.Add(webHubItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(quit);
            menu.Opening += delegate
            {
                // 暂停时不做周期读档，显示可能已经过时；弹出菜单这一下补读一次
                if (!Enabled && !_readBusy && !_readPending) StartRead(false);
                // 注意：这里不能碰 NotifyIcon.Text，否则菜单会留在屏幕上但收不到鼠标
                RefreshPauseItem(pauseItem);
                try { _statusItem.Text = MenuStatusText(); } catch { }
            };

            _tray = new NotifyIcon();
            _tray.Icon = MakeIcon(-1);
            _iconIndex = -1;
            _tray.Text = "霓虹超竞版 板载自动切换";
            _menu = menu;
            // 不用 NotifyIcon.ContextMenuStrip：那条路径下菜单会弹出来但收不到鼠标点击。
            // 改成自己在 MouseUp 里用 Show(owner, pos) 弹同一个菜单，实测点击正常。
            _menuOwner = new Form();
            _menuOwner.FormBorderStyle = FormBorderStyle.None;
            _menuOwner.ShowInTaskbar = false;
            _menuOwner.StartPosition = FormStartPosition.Manual;
            _menuOwner.Location = new Point(0, 0);
            _menuOwner.Size = new Size(1, 1);
            _menuOwner.Opacity = 0;
            _menuOwner.Show();
            _tray.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Right) return;
                ShowTrayMenu();
            };
            _tray.Visible = true;
            _tray.DoubleClick += delegate { ShowSettings(); };

            _timerTick = new System.Windows.Forms.Timer();
            _timerTick.Interval = 400;
            _timerTick.Tick += OnTick;
            _timerTick.Start();

            Log("启动，配置：" + _configPath);
            Log("界面缩放系数：" + UiScale.F.ToString("0.##"));
            _devicePresent = _kb.IsDevicePresent();
            try { _kb.SyncChannel(true); } catch { }
            if (_devicePresent) Log(_kb.IsWireless ? "通道：2.4G 接收器" : "通道：有线");
            try { _actual = _kb.GetProfile(); } catch { }
            if (_actual >= 0) Log("键盘当前在板载" + (_actual + 1));
            else if (!_devicePresent) Log("启动时没检测到键盘");
            if (_devicePresent && _actual >= 0) ApplySideLight(_actual);
            UpdateTip();

            if (openSettingsAtStart)
            {
                EventHandler once = null;
                once = delegate
                {
                    Application.Idle -= once;
                    ShowSettings();
                };
                Application.Idle += once;
            }

            if (_menuTest)
            {
                EventHandler once2 = null;
                once2 = delegate
                {
                    Application.Idle -= once2;
                    Log("菜单测试：用生产路径在 (900,400) 弹出菜单");
                    Cursor.Position = new Point(900, 400);
                    ShowTrayMenu();
                };
                Application.Idle += once2;
            }

            if (switchTest >= 0)
            {
                int target = switchTest;
                EventHandler once3 = null;
                once3 = delegate
                {
                    Application.Idle -= once3;
                    Log("切档自测：走托盘“手动切换”同一条路径切到板载" + (target + 1));
                    ManualSwitch(target);
                };
                Application.Idle += once3;
            }
        }

        // 设置窗口只保留一个实例：再点就把它拉到前面，不再堆新窗口
        private SettingsForm _settingsForm;

        // 设置窗口顶栏的实时状态（窗口会每 2 秒回调一次）
        private LinkStatus HeadStatus()
        {
            bool present = false;
            try { present = _kb.IsDevicePresent(); } catch { }
            bool wireless = false;
            try { wireless = _kb.IsWireless; } catch { }

            LinkStatus s = new LinkStatus();
            if (!present)
            {
                s.Text = "⚠ 没检测到键盘（USB 直连和 2.4G 接收器都没找到）。配置可以照常编辑。";
                s.Ok = false;
            }
            else if (!_kbAwake || _readFailNoted)
            {
                s.Text = "⚠ 接收器已连接（2.4G 无线），但键盘不在线（可能已关机或休眠）。配置可以照常编辑。";
                s.Ok = false;
            }
            else if (wireless)
            {
                s.Text = "接收器已连接（2.4G 无线），键盘在线。给每个游戏或应用选一个板载配置，切到它时自动切换。";
                s.Ok = true;
            }
            else
            {
                s.Text = "键盘已连接（USB 直连）。给每个游戏或应用选一个板载配置，切到它时自动切换。";
                s.Ok = true;
            }
            return s;
        }

        private void ShowSettings()
        {
            if (_settingsForm != null && !_settingsForm.IsDisposed)
            {
                try
                {
                    if (_settingsForm.WindowState == FormWindowState.Minimized)
                        _settingsForm.WindowState = FormWindowState.Normal;
                    _settingsForm.Activate();
                    _settingsForm.BringToFront();
                }
                catch { }
                return;
            }

            // 先探测一次接口（这一步顺带刷新无线/有线模式），再读 IsWireless，
            // 否则刚启动、还没读过档位时会误判成"USB 直连"。
            SettingsForm f = new SettingsForm(_settings, HeadStatus, IsAutoStart(), PreviewSideLight);
            _settingsForm = f;
            DialogResult dr = DialogResult.Cancel;
            try
            {
                dr = f.ShowDialog();
            }
            finally
            {
                _settingsForm = null;
            }

            try
            {
                if (dr == DialogResult.OK)
                {
                    bool wantAuto = f.WantAutoStart;
                    if (wantAuto != IsAutoStart())
                    {
                        if (SetAutoStart(wantAuto)) Log(wantAuto ? "已加入开机自启" : "已取消开机自启");
                        else MessageBox.Show("开机自启写入注册表失败，可能被安全软件拦了。", "出错了", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    _settings = f.Result;
                    try
                    {
                        _settings.Save(_configPath);
                        _settingsStamp = File.GetLastWriteTime(_configPath);
                        Log("配置已保存：条目 " + _settings.Apps.Count + " 个，默认=" + _settings.DefaultProfile);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("保存失败：" + ex.Message, "出错了", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    _applied = int.MinValue;
                    _lastProc = "";
                    UpdateTip();
                    // 颜色可能被改了（也可能刚从关切成开）：无条件重写一次侧灯，
                    // 图标配色也跟侧灯共用一套，所以要让它重画
                    _sideApplied = int.MinValue;
                    _sideFailFor = int.MinValue;
                    _iconIndex = int.MinValue;
                    if (_devicePresent && _actual >= 0) ApplySideLight(_actual);
                }
            }
            finally
            {
                try { f.Dispose(); } catch { }
            }
        }

        // 点托盘图标时前台往往变成 explorer.exe，所以在那种情况下回退到"最近一次真正的活动程序"
        private void RefreshPauseItem(ToolStripMenuItem item)
        {
            // 不再用勾：勾和“暂停/继续”这个动词说法容易打架（勾着却写着“继续”）。
            // 现在只让文字说清“点下去会做什么”，当前是暂停还是自动由状态行交代。
            item.Checked = false;
            if (Enabled) item.Text = "暂停自动切换";
            else item.Text = "继续自动切换";
        }

        // 托盘菜单里的每一项都走同一套字号和内边距
        private static ToolStripMenuItem MakeItem(string text)
        {
            ToolStripMenuItem it = new ToolStripMenuItem(text);
            it.Padding = new Padding(UiScale.S(3), UiScale.S(3), UiScale.S(16), UiScale.S(3));
            return it;
        }

        // 二级菜单的 DropDown 是独立的 ToolStripDropDownMenu 实例，主菜单关掉图标/勾选列不会传下来
        private static void StripMargin(ToolStripMenuItem owner)
        {
            ToolStripDropDownMenu dd = owner.DropDown as ToolStripDropDownMenu;
            if (dd == null) return;
            dd.ShowImageMargin = false;
            dd.ShowCheckMargin = false;
        }

        private string TargetProc()
        {
            string proc = ForegroundProcessName();
            if (IsUsableProc(proc)) return proc;
            if (IsUsableProc(_lastUsefulProc)) return _lastUsefulProc;
            if (IsUsableProc(_lastProc)) return _lastProc;
            return "";
        }

        // 没取到目标时，让用户从"当前正在运行、有窗口的程序"里直接挑一个
        private static string PickProcess()
        {
            string[] names;
            try
            {
                System.Collections.Generic.List<string> list = new System.Collections.Generic.List<string>();
                Process[] all = Process.GetProcesses();
                for (int i = 0; i < all.Length; i++)
                {
                    string n = null;
                    try
                    {
                        if (all[i].MainWindowHandle == IntPtr.Zero) continue;
                        n = Settings.NormalizeExe(all[i].ProcessName);
                    }
                    catch { }
                    if (!IsUsableProc(n)) continue;
                    if (!list.Contains(n)) list.Add(n);
                }
                names = list.ToArray();
                Array.Sort(names, StringComparer.OrdinalIgnoreCase);
            }
            catch { return ""; }

            if (names.Length == 0) return "";

            using (Form f = new Form())
            {
                f.Text = "选择要绑定的程序";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.MinimizeBox = false;
                f.MaximizeBox = false;
                f.ClientSize = new Size(380, 330);
                f.Font = new Font("Microsoft YaHei UI", 9F);

                Label tip = new Label();
                tip.Text = "当前没取到前台程序，从下面挑一个（只列有窗口的）：";
                tip.Location = new Point(12, 10);
                tip.Size = new Size(356, 20);

                ListBox lb = new ListBox();
                lb.Location = new Point(12, 34);
                lb.Size = new Size(356, 240);
                lb.IntegralHeight = false;
                lb.Items.AddRange(names);
                if (lb.Items.Count > 0) lb.SelectedIndex = 0;

                Button ok = new Button();
                ok.Text = "就用这个";
                ok.Location = new Point(200, 284);
                ok.Size = new Size(80, 30);
                ok.DialogResult = DialogResult.OK;

                Button cancel = new Button();
                cancel.Text = "取消";
                cancel.Location = new Point(288, 284);
                cancel.Size = new Size(80, 30);
                cancel.DialogResult = DialogResult.Cancel;

                f.Controls.Add(tip);
                f.Controls.Add(lb);
                f.Controls.Add(ok);
                f.Controls.Add(cancel);
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                UiScale.Apply(f);
                f.ClientSize = new Size(UiScale.S(380), UiScale.S(330));

                if (f.ShowDialog() != DialogResult.OK) return "";
                if (lb.SelectedItem == null) return "";
                return (string)lb.SelectedItem;
            }
        }

        private static bool IsUsableProc(string proc)
        {
            if (string.IsNullOrEmpty(proc)) return false;
            if (proc == SelfExe) return false;
            if (proc == "explorer.exe") return false;
            return true;
        }

        private void BindForeground(int profile)
        {
            string proc = TargetProc();
            if (proc.Length == 0) proc = PickProcess();
            if (proc.Length == 0)
            {
                MessageBox.Show(
                    "没取到要绑定的程序。\n\n可以先用「设置…」窗口里的按钮添加，\n那边能扫 Steam / Epic / WeGame 里的游戏或应用。",
                    "绑定板载", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string shown = DisplayNameFor(proc);
            string label = string.IsNullOrEmpty(shown) ? proc : shown;

            DialogResult dr = MessageBox.Show(
                "把  " + label + "  （" + proc + "）\n绑定到  板载配置" + (profile + 1) + "  ？\n\n绑定后，每次切到这个程序会自动换成该板载。",
                "确认绑定", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (dr != DialogResult.OK) return;

            AppEntry target = null;
            for (int i = 0; i < _settings.Apps.Count; i++)
            {
                if (string.Equals(_settings.Apps[i].Exe, proc, StringComparison.OrdinalIgnoreCase))
                {
                    target = _settings.Apps[i];
                    break;
                }
            }
            if (target == null)
            {
                target = new AppEntry();
                target.Exe = proc;
                target.Name = proc;
                _settings.Apps.Add(target);
            }
            target.Profile = profile;
            try
            {
                _settings.Save(_configPath);
                _settingsStamp = File.GetLastWriteTime(_configPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show("保存失败：" + ex.Message, "出错了", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // 走 WriteProfile 而不是直接 SetProfile：复核/重写/读档避让的记账要一致
            if (_devicePresent && WriteProfile(profile))
            {
                _pendingApply = -1;
                _pendingByUser = false;
                _pendingTries = 0;
                _applied = profile;
                _actual = profile;
                ApplySideLight(profile);
            }
            else
            {
                _pendingApply = profile;   // 等设备空闲时补写
                _pendingByUser = true;
                _applied = int.MinValue;
            }
            _lastProc = "";
            Log("绑定：" + proc + " → 板载" + (profile + 1));
            ShowBalloon("已绑定", label + " → 板载配置" + (profile + 1));
            UpdateTip();
        }

        private void ManualSwitch(int profile)
        {
            Log("托盘菜单：手动切换到板载" + (profile + 1));
            if (!_devicePresent || !_kb.IsDevicePresent())
            {
                ShowBalloon("提示", "没检测到键盘，插上再试");
                return;
            }
            // 先停自动切换，再动档位。
            // 设备正忙时这一次写入会挂起到下一个 tick 补写，但“我要自己管”这个意思
            // 不能因为挂起就丢掉——以前是先写档、写成功才暂停，挂起那条路根本没停，
            // 补写完成后自动切换还活着，于是过一会儿档位又被抢走。
            PauseForManualPick(profile);
            _appliedProc = _lastProc == null ? "" : _lastProc;
            ApplyProfile(profile, true);
        }

        // 手动从托盘切档之后自动暂停：不暂停的话，回到游戏或换个窗口它又会把档位抢回去
        private void PauseForManualPick(int profile)
        {
            if (!Enabled) return;
            Pause(RunState.PausedManual, "已暂停自动切换",
                "你要手动用板载" + (profile + 1) + "，自动切换先停了。要恢复：右键托盘图标 →「继续自动切换」。",
                "手动切换后已暂停自动切换（右键「继续自动切换」恢复）");
        }

        // 暂停的唯一入口：状态、日志、提示一起落，谁想暂停都得走这里
        private void Pause(RunState why, string balloonTitle, string balloonText, string logMsg)
        {
            if (!Enabled) return;
            _state = why;
            string label = PauseReasonText();
            Log(string.IsNullOrEmpty(logMsg)
                ? ("已暂停自动切换" + (string.IsNullOrEmpty(label) ? "" : "（" + label + "）"))
                : logMsg);
            if (!string.IsNullOrEmpty(balloonTitle)) ShowBalloon(balloonTitle, balloonText);
            UpdateTip();
        }

        // 恢复的唯一入口。恢复时把“上次是谁、上次切到哪一档”清掉，
        // 让下一个 tick 当作全新一次判定，避免拿着旧状态直接乱切
        private void Resume(string logMsg)
        {
            if (Enabled) return;
            _state = RunState.Auto;
            _applied = int.MinValue;
            _sideApplied = int.MinValue;   // 恢复后灯要按当前档重写一次
            _readFailStreak = 0;
            _lastProc = "";
            _candProc = "";
            _candTarget = int.MinValue;
            _candSince = Clock.ElapsedMilliseconds;
            Log(string.IsNullOrEmpty(logMsg) ? "已恢复自动切换" : logMsg);
            UpdateTip();
        }

        private string PauseReasonText()
        {
            switch (_state)
            {
                case RunState.PausedManual: return "手动切换";
                case RunState.PausedBusy: return "设备被其它程序占用";
                // 自己在菜单里按的暂停不需要解释原因，菜单项写「继续自动切换」就够清楚
                default: return "";
            }
        }

        private void ShowBalloon(string msg)
        {
            ShowBalloon("已绑定", msg);
        }

        private void ShowBalloon(string title, string msg)
        {
            try
            {
                _tray.BalloonTipTitle = title;
                _tray.BalloonTipText = msg;
                _tray.ShowBalloonTip(1500);
            }
            catch { }
        }

        private System.Windows.Forms.Timer _menuWatch;

        // 托盘菜单没有前台窗口，Windows 不一定会把「点在菜单外面」当成关闭
        // （注册的鼠标捕获拿不到别的进程的点击）。所以自己盯着左右键：
        // 只要在菜单外面按下鼠标，就把菜单收起来。
        private void ShowTrayMenu()
        {
            try
            {
                _menu.Show(_menuOwner, Cursor.Position);
                Log("菜单：弹出，bounds=" + _menu.Bounds.ToString());
                if (_menuWatch == null)
                {
                    _menuWatch = new System.Windows.Forms.Timer();
                    _menuWatch.Interval = 40;
                    _menuWatch.Tick += MenuWatchTick;
                }
                _menuWatch.Start();
            }
            catch { }
        }

        private void MenuWatchTick(object sender, EventArgs e)
        {
            if (_menu == null || !_menu.Visible)
            {
                if (_menuWatch != null) _menuWatch.Stop();
                return;
            }
            bool down = ((Native.GetAsyncKeyState(0x01) & 0x8000) != 0) || ((Native.GetAsyncKeyState(0x02) & 0x8000) != 0);
            if (!down) return;
            Point p = Cursor.Position;
            if (InMenuArea(p)) return;
            try { _menu.Close(); } catch { }
            if (_menuWatch != null) _menuWatch.Stop();
        }

        // 主菜单和它下面弹出的子菜单都算「菜单里」，否则点子菜单会被当成点外面
        private bool InMenuArea(Point p)
        {
            try
            {
                if (_menu.Bounds.Contains(p)) return true;
                foreach (ToolStripItem it in _menu.Items)
                {
                    ToolStripDropDownItem di = it as ToolStripDropDownItem;
                    if (di == null || !di.HasDropDownItems) continue;
                    try { if (di.DropDown.Visible && di.DropDown.Bounds.Contains(p)) return true; }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private void UpdateTip()
        {            string state = StateText();
            string text = "霓虹超竞版 板载自动切换 · " + state;
            if (text.Length > 63) text = text.Substring(0, 63);
            // 菜单开着的时候一律不动托盘/菜单项：改 NotifyIcon.Text 或改菜单项文字都会让
            // 已经弹出的菜单失去鼠标捕获（菜单还在屏幕上，但点什么都没反应）
            bool menuOpen = false;
            try { menuOpen = _menu != null && _menu.Visible; } catch { }
            if (menuOpen) return;
            try { _tray.Text = text; } catch { }
            try { if (_statusItem != null) _statusItem.Text = MenuStatusText(); } catch { }

            // 图标回答两件事：正常时是“第几档”，让路时换成暂停符号（灰底两竖杠），
            // 让人一眼看出“自动切换暂时不管了”，不用去悬停看提示
            int shown = _actual >= 0 ? _actual : _applied;
            bool yielded = _driverFront || _webDriverOpen;
            int idx = (!_devicePresent || !_kbAwake || shown < 0) ? -1 : shown;
            int key = yielded ? -2 : idx;   // -2 借用表示“让路中”，避免和 -1 撞
            if (key != _iconIndex)
            {
                try
                {
                    _tray.Icon = MakeIcon(yielded ? -1 : idx, yielded);
                    _iconIndex = key;
                }
                catch { }
            }
        }

        // 让路开始时弹一次气泡，免得人以为工具坏了或自动切换失效
        private void NotifyYield(bool entering, string why)
        {
            try
            {
                if (entering)
                    _tray.ShowBalloonTip(4000, "自动切换已暂停",
                        why + "，切走或关掉它就自动恢复", ToolTipIcon.Info);
                else
                    _tray.ShowBalloonTip(2500, "自动切换已恢复",
                        "继续按前台程序切档", ToolTipIcon.Info);
            }
            catch { }
        }

        // 菜单顶部那一行：档位 · 连接方式 · 运行状态。
        // 勾去掉之后“现在是什么状态”全靠这一行，所以它必须说全，不能只写档位。
        private string MenuStatusText()
        {
            string link = "";
            try { link = _kb.IsWireless ? "2.4G" : "有线"; } catch { }

            if (!_devicePresent) return "未连接键盘";
            if (_webDriverOpen) return "网页版驱动开着 · 已让路" + (link.Length > 0 ? " · " + link : "");
            if (_driverFront) return "官方驱动操作中 · 已让路" + (link.Length > 0 ? " · " + link : "");
            if (!_kbAwake) return "键盘不在线" + (link.Length > 0 ? " · " + link : "");
            if (_readFailNoted && _actual < 0) return "键盘未响应";

            int cur = _actual >= 0 ? _actual : _applied;
            string head = cur >= 0 ? "板载" + (cur + 1) : "待命";
            if (link.Length > 0) head += " · " + link;

            if (!Enabled)
            {
                string why = PauseReasonText();
                return head + " · 已暂停" + (string.IsNullOrEmpty(why) ? "" : "（" + why + "）");
            }
            if (cur < 0) return head;
            // “手动”说的是这一档怎么来的，不是说工具停了：没暂停时它照样按前台规则切档。
            // 以前这里只写“手动”，跟“已暂停”混着看，会以为是两种运行模式，实际是一个模式一个来源。
            bool manual = (_applied >= 0 && _actual >= 0 && _actual != _applied);
            return head + " · 自动" + (manual ? "（这一档是你手动改的）" : "");
        }

        private string StateText()
        {
            if (!_devicePresent) return "未连接键盘";
            if (_webDriverOpen) return "网页版驱动开着，暂时让路（不读不写，随便改）";
            if (_driverFront) return "官方驱动在前台，暂时让路（不读不写，随便改）";
            if (!_kbAwake) return "键盘不在线（可能已关机或休眠）";
            if (_readFailNoted && _actual < 0) return "键盘未响应（可能已关机或休眠）";
            if (!Enabled)
            {
                string why = PauseReasonText();
                int cur = _actual >= 0 ? _actual : _applied;
                if (!string.IsNullOrEmpty(why))
                    return "已暂停（" + why + (cur >= 0 ? "，现在板载" + (cur + 1) : "") + "）";
                return "已暂停";
            }
            int shown = _actual >= 0 ? _actual : _applied;
            if (shown < 0) return "待命（当前程序未绑定）";
            string tail = "";
            // 只有“程序自己切过一档、设备读数又不是那一档”才算手动。
            // 刚启动时 _applied 还没有值（int.MinValue），不能因此标成手动。
            if (_applied >= 0 && _actual >= 0 && _actual != _applied) tail = " · 你手动改的";
            else
            {
                string name = DisplayNameFor(_lastProc);
                if (!string.IsNullOrEmpty(name)) tail = " · " + name;
            }
            return "板载" + (shown + 1) + tail;
        }

        private string DisplayNameFor(string proc)
        {
            if (string.IsNullOrEmpty(proc)) return "";
            for (int i = 0; i < _settings.Apps.Count; i++)
            {
                if (string.Equals(_settings.Apps[i].Exe, proc, StringComparison.OrdinalIgnoreCase))
                {
                    string n = _settings.Apps[i].Name;
                    return string.IsNullOrEmpty(n) ? proc : n;
                }
            }
            return proc;
        }

        // index = 0..3 显示档位数字与配色；-1 表示没有档位信息（未连接 / 休眠 / 读不到）
        // 配色跟侧灯共用一套，避免“灯是一个色、图标是另一个色”
        private Icon MakeIcon(int index, bool yielded = false)
        {
            Color c = yielded ? Color.FromArgb(0x8E, 0x8E, 0x8E)
                    : (index < 0 ? Color.FromArgb(0x7A, 0x7A, 0x7A) : _settings.SideColors[index]);
            return Icon.FromHandle(MakeIconBitmap(index, c, yielded).GetHicon());
        }

        // 仅用于核对托盘图标在自定义颜色下的可读性（--icon-test）
        internal static void RunIconTest(Settings s, string outDir)
        {
            string[] names = { "idx1", "idx2", "idx3", "idx4", "idle" };
            for (int i = -1; i < 4; i++)
            {
                Color c = i < 0 ? Color.FromArgb(0x7A, 0x7A, 0x7A) : s.SideColors[i];
                using (Bitmap small = MakeIconBitmap(i, c))
                using (Bitmap big = new Bitmap(160, 160))
                using (Graphics g = Graphics.FromImage(big))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                    g.Clear(Color.FromArgb(0x20, 0x20, 0x20));
                    g.DrawImage(small, 0, 0, 160, 160);
                    big.Save(Path.Combine(outDir, names[i + 1] + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                }
            }
        }

        // index = 0..3 显示档位数字与配色；-1 表示没有档位信息（未连接 / 休眠 / 读不到）
        // yielded = true 时画两条竖杠，表示让路中（自动切换暂停），这时不显示档位数字
        // 配色跟侧灯共用一套，避免“灯是一个色、图标是另一个色”
        private static Bitmap MakeIconBitmap(int index, Color c, bool yielded = false)
        {
            Bitmap bmp = new Bitmap(16, 16);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, 0, 0, 15, 15);
                using (Pen p = new Pen(Color.FromArgb(70, 0, 0, 0))) g.DrawEllipse(p, 0, 0, 15, 15);
                // 浅色底上的白字看不清，按亮度自动换深色字
                int lum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                Color digit = lum > 150 ? Color.FromArgb(0x22, 0x22, 0x22) : Color.White;
                if (yielded)
                {
                    // 让路中：两条竖杠（暂停符号），不再显示档位数字
                    using (SolidBrush wb = new SolidBrush(Color.White))
                    {
                        g.FillRectangle(wb, 4.4f, 4.2f, 2.4f, 7.6f);
                        g.FillRectangle(wb, 9.2f, 4.2f, 2.4f, 7.6f);
                    }
                }
                else
                {
                    string t = index < 0 ? "-" : (index + 1).ToString();
                    using (Font f = new Font("Segoe UI", 10f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (SolidBrush wb = new SolidBrush(digit))
                    using (StringFormat sf = new StringFormat())
                    {
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                        g.DrawString(t, f, wb, new RectangleF(0, 0, 16, 16), sf);
                    }
                }
            }
            return bmp;
        }

        private static bool IsAutoStart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (k == null) return false;
                    return k.GetValue(RunValueName) != null;
                }
            }
            catch { return false; }
        }

        private static bool SetAutoStart(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (k == null) return false;
                    if (on) k.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(RunValueName, false);
                }
                return IsAutoStart() == on;
            }
            catch { return false; }
        }

        private void Log(string msg)
        {
            try
            {
                FileInfo fi = new FileInfo(_logPath);
                if (fi.Exists && fi.Length > 200000) File.Delete(_logPath);
                File.AppendAllText(_logPath, DateTime.Now.ToString("MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        private void ReloadIfChanged()
        {
            try
            {
                DateTime stamp = File.GetLastWriteTime(_configPath);
                if (stamp != _settingsStamp)
                {
                    _settingsStamp = stamp;
                    _settings = Settings.Load(_configPath);
                    Log("配置已从文件重新载入：条目 " + _settings.Apps.Count + " 个");
                }
            }
            catch { }
        }

        // 前台进程名查询有缓存：同一个窗口进程名不变，pid 没变就直接返回。
        // Process.GetProcessById 一次要 3ms 左右，400ms 一调就是几十分之一的 CPU，不值得。
        private int _fgPid = -1;
        private string _fgPidName;

        private string ForegroundProcessName()
        {
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero) return null;
            int pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid <= 0) return null;
            if (pid == _fgPid && _fgPidName != null) return _fgPidName;
            try
            {
                Process p = Process.GetProcessById(pid);
                string name = Settings.NormalizeExe(p.ProcessName);
                _fgPid = pid;
                _fgPidName = name;
                return name;
            }
            catch { return null; }
        }

        private void OnTick(object sender, EventArgs e)
        {
            ReloadIfChanged();

            string proc = ForegroundProcessName();

            // 网页版驱动（Web HUB）：跑在浏览器里，进程名不是 vhub，前台判断抓不到；但它开着那个
            // 标签页就一直拴着设备。所以每 2 秒扫一次浏览器窗口标题，命中就续让路。
            if (_pollCount % 5 == 1)
            {
                bool wasWeb = _webDriverOpen;
                _webDriverOpen = BrowserDriverOpen();
                if (_webDriverOpen != wasWeb)
                {
                    Log(_webDriverOpen ? "网页版驱动（Web HUB）在浏览器里开着，先不碰键盘"
                                       : "网页版驱动的标签页不见了，等让路结束再接手");
                    if (_webDriverOpen) NotifyYield(true, "网页版驱动（Web HUB）开着");
                    UpdateTip();
                }
            }
            // 窗口标题只反映当前活动标签，切到别的标签就看不见了；所以命中后让路时间给长一点，
            // 免得他切个标签回来又被抢。关掉标签后最多两分钟恢复。
            if (_webDriverOpen) _yieldUntil = Clock.ElapsedMilliseconds + 120000;

            // 官方升级/校准工具（ry_upgrade 等）在跑时同样撒手：刷固件、磁轴行程校准、配对接收器
            // 都要独占设备，我们插一次读写就可能让它报“数据错误”。它自己的检查也要求先关掉
            // 驱动和别的 RY 工具——我们就算“别的 RY 工具”。
            // 用进程存在判断而不是前台：刷机中途切窗口看进度很正常，那时前台已经不是它了。
            if (_pollCount % 5 == 3)
            {
                bool wasUp = _upgraderRunning;
                _upgraderRunning = UpgraderRunning();
                if (_upgraderRunning != wasUp)
                {
                    Log(_upgraderRunning
                        ? "官方升级/校准工具在跑，先不碰键盘"
                        : "官方升级/校准工具关掉了，等让路结束再接手");
                    UpdateTip();
                }
            }
            if (_upgraderRunning) _yieldUntil = Clock.ElapsedMilliseconds + 120000;

            // 官方驱动拿到前台就彻底让路：用户在驱动里改板载时，我们插一次读都可能把它挤掉；
            // 而一旦读档，下面的回退规则又会按 default 把他刚改的值覆盖回去。
            // 用 10 秒宽限而不是逐帧判断：VHUB 是 Electron，焦点会在它自己的多进程之间跳，
            // 逐帧判断会在“让出→恢复”之间来回抖，每抖一次就插一次读，等于没让。
            if (IsDriverTool(proc)) _yieldUntil = Clock.ElapsedMilliseconds + 10000;
            if (Clock.ElapsedMilliseconds < _yieldUntil)
            {
                if (!_driverFront)
                {
                    _driverFront = true;
                    Log(_upgraderRunning ? "官方升级工具在跑，先不碰键盘" : "官方驱动在前台，先不碰键盘");
                    NotifyYield(true, _upgraderRunning ? "官方升级工具在运行" : "官方驱动在前台");
                    UpdateTip();
                }
                // 连句柄一起放掉：有些驱动要独占设备，光是不读写也可能被挡
                if (!_readBusy)
                {
                    try { if (_kb.IsOpen) _kb.Close(); } catch { }
                }
                return;
            }
            if (_driverFront)
            {
                _driverFront = false;
                Log("官方驱动让出前台，恢复自动切换");
                NotifyYield(false, null);
                UpdateTip();
            }

            // 补写挂起的切档（即使是暂停状态，用户手动点的那次也要完成）
            if (_pendingApply >= 0 && !_readBusy) ApplyProfile(_pendingApply, _pendingByUser);

            // 读档：自动状态下每 5 次（约 2 秒）读一次；写完之后的复核、读数变化后的二次确认
            // 会各自插一次单独的读取。
            // 暂停状态下一律不主动读：官方驱动改板载要独占设备，我们每 2 秒插一次读会把它挤掉，
            // 表现出来就是“驱动里点不动”。暂停时只在托盘菜单弹出那一下补读一次。
            _pollCount++;
            if (_readSkip > 0) _readSkip--;
            if (!_readBusy && !_readPending)
            {
                if (_verifyFor >= 0 && Clock.ElapsedMilliseconds >= _verifyAt) StartRead(true);
                else if (_confirming && Clock.ElapsedMilliseconds >= _confirmAt) StartRead(false);
                else if ((Enabled || _state == RunState.PausedBusy) && _pollCount % 5 == 0 && _readSkip <= 0) StartRead(false);
            }

            if (_readPending)
            {
                _readPending = false;
                HandleRead(_readResult, _readPresent, _readIsConfirm);
            }

            // 上次写侧灯没成功（设备正好在忙）时，这里自己重试，直到灯和档位对上。
            // 暂停时也不碰：灯归官方驱动管，连写都不写。
            if (Enabled && _devicePresent && _actual >= 0 && _sideApplied != _actual) SyncSideLight(_actual);

            if (!Enabled) return;

            // 刚写完 5 秒内读数却不是我们写的那一档，说明这次写入被吞了或被改回去了：
            // 重写一次（最多三次）。超过这个窗口的偏差算你自己的手动切换，不抢。
            if (_applied >= 0 && _actual >= 0 && _actual != _applied
                && _retryLeft > 0 && Clock.ElapsedMilliseconds >= _retryAt
                && _pendingApply < 0 && !_readBusy && !_readPending && !_confirming
                && Clock.ElapsedMilliseconds - _lastWriteAt < 5000)
            {
                _retryLeft--;
                _retryAt = Clock.ElapsedMilliseconds + 2000;
                Log("档位没保持住（读到板载" + (_actual + 1) + "，应为板载" + (_applied + 1) + "），重写一次");
                if (!WriteProfile(_applied)) Log("重写失败，稍后再试");
            }

            if (proc == null) return;
            if (proc == SelfExe) return;

            // 前台要“稳住”再切：游戏里焦点偶尔闪一下（覆盖层、通知、输入法窗口）
            // 不至于把板载来回翻。绑定的程序稳 0.8 秒就切，没绑定的回退档要稳 2.5 秒。
            int target = _settings.ProfileFor(proc);
            if (proc != _candProc || target != _candTarget)
            {
                _candProc = proc;
                _candTarget = target;
                _candSince = Clock.ElapsedMilliseconds;
                _lastProc = proc;
                if (IsUsableProc(proc)) _lastUsefulProc = proc;
                _lastProcName = proc;
                return;
            }
            if (target < 0 || target > 3) return;
            if (target == _applied) return;
            bool bound = IsBoundProc(proc);

            // 前台要“稳够了”才换档：
            //   进绑定的程序（游戏/应用）       1.0 秒
            //   从绑定的程序切到没绑定的程序     2.5 秒 ← alt-tab 出去说句话不算，真待着才换
            //   没绑定的程序之间互切             2.5 秒
            // 出门和互切现在同值，仍分开写：以后想给两个方向不同门槛只改一处。
            long need;
            if (bound) need = 1000;
            else if (_appliedProc.Length > 0 && IsBoundProc(_appliedProc)) need = 2500;
            else need = 2500;
            if (Clock.ElapsedMilliseconds - _candSince < need) return;
            _appliedProc = proc;
            ApplyProfile(target, false);
        }

        private bool IsBoundProc(string exe)
        {
            for (int i = 0; i < _settings.Apps.Count; i++)
            {
                if (string.Equals(_settings.Apps[i].Exe, exe, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // 官方驱动自己的窗口：VGN VHUB（Electron 应用，进程名带 vhub，多实例）。
        // 它在前台说明用户正在改板载，我们一律不动作。
        private static bool IsDriverTool(string exe)
        {
            if (string.IsNullOrEmpty(exe)) return false;
            if (exe.IndexOf("vhub", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            // 官方升级/校准工具（容圆 RY 方案）：刷固件、磁轴行程校准、配对接收器都走同一套 vendor 通道
            if (exe.IndexOf("ry_upgrade", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (exe.IndexOf("ry upgrade", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (exe.IndexOf("iot-driver", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // 官方升级工具不一定一直在前台（刷机中途切窗口很正常），所以按进程在不在判断。
        // GetProcessesByName 只比对进程名，开销远小于遍历所有窗口，两秒一次可以忽略。
        private static bool ProcRunning(string name)
        {
            Process[] ps = null;
            try
            {
                ps = Process.GetProcessesByName(name);
                return ps.Length > 0;
            }
            catch { return false; }
            finally
            {
                if (ps != null)
                {
                    for (int i = 0; i < ps.Length; i++) ps[i].Dispose();
                }
            }
        }

        // 升级工具自己也要求先关掉驱动和别的 RY 工具：它在跑的时候我们一律撒手
        private static bool UpgraderRunning()
        {
            return ProcRunning("ry_upgrade") || ProcRunning("iot-driver");
        }

        // 网页版驱动（Web HUB）没有自己的进程，只能看浏览器窗口标题：页面上写着 "V HUB"。
        // 标签页最小化或不在前台也算——只要它还开着，WebHID 那个句柄就一直攥着设备。
        private static bool BrowserDriverOpen()
        {
            bool hit = false;
            try
            {
                Native.EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    int len = Native.GetWindowTextLength(h);
                    if (len <= 0) return true;
                    System.Text.StringBuilder sb = new System.Text.StringBuilder(len + 2);
                    Native.GetWindowText(h, sb, sb.Capacity);
                    // 去掉空格再比：网页驱动的标签标题实测是 "VGN HUB - 个人 - Microsoft Edge"，
                    // 桌面版窗口叫 "VGN VHUB"，所以两种写法都要认
                    string t = sb.ToString();
                    for (int i = t.Length - 1; i >= 0; i--)
                    {
                        if (t[i] == ' ' || t[i] == '-' || t[i] == '_') t = t.Remove(i, 1);
                    }
                    bool titleHit = t.IndexOf("VHUB", StringComparison.OrdinalIgnoreCase) >= 0
                                 || t.IndexOf("VGNHUB", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!titleHit) return true;

                    // 排除桌面版客户端：它的进程名里就带 vhub，那条路由前台判断处理。
                    // 剩下的都当浏览器（Chrome/Edge/豆包等），不写死名单，免得换个浏览器就漏。
                    int pid;
                    Native.GetWindowThreadProcessId(h, out pid);
                    if (pid <= 0) return true;
                    string pn = "";
                    try { pn = Process.GetProcessById(pid).ProcessName.ToLowerInvariant(); } catch { return true; }
                    if (pn.IndexOf("vhub") >= 0) return true;
                    hit = true;
                    return false;
                }, IntPtr.Zero);
            }
            catch { }
            return hit;
        }

        // 后台读档：不阻塞界面线程（键盘休眠时这一次可能要两秒）
        private void StartRead(bool confirm)
        {
            _readBusy = true;
            _readIsConfirm = confirm;
            _readResult = int.MinValue;
            ThreadPool.QueueUserWorkItem(delegate
            {
                int r = int.MinValue;
                bool pres = false;
                try
                {
                    // 线和接收器可能同时插着：每轮读档前先确认走哪条通道
                    try { _kb.SyncChannel(false); } catch { }
                    pres = _kb.IsDevicePresent();
                    if (pres) r = _kb.GetProfile();
                }
                catch { }
                _readPresent = pres;
                _readResult = r;
                _readPending = true;
                _readBusy = false;
            });
        }

        // 结果一律回到界面线程处理（改图标、弹气泡、写日志）
        private void HandleRead(int actual, bool present, bool isConfirm)
        {
            if (!present)
            {
                if (_devicePresent)
                {
                    _devicePresent = false;
                    _actual = -1;
                    _applied = int.MinValue;
                    _pendingApply = -1;
                    _sideApplied = int.MinValue;   // 重新连上后侧灯状态未知，要重写一次
                    _confirming = false;
                    _verifyFor = -1;
                    Log("键盘已断开（等待重连）");
                    UpdateTip();
                }
                return;
            }
            if (!_devicePresent)
            {
                _devicePresent = true;
                _applied = int.MinValue;
                _lastProc = "";
                _sideApplied = int.MinValue;
                _confirming = false;
                _verifyFor = -1;
                Log("键盘已重新连接");
                UpdateTip();
            }

            // 有线 / 2.4G 之间换通道了（比如插线切到有线）：新通道上侧灯状态未知，重写一次
            if (_kb.ChannelJustSwitched)
            {
                _kb.ChannelJustSwitched = false;
                _sideApplied = int.MinValue;
                _applied = int.MinValue;
                Log(_kb.IsWireless ? "连接方式变化 → 改走 2.4G 接收器" : "连接方式变化 → 改走有线");
            }

            if (actual < 0)
            {
                // 收不到回包（常见于键盘关机/休眠，也可能是官方驱动把设备占着）：
                // 退避间隔从 5 秒逐步拉长，连续读不到就认定设备被别家占着，主动撒手。
                _readFailStreak++;
                _readSkip = (_state == RunState.PausedBusy) ? 75 : 12;
                _confirming = false;
                _verifyFor = -1;
                if (!_readFailNoted)
                {
                    _readFailNoted = true;
                    Log("没收到键盘响应（可能已关机或休眠），改为每 5 秒重试一次");
                }
                if (Enabled && _readFailStreak >= 3)
                {
                    Pause(RunState.PausedBusy, "读不到键盘，先撒手",
                        "连着几次都读不到键盘，可能是官方驱动（含网页版驱动）正占着设备。自动切换已暂停，等设备空出来我会自己恢复。",
                        "连续 " + _readFailStreak + " 次读不到键盘，可能被官方驱动/网页版驱动占用，已暂停自动切换");
                    _readSkip = 75;   // 之后每 30 秒试探一次，能读了就自己恢复
                }
                if (_devicePresent && _actual != -1)
                {
                    _actual = -1;
                    UpdateTip();
                }
                return;
            }
            _readSkip = 0;
            _readFailStreak = 0;
            if (_readFailNoted)
            {
                _readFailNoted = false;
                Log("键盘恢复响应");
            }
            if (_state == RunState.PausedBusy)
            {
                Resume("设备空出来了，自动切换继续");
            }

            // 2.4G 状态包第 5 字节：0 = 键盘在线，1 = 键盘休眠/未开机
            bool awake = true;
            try { awake = !(_kb.IsWireless && _kb.LinkFlag == 1); } catch { }
            if (awake != _kbAwake)
            {
                _kbAwake = awake;
                Log(awake ? "键盘已在线" : "键盘不在线（休眠或已关机）");
                UpdateTip();
            }

            // 复核读、二次确认读：直接采信
            if (isConfirm)
            {
                _confirming = false;
                _confirmValue = int.MinValue;
                int want = _verifyFor;
                _verifyFor = -1;
                // 复核我们自己刚写的那一档时，读到不一样先别急着改灯，再读一次确认
                if (want >= 0 && actual != want && _verifyTries < 1)
                {
                    _verifyTries++;
                    _verifyFor = want;
                    _verifyAt = Clock.ElapsedMilliseconds + 700;
                    Log("复核读到板载" + (actual + 1) + "，再读一次确认");
                    return;
                }
                _verifyTries = 0;
                AcceptActual(actual);
                return;
            }

            if (actual == _actual)
            {
                _confirming = false;
                return;
            }

            if (_confirming && actual == _confirmValue)
            {
                // 两次读到同一个值才认，避免偶发的错包让灯和图标乱跳
                _confirming = false;
                _confirmValue = int.MinValue;
                AcceptActual(actual);
                return;
            }

            // 读数变了：先不当真，0.5 秒后再读一次
            _confirmValue = actual;
            _confirming = true;
            _confirmAt = Clock.ElapsedMilliseconds + 500;
            Log("读到板载" + (actual + 1) + "，复核一次再确认");
        }

        private void AcceptActual(int actual)
        {
            if (actual == _actual) return;
            bool external = (_actual >= 0 && _applied >= 0 && actual != _applied);
            if (external)
            {
                // 档位不是程序写的（驱动里改的、或别的工具改的）。
                // 以前这里会立刻暂停自动切换，但有了“官方驱动在前台就整体让路”之后，
                // 在驱动里改档本来就被让路窗口罩住了，出来再判一次“手动改档”等于自己把自己停掉，
                // 反而要你手动点继续。所以现在只记一笔，接着按规则干活。
                Log("档位被外部改成板载" + (actual + 1) + "，继续自动切换");
            }
            _actual = actual;
            // 档位是你（或驱动、或程序）改的都不管，灯一律跟着真实档位走
            SyncSideLight(actual);
            UpdateTip();
        }

        // 切档后把侧灯点成该档的颜色：独占全屏时也能一眼看到当前是哪档。
        // 只认键盘的真实档位，所以不管是程序自动切的、托盘手动切的、还是你在驱动里切的，
        // 灯最后都会回到“当前档位对应的颜色”这一个状态。
        // 亮度走固件自带的亮度字节（1~4，4 最亮），不再靠按比例缩 RGB：
        // 那条帧里的亮度字段实测有效，超过 4 的值会被固件按最高档处理。
        private static byte BrightnessLevel(int level)
        {
            if (level < 1) level = 1;
            if (level > 4) level = 4;
            return (byte)level;
        }

        private void ApplySideLight(int profile)
        {
            if (!_settings.SideLight) return;
            if (profile < 0 || profile > 3) return;
            Color c = _settings.SideColors[profile];
            byte level = BrightnessLevel(_settings.SideBrightness);
            if (_kb.SetSideLight(c.R, c.G, c.B, level))
            {
                _sideApplied = profile;
                _sideFailFor = int.MinValue;
                Log("侧灯 → 板载" + (profile + 1) + " 颜色 " + c.R + "," + c.G + "," + c.B
                    + " 亮度 " + level + " 档");
            }
            else
            {
                if (_sideFailFor != profile)
                {
                    _sideFailFor = profile;
                    Log("侧灯写入未成功（设备忙或未连接），会自己重试");
                }
            }
        }

        // 「挑完颜色立刻点灯」用：不进配置、不改 _sideApplied，
        // 只是把这一下写进硬件，让你盯着灯继续调；下次切档/保存会被正常逻辑覆盖
        private void PreviewSideLight(Color c, int brightness)
        {
            // 写不进去就抛出来，让颜色窗口提示一下，别让人觉得“点了没反应”
            if (!_devicePresent) throw new InvalidOperationException("键盘未连接");
            Color lit = c;
            if (!_kb.SetSideLight(lit.R, lit.G, lit.B, BrightnessLevel(brightness)))
                throw new InvalidOperationException("写入未成功（设备忙）");
        }

        // 颜色已经对上了就不重复写：既省 HID 写入，也不会和你手动改的灯效抢
        private void SyncSideLight(int profile)
        {
            if (!_settings.SideLight) return;
            if (profile < 0 || profile > 3) return;
            if (profile == _sideApplied) return;
            ApplySideLight(profile);
        }

        // 写一次板载。只发一帧：多发会让键盘重新应用一次档位（灯效跟着重放），
        // 看起来就是一格一格地闪；补偿交给下面的“1.2 秒后复核 + 需要时重写”。
        private bool WriteProfile(int target)
        {
            bool ok = _kb.SetProfile(target);
            if (!ok) return false;
            _lastWriteAt = Clock.ElapsedMilliseconds;
            _readSkip = 3;                       // 让轮询停一会儿，别和这次写入抢设备
            _confirming = false;
            _verifyFor = target;
            _verifyAt = Clock.ElapsedMilliseconds + 1200;
            return true;
        }

        // 写档的唯一入口。byUser = 这一次是不是用户主动要的（托盘手动切、绑定）。
        // 暂停状态下自动请求一律被挡在这里，谁都不能从别处绕过去写档。
        private void ApplyProfile(int target, bool byUser)
        {
            if (!byUser && !Enabled)
            {
                _pendingApply = -1;
                _pendingTries = 0;
                Log("已暂停自动切换，跳过切到板载" + (target + 1));
                return;
            }

            // 后台正在读档时先让路，别在设备忙的时候硬写
            if (_readBusy || _readPending)
            {
                _pendingApply = target;
                _pendingByUser = byUser;
                return;
            }

            _retryLeft = 2;
            _retryAt = 0;
            if (WriteProfile(target))
            {
                _pendingApply = -1;
                _pendingByUser = false;
                _pendingTries = 0;
                _applied = target;
                _actual = target;
                Log((byUser ? "手动切换" : "前台 " + _lastProc) + " → 切到板载" + (target + 1));
                ApplySideLight(target);
                UpdateTip();
                return;
            }

            // 多半是后台正在读档占着设备，下一个 tick 再试
            _pendingApply = target;
            _pendingByUser = byUser;
            _pendingTries++;
            if (_pendingTries == 1) Log("写入未成功，稍后重试");
            if (_pendingTries >= 12)
            {
                _pendingApply = -1;
                _pendingByUser = false;
                _pendingTries = 0;
                _kb.Close();
                _applied = int.MinValue;
                Log("连续写入失败，已重置设备连接");
            }
        }

        protected override void ExitThreadCore()
        {
            try { _timerTick.Stop(); } catch { }
            try { _kb.Close(); } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            Log("退出");
            base.ExitThreadCore();
        }
    }

}

