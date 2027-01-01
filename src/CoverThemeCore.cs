using System;
using System.Drawing;
using System.IO;

public sealed partial class CoverThemeCore
{
    // ---- 为 LED 设计的取色 ----
    public static bool ExtractLedColor(byte[] jpg, out int R, out int G, out int B, out string dbg)
    {
        int sr0, sg0, sb0;
        return ExtractLedColor(jpg, out R, out G, out B, out sr0, out sg0, out sb0, out dbg);
    }

    // SR/SG/SB = 从封面上直接量到的原始主色，没做任何灯光补偿。
    // 用于在屏幕上对照「封面本来是什么颜色」与「最终发给灯是什么颜色」。
    // 第一步：从封面选出主题色。只回答「这张画面的颜色信息落在哪」，不做任何灯光补偿。
    // achromatic = true 表示这张封面没有可用颜色（黑白、灰调），此时 SR/SG/SB 恒为纯白。
    public static bool ExtractScreenColorF(byte[] jpg, out double SR, out double SG, out double SB,
                                           out bool achromatic, out string dbg)
    {
        SR = SG = SB = 0;
        achromatic = false;
        dbg = "";
        try
        {
            using (var ms = new MemoryStream(jpg))
            using (var bmp = new Bitmap(ms))
            using (var small = new Bitmap(bmp, new Size(64, 64)))
            {
                var cnt = new int[NBUCKET];
                var sr = new double[NBUCKET]; var sg = new double[NBUCKET]; var sb = new double[NBUCKET];
                double sumV = 0; int pixAll = 0;

                // 亮度上限放到 1.0：原先卡 0.93 会把浅天蓝、浅黄这类亮色整体排除，
                // 导致候选里只剩暗色，选色时就偏向难处理的暗调。白色靠 sMin 过滤，不需要靠 vMax 挡。
                // ① 先找平涂大色块：唱片封面最常见就是一大块底色加一个元素，
                //    这种封面的主题色就是那块底色，不该拿全图去平均。
                // 暗调封面（整张压暗、大面积暗部）的平坦块往往就是那块暗底。
                // 它的识别点在暗底之上那一小块亮色，交给下面的暗调分支按「最鲜明」取才对，
                // 不能让 flat 用一个暗色块把它短路掉。
                double preV = 0; int preAll = 0, preDark = 0;
                for (int py = 0; py < 64; py++)
                {
                    for (int px = 0; px < 64; px++)
                    {
                        Color pc = small.GetPixel(px, py);
                        double pv2 = Math.Max(pc.R, Math.Max(pc.G, pc.B)) / 255.0;
                        preV += pv2; preAll++;
                        if (pv2 < 0.25) preDark++;
                    }
                }
                bool darkPre = preAll > 0 && (preV / preAll) < 0.32
                               && ((double)preDark / preAll) > 0.30;

                int fR, fG, fB; double fRatio, fBig, fSat;
                // 平坦色块够格当主题色，有两种情形，对应两种不同的封面：
                //   A 画面本身就是一块块平涂拼起来的（插画、绘画、拼贴）：
                //     没有哪一块特别大，但整片平涂区域加起来不少。此时平坦块总量过 6% 就成立。
                //   B 一整片淡底色铺开（藕粉、米白、淡青）：饱和度只有 0.04~0.10，
                //     但它是画面的底，必须自己占够 15% 才算，否则就是边角上的一小块浅色。
                bool haveFlat = DetectFlatBlock(small, out fR, out fG, out fB, out fRatio, out fBig, out fSat)
                                && ((fSat >= 0.18 && fRatio >= 0.06) || (fSat >= 0.03 && fBig >= 0.15));
                if (NOFLAT_TEST) haveFlat = false;
                if (haveFlat && darkPre) { haveFlat = false; dbg += "darkPre "; }
                dbg += string.Format("flatchk(总{0:F0}% 大{1:F0}% s{2:F2}) ", fRatio * 100, fBig * 100, fSat);

                double rr = 0, gg = 0, bb = 0;
                {
                int n1 = Scan(small, 0.12, 0.20, 1.00, cnt, sr, sg, sb, out sumV, out pixAll);
                // 判断这一档是否真摸到了主色。两条任一成立都算没摸到：
                //   1) 覆盖率不到 2% —— 只是零星噪点
                //   2) 摸到的东西比画面整体暗得多 —— 画面明明很亮，却只收到暗部
                // 奶油米白、浅米粉这类底色饱和度只有 0.05~0.10，过不了严格档的 s≥0.12，
                // 于是几十个衣服边缘的暗点就顶掉了占画面七成的底色。
                // Rumours：严格档收 1.2%、次档收 5.5%，拿到的都是人物衣服暗部；
                // 兜底档能收到 72.3% 的奶油米白。Khalid 同理。
                double avgVAll = pixAll > 0 ? sumV / pixAll : 0;
                bool missed = n1 * 50 < pixAll || (n1 > 0 && MeanV(cnt, sr, sg, sb, n1) < avgVAll * 0.6);
                if (!missed) dbg += "strict n=" + n1 + " ";
                if (missed)
                {
                    cnt = new int[NBUCKET]; sr = new double[NBUCKET]; sg = new double[NBUCKET]; sb = new double[NBUCKET];
                    int n2 = Scan(small, 0.10, 0.12, 1.00, cnt, sr, sg, sb, out sumV, out pixAll);
                    dbg = "relaxed n=" + n2 + " ";
                    n1 = n2;
                    avgVAll = pixAll > 0 ? sumV / pixAll : 0;
                    if (n2 * 50 < pixAll || (n2 > 0 && MeanV(cnt, sr, sg, sb, n2) < avgVAll * 0.6))
                    {
                        // 第三轮：放开亮度上限，专捞浅粉/浅黄/浅蓝这类高亮低饱和色
                        cnt = new int[NBUCKET]; sr = new double[NBUCKET]; sg = new double[NBUCKET]; sb = new double[NBUCKET];
                        int n3 = Scan(small, 0.03, 0.50, 1.01, cnt, sr, sg, sb, out sumV, out pixAll);
                        dbg = "highkey n=" + n3 + " ";
                        n1 = n3;
                    }
                }

                // ---- 选色：在色相直方图上找峰 ----
                // 72 格（每格 5°）只当统计刻度，真正的分界由数据自己决定：
                //   峰 = 一种颜色在画面里的密集处，峰的位置就是这个颜色的色相
                //   谷 = 两种颜色之间的稀疏处，也就是它们的天然分界
                // 固定格边界的做法会把同一个颜色切碎（正红跨 0°、玫红能跨 40°），
                // 每半都不够大；找峰则完全不受格子落在哪里的影响。
                const int NB = NBUCKET;
                var sm = new double[NB];
                double tot = 0;
                for (int i = 0; i < NB; i++)
                {
                    sm[i] = (cnt[(i + NB - 1) % NB] + 2.0 * cnt[i] + cnt[(i + 1) % NB]) / 4.0;
                    tot += cnt[i];
                }

                // 局部极大：±3 格（±15°）内没有比它更高的，才算一座峰。
                // 这个窗口保证两座峰至少隔 4 格（20°），本身就够区分不同颜色，
                // 不需要再做合并。
                var peaks = new int[NB];
                int peakN = 0;
                for (int i = 0; i < NB; i++)
                {
                    if (sm[i] <= 0) continue;
                    bool isPeak = true;
                    for (int d = -3; d <= 3; d++)
                    {
                        if (d == 0) continue;
                        if (sm[(i + d + NB) % NB] > sm[i]) { isPeak = false; break; }
                    }
                    if (isPeak) peaks[peakN++] = i;
                }

                int best = -1;
                double bestScore = -1, bestR = 0, bestG = 0, bestB = 0, bestWsum = 0;
                int bestLo = 0, bestHi = 0;
                double bestSat = 0;
                double avgV = pixAll > 0 ? sumV / pixAll : 0;
                bool darkScene = avgV < 0.32 && n1 > 0 && (double)n1 / Math.Max(pixAll, 1) > 0.30;

                for (int pi = 0; pi < peakN; pi++)
                {
                    int pk = peaks[pi];
                    // 从峰往两侧走到最近的谷，谷之间这一段才是一种颜色的真实范围。
                    // 峰高只反映最密集的那一格：颜色分布宽（金面罩有高光也有阴影）时峰就很矮，
                    // 拿它当面积会低估整块颜色的分量。谷才是两种颜色的分界，也正是用户说的分组依据。
                    int lo = pk, hi = pk;
                    for (int step = 0; step < NB - 1; step++)
                    {
                        int prev = (lo + NB - 1) % NB;
                        if (sm[prev] >= sm[lo]) break;
                        lo = prev;
                    }
                    for (int step = 0; step < NB - 1; step++)
                    {
                        int nxt = (hi + 1) % NB;
                        if (sm[nxt] >= sm[hi]) break;
                        hi = nxt;
                    }
                    // 峰周围整段（谷到谷）求和：这里的总和是这种颜色的面积，
                    // 这段内的加权平均是它的实际 RGB。峰的位置决定它算哪种颜色，
                    // 整段决定它有多大、具体是什么色。
                    double wsum = 0, rsum = 0, gsum = 0, bsum = 0;
                    {
                        int cur = lo;
                        for (int step = 0; step < NB; step++)
                        {
                            if (cnt[cur] > 0) { wsum += cnt[cur]; rsum += sr[cur]; gsum += sg[cur]; bsum += sb[cur]; }
                            if (cur == hi) break;
                            cur = (cur + 1) % NB;
                        }
                    }
                    if (wsum < 8) continue;
                    double cr = rsum / wsum, cg = gsum / wsum, cb = bsum / wsum;
                    double chh, cs, cv;
                    RgbToHsv(cr, cg, cb, out chh, out cs, out cv);
                    if (cv < 0.25) continue;          // 几乎全黑的峰不算颜色

                    // 评分用的量必须锁在「面积加权平均」上，先存下来。
                    // 面积（wsum，谷到谷的像素总和）是选色的基础判据：
                    // 哪块颜色占的画面多，它就是主色。提亮是「同一块颜色里取哪一点」的事，
                    // 发生在选中之后，绝不能反过来影响「该选哪块」——
                    // 否则一块小而亮的区域会因为变亮而在评分里赢过大面积的主色，选色就跑偏了。
                    double scoreCs = cs, scoreCv = cv;

                    // 暗色簇改取「同一个颜色的亮部」：色相不动，取样位置往亮处挪。
                    // 判据用提亮前的 cv，所以不会把本来不合格的暗峰救回来（不引入新的候选）。
                    //
                    // 范围必须收窄到「峰 ± 3 桶（15°）」，不能用整段 lo~hi：
                    // 段是两个谷之间的全部色相，宽的时候能跨几十度，
                    // 直接拿它去扫亮部会捞到别的颜色（实测 M83 暗红里扫出了暗蓝）。
                    // 饱和度也要有个下限：低饱和的亮像素色相本身不稳定（近白处色相是噪声）。
                    if (cv < BRIGHT_PICK_V)
                    {
                        double bLo = ((pk - 3 + NB) % NB) * 5.0;
                        double bHi = (((pk + 3) % NB) * 5.0 + 5.0) % 360.0;
                        double minS = cs * 0.4; if (minS < 0.15) minS = 0.15;
                        double ar, ag, ab; int an;
                        RefineBrightColor(small, bLo, bHi, minS, BRIGHT_PICK_PCT, out ar, out ag, out ab, out an);
                        if (an >= 40)
                        {
                            double nh, ns, nv;
                            RgbToHsv(ar, ag, ab, out nh, out ns, out nv);
                            // 保险：提亮后若没更亮、或色相跑出峰范围，就当没做
                            double hd = nh - chh;
                            while (hd > 180) hd -= 360;
                            while (hd < -180) hd += 360;
                            if (nv > cv + 0.02 && Math.Abs(hd) <= 20.0)
                            {
                                cr = ar; cg = ag; cb = ab;
                                RgbToHsv(cr, cg, cb, out chh, out cs, out cv);
                                dbg += "bright" + an + " ";
                            }
                        }
                    }

                    double score;
                    if (darkScene)
                        score = scoreCs;               // 暗调封面：只要最鲜明的那一块
                    else
                    {
                        // 面积（谷到谷的像素总和）× 饱和度 = 色彩量，决定它是不是这张图的主色。
                        // 饱和度取 0.75 次方：感知强度对物理量是亚线性的（幂律），
                        // 一次方会让「淡色大片」被「浓色小块」压掉——Katy Perry 的粉云占画面六成
                        // （S=0.15）、蓝天只占顶部一条（S=0.49），一次方时蓝赢，0.75 次方时粉赢。
                        // 亮度只做温和修正（映射到 0.5~1.0）：用来压掉真正暗的颜色，
                        // 不在 0.72 / 0.77 这种肉眼无差的差别上分胜负。
                        score = wsum * Math.Pow(scoreCs, SAT_POW) * (0.5 + 0.5 * scoreCv);
                        if (scoreCv < 0.35) score *= 0.5 + 0.5 * (scoreCv / 0.35);
                    }
                    dbg += string.Format("[{0}°:m{1:F0} s{2:F2} v{3:F2} sc{4:F0}] ",
                        (int)Math.Round(pk * 5.0) % 360, wsum, cs, cv, score);
                    if (score > bestScore) { bestScore = score; best = pk; bestR = cr; bestG = cg; bestB = cb; bestWsum = wsum; bestLo = lo; bestHi = hi; bestSat = cs; }
                }
                if (darkScene) dbg += "dark ";

                if (best < 0 && !haveFlat)
                {
                    // 一座峰都立不住，也没有平坦块：这张封面没有可用颜色。
                    // 这里只下这个判断，具体在灯上发什么由第二步决定。
                    SR = 255; SG = 255; SB = 255;
                    achromatic = true;
                    dbg += "-> no color";
                    return true;
                }

                // 平坦块和峰谷是两种不同的候选，不能一有一无就短路。
                //   平坦块的优势：大片平涂底色（米白、淡青）不会有渐变，量化簇很干净
                //   峰谷的优势：带渐变的区域（光照、天空）根本进不了平坦块判定，
                //               但它们在直方图上同样是一座完整的峰
                // 两者的面积都按"占全图比例"折算，谁大用谁。
                double peakRatio = best >= 0 ? bestWsum / Math.Max(pixAll, 1) : 0;
                bool useFlat = haveFlat && (best < 0 || fRatio >= peakRatio);

                if (useFlat)
                {
                    rr = fR; gg = fG; bb = fB;
                    dbg += "flat" + (int)Math.Round(fRatio * 100) + "%(vs峰" + (int)Math.Round(peakRatio * 100) + "%) ";
                }
                else
                {
                    rr = bestR; gg = bestG; bb = bestB;
                    // 暗调封面按「最鲜明」选了这一段，输出却用整段的面积平均，
                    // 最扎眼的那个颜色会被段里的暗浊像素拉平（紫色的浓度、绿色的纯度都掉）。
                    // 所以在这一段的色相范围里再筛一次：只留饱和度不低于段平均的那一半，
                    // 等权平均。段内像素太少的就退回原值。
                    if (darkScene && best >= 0)
                    {
                        double hlo = (bestLo * 5.0) % 360.0;
                        double hhi = (bestHi * 5.0 + 5.0) % 360.0;
                        double rrr, rgg, rbb; int rn;
                        RefineDarkColor(small, hlo, hhi, bestSat, out rrr, out rgg, out rbb, out rn);
                        if (rn >= 40) { rr = rrr; gg = rgg; bb = rbb; dbg += "refine" + rn + " "; }
                        else dbg += "refine" + rn + "(keep) ";
                    }
                    dbg += "peak" + ((int)Math.Round(best * 5.0) % 360) + " "; 
                }
                SR = rr; SG = gg; SB = bb;
                }
                double h, s, v;
                RgbToHsv(rr, gg, bb, out h, out s, out v);
                double cstar = LabChroma(rr, gg, bb);
                dbg += string.Format("H={0:F0} S={1:F2} V={2:F2} Cab={3:F1} ", h, s, v, cstar);

                // 这张封面到底有没有颜色，是取色层的事，与灯无关。
                // 判据必须只看色度，不能掺亮度：亮度惩罚是「暗色在灯上不明显」的顾虑，
                // 那属于校准层。混进来会让暗彩封面（Currents 暗紫、Johnny Cash 暗棕）
                // 比真正无彩的灰照片（敷衍）算得更「无彩」，判断直接颠倒。
                // 用 CIE Lab 的 C*ab：与 L* 正交，只回答「这个颜色离中性轴多远」。
                if (cstar < ACHROMATIC_CSTAR)
                {
                    SR = 255; SG = 255; SB = 255;
                    achromatic = true;
                    dbg += "-> no color ";
                }
                return true;
            }
        }
        catch (Exception ex) { dbg = "extract:" + ex.Message; return false; }
    }

    // 第二步：把屏幕原色映射成要发给灯的 RGB。
    // 这一层只回答「这个颜色在灯上怎么发才不走样」，不参与决定取哪个颜色。
    // 分开的好处：取色对不对可以单独验证，补偿怎么调也不会反过来影响取色结果。
    // 第二步：把屏幕原色映射成要发给灯的 RGB。
    //
    // 这一层只回答「这个颜色在灯上怎么发才不走样」，不参与决定取哪个颜色。
    //
    // 核心事实：这盏灯的三通道效率并不相等。发 (255,175,120) 观感才是白，
    // 说明 B 通道效率最高、G 次之、R 最低。纯红 (255,0,0) 只点亮 R 一个通道，
    // 完全不经过白点，所以它一直是准的；只要掺进第二、第三个通道，就会带着这个
    // 偏掉的白一起走，掺得越多偏得越狠。
    //
    // 所以偏差的源头是白点，不是某个单色不纯。旧的 gDiv 按色相分区压绿，等于
    // 只给红区打了块补丁，青蓝紫区完全没有对应校正，同一个病在那边表现成
    // 「淡青变米色」，靠的是另一套掺白补丁。两套补丁各自近似同一个全局问题。
    //
    // 正确做法是按通道效率反比缩放：R 原样、G × 175/255、B × 120/255。
    // 这样白 (255,255,255) 落成 (255,175,120)，纯红不动。这个操作是保亮度的：
    // G=175 在灯上的视觉强度恰好等于 R=255，所以整体明暗关系不变。
    public static void MapToLamp(double SR, double SG, double SB, bool achromatic,
                                 out int R, out int G, out int B, out string dbg)
    {
        if (UseWhitePointModel)
            MapToLampWhitePoint(SR, SG, SB, achromatic, out R, out G, out B, out dbg);
        else
            MapToLampLegacy(SR, SG, SB, achromatic, out R, out G, out B, out dbg);
    }

    // true = 白点校正模型（当前基线）；false = 旧的分区压绿 + 掺白
    public static bool UseWhitePointModel = true;

    // 试验开关：临时关掉平坦色块分支，验证峰谷能否独立处理这类封面
    public static bool NOFLAT_TEST = false;

    // 选色评分里的饱和度指数。
    // 面积决定"这种颜色在这张图里占多大分量"，饱和度只用来微调：
    //   MGMT 封面紫天占 34%、红裤占 23%，饱和 0.22 对 0.60——指数 0.75 时红翻盘（错），
    //   Katy Perry 粉云占 60%、蓝天 11%，饱和 0.15 对 0.49——指数超过 0.86 时蓝翻盘（错）。
    // 两边的允许上限取交集，0.4 同时满足。
    public static double SAT_POW = 0.4;

    // 色相直方图的分辨率：72 格，每格 5°。
    // 这里只当"统计刻度"用，不当分类边界——真正的分界由直方图自己找（峰与谷），
    // 而不是由格子边界决定。固定边界会把同一个颜色切在两格之间，每半都不够大。
    public const int NBUCKET = 72;

    // 实测白点：发这个值在灯上观感为中性白。
    // 注意这不是「LED 裸灯的中性白」，而是「装在这把键盘上、经过粉色轴体反射后」
    // 看起来是中性的值。粉色轴体会把白染暖，所以白点必须往冷侧（G/B 偏高）补。
    // 2026-12-29 由 (255,175,120) 上调至 (255,183,133)：原值在键盘上偏红。
    // 同日经灯上目视微调，B 再收 3 点定为 (255,183,130)：133 时仍略带蓝，130 目视为中性。
    // 注意白点偏差不是单一原因造成的（轴体染色只是其一），白点数值本身也须独立校准。
    public const double WHITE_R = 255.0, WHITE_G = 183.0, WHITE_B = 130.0;

    // 白点校正量随饱和度的增长指数，G 与 B 分开定。
    // 白点 (255,175,120) 里 B 的偏差（53%）远大于 G（31%），两条通道对「饱和度」的反应不一样：
    //   B 用 >1 的指数，饱和度一高就少压，把「发粉」收住（粉 = 红+蓝）
    //   G 用 <1 的指数，衰减得慢，保住「不灰不紫」（青蓝靠 G，暖色的中和也靠 G）
    // 端点不变：s=0 → 满量校正（白仍准），s=1 → 不校（纯色不动）。
    public static double WHITE_CURVE_EXP_G = 0.5;
    public static double WHITE_CURVE_EXP_B = 2.0;

    // 低饱和暖区提纯。
    // 越接近白的封面，白点校正压得越狠：piki 屏幕 S=0.061，出来 S=0.52，
    // G/B 已经对齐（1.03）但整体不够纯，灯上像「灰粉」而不是「粉」。
    // 同一批低饱和样本呈单调规律：S=0.061→0.52、0.10→0.57、0.15→0.61。
    // 实测灯能做的最小「看得出是粉」的浓度约 S=0.65（255,90,90 那一档，
    // 再往上加 G/B 就发白、开始往淡紫漂）。
    // 所以这里只做一件事：把低饱和暖色的 S 往 PINK_PURE_SAT 提，不碰色相、不碰亮度。
    // 只在暖色相附近生效，且随饱和度升高而退出，高于目标的颜色完全不受影响。
    public static double PINK_PURE_SAT = 0.66;
    public static double PINK_PURE_HUE = 345.0;
    public static double PINK_PURE_WIDTH = 60.0;
    public static double PINK_PURE_SAT_FULL = 0.60;
    public static double PINK_PURE_SAT_ZERO = 0.75;

    // 品红区 B 拉平。实测结论：灯上「粉」和「紫」的区别不在饱和度也不在亮度，
    // 而在 B 有没有超过 G：
    //   用户认可的三个粉  255,55,55 (G/B=1.00)、255,90,90 (1.00)、piki 244,106,87 (1.22)
    //   被叫「淡紫」的    196,42,89 (G/B=0.47)、255,55,80 (0.69)
    // 也就是只要 B 明显高过 G，灯上就落进紫区，怎么提亮都救不回来。
    // 而且 R 越低这个效应越强：G+B 在总光通量里占比变大，B 的紫更显眼。
    // 所以对「B 已经超过 G」的低饱和暖色，把 G/B 拉到中点、并让 B 落在 G 的
    // PINK_GB_RATIO 上（R 越接近满，这个比例越接近 1）。
    // B 本来就不超过 G 的颜色（如 piki）权重为 0，完全不参与。
    public static double PINK_GB_RATIO = 0.85;
    public static double PINK_GB_SRC_SAT_FULL = 0.60;
    public static double PINK_GB_SRC_SAT_ZERO = 0.80;
    public static double PINK_GB_WIDTH = 45.0;
    public static double PINK_GB_OVERCUT = 0.30;
    public static bool PINK_GB_ENABLE = true;

    // B 通道杂质收缩：B' = B * (1 - B_REC * (1 - B/max)^B_REC_POW)
    //
    // 37 条真机反馈里最一致的一条规律：用户嫌「偏粉」「偏紫」「不够纯」的颜色，
    // 灯色与屏幕色的色相差几乎都是 0，但 B/R 比值偏高。
    //   Seven         灯 193,0,1    B/R=0.005  「挺红的」「没啥问题」
    //   shadow dance  灯 236,17,14  B/R=0.06   「还可以更纯的红」
    //   サイサキ      灯 214,30,45  B/R=0.21   「可以更红」
    //   RUNNING FOR   灯 185,29,46  B/R=0.25   「可以更红」
    //   Awake Now     灯 215,23,88  B/R=0.41   「纯纯浅紫」
    // 即：B/R 超过 0.1 开始被嫌不纯，过 0.4 直接被叫紫。色相是对的，是色度被 B 稀释了。
    //
    // 但 B 在红色里是杂质（红+蓝=洋红），在蓝色里是本体，不能一刀切压。
    // 判据取 B 在自身三通道中的占比：
    //   B 是最大通道 → 占比 1 → 收缩量 0（纯蓝、蓝绿完全不动）
    //   B 被稀释得越多 → 占比越小 → 收缩越狠（红色、橙色、黄绿）
    // 单参数、连续、无色相分区。端点天然安全：灰/白/蓝都不受影响。
    //
    // 同时解释了另外两类抱怨的一半：
    //   橙金系「偏白」——B 与 G 在稀释橙色，B 压掉后颜色立起来
    //   紫系「不够浓」——紫是 R+B，B 本来够，缺的是 R（此步不动，另议）
    public static double B_REC = 0.6;
    public static double B_REC_POW = 2.0;
    public static double B_REC_SAT_POW = 1.5;

    // 饱和度加深指数：s' = s^k。1 = 不加深；越小加深越狠（0.5 ≈ 平方根）。
    // 这盏灯对中低饱和暖色几乎无能为力（会发暗白），加深是唯一能让它显色的手段。
    public static double SAT_GAIN_EXP = 0.45;

    // 暗色的额外饱和度补偿。    // 原因：暗色上灯必须先提亮（见下面的亮度地板），提亮会把颜色「稀释」——
    // 数学上 S 不变，但发光体亮起来之后，同样的 S 看起来就是淡。
    // MONTAGEM 486 那张紫色封面 S=0.59 V=0.38，提亮后用户仍觉得「紫色不够浓」，
    // 就是这个稀释。所以提亮幅度越大，饱和度要多补一点。
    // 只补 V 低于阈值的暗色；亮色的观感本来就正常，不需要动。
    public static double DARK_SAT_FROM = 0.55;
    public static double DARK_SAT_BOOST = 0.45;

    // 绿色往「绿」收：最大收敛比例，以及按饱和度加权的两端。
    // 灯只用 G 通道发绿时，发出来的是 G 本身的颜色，而 RGB LED 的绿通常是 525nm 左右的
    // 翠绿（色相约 134°），比人眼认知的纯绿（120°）偏青。所以只把 B 压下去不够，
    // 偏青来自 G 本身；要拉回纯绿，得掺一点红把合成色相往黄绿方向带。
    // 实测印证：Custom Build S2 屏幕原色 (10,211,120) 与灯值 (5,210,115) 几乎一致，
    // 用户仍说「明显偏蓝」；而淡青绿底（掺了红）从来没人抱怨过偏蓝。
    // GREEN_FIX_TARGET 就是要收到的目标色相。
    // 实测（用户看键盘）：纯 G 通道 (0,255,0) 在灯上是「普通的绿，虽不太正但能接受」。
    // 所以灯本身没有问题，偏青是「给的 B 太高」造成的——不是 G 发不出绿。
    // 一开始设 115° 想靠掺红去抵消 G 偏青，实测结果是「越来越草绿」，方向错。
    // 目标改回 120°：只把多余的 B 压掉，不掺红。
    public static double GREEN_FIX_TARGET = 120.0;
    public static double GREEN_FIX_MAX = 0.85;
    // 180° 附近的收尾宽度：这一段里收敛强度线性衰减到 0，避免色相在 180° 两侧跳变。
    public static double GREEN_FIX_FADE = 5.0;
    public static double GREEN_FIX_SAT_FLOOR = 0.35;
    public static double GREEN_FIX_SAT_FULL = 0.80;

    // ---- 色相套回的代价权重 ----
    //
    // 白点校正按通道效率缩放 RGB，必然改动比例，也就必然改动色相。
    // 最后一步「把色相套回屏幕原色相」，代价并不处处相同：
    //
    //   红橙区：套回靠「压低 G」。G 保留率 0.91，是高效通道，压它不亏，全额拉回。
    //   蓝青区：套回靠「抬高 G 相对 B」。B 保留率 0.51 已经很低，不再压它，全额拉回。
    //   品红区：品红靠 R+B 混出来，B 被白点压掉近一半，色相就往红跑。
    //           要拉回必须把 B 重新抬上去，而 B 效率只有 0.51 ——
    //           抬它等于用虚高的数值去凑色相，实际发光偏暗偏紫。
    //           实测淡粉 #F4E5ED 被白点从 332° 推到 17.8°，全额拉回会显紫。
    //
    // 所以「套回多少」是色相的连续函数，不是区间判断：
    //
    //   bump(hh) = ½·(1 + cos(π · d / W))，d = hh 与品红中心的角距
    //   k        = 1 − (1 − kBase) · bump
    //   kBase    = clamp(ss, 0.15, 1)        低饱和少套回
    //
    // 这个核在品红中心 bump=1（套回最少），到 ±W 处 bump=0 且一阶导为 0
    // （套回恢复满额，且与区外无缝衔接）——没有任何 if 判断色相落在哪个区间，
    // 也没有过渡带的折角。cos 在端点导数恰好为 0，所以边界前后看不出断点。
    //
    // 为什么比例还要乘 kBase：核只解决「落在哪个色相」，不解决「这个色相稳不稳」。
    // 实测偏移量随饱和度从 46°(淡粉) 变到 11°(浓紫)：低饱和色的色相本身就不稳定，
    // 全额套回等于把它放大成假色；浓色则相反。用 ss 当比例天然满足这个关系。
    // 注意必须用 ss（加深后的原饱和度），不能用 cs2 —— cs2 被白点压扁又撑大，
    // 拿它当比例等于把饱和度再放大一遍（实测 0.284 → 0.553）。
    public const double HUE_MAGENTA_CENTER = 330.0;  // 品红中心
    public const double HUE_MAGENTA_WIDTH = 40.0;    // 核半宽：290°~370°(=10°)
    public const double HUE_KEEP_MIN = 0.15;         // 套回比例下限

    // 把白点校正后的色相 ch 按核权重拉回屏幕原色相 hh，返回最终要用的色相。
    // ss 是「加深后的饱和度」（校正前）。
    static double HueKeep(double ch, double hh, double ss)
    {
        // 沿最短弧求差值，避免 332° 与 17.8° 这种跨 0° 的色相被线性插到绿区去
        double delta = hh - ch;
        while (delta > 180.0) delta -= 360.0;
        while (delta < -180.0) delta += 360.0;
        if (Math.Abs(delta) < 1e-9) return ch;

        double kBase = ss;
        if (kBase < HUE_KEEP_MIN) kBase = HUE_KEEP_MIN;
        else if (kBase > 1.0) kBase = 1.0;

        // 到品红中心的角距，取最短弧
        double d = hh - HUE_MAGENTA_CENTER;
        while (d > 180.0) d -= 360.0;
        while (d < -180.0) d += 360.0;
        d = Math.Abs(d);

        double bump = 0.0;
        if (d < HUE_MAGENTA_WIDTH)
        {
            bump = 0.5 * (1.0 + Math.Cos(Math.PI * d / HUE_MAGENTA_WIDTH));
        }

        double k = 1.0 - (1.0 - kBase) * bump;

        double res = ch + delta * k;
        if (res < 0.0) res += 360.0;
        if (res >= 360.0) res -= 360.0;
        return res;
    }
}

