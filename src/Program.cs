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
{    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            // 必须在任何 GDI / 窗口初始化之前调用，否则 Windows 会拒绝切换成 DPI 感知
            try { Native.SetProcessDPIAware(); } catch { }
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                    UiScale.F = g.DpiX / 96f;
            }
            catch { UiScale.F = 1f; }

            string[] args = Environment.GetCommandLineArgs();
            bool colorTest = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--scan-test", StringComparison.OrdinalIgnoreCase))
                {
                    RunScanTest();
                    return;
                }
                if (string.Equals(args[i], "--color-test", StringComparison.OrdinalIgnoreCase)) colorTest = true;
                if (string.Equals(args[i], "--icon-test", StringComparison.OrdinalIgnoreCase))
                {
                    TrayContext.RunIconTest(Settings.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini")),
                        AppDomain.CurrentDomain.BaseDirectory);
                    return;
                }
            }

            // 自测参数（--menu-test / --settings / --switch-test / --color-test）用独立互斥名：
            // 否则想截图核对界面，就得先把你正在用的实例关掉。
            bool selfTestArg = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] != null && args[i].StartsWith("--", StringComparison.Ordinal)) { selfTestArg = true; break; }
            }
            string mutexName = selfTestArg ? "Neon75-Extreme-Auto-Profile_SingleInstance_test" : "Neon75-Extreme-Auto-Profile_SingleInstance";

            bool created;
            using (Mutex mutex = new Mutex(true, mutexName, out created))

            {
                if (!created)
                {
                    MessageBox.Show("程序已经在运行了，看右下角托盘图标。", "霓虹超竞版 板载自动切换",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                if (colorTest)
                {
                    // 仅用于截图核对侧灯颜色对话框排版，不影响正常运行
                    using (SideColorForm f = new SideColorForm(Settings.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini")).SideColors)) Application.Run(f);
                    return;
                }
                bool openSettings = false;
                bool menuTest = false;
                int switchTest = -1;
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--settings", StringComparison.OrdinalIgnoreCase)) openSettings = true;
                    if (string.Equals(args[i], "--menu-test", StringComparison.OrdinalIgnoreCase)) menuTest = true;
                    // 只用于自测：走和托盘菜单完全一样的“手动切换”路径
                    if (string.Equals(args[i], "--switch-test", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        int v;
                        if (int.TryParse(args[i + 1], out v) && v >= 0 && v <= 3) switchTest = v;
                    }
                }
                Application.Run(new TrayContext(openSettings, menuTest, switchTest));
            }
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
