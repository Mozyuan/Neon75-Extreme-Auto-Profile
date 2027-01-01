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

        internal void Log(string msg)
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
                    // 外部手改 ini 后，律动服务的参数也跟着同步一遍，别等重启才生效
                    if (Cover != null)
                    {
                        try { Cover.Apply(_settings); } catch { }
                    }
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
            Process p = null;
            try
            {
                p = Process.GetProcessById(pid);
                string name = Settings.NormalizeExe(p.ProcessName);
                _fgPid = pid;
                _fgPidName = name;
                return name;
            }
            catch { return null; }
            finally { if (p != null) p.Dispose(); }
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
                bool wasClient = _clientAppRunning;
                _clientAppRunning = ClientAppRunning();
                if (_upgraderRunning != wasUp)
                {
                    Log(_upgraderRunning
                        ? "官方升级/校准工具在跑，先不碰键盘"
                        : "官方升级/校准工具关掉了，等让路结束再接手");
                    UpdateTip();
                }
                if (_clientAppRunning != wasClient)
                {
                    Log(_clientAppRunning ? "官方客户端在运行，律动让路" : "官方客户端退出，律动恢复");
                }
            }
            if (_upgraderRunning) _yieldUntil = Clock.ElapsedMilliseconds + 120000;

            // 官方驱动拿到前台就彻底让路：用户在驱动里改板载时，我们插一次读都可能把它挤掉；
            // 而一旦读档，下面的回退规则又会按 default 把他刚改的值覆盖回去。
            // 用 10 秒宽限而不是逐帧判断：VHUB 是 Electron，焦点会在它自己的多进程之间跳，
            // 逐帧判断会在“让出→恢复”之间来回抖，每抖一次就插一次读，等于没让。
            if (IsDriverTool(proc)) _yieldUntil = Clock.ElapsedMilliseconds + 10000;

            bool yielding = Clock.ElapsedMilliseconds < _yieldUntil;
            bool held = Clock.ElapsedMilliseconds < _holdUntil;

            // 律动路让路边沿（独立于档位路）：官方客户端进程在跑（前后台都算）或升级工具在跑，
            // 网页版不挡。只停自己的推帧、还原灯，不关句柄——句柄归档位路管，这时它可能还在用。
            // 先于档位路处理：两路同时进入时，先把主灯还回去，再由档位路撒手放掉句柄。
            bool coverYield = CoverYielding;
            if (coverYield && !_coverYieldFront)
            {
                _coverYieldFront = true;
                Log("官方客户端/升级工具在跑，律动暂停让路");
                try { if (Cover != null) Cover.OnYieldEntered(); } catch { }
            }
            else if (!coverYield && _coverYieldFront)
            {
                _coverYieldFront = false;
                Log("官方客户端/升级工具退出，律动恢复");
                try { if (Cover != null) Cover.OnYieldResumed(); } catch { }
            }

            // 档位路让路边沿：进入时放掉句柄；退出时原地恢复。推帧开关由上面律动路边沿单独管。
            if (yielding && !_driverFront)
            {
                _driverFront = true;
                Log(_upgraderRunning ? "官方升级工具在跑，先不碰键盘" : "官方驱动在前台，先不碰键盘");
                NotifyYield(true, _upgraderRunning ? "官方升级工具在运行" : "官方驱动在前台");
                UpdateTip();
                // 连句柄一起放掉：有些驱动要独占设备，光是不读写也可能被挡
                if (!_readBusy)
                {
                    try { if (_kb.IsOpen) _kb.Close(); } catch { }
                }
            }
            else if (!yielding && _driverFront)
            {
                _driverFront = false;
                Log("官方驱动让出前台，恢复自动切换");
                NotifyYield(false, null);
                UpdateTip();
            }

            // 启动等待期：还不碰键盘；Cover 服务等这一小段过去再按配置起，好让自启的官方驱动先注册进程
            if (!_coverApplied)
            {
                _coverApplied = true;
                try { if (Cover != null) Cover.Apply(_settings); } catch { }
            }
            if (held) return;

            // 启动等待期过后再读一次档；侧灯由后面的 SyncSideLight 按让路状态决定写不写
            if (!_initialScanned)
            {
                _initialScanned = true;
                try { InitialScan(); } catch { }
            }

            if (yielding)
            {
                if (!_readBusy)
                {
                    try { if (_kb.IsOpen) _kb.Close(); } catch { }
                }
                return;
            }

            // 补写挂起的切档（即使是暂停状态，用户手动点的那次也要完成）
            if (_pendingApply >= 0 && !_readBusy) ApplyProfile(_pendingApply, _pendingByUser);

            // 读档：自动状态下每 5 次（约 2 秒）读一次；写完之后的复核、读数变化后的二次确认
            // 会各自插一次单独的读取。
            // 暂停状态下一律不主动读：官方驱动改板载要独占设备，我们每 2 秒插一次读会把它挤掉，
            // 表现出来就是“驱动里点不动”。暂停时只在托盘菜单弹出那一下补读一次。
            _pollCount++;
            if (_readSkip > 0) _readSkip--;
            // 律动在推帧时把读档降到 10 秒一次：一次 GetConfig 要占住 HID 锁一百多毫秒，
            // 25Hz 的推帧排在这后面就是肉眼可见的一顿（探针实测最大 120ms）
            int readEvery = (Cover != null && Cover.IsRunning && Cover.Rhythm) ? 25 : 5;
            if (!_readBusy && !_readPending)
            {
                if (_verifyFor >= 0 && Clock.ElapsedMilliseconds >= _verifyAt) StartRead(true);
                else if (_confirming && Clock.ElapsedMilliseconds >= _confirmAt) StartRead(false);
                else if ((Enabled || _state == RunState.PausedBusy) && _pollCount % readEvery == 0 && _readSkip <= 0) StartRead(false);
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

        // 官方客户端（VGN VHUB，Electron 多进程）在不在跑：律动路前后台都让，
        // 所以按进程存在判断，不看前台。进程名带 vhub 子串，GetProcessesByName 只能精确匹配，
        // 这里遍历全部进程做子串比对。
        private static bool ClientAppRunning()
        {
            Process[] ps = null;
            try
            {
                ps = Process.GetProcesses();
                for (int i = 0; i < ps.Length; i++)
                {
                    string n = "";
                    try { n = ps[i].ProcessName; } catch { continue; }
                    if (n.IndexOf("vhub", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
                return false;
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
                    Process bp = null;
                    try { bp = Process.GetProcessById(pid); pn = bp.ProcessName.ToLowerInvariant(); }
                    catch { return true; }
                    finally { if (bp != null) bp.Dispose(); }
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
    }
}
