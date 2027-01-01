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
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            InitDpi();

            string[] args = Environment.GetCommandLineArgs();

            bool colorTest = false;
            if (RunEarlySelfTest(args, ref colorTest)) return;

            // 自测参数（--menu-test / --settings / --switch-test / --color-test）用独立互斥名：
            // 否则想截图核对界面，就得先把你正在用的实例关掉。
            bool selfTestArg = HasAnyDashArg(args);
            string mutexName = selfTestArg ? "Neon75-Extreme-Tool_SingleInstance_test" : "Neon75-Extreme-Tool_SingleInstance";

            bool created;
            using (Mutex mutex = new Mutex(true, mutexName, out created))
            {
                if (!created)
                {
                    MessageBox.Show("程序已经在运行了，看右下角托盘图标。", "霓虹超竞版 键盘工具",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                if (colorTest) { ShowColorTest(); return; }

                bool openSettings = false;
                bool menuTest = false;
                int switchTest = -1;
                ParseRunArgs(args, ref openSettings, ref menuTest, ref switchTest);
                RunTray(openSettings, menuTest, switchTest);
            }
        }

        // DPI 感知必须在任何 GDI / 窗口初始化之前设置，否则 Windows 会拒绝
        private static void InitDpi()
        {
            try { Native.SetProcessDPIAware(); } catch { }
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                    UiScale.F = g.DpiX / 96f;
            }
            catch { UiScale.F = 1f; }
        }

        // 早期自测参数（扫库 / 图标 / 侧灯颜色）：跑完直接退出，不进托盘
        private static bool RunEarlySelfTest(string[] args, ref bool colorTest)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--scan-test", StringComparison.OrdinalIgnoreCase))
                {
                    RunScanTest();
                    return true;
                }
                if (string.Equals(args[i], "--color-test", StringComparison.OrdinalIgnoreCase)) colorTest = true;
                if (string.Equals(args[i], "--icon-test", StringComparison.OrdinalIgnoreCase))
                {
                    TrayContext.RunIconTest(Settings.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini")),
                        AppDomain.CurrentDomain.BaseDirectory);
                    return true;
                }
            }
            return false;
        }

        private static bool HasAnyDashArg(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
                if (args[i] != null && args[i].StartsWith("--", StringComparison.Ordinal)) return true;
            return false;
        }

        private static void ShowColorTest()
        {
            // 仅用于截图核对侧灯颜色对话框排版，不影响正常运行
            using (SideColorForm f = new SideColorForm(Settings.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini")).SideColors)) Application.Run(f);
        }

        private static void ParseRunArgs(string[] args, ref bool openSettings, ref bool menuTest, ref int switchTest)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--settings", StringComparison.OrdinalIgnoreCase)) openSettings = true;
                if (string.Equals(args[i], "--menu-test", StringComparison.OrdinalIgnoreCase)) menuTest = true;
                if (string.Equals(args[i], "--music", StringComparison.OrdinalIgnoreCase)) SettingsForm.StartIndex = 1;
                // 只用于自测：让设置窗口自己来回切页，量滑动帧率
                if (string.Equals(args[i], "--anim-test", StringComparison.OrdinalIgnoreCase)) SettingsForm.AnimTest = true;
                if (string.Equals(args[i], "--anim-test-nogrid", StringComparison.OrdinalIgnoreCase)) { SettingsForm.AnimTest = true; SettingsForm.AnimTestNoGrid = true; }
                if (string.Equals(args[i], "--anim-test-nomove", StringComparison.OrdinalIgnoreCase)) { SettingsForm.AnimTest = true; SlideHost.NoMove = true; }
                if (string.Equals(args[i], "--anim-test-fast", StringComparison.OrdinalIgnoreCase)) { SettingsForm.AnimTest = true; SettingsForm.AnimTestFast = true; }
                if (string.Equals(args[i], "--live-test", StringComparison.OrdinalIgnoreCase)) { SettingsForm.LiveTest = true; }
                if (string.Equals(args[i], "--music-test", StringComparison.OrdinalIgnoreCase)) { SettingsForm.MusicTest = true; SettingsForm.StartIndex = 1; }
                if (string.Equals(args[i], "--bars-probe", StringComparison.OrdinalIgnoreCase)) { CoverService.Probe = true; }
            if (string.Equals(args[i], "--close-test", StringComparison.OrdinalIgnoreCase)) { SettingsForm.CloseTest = true; }
                // 只用于自测：走和托盘菜单完全一样的“手动切换”路径
                if (string.Equals(args[i], "--switch-test", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    int v;
                    if (int.TryParse(args[i + 1], out v) && v >= 0 && v <= 3) switchTest = v;
                }
            }
        }

        // 组装并运行托盘程序；封面跟色作为可选组件挂上去
        private static void RunTray(bool openSettings, bool menuTest, int switchTest)
        {
            // ---- 封面跟色：可选组件，默认不启动 ----
            // 它和切换器各持一个 HID 句柄，同进程内由内核串行化，不会互相踩；
            // 不启用时不会建线程、不会开音频设备，等于不存在。
            CoverService cover = new CoverService();

            TrayContext ctx = new TrayContext(openSettings, menuTest, switchTest,
                delegate (TrayContext c) { return BuildCoverMenu(c, cover); });
            ctx.Cover = cover;      // 设置窗口的音乐页要读它，保存后也要靠它热重启

            Action<string> sink = delegate (string s)
            {
                try { ctx.Log("[封面] " + s); } catch { }
            };
            CoverService.Logger = sink;
            SlideHost.Trace = delegate (string s)
            {
                try { ctx.Log("[界面] " + s); } catch { }
            };
            cover.Bind(ctx.Keyboard);
            // 推帧流用独立的律动路闸门（客户端前后台都让、升级工具让，网页版不挡）；
            // 启动等待期由 TrayContext 统一放行
            cover.YieldCheck = () => ctx.CoverYielding;
            cover.StartupHold = () => ctx.StartupHold;

            // Cover 服务不在这儿起：等 TrayContext 的启动等待期结束（或让路状态确定）后，
            // 由 OnTick 首次 Cover.Apply，避免开机头 3 秒就抢在自启的官方驱动前面碰键盘。

            try { Application.Run(ctx); }
            finally { try { cover.Stop(); } catch { } }
        }

        // 「增强音乐律动」托盘子菜单：一行状态 + 一个总开关。
        // 跟色 / 律动 / 常亮这些细分项都在设置窗音乐页调，托盘这里只管整体开或关。
        private static ToolStripMenuItem BuildCoverMenu(TrayContext ctx, CoverService svc)
        {
            ToolStripMenuItem root = new ToolStripMenuItem("增强音乐律动");
            ToolStripMenuItem status = new ToolStripMenuItem("未在跟随");
            status.Enabled = false;
            ToolStripMenuItem toggle = new ToolStripMenuItem("开启主灯灯效");

            void Refresh()
            {
                if (!svc.IsRunning) status.Text = "未在跟随";
                else if (svc.IsStandby) status.Text = "已还灯，待机中";
                else status.Text = string.IsNullOrEmpty(svc.StatusText)
                    ? "运行中，等待播放" : "正在跟随：" + svc.StatusText;
                // 不用勾选：这套皮肤勾选列不留边距，勾画不出来。状态靠状态行说，
                // 菜单项文字随状态翻转成动作（开启 / 关闭），和「暂停自动切换」一个范式。
                toggle.Text = svc.IsRunning ? "关闭主灯灯效" : "开启主灯灯效";
            }

            toggle.Click += delegate
            {
                // 总开关同开同关两个细分开关：开启 = 跟色 + 律动都开；关闭 = 都关，服务还回原灯。
                bool wantOn = !svc.IsRunning;
                ctx.SettingsRef.CoverEnabled = wantOn;
                ctx.SettingsRef.CoverRhythm = wantOn;
                svc.Apply(ctx.SettingsRef);
                ctx.SettingsRef.Save(ctx.ConfigPathRef);
                Refresh();
            };

            root.DropDownItems.Add(status);
            root.DropDownItems.Add(new ToolStripSeparator());
            root.DropDownItems.Add(toggle);

            root.DropDownOpening += delegate { Refresh(); };
            Refresh();
            return root;
        }

        private static void RunScanTest()
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                List<AppEntry> list = GameScanner.ScanWeGame();
                sb.AppendLine("=== WeGame (" + list.Count + ") ===");
                for (int i = 0; i < list.Count; i++) sb.AppendLine(list[i].Name + "\t" + list[i].Exe);
            }
            catch (Exception ex) { sb.AppendLine("WeGame 扫描异常：" + ex.Message); }

            try
            {
                List<AppEntry> list = GameScanner.ScanSteam();
                sb.AppendLine("=== Steam (" + list.Count + ") ===");
                for (int i = 0; i < list.Count; i++) sb.AppendLine(list[i].Name + "\t" + list[i].Exe);
            }
            catch (Exception ex) { sb.AppendLine("Steam 扫描异常：" + ex.Message); }

            try
            {
                List<AppEntry> list = GameScanner.ScanEpic();
                sb.AppendLine("=== Epic (" + list.Count + ") ===");
                for (int i = 0; i < list.Count; i++) sb.AppendLine(list[i].Name + "\t" + list[i].Exe);
            }
            catch (Exception ex) { sb.AppendLine("Epic 扫描异常：" + ex.Message); }

            string outFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scan_test.txt");
            File.WriteAllText(outFile, sb.ToString(), new UTF8Encoding(true));
        }
    }
}
