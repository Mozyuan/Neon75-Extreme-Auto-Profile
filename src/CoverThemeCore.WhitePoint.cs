using System;
using System.Drawing;
using System.IO;

public sealed partial class CoverThemeCore
{
    public static void MapToLampWhitePoint(double SR, double SG, double SB, bool achromatic,
                                           out int R, out int G, out int B, out string dbg)
    {
        R = 255; G = 175; B = 120;
        dbg = "";
        if (achromatic) { dbg = "wp:achromatic "; return; }

        // 白点误差 = 三通道增益不一致。这个误差只在「多通道同时发力」时显现：
        // 纯红只点亮 R，完全不受影响；白色三通道全开，错得最多；彩色介于两者之间。
        // 所以校正量必须按饱和度插值：s 越低越接近白，校正越满；s 越高越接近纯色，校正越少。
        // 用满量校正套到彩色上会把 G/B 压光，只剩 R，颜色就灰了。
        //
        // 插值用平方而不是线性（WHITE_CURVE_EXP）。线性在中等饱和度上压得不够，
        // 蓝通道残留偏多，红蓝相撞就在灯上显出「粉」。平方让两端不变（s=0 仍是满量、
        // s=1 仍是不校），中间一路压低，把偏粉收住。
        // 屏幕颜色先做饱和度加深，再进白点校正。
        // 原因：灯的白点是 (255,175,120)，屏幕上一个深暖色（如 (156,93,63)）归一化后
        // 三个通道都接近 0.5，在灯上就是「暗白」——不是算错，是这盏灯的白点比例和
        // 屏幕深暖色的比例撞在了一起。要让它显色，只能把屏幕饱和度推高，
        // 让 R 相对 G/B 占得更狠。端点安全：s=0（白）和 s=1（纯色）都不变。
        // 代价：颜色比封面更艳，这是风格化而不是还原。
        double hh, ss, vv;
        RgbToHsv(SR, SG, SB, out hh, out ss, out vv);
        double satExp = SAT_GAIN_EXP;
        if (vv < DARK_SAT_FROM)
        {
            double dt = 1.0 - vv / DARK_SAT_FROM;
            satExp -= DARK_SAT_BOOST * dt;
            if (satExp < 0.10) satExp = 0.10;
        }
        double sBoosted = satExp >= 0.999 ? ss : Math.Pow(ss, satExp);
        double srcSat0 = ss;   // 屏幕原始饱和度，品红区 B 拉平要用它判权重
        if (sBoosted != ss)
        {
            HsvToRgb(hh, sBoosted, vv, out int br0, out int bg0, out int bb0);
            SR = br0; SG = bg0; SB = bb0;
            ss = sBoosted;
        }

        double fG = Math.Pow(ss, WHITE_CURVE_EXP_G);
        double fB = Math.Pow(ss, WHITE_CURVE_EXP_B);
        double wG = (WHITE_G / 255.0) + (1.0 - WHITE_G / 255.0) * fG;
        double wB = (WHITE_B / 255.0) + (1.0 - WHITE_B / 255.0) * fB;

        double r = SR * (WHITE_R / 255.0);
        double g = SG * wG;
        double b = SB * wB;

        // 白点校正对 G 和 B 的保留率不一样（约 0.93 对 0.67），色相被连带改掉：
        // 蓝主导的颜色里 G 相对抬高，屏幕上的蓝到灯上就成了青。
        // 实测偏移：低饱和蓝/青绿偏青 22~28°，中饱和蓝偏青 6°，高饱和紫偏紫 11°。
        // 校准该决定「这个色相在这盏灯上要多亮、多浓」，色相本身不该被它改。
        // 所以把校正后的 S、V 套回原色相 hh。
        double ch, cs2, cv2;
        RgbToHsv(r, g, b, out ch, out cs2, out cv2);
        if (cs2 > 0.02 && cv2 > 0.02)
        {
            // 绿色在灯上被看成偏蓝（实测两条反馈都指向同一方向）：
            //   Custom Build S2  屏幕 (10,211,120)=155° 灯上 (5,210,115)，数值几乎一致，
            //                    用户仍说「明显偏蓝」
            //   My Jealousy      灯 156°，用户说「可以再绿一点」
            // 两条都是高饱和的青绿，用户对蓝绿的区分本来就弱，实际看到的就是偏蓝。
            // 所以把 120° 以上的绿往 120° 收一点。收敛量按饱和度加权：
            // 高饱和的绿（画面主色就是这块绿）收得多，淡青绿底（王菲唱遊那种）几乎不动，
            // 否则淡彩底会被推成一块真绿，反而失真。
            double hFix = HueKeep(ch, hh, ss);
            // 收敛强度是一条连续的斜坡，没有任何硬边界：
            //   色相 120° 以下不收（本来就不是青绿）
            //   120°~175° 全量收
            //   175°~180° 线性衰减到 0
            // 没有这最后 5° 的衰减，179.9° 会被收成 129°、180.1° 却纹丝不动，
            // 差 0.2° 的两个颜色在灯上完全不同，这是最典型的不连续。
            if (hh > GREEN_FIX_TARGET && hh < 180.0 + GREEN_FIX_FADE)
            {
                double w = (cs2 - GREEN_FIX_SAT_FLOOR) / (GREEN_FIX_SAT_FULL - GREEN_FIX_SAT_FLOOR);
                if (w < 0.0) w = 0.0; else if (w > 1.0) w = 1.0;
                double fade = 1.0;
                double edge = 180.0 - GREEN_FIX_FADE;
                if (hh > edge)
                {
                    fade = (180.0 - hh) / GREEN_FIX_FADE;
                    if (fade < 0.0) fade = 0.0;
                }
                hFix = GREEN_FIX_TARGET + (hh - GREEN_FIX_TARGET) * (1.0 - GREEN_FIX_MAX * w * fade);
            }
            HsvToRgb(hFix, cs2, cv2, out int hr2, out int hg2, out int hb2);
            r = hr2; g = hg2; b = hb2;
        }

        // 灯能掺白、不能变暗，极低亮度会被顶起来看不清，所以给暗色一个亮度地板。
        // 这一步是等比放大，三通道比例不变，白点校正出来的色相关系不会被破坏。
        //
        // 判据必须用「校正前的原色亮度」，不能用校正后的数值：
        // 白点校正会把 G/B 按通道效率压下去，一个本来很亮的蓝 (103,165,251) 压完只剩
        // (103,113,118)，数值上像是暗色，实际原色 V=0.98。用地板去救它等于给亮色
        // 白加一档亮度，颜色就变浅了。
        double srcMax = Math.Max(SR, Math.Max(SG, SB));
        double mx = Math.Max(r, Math.Max(g, b));
        if (srcMax > 0.0 && srcMax < 199.0 && mx < 199.0 && mx > 0.0)
        {
            double k = (mx + (199.0 - mx) * 0.75) / mx;
            r *= k; g *= k; b *= k;
        }

        // B 杂质收缩：见 B_REC 的说明。
        // 必须放在亮度地板之后：地板是等比缩放、不改三通道比例，
        // 而这一步专门改比例，所以要压在链条最末尾。
        //
        // 再乘一个饱和度权重（B_REC_SAT_POW）：不加这一项，米白、暖白这类低饱和色
        // 的 B/max 也不高，会被一起压掉，结果暖白变土黄——
        //   Brian Eno Ambient 1  灯 232,230,71  → 50（232,230,50 已经很黄）
        //   Fleetwood Mac Rumours 灯 249,228,94 → 72
        // 「白该多冷」是白点的职责，已经由上面的白点曲线管了；
        // 这一步只管「彩色里的杂质」。所以用饱和度把两种职责分开：
        //   s→0（白/米白）系数→0，完全不动
        //   s→1（纯色）  系数→1，全量收缩
        double mxAll = Math.Max(r, Math.Max(g, b));
        if (mxAll > 1.0)
        {
            double bRatio = b / mxAll;
            double sNow;
            {
                double mxT = Math.Max(r, Math.Max(g, b));
                double mnT = Math.Min(r, Math.Min(g, b));
                sNow = mxT > 0 ? (mxT - mnT) / mxT : 0.0;
            }
            double fRec = 1.0 - B_REC * Math.Pow(1.0 - bRatio, B_REC_POW) * Math.Pow(sNow, B_REC_SAT_POW);
            b *= fRec;
        }

        // 低饱和暖区提纯：见 PINK_PURE_SAT 的说明。
        // 必须放在 B 收缩之后：收缩是按通道比例压 B 的，先提纯再收缩会把刚补上来的 B
        // 又压回去（piki 实测 244,86,86 被压成 244,98,76，反而偏橙）。
        // 用余弦核做色相权重（中心 345°，无硬区间，接缝处权重自然归零），
        // 再用一条斜坡做饱和度权重（S 越高越不需要提，超过目标完全不介入）。
        {
            double hP, sP, vP;
            RgbToHsv(r, g, b, out hP, out sP, out vP);
            double dP = Math.Abs(hP - PINK_PURE_HUE);
            if (dP > 180.0) dP = 360.0 - dP;
            double wHue = 0.0;
            if (dP < PINK_PURE_WIDTH)
                wHue = Math.Sqrt(0.5 * (1.0 + Math.Cos(Math.PI * dP / PINK_PURE_WIDTH)));
            double wSat = (PINK_PURE_SAT_ZERO - sP) / (PINK_PURE_SAT_ZERO - PINK_PURE_SAT_FULL);
            if (wSat < 0.0) wSat = 0.0; else if (wSat > 1.0) wSat = 1.0;
            double wPink = wHue * wSat;
            if (wPink > 0.001 && sP < PINK_PURE_SAT)
            {
                double sNew = sP + (PINK_PURE_SAT - sP) * wPink;
                HsvToRgb(hP, sNew, vP, out int pr, out int pg, out int pb);
                r = pr; g = pg; b = pb;
            }
        }

        // 品红区 B 拉平：见 PINK_GB_RATIO 的说明。
        // 判据只看一件事：B 有没有高过 G。只有 B 高过 G 才会落进紫区，
        // 所以权重直接用 (b-g)/b —— B 恰好等于 G 时权重为 0，接缝处自然归零，
        // 不需要任何区间判断。再乘同一条余弦核（中心 345°），离开品红区就完全不介入。
        {
            double hGB, sGB, vGB;
            RgbToHsv(r, g, b, out hGB, out sGB, out vGB);
            if (PINK_GB_ENABLE && b > g && b > 1.0 && sGB > 0.02)
            {
                double dGB = Math.Abs(hGB - PINK_PURE_HUE);
                if (dGB > 180.0) dGB = 360.0 - dGB;
                if (dGB < PINK_GB_WIDTH)
                {
                    double wHueGB = Math.Pow(0.5 * (1.0 + Math.Cos(Math.PI * dGB / PINK_GB_WIDTH)), 0.5);
                    double over = (b - g) / b;
                    if (over > PINK_GB_OVERCUT) over = PINK_GB_OVERCUT;
                    // 屏幕原始饱和度越高，越可能是「本来就是紫」，不该拉平。
                    // 3 Strikes (S=0.82)、MONTAGEM SOLITARIA (S=0.65) 这类属于真紫，
                    // 拉平会把整张封面改成红色；率真浅粉（S<0.6）才需要救。
                    double wSatGB = (PINK_GB_SRC_SAT_ZERO - srcSat0) / (PINK_GB_SRC_SAT_ZERO - PINK_GB_SRC_SAT_FULL);
                    if (wSatGB < 0.0) wSatGB = 0.0; else if (wSatGB > 1.0) wSatGB = 1.0;
                    double wGB = wHueGB * (over / PINK_GB_OVERCUT) * wSatGB;
                    if (wGB > 0.001)
                    {
                        double mGB = (g + b) * 0.5;
                        g = g + (mGB - g) * wGB;
                        b = b + (mGB * PINK_GB_RATIO - b) * wGB;
                    }
                }
            }
        }

        R = Clamp255(r); G = Clamp255(g); B = Clamp255(b);
        dbg = string.Format("wp {0:F0},{1:F0},{2:F0} ", r, g, b);
    }

    // 「同一个颜色，取它浅一点的地方」。
    // 段内面积平均（rsum/wsum）按像素个数加权，暗部像素多就把整段亮度拖下来：
    // 一个深紫封面输出 V=0.28，送到灯上就是一块发暗的紫，用户看到的不是「紫」而是「暗」。
    // 而这一段里往往同时存在这个颜色的亮面（受光面、渐变上半部），色相与它完全一致，
    // 只是明度更高。所以暗色簇不取平均，取「该簇亮度分布的高分位」那一批像素的平均色：
    // 色相不动，只把取样位置往亮处挪。
    //
    // 只在簇平均亮度低于 BRIGHT_PICK_V 时才做：亮封面本来就不暗，动了会整体发白。
    // 分位不能取太高（如 0.95），那会摸到高光镜面反射，色相会往白跑；
    // 0.70 落在「这个颜色的亮部」而不是「高光」上。
    public static double BRIGHT_PICK_V = 0.45;
    public const double BRIGHT_PICK_PCT = 0.70;

    static void RefineBrightColor(Bitmap img, double hueLo, double hueHi, double minSat,
                                  double pct, out double rr, out double gg, out double bb, out int n)
    {
        int cap = img.Width * img.Height;
        var vr = new double[cap]; var vg = new double[cap]; var vb = new double[cap];
        var vv = new double[cap];
        int m = 0;
        bool fullRing = (hueHi - hueLo) < 0.001 && (hueHi - hueLo) > -0.001;
        bool wrap = !fullRing && hueLo > hueHi;
        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                Color c = img.GetPixel(x, y);
                double hh, ss, v;
                RgbToHsv(c.R, c.G, c.B, out hh, out ss, out v);
                if (v < 0.10) continue;
                if (ss < minSat) continue;
                bool inRange;
                if (fullRing) inRange = true;
                else if (wrap) inRange = hh >= hueLo || hh <= hueHi;
                else inRange = hh >= hueLo && hh <= hueHi;
                if (!inRange) continue;
                vr[m] = c.R; vg[m] = c.G; vb[m] = c.B; vv[m] = v; m++;
            }
        }
        rr = 0; gg = 0; bb = 0; n = 0;
        if (m == 0) return;

        var sorted = new double[m];
        Array.Copy(vv, sorted, m);
        Array.Sort(sorted);
        int idx = (int)Math.Floor((m - 1) * pct);
        if (idx < 0) idx = 0;
        double thr = sorted[idx];

        double rs = 0, gs = 0, bs = 0; int k = 0;
        for (int i = 0; i < m; i++)
        {
            if (vv[i] < thr) continue;
            rs += vr[i]; gs += vg[i]; bs += vb[i]; k++;
        }
        if (k > 0) { rr = rs / k; gg = gs / k; bb = bs / k; }
        n = k;
    }

    // 暗调封面的「代表性颜色」：段内面积平均会把最鲜明的像素和周围的暗浊像素混在一起，
    // 亮度被拉低、饱和度被摊平，送到灯上就显得不够浓。
    // 这里在选中段的色相范围里只保留饱和度不低于段平均值的那一半像素，再等权平均，
    // 得到的是"画面上真正扎眼的那个颜色"。
    // 只用于暗调分支：亮调封面的平均色本来就对应大面积色块，不需要提纯。
    static void RefineDarkColor(Bitmap img, double hueLo, double hueHi, double minSat,
                                out double rr, out double gg, out double bb, out int n)
    {
        double rs = 0, gs = 0, bs = 0;
        n = 0;
        bool fullRing = (hueHi - hueLo) < 0.001 && (hueHi - hueLo) > -0.001;
        bool wrap = !fullRing && hueLo > hueHi;
        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                Color c = img.GetPixel(x, y);
                double hh, ss, vv;
                RgbToHsv(c.R, c.G, c.B, out hh, out ss, out vv);
                if (vv < 0.10) continue;
                if (ss < minSat) continue;
                bool inRange;
                if (fullRing) inRange = true;
                else if (wrap) inRange = hh >= hueLo || hh <= hueHi;
                else inRange = hh >= hueLo && hh <= hueHi;
                if (!inRange) continue;
                rs += c.R; gs += c.G; bs += c.B; n++;
            }
        }
        if (n > 0) { rr = rs / n; gg = gs / n; bb = bs / n; }
        else { rr = 0; gg = 0; bb = 0; }
    }

    static int Clamp255(double x)
    {
        if (x < 0.0) return 0;
        if (x > 255.0) return 255;
        return (int)Math.Round(x);
    }
}

