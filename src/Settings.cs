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
{    // ============================ 配置 ============================
    internal sealed class AppEntry
    {
        public string Name = "";
        public string Exe = "";
        public int Profile = 1;

        public string Display
        {
            get { return string.IsNullOrEmpty(Name) ? Exe : Name; }
        }
    }

    internal sealed class Settings
    {
        public int DefaultProfile = -1;
        public bool PauseOnManual = false;
        public bool SideLight = true;
        // 侧灯亮度档（1 最暗 = 20%，5 最亮 = 100%）：侧灯命令自带的亮度字节
        // 实测在 1~20 之间分不出档位，所以调暗是靠按比例缩 RGB 实现的
        public int SideBrightness = 5;

        // 每档侧灯颜色，可在设置里自定义
        public Color[] SideColors = new Color[]
        {
            Color.FromArgb(0x39, 0xC5, 0xBB),
            Color.FromArgb(0xFF, 0x00, 0x00),
            Color.FromArgb(0x6C, 0xFF, 0x00),
            Color.FromArgb(0xAA, 0x3C, 0xFF)
        };
        public readonly List<AppEntry> Apps = new List<AppEntry>();

        public int ProfileFor(string exe)
        {
            if (string.IsNullOrEmpty(exe)) return DefaultProfile;
            for (int i = 0; i < Apps.Count; i++)
            {
                if (string.Equals(Apps[i].Exe, exe, StringComparison.OrdinalIgnoreCase)) return Apps[i].Profile;
            }
            return DefaultProfile;
        }

        public static int Clamp255(int v)
        {
            if (v < 0) return 0;
            if (v > 255) return 255;
            return v;
        }

        public static string NormalizeExe(string name)
        {
            if (name == null) return "";
            string s = name.Trim().ToLowerInvariant();
            if (s.Length == 0) return "";
            if (!s.EndsWith(".exe")) s += ".exe";
            return s;
        }

        public static Settings Load(string file)
        {
            Settings s = new Settings();
            if (!File.Exists(file)) return s;
            foreach (string raw in File.ReadAllLines(file, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();

                if (key.Equals("pauseonmanual", StringComparison.OrdinalIgnoreCase))
                {
                    s.PauseOnManual = (val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase));
                    continue;
                }

                if (key.Equals("sidelight", StringComparison.OrdinalIgnoreCase))
                {
                    s.SideLight = (val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase));
                    continue;
                }

                if (key.Equals("sidebright", StringComparison.OrdinalIgnoreCase))
                {
                    int b;
                    if (int.TryParse(val, out b))
                    {
                        if (b < 1) b = 1;
                        if (b > 5) b = 5;
                        s.SideBrightness = b;
                    }
                    continue;
                }

                // sidecolor1=0,120,255
                if (key.StartsWith("sidecolor", StringComparison.OrdinalIgnoreCase))
                {
                    int idx;
                    if (int.TryParse(key.Substring(9), out idx) && idx >= 1 && idx <= 4)
                    {
                        string[] parts = val.Split(',');
                        if (parts.Length == 3)
                        {
                            int r, g, b;
                            if (int.TryParse(parts[0].Trim(), out r) && int.TryParse(parts[1].Trim(), out g) && int.TryParse(parts[2].Trim(), out b))
                                s.SideColors[idx - 1] = Color.FromArgb(Clamp255(r), Clamp255(g), Clamp255(b));
                        }
                    }
                    continue;
                }

                string numPart = val;
                string namePart = "";
                int bar = val.IndexOf('|');
                if (bar >= 0)
                {
                    numPart = val.Substring(0, bar).Trim();
                    namePart = val.Substring(bar + 1).Trim();
                }
                int num;
                if (!int.TryParse(numPart, out num)) continue;

                if (key.Equals("default", StringComparison.OrdinalIgnoreCase))
                {
                    s.DefaultProfile = num;
                }
                else
                {
                    string exe = NormalizeExe(key);
                    if (exe.Length == 0) continue;
                    AppEntry e = new AppEntry();
                    e.Exe = exe;
                    e.Profile = num;
                    e.Name = namePart;
                    s.Apps.Add(e);
                }
            }
            return s;
        }

        public void Save(string file)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# 霓虹超竞版 板载自动切换 —— 配置文件（也可以用托盘里\"设置\"界面改）");
            sb.AppendLine("# 0 = 板载配置1，1 = 板载配置2，2 = 板载配置3，-1 = 不切换");
            sb.AppendLine("# 行格式：进程名=板载编号|显示名称");
            sb.AppendLine("default=" + DefaultProfile);
            sb.AppendLine("pauseonmanual=" + (PauseOnManual ? "1" : "0"));
            sb.AppendLine("sidelight=" + (SideLight ? "1" : "0"));
            sb.AppendLine("sidebright=" + SideBrightness);
            for (int i = 0; i < 4; i++)
            {
                Color c = SideColors[i];
                sb.AppendLine("sidecolor" + (i + 1) + "=" + c.R + "," + c.G + "," + c.B);
            }
            sb.AppendLine();
            for (int i = 0; i < Apps.Count; i++)
            {
                AppEntry e = Apps[i];
                if (string.IsNullOrEmpty(e.Exe)) continue;
                sb.AppendLine(e.Exe + "=" + e.Profile + "|" + e.Name);
            }
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
        }
    }

}
