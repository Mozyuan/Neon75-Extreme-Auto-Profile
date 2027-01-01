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
        public bool SideLight = true;
        // 侧灯亮度档 1~4（4 最亮）：直写侧灯命令自带的亮度字节，由固件按档渲染
        // 超过 4 会被固件按最高档处理，所以上限就是 4
        public int SideBrightness = 4;

        // ---- 封面跟色（只有增强版会用到，标准版读到这些键会自动忽略）----
        public bool CoverEnabled = false;
        public bool CoverRhythm = true;         // true=主灯律动，false=常亮
        public int CoverLum = 4;                // 主灯亮度 0~4
        public int RhythmBalance = 1;           // 频谱权重：0 原始 / 1 粉红 / 2 A计权 / 3 AGC
        public string CoverDevice = "auto";     // "auto" 或设备名关键字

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

                if (TryApplyKey(s, key, val)) continue;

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

        // 固定键的解析：封面 / 侧灯 / 侧灯颜色。命中返回 true，让 Load 的循环跳过规则行解析
        private static bool TryApplyKey(Settings s, string key, string val)
        {
            if (key.Equals("cover", StringComparison.OrdinalIgnoreCase))
            {
                s.CoverEnabled = (val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase));
                return true;
            }
            if (key.Equals("coverrhythm", StringComparison.OrdinalIgnoreCase))
            {
                s.CoverRhythm = (val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase));
                return true;
            }
            if (key.Equals("coverlum", StringComparison.OrdinalIgnoreCase))
            {
                int b;
                if (int.TryParse(val, out b))
                {
                    if (b < 0) b = 0;
                    if (b > 4) b = 4;
                    s.CoverLum = b;
                }
                return true;
            }
            if (key.Equals("rhythmbalance", StringComparison.OrdinalIgnoreCase))
            {
                int b;
                if (int.TryParse(val, out b))
                {
                    if (b < 0) b = 0;
                    if (b > 3) b = 3;
                    s.RhythmBalance = b;
                }
                return true;
            }
            if (key.Equals("coverdevice", StringComparison.OrdinalIgnoreCase))
            {
                s.CoverDevice = string.IsNullOrEmpty(val) ? "auto" : val;
                return true;
            }
            if (key.Equals("sidelight", StringComparison.OrdinalIgnoreCase))
            {
                s.SideLight = (val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase));
                return true;
            }
            if (key.Equals("sidebright", StringComparison.OrdinalIgnoreCase))
            {
                int b;
                if (int.TryParse(val, out b))
                {
                    if (b < 1) b = 1;
                    if (b > 4) b = 4;
                    s.SideBrightness = b;
                }
                return true;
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
                return true;
            }
            return false;
        }

        public void Save(string file)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# 霓虹超竞版 · 全部设置（自动切换板载 + 增强音乐律动，两块都在这个文件里）");
            sb.AppendLine("# 用托盘「设置」界面改最省事；手改这个文件也行，下次启动读取");
            sb.AppendLine("#");
            sb.AppendLine("# ---- 自动切换板载 ----");
            sb.AppendLine("# default：没匹配到游戏或应用时用哪一档。0 = 板载配置1，1 = 板载配置2，2 = 板载配置3，3 = 板载配置4，-1 = 不切换");
            sb.AppendLine("# 下面每行一个规则：进程名=板载编号|显示名称");
            sb.AppendLine("#");
            sb.AppendLine("# ---- 侧灯 ----");
            sb.AppendLine("# sidelight：切档时用侧灯颜色显示当前板载；sidebright：1~4 档亮度");
            sb.AppendLine("# sidecolor1~4：板载配置1~4 对应的侧灯颜色，格式 R,G,B");
            sb.AppendLine("#");
            sb.AppendLine("# ---- 增强音乐律动 ----");
            sb.AppendLine("# cover：跟随歌曲封面换主灯颜色；coverrhythm：主灯律动（跟着节拍闪）");
            sb.AppendLine("# coverlum：主灯亮度 0~4（4 最亮，0 = 不点亮主灯）");
            sb.AppendLine("# rhythmbalance：律动的频谱权重。0 = 原始（照实画），1 = 粉红（按频率固定上行斜率），2 = A计权（按 A 计权曲线加权），3 = AGC（每列独立算基准）");
            sb.AppendLine("# coverdevice：采集哪一路音频，auto = 跟随播放器所在设备，也可以写设备名里的关键词");
            sb.AppendLine();
            sb.AppendLine("default=" + DefaultProfile);
            sb.AppendLine("sidelight=" + (SideLight ? "1" : "0"));
            sb.AppendLine("sidebright=" + SideBrightness);
            for (int i = 0; i < 4; i++)
            {
                Color c = SideColors[i];
                sb.AppendLine("sidecolor" + (i + 1) + "=" + c.R + "," + c.G + "," + c.B);
            }
            sb.AppendLine("cover=" + (CoverEnabled ? "1" : "0"));
            sb.AppendLine("coverrhythm=" + (CoverRhythm ? "1" : "0"));
            sb.AppendLine("coverlum=" + CoverLum);
            sb.AppendLine("rhythmbalance=" + RhythmBalance);
            sb.AppendLine("coverdevice=" + (string.IsNullOrEmpty(CoverDevice) ? "auto" : CoverDevice));
            sb.AppendLine();
            sb.AppendLine("# ---- 规则表 ----");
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
