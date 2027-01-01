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
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr hIcon);

        private void ShowSettings()
        {
            Log("打开设置窗口");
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
            SettingsForm f = new SettingsForm(_settings, HeadStatus, IsAutoStart(), PreviewSideLight, Cover,
                                              delegate { return _actual; });
            _settingsForm = f;
            // 即时生效通道：音乐页/侧灯/默认档/自启改完直接从这里出去，不等“保存”
            f.Live = delegate(bool touchCover) { ApplyLiveSettings(f, touchCover); };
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

                    // 音乐页的四项只有在保存后才落到设备上（跟侧灯一个节奏）。
                    // Apply 内部会 Stop/Start 一次：Stop 要 join 采集线程，实测约 100ms。
                    if (Cover != null)
                    {
                        try { Cover.Apply(_settings); }
                        catch (Exception ex) { Log("封面跟色按新配置重启失败：" + ex.Message); }
                    }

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

        // 即时生效：音乐页四项 / 侧灯开关与颜色 / 默认档 / 开机自启。
        // 点一下就要看得见效果，所以这里改内存、落盘、下发一次全做完；
        // 表格不在这儿——它还是靠“保存”提交，重复进程名得攒齐了才校验得住。
        private void ApplyLiveSettings(SettingsForm f, bool touchCover)
        {
            try { f.ApplyLiveTo(_settings); }
            catch { return; }

            try
            {
                _settings.Save(_configPath);
                _settingsStamp = File.GetLastWriteTime(_configPath);
            }
            catch (Exception ex) { Log("即时保存失败：" + ex.Message); }
            Log("即时生效：封面跟色=" + (_settings.CoverEnabled ? "开" : "关")
                + "，主灯律动=" + (_settings.CoverRhythm ? "开" : "关")
                + "，亮度=" + _settings.CoverLum
                + "，频谱权重=" + RhythmEngine.BalanceName(_settings.RhythmBalance)
                + "，侧灯=" + (_settings.SideLight ? "开" : "关"));

            // 开机自启不在 ini 里，走注册表
            bool wantAuto = f.WantAutoStart;
            if (wantAuto != IsAutoStart())
            {
                if (SetAutoStart(wantAuto)) Log(wantAuto ? "已加入开机自启" : "已取消开机自启");
                else MessageBox.Show("开机自启写入注册表失败，可能被安全软件拦了。", "出错了",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            // 默认档可能换了：让下一次 tick 重新判一次该切哪一档
            _applied = int.MinValue;
            _lastProc = "";

            // 音乐页这些项都走一次增量 Apply：设备没变时它只改字段、必要时补一帧，不会 Stop/Start。
            // 原来是 touchCover 才调，于是换频谱权重、改亮度这种不动采集的项压根不会下发。
            if (Cover != null)
            {
                try { Cover.Apply(_settings); }
                catch (Exception ex) { Log("音乐页配置下发失败：" + ex.Message); }
            }

            // 侧灯可能刚从关切成开，也可能换了颜色：无条件重写一次
            _sideApplied = int.MinValue;
            _sideFailFor = int.MinValue;
            _iconIndex = int.MinValue;
            if (_devicePresent && _actual >= 0) ApplySideLight(_actual);

            UpdateTip();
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
            // 左右留白做在项的内边距上：外层 Padding 会被 WinForms 改写，靠不住
            it.Padding = new Padding(UiScale.S(10), UiScale.S(5), UiScale.S(16), UiScale.S(5));
            return it;
        }


        private static bool IsUsableProc(string proc)
        {
            if (string.IsNullOrEmpty(proc)) return false;
            if (proc == SelfExe) return false;
            if (proc == "explorer.exe") return false;
            return true;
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


        private void UpdateTip()
        {            string state = StateText();
            string text = "霓虹超竞版 键盘工具 · " + state;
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
                    Icon old = _tray.Icon;
                    _tray.Icon = MakeIcon(yielded ? -1 : idx, yielded);
                    if (old != null) old.Dispose();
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
            using (Bitmap bmp = MakeIconBitmap(index, c, yielded))
            {
                IntPtr h = bmp.GetHicon();
                Icon ic = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                return ic;
            }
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
    }
}
