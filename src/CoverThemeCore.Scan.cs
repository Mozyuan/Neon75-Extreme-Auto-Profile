using System;
using System.Drawing;
using System.IO;

public sealed partial class CoverThemeCore
{
    public static void MapToLampLegacy(double SR, double SG, double SB, bool achromatic,
                                       out int R, out int G, out int B, out string dbg)
    {
        R = 255; G = 175; B = 120;
        dbg = "";

        // 封面没有可用颜色：灯上用实测校准过的中性白
        if (achromatic) { dbg = "achromatic "; return; }

        double h, s, v;
        RgbToHsv(SR, SG, SB, out h, out s, out v);

        // 「这张封面有没有颜色」已经在第一步判完了，这里不再重判。
        // 重判会在门槛边界上翻车：Johnny Cash 那张算出来 0.0193，
        // 原色四舍五入成整数后重算就掉到线下，灯色被整张换成白。

        // 灯能掺白（往浅走），不能变暗，所以只把暗色抬到中高亮度。
        // 中等以上的亮度不动：强拉会把暗浊色冲淡发白。
        if (v < 0.78) v = v + (0.78 - v) * 0.75;

        HsvToRgb(h, s, v, out R, out G, out B);

        // 绿通道增益补偿：该灯 G 增益偏高，浓暖色会偏黄，需要压绿。
        // 但只对「浓色」压：粉这类靠掺白得来的浅色，压绿等于把白抽掉，会直接变红。
        // 所以压缩强度跟着饱和度走，s<=0.40 完全不压，s>=0.85 才压到满。
        double gDiv = 1.0;
        if (h >= 330.0 || h <= 22.0) gDiv = 2.75;
        else if (h > 22.0 && h <= 35.0) gDiv = 2.75 - 1.75 * (h - 22.0) / 13.0;
        else if (h > 35.0 && h < 75.0) gDiv = 1.0 + 0.15 * (75.0 - h) / 40.0;
        double rich = (s - 0.40) / 0.45;
        if (rich < 0) rich = 0; if (rich > 1) rich = 1;
        gDiv = 1.0 + (gDiv - 1.0) * rich;
        if (gDiv > 1.0) G = (int)Math.Round(G / gDiv);
        if (G < 0) G = 0; if (G > 255) G = 255;

        // 红系蓝通道上限：浓红一提亮会泛粉，把 B 限到 G 的一半以下。
        // 同样只对浓色生效——浅粉本来就该有蓝，压了就变成正红。
        if ((h >= 330.0 || h <= 22.0) && G > 0 && B > G * 0.5 && s >= 0.60)
            B = (int)Math.Round(G * 0.5);
        if (B < 0) B = 0; if (B > 255) B = 255;

        // 越接近无彩色，越向实测校准过的中性白收敛。
        // 灯的白有固定偏色，浅色直接用三通道混出来的白会偏；掺校准白才在灯上看起来是白的。
        // 校准白数值本身偏暖，所以只在颜色真的很淡时才掺，否则会把紫、蓝染成米色。
        double mixW = (0.35 - s) / 0.35;
        if (mixW < 0) mixW = 0; if (mixW > 1) mixW = 1;
        mixW = mixW * mixW;
        if (mixW > 0)
        {
            R = (int)Math.Round(R * (1.0 - mixW) + 255 * mixW);
            G = (int)Math.Round(G * (1.0 - mixW) + 175 * mixW);
            B = (int)Math.Round(B * (1.0 - mixW) + 120 * mixW);
        }

        dbg = string.Format("lamp mixW={0:F2} ", mixW);
    }

    // 组合入口：取色 + 灯映射一次做完。外部照旧调这个即可。
    public static bool ExtractLedColor(byte[] jpg, out int R, out int G, out int B,
                                       out int SR, out int SG, out int SB, out string dbg)
    {
        R = G = B = 0;
        SR = SG = SB = 0;
        dbg = "";
        double srF, sgF, sbF;
        bool achromatic;
        string d1, d2;
        if (!ExtractScreenColorF(jpg, out srF, out sgF, out sbF, out achromatic, out d1))
        {
            dbg = d1;
            return false;
        }
        SR = (int)Math.Round(srF); SG = (int)Math.Round(sgF); SB = (int)Math.Round(sbF);
        MapToLamp(srF, sgF, sbF, achromatic, out R, out G, out B, out d2);
        dbg = d1 + d2;
        return true;
    }

    // 只要屏幕原色的便利版（整数，用于显示和对照）
    public static bool ExtractScreenColor(byte[] jpg, out int SR, out int SG, out int SB,
                                          out bool achromatic, out string dbg)
    {
        double srF, sgF, sbF;
        bool ok = ExtractScreenColorF(jpg, out srF, out sgF, out sbF, out achromatic, out dbg);
        SR = (int)Math.Round(srF); SG = (int)Math.Round(sgF); SB = (int)Math.Round(sbF);
        return ok;
    }

    // 找封面上的「平坦纯色大块」。很多唱片封面就是一大块平涂底色加一个元素，
    // 这种封面的主题色就是那块底色，不该拿全图去平均。
    // 判据：8×8 小块内颜色几乎不变（标准差小）→ 平坦；只取够亮的；再按颜色分簇取最大的一簇。
    // 人像、暗调实拍、黑底图形都找不到这种块，会自然落到后面的逻辑。
    // 返回两个占比：
    //   ratio       = 所有平坦块的像素总量 / 全图  → 衡量"这张画面是不是由色块拼成的"
    //   bigRatio    = 最大那一簇的像素数 / 全图   → 衡量"有没有一整片单色铺开"
    static bool DetectFlatBlock(Bitmap small, out int FR, out int FG, out int FB, out double ratio, out double bigRatio, out double sat)
    {
        FR = FG = FB = 0; ratio = 0; bigRatio = 0; sat = 0;
        const int B = 8;
        int px = small.Width, py = small.Height;
        int total = px * py;
        var pr = new int[4096]; var pg = new int[4096]; var pb = new int[4096];
        int n = 0;

        for (int by = 0; by + B <= py; by += B)
        {
            for (int bx = 0; bx + B <= px; bx += B)
            {
                double mR = 0, mG = 0, mB = 0, qR = 0, qG = 0, qB = 0;
                for (int y = by; y < by + B; y++)
                    for (int x = bx; x < bx + B; x++)
                    {
                        var c = small.GetPixel(x, y);
                        mR += c.R; mG += c.G; mB += c.B;
                        qR += c.R * c.R; qG += c.G * c.G; qB += c.B * c.B;
                    }
                int k = B * B;
                mR /= k; mG /= k; mB /= k;
                double sd = (Math.Sqrt(Math.Max(0, qR / k - mR * mR)) +
                             Math.Sqrt(Math.Max(0, qG / k - mG * mG)) +
                             Math.Sqrt(Math.Max(0, qB / k - mB * mB))) / 3.0;
                if (sd >= 9.0) continue;

                for (int y = by; y < by + B; y++)
                    for (int x = bx; x < bx + B; x++)
                    {
                        var c = small.GetPixel(x, y);
                        int mx = Math.Max(c.R, Math.Max(c.G, c.B));
                        if (mx < 0.28 * 255) continue;      // 暗部不算色块，否则黑底全被当色块
                        if (n >= pr.Length) continue;
                        pr[n] = c.R; pg[n] = c.G; pb[n] = c.B; n++;
                    }
            }
        }

        if (n < 40) return false;

        var hist = new int[4096];
        var qq = new int[n];
        for (int i = 0; i < n; i++)
        {
            int key = ((pr[i] >> 4) << 8) | ((pg[i] >> 4) << 4) | (pb[i] >> 4);
            qq[i] = key;
            hist[key]++;
        }
        int bestKey = 0, bestCnt = 0;
        for (int i = 0; i < 4096; i++) if (hist[i] > bestCnt) { bestCnt = hist[i]; bestKey = i; }

        double sR = 0, sG = 0, sB = 0; int cn = 0;
        for (int i = 0; i < n; i++)
            if (qq[i] == bestKey) { sR += pr[i]; sG += pg[i]; sB += pb[i]; cn++; }
        if (cn == 0) return false;

        sR /= cn; sG /= cn; sB /= cn;
        FR = (int)Math.Round(sR); FG = (int)Math.Round(sG); FB = (int)Math.Round(sB);
        double mx2 = Math.Max(sR, Math.Max(sG, sB));
        double mn2 = Math.Min(sR, Math.Min(sG, sB));
        sat = mx2 > 0 ? (mx2 - mn2) / mx2 : 0;
        ratio = (double)n / Math.Max(total, 1);
        bigRatio = (double)cn / Math.Max(total, 1);
        return true;
    }

    // 收录像素的平均亮度。用来判断"这一档摸到的到底是画面主体，还是边角噪点"。
    // 画面整体很亮、收录到的却很暗，说明真正的大片浅色底色没进来。
    static double MeanV(int[] cnt, double[] sr, double[] sg, double[] sb, int tot)
    {
        if (tot <= 0) return 0;
        double r = 0, g = 0, b = 0;
        for (int i = 0; i < cnt.Length; i++) { r += sr[i]; g += sg[i]; b += sb[i]; }
        double mx = Math.Max(r, Math.Max(g, b)) / tot / 255.0;
        return mx;
    }

    static int Scan(Bitmap small, double sMin, double vMin, double vMax, int[] cnt, double[] sr, double[] sg, double[] sb,
                    out double sumV, out int pixAll)
    {
        int total = 0;
        sumV = 0;
        pixAll = 0;
        for (int y = 0; y < small.Height; y++)
        {
            for (int x = 0; x < small.Width; x++)
            {
                var c = small.GetPixel(x, y);
                int r = c.R, g = c.G, b = c.B;
                int mx = Math.Max(r, Math.Max(g, b));
                int mn = Math.Min(r, Math.Min(g, b));
                if (mx <= 0) continue;
                double v = mx / 255.0;
                sumV += v;
                pixAll++;
                double s = (double)(mx - mn) / mx;
                if (s < sMin || v < vMin || v > vMax) continue;

                double d = mx - mn;
                double h;
                if (d == 0) h = 0;
                else if (mx == r) h = 60.0 * (((g - b) / d) % 6);
                else if (mx == g) h = 60.0 * (((b - r) / d) + 2);
                else h = 60.0 * (((r - g) / d) + 4);
                if (h < 0) h += 360;

                int idx = (int)(h / 5.0); if (idx > 71) idx = 71;
                cnt[idx]++; sr[idx] += r; sg[idx] += g; sb[idx] += b; total++;
            }
        }
        return total;
    }

    // ---- 判无彩：只看色度，不看亮度 ----
    // C*ab 阈值。敷衍（灰）与 Johnny Cash（暗棕）在旧判据下顺序颠倒，
    // 就是因为旧判据掺了亮度。C* 只答「离中性轴多远」，与明暗无关。
    public const double ACHROMATIC_CSTAR = 5.0;

    // sRGB → CIE Lab(D65) → C*ab 色度（0 = 完全中性）
    public static double LabChroma(double r255, double g255, double b255)
    {
        double r = Lin(r255), g = Lin(g255), b = Lin(b255);
        double X = r * 0.4124564 + g * 0.3575761 + b * 0.1804375;
        double Y = r * 0.2126729 + g * 0.7151522 + b * 0.0721750;
        double Z = r * 0.0193339 + g * 0.1191920 + b * 0.9503041;
        double fx = LabF(X / 0.95047), fy = LabF(Y / 1.00000), fz = LabF(Z / 1.08883);
        double a = 500.0 * (fx - fy);
        double bb = 200.0 * (fy - fz);
        return Math.Sqrt(a * a + bb * bb);
    }

    static double Lin(double v)
    {
        double x = v / 255.0;
        return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
    }

    static double LabF(double t)
    {
        return t > 0.008856 ? Math.Pow(t, 1.0 / 3.0) : (7.787 * t + 16.0 / 116.0);
    }

    public static void RgbToHsv(double r, double g, double b, out double h, out double s, out double v)
    {
        double mx = Math.Max(r, Math.Max(g, b));
        double mn = Math.Min(r, Math.Min(g, b));
        double d = mx - mn;
        v = mx / 255.0;
        s = mx == 0 ? 0 : d / mx;
        if (d == 0) { h = 0; return; }
        if (mx == r) h = 60.0 * (((g - b) / d) % 6);
        else if (mx == g) h = 60.0 * (((b - r) / d) + 2);
        else h = 60.0 * (((r - g) / d) + 4);
        if (h < 0) h += 360;
    }

    public static void HsvToRgb(double h, double s, double v, out int R, out int G, out int B)
    {
        double c = v * s;
        double hp = h / 60.0;
        double x = c * (1 - Math.Abs(hp % 2 - 1));
        double r1 = 0, g1 = 0, b1 = 0;
        if (hp < 1) { r1 = c; g1 = x; }
        else if (hp < 2) { r1 = x; g1 = c; }
        else if (hp < 3) { g1 = c; b1 = x; }
        else if (hp < 4) { g1 = x; b1 = c; }
        else if (hp < 5) { r1 = x; b1 = c; }
        else { r1 = c; b1 = x; }
        double m = v - c;
        R = (int)Math.Round((r1 + m) * 255);
        G = (int)Math.Round((g1 + m) * 255);
        B = (int)Math.Round((b1 + m) * 255);
        if (R < 0) R = 0; if (R > 255) R = 255;
        if (G < 0) G = 0; if (G > 255) G = 255;
        if (B < 0) B = 0; if (B > 255) B = 255;
    }
}

