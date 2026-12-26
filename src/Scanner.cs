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
{    // ============================ 游戏扫描 ============================
    internal static class GameScanner
    {
        private static string GetVdfValue(string text, string key)
        {
            Match m = Regex.Match(text, "\"" + Regex.Escape(key) + "\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static readonly string[] SkipDirs = new string[]
        {
            "engine", "wegamelauncher", "redist", "_commonredist", "thirdparty", "aclos",
            "easyanticheat", "eac", "support", "crashpad", "crashreport", "directx",
            "dotnet", "vcredist", "dxsetup", "redistributables", "dependencies", "anticheat"
        };

        private static void CollectExes(string dir, int depth, int maxDepth, List<string> outList)
        {
            if (depth > maxDepth) return;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*.exe")) outList.Add(f);
            }
            catch { return; }
            string[] subs;
            try { subs = Directory.GetDirectories(dir); }
            catch { return; }
            foreach (string d in subs)
            {
                string n = Path.GetFileName(d).ToLowerInvariant();
                bool skip = false;
                for (int i = 0; i < SkipDirs.Length; i++)
                {
                    if (n == SkipDirs[i]) { skip = true; break; }
                }
                if (skip) continue;
                CollectExes(d, depth + 1, maxDepth, outList);
            }
        }

        private static string FindMainExe(string dir, string hint)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            List<string> cands = new List<string>();
            CollectExes(dir, 0, 5, cands);

            string hintClean = Regex.Replace((hint ?? "").ToLowerInvariant(), "[^a-z0-9]", "");
            string best = null;
            long bestScore = long.MinValue;
            foreach (string c in cands)
            {
                string fn = Path.GetFileName(c);
                string fl = fn.ToLowerInvariant();
                if (fl.StartsWith("unins") || fl.Contains("vcredist") || fl.Contains("dxsetup")
                    || fl.Contains("crashreport") || fl.Contains("crashpad") || fl.Contains("easyanticheat")
                    || fl.Contains("eac_") || fl.Contains("beservice") || fl.Contains("touchup")
                    || fl.Contains("setup") || fl.Contains("ue4prereq") || fl.Contains("ue5prereq")
                    || fl.Contains("epicwebhelper") || fl.Contains("bugreport") || fl.Contains("launcher")
                    || fl.Contains("installer") || fl.Contains("anticheat") || fl.Contains("crashhandler")
                    || fl.Contains("protected_game") || fl.Contains("unittest")
                    || fl == "install.exe" || fl == "launch.exe" || fl == "launcher.exe") continue;

                string full = c.ToLowerInvariant();
                long score = 0;
                if (full.Contains("\\binaries\\win64\\") || full.Contains("\\binaries\\win32\\")) score += 800;
                if (fl.Contains("shipping")) score += 400;
                if (fl.Contains("client") || fl.Contains("game")) score += 80;

                string fnClean = Regex.Replace(Path.GetFileNameWithoutExtension(fn).ToLowerInvariant(), "[^a-z0-9]", "");
                if (hintClean.Length > 0 && fnClean.Length > 0)
                {
                    if (fnClean == hintClean) score += 1000;
                    else if (fnClean.Contains(hintClean) || hintClean.Contains(fnClean)) score += 500;
                }
                try
                {
                    FileInfo fi = new FileInfo(c);
                    score += Math.Min(fi.Length / 1048576L, 400);
                    int depth = fi.DirectoryName.Split('\\').Length;
                    score -= depth * 5;
                }
                catch { }
                if (score > bestScore)
                {
                    bestScore = score;
                    best = fn;
                }
            }
            return best;
        }

        public static List<AppEntry> ScanWeGame()
        {
            List<AppEntry> result = new List<AppEntry>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DriveInfo[] drives = DriveInfo.GetDrives();
            for (int i = 0; i < drives.Length; i++)
            {
                DriveInfo dr = drives[i];
                try
                {
                    if (dr.DriveType != DriveType.Fixed || !dr.IsReady) continue;
                }
                catch { continue; }

                string rail = Path.Combine(dr.RootDirectory.FullName, "WeGameApps", "rail_apps");
                if (!Directory.Exists(rail)) continue;

                string[] subs;
                try { subs = Directory.GetDirectories(rail); }
                catch { continue; }
                for (int k = 0; k < subs.Length; k++)
                {
                    string folder = Path.GetFileName(subs[k]);
                    if (folder.Equals("downloading", StringComparison.OrdinalIgnoreCase)) continue;
                    if (folder.StartsWith(".")) continue;

                    string display = Regex.Replace(folder, @"\(\d+\)$", "").Trim();
                    if (display.Length == 0) continue;

                    string exe = FindMainExe(subs[k], display);
                    if (string.IsNullOrEmpty(exe)) continue;
                    if (!seen.Add(exe)) continue;

                    AppEntry e = new AppEntry();
                    e.Name = display;
                    e.Exe = exe.ToLowerInvariant();
                    result.Add(e);
                }
            }
            result.Sort(delegate (AppEntry a, AppEntry b) { return string.Compare(a.Name, b.Name, StringComparison.CurrentCulture); });
            return result;
        }

        public static List<AppEntry> ScanSteam()
        {
            List<AppEntry> result = new List<AppEntry>();
            string steamPath = null;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    if (k != null) steamPath = k.GetValue("SteamPath") as string;
                }
            }
            catch { }
            if (string.IsNullOrEmpty(steamPath) || !Directory.Exists(steamPath)) return result;

            List<string> roots = new List<string>();
            string baseApps = Path.Combine(steamPath, "steamapps");
            if (Directory.Exists(baseApps)) roots.Add(baseApps);

            string lf = Path.Combine(baseApps, "libraryfolders.vdf");
            if (File.Exists(lf))
            {
                try
                {
                    string txt = File.ReadAllText(lf);
                    foreach (Match m in Regex.Matches(txt, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string p = m.Groups[1].Value.Replace("\\\\", "\\");
                        string sa = Path.Combine(p, "steamapps");
                        if (Directory.Exists(sa) && !roots.Contains(sa)) roots.Add(sa);
                    }
                }
                catch { }
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string sa in roots)
            {
                string[] acfs;
                try { acfs = Directory.GetFiles(sa, "appmanifest_*.acf"); }
                catch { continue; }
                foreach (string acf in acfs)
                {
                    try
                    {
                        string txt = File.ReadAllText(acf);
                        string name = GetVdfValue(txt, "name");
                        string dir = GetVdfValue(txt, "installdir");
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(dir)) continue;
                        string gdir = Path.Combine(sa, "common", dir);
                        string exe = FindMainExe(gdir, dir);
                        if (string.IsNullOrEmpty(exe)) continue;
                        if (!seen.Add(exe)) continue;
                        AppEntry e = new AppEntry();
                        e.Name = name;
                        e.Exe = exe.ToLowerInvariant();
                        result.Add(e);
                    }
                    catch { }
                }
            }
            result.Sort(delegate (AppEntry a, AppEntry b) { return string.Compare(a.Name, b.Name, StringComparison.CurrentCulture); });
            return result;
        }

        public static List<AppEntry> ScanEpic()
        {
            List<AppEntry> result = new List<AppEntry>();
            string dat = @"C:\ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat";
            if (!File.Exists(dat)) return result;
            try
            {
                string txt = File.ReadAllText(dat);
                foreach (Match m in Regex.Matches(txt, "\\{[^{}]*\\}"))
                {
                    string block = m.Value;
                    Match loc = Regex.Match(block, "\"InstallLocation\"\\s*:\\s*\"([^\"]+)\"");
                    Match app = Regex.Match(block, "\"AppName\"\\s*:\\s*\"([^\"]+)\"");
                    if (!loc.Success) continue;
                    string dir = loc.Groups[1].Value.Replace("\\\\", "\\");
                    string nm = app.Success ? app.Groups[1].Value : Path.GetFileName(dir);
                    // Epic 有时只给一串 32 位哈希当名字，退回用目录名
                    if (Regex.IsMatch(nm, "^[0-9a-fA-F]{16,}$")) nm = Path.GetFileName(dir);
                    string exe = FindMainExe(dir, Path.GetFileName(dir));
                    if (string.IsNullOrEmpty(exe)) continue;
                    AppEntry e = new AppEntry();
                    e.Name = nm;
                    e.Exe = exe.ToLowerInvariant();
                    result.Add(e);
                }
            }
            catch { }
            result.Sort(delegate (AppEntry a, AppEntry b) { return string.Compare(a.Name, b.Name, StringComparison.CurrentCulture); });
            return result;
        }
    }

}
