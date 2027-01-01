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

namespace Neon75ExtremeTool
{
    internal sealed partial class TrayContext : ApplicationContext
    {
        private readonly string _exeDir;
        private readonly string _configPath;
        private readonly string _logPath;
        private System.Windows.Forms.Timer _timerTick;
        private NotifyIcon _tray;
        private ToolStripMenuItem _statusItem;
        private ContextMenuStrip _menu;
        private readonly bool _menuTest;
        private System.Windows.Forms.Timer _watchdog;

        // 给封面功能读写配置用（增强版的菜单和设置页都要碰这两样）
        internal Settings SettingsRef { get { return _settings; } }
        internal string ConfigPathRef { get { return _configPath; } }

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

        // 封面跟色要复用同一条 HID 通道：两个句柄会争设备级缓冲
        internal HidKeyboard Keyboard { get { return _kb; } }

        // 封面跟色服务：由 Program 创建后挂到这里。设置窗口的音乐页要读它的运行状态和
        // 最近一次取色结果，保存后还要靠它按新配置重启。
        internal CoverService Cover;

        // 档位切换路的让路闸门：官方驱动前台 / 网页版 HUB / 升级工具在场，期间不读不写、放掉句柄。
        internal bool Yielding { get { return Clock.ElapsedMilliseconds < _yieldUntil; } }
        // 律动（主灯灯效）路的让路闸门：规则和档位路分开算——只认官方客户端进程在不在跑
        // （前后台都算）和升级/校准工具；网页版驱动不调灯效，不会双写，不挡律动。
        internal bool CoverYielding { get { return _clientAppRunning || _upgraderRunning; } }
        // 启动等待期：期间不碰键盘，Cover 服务延后到等待期结束再启动
        internal bool StartupHold { get { return Clock.ElapsedMilliseconds < _holdUntil; } }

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
        // 启动后先缓 3 秒再碰键盘：等开机自启的官方驱动先起来，启动守卫才检得到
        private readonly long _holdUntil = Clock.ElapsedMilliseconds + 3000;
        // Cover 服务是否已按首次配置启动（启动等待期结束后再起）
        private bool _coverApplied;
        // 启动读档是否已跑过一次（等待期结束后由 OnTick 调 InitialScan）
        private bool _initialScanned;
        // 连续读不到键盘的次数：攒够了就认定设备被别人占着，主动暂停
        private int _readFailStreak;
        // 浏览器里开着网页版驱动（Web HUB）的标签页
        private bool _webDriverOpen;
        // 官方升级/校准工具（ry_upgrade 等）在跑：刷机或磁轴校准期间它要独占设备
        private bool _upgraderRunning;
        // 官方客户端（VGN VHUB）进程在跑：律动路前后台都让，档位路仍只认前台
        private bool _clientAppRunning;
        // 律动路让路边沿状态（独立于档位路的 _driverFront）
        private bool _coverYieldFront;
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
        private const string RunValueName = "Neon75-Extreme-Tool";

        public TrayContext(bool openSettingsAtStart, bool menuTest, int switchTest,
                           Func<TrayContext, ToolStripMenuItem> coverMenuFactory = null)
        {
            _menuTest = menuTest;
            _exeDir = AppDomain.CurrentDomain.BaseDirectory;
            _configPath = Path.Combine(_exeDir, "settings.ini");
            _logPath = Path.Combine(_exeDir, "run.log");
            _settings = Settings.Load(_configPath);
            try { _settingsStamp = File.GetLastWriteTime(_configPath); } catch { }

            _menu = BuildMenu(coverMenuFactory);
            SetupTray(_menu);

            _timerTick = new System.Windows.Forms.Timer();
            _timerTick.Interval = 400;
            _timerTick.Tick += OnTick;
            _timerTick.Start();

            // 键盘读档/侧灯写帧延后到启动等待期结束，由 OnTick 首次调用 InitialScan：
            // 头 3 秒不抢在自启的官方驱动前面碰设备。
            if (openSettingsAtStart) ScheduleOnce(delegate { ShowSettings(); });
            if (_menuTest)
            {
                ScheduleOnce(delegate
                {
                    Log("菜单测试：在 (900,400) 弹出菜单");
                    Cursor.Position = new Point(900, 400);
                    if (_menu != null) _menu.Show(Cursor.Position);
                });
            }
            if (switchTest >= 0)
            {
                int target = switchTest;
                ScheduleOnce(delegate
                {
                    Log("切档自测：走托盘“手动切换”同一条路径切到板载" + (target + 1));
                    ManualSwitch(target);
                });
            }
        }

        // 界面空闲后再执行一次：构造期间窗口还没起来，这时弹窗位置会不对
        private void ScheduleOnce(EventHandler action)
        {
            EventHandler once = null;
            once = delegate
            {
                Application.Idle -= once;
                action(null, EventArgs.Empty);
            };
            Application.Idle += once;
        }

        // 托盘菜单：状态行 / 暂停 / 手动切换 / 封面（可选）/ 设置 / 网页版驱动 / 退出
        private ContextMenuStrip BuildMenu(Func<TrayContext, ToolStripMenuItem> coverMenuFactory)
        {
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
            MenuSkin.Apply(menu);
            _fontMenuBold = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            // 二级菜单是独立的 ToolStripDropDownMenu，不跟着主菜单的设置走，得单独套
            MenuSkin.ApplyDropDown(manualItem);
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(pauseItem);
            menu.Items.Add(manualItem);
            if (coverMenuFactory != null)
            {
                try
                {
                    ToolStripMenuItem cm = coverMenuFactory(this);
                    if (cm != null)
                    {
                        MenuSkin.ApplyDropDown(cm);
                        menu.Items.Add(new ToolStripSeparator());
                        menu.Items.Add(cm);
                    }
                }
                catch (Exception ex) { Log("封面菜单构建失败：" + ex.Message); }
            }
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
            return menu;
        }

        private void SetupTray(ContextMenuStrip menu)
        {
            _tray = new NotifyIcon();
            _tray.Icon = MakeIcon(-1);
            _iconIndex = -1;
            _tray.Text = "霓虹超竞版 键盘工具";
            // 交给 NotifyIcon 自己弹：框架内部会先把托盘的隐藏窗口设为前台，再显示菜单，
            // 所以点别处会自动关、键盘也能操作，位置按工作区自动避让。
            // 早前这里出现过"菜单弹出来但点不动"，原因是当时一边设了 ContextMenuStrip、
            // 一边又在 MouseUp 里自己 Show 同一个菜单，状态打架；现在只留这一条路径。
            _tray.ContextMenuStrip = menu;
            _tray.Visible = true;
            // 双击开窗：不挂 DoubleClick（个别环境该事件不触发），改在 MouseDown 里判左键双击，先派发更稳
            _tray.MouseDown += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left && e.Clicks == 2)
                {
                    Log("托盘：双击打开设置窗口");
                    ShowSettings();
                }
            };
        }

        // 启动时把键盘读一遍，侧灯按当前档位先亮起来
        private void InitialScan()
        {
            Log("启动，配置：" + _configPath);
            Log("界面缩放系数：" + UiScale.F.ToString("0.##"));
            _devicePresent = _kb.IsDevicePresent();
            try { _kb.SyncChannel(true); } catch { }
            if (_devicePresent) Log(_kb.IsWireless ? "通道：2.4G 接收器" : "通道：有线");
            try { _actual = _kb.GetProfile(); } catch { }
            if (_actual >= 0) Log("键盘当前在板载" + (_actual + 1));
            else if (!_devicePresent) Log("启动时没检测到键盘");
            // 侧灯不在这儿直接写：交给 OnTick 的 SyncSideLight，让路/等待期内不会发帧
            UpdateTip();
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
            // 顶栏只报连接情况。怎么用、怎么选板载这些说明属于页内文字，
            // 放在这里会和两页内容抢同一行，也会把真正要看的“连上没有”挤成次要信息。
            if (!present)
            {
                s.Text = "⚠ 没检测到键盘（USB 直连和 2.4G 接收器都没找到）";
                s.Ok = false;
            }
            else if (!_kbAwake || _readFailNoted)
            {
                s.Text = "⚠ 接收器已连接（2.4G 无线），键盘不在线（可能已关机或休眠）";
                s.Ok = false;
            }
            else if (wireless)
            {
                s.Text = "接收器已连接（2.4G 无线），键盘在线";
                s.Ok = true;
            }
            else
            {
                s.Text = "键盘已连接（USB 直连）";
                s.Ok = true;
            }
            return s;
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
