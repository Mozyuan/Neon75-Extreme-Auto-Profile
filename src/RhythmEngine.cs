// 音乐律动引擎：从系统回环音频取电平，做 FFT，映射成 15 个柱高，25Hz 推给键盘。
// 采哪一路由 deviceSpec 决定：
//   auto          跟随播放器当前挂在的那台设备（推荐）
//   <设备名关键词> 固定采匹配到的设备，可用逗号写多个
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Neon75ExtremeTool;   // 用共享的单调时钟 Clock

class RhythmEngine
{
    public const int N = 1024;
    public const int BARS = 15;
    const double FMIN = 45.0;
    const double FMAX = 14000.0;

    // ---- 频谱权重（横向，四档可选）----
    // 频谱天生 1/f，跨 45Hz→14kHz 约 50dB 落差，原样画出来就是"左边顶格、右边全灭"。
    // 前三个走"固定倾斜补偿 + 全局基准线"，第四个走"每列各归一"，互不相干：
    //   0 原始    照实画
    //   1 粉红    按 log2 频率回补 50% 的 1/f 斜率（K=1 是完全拉平）
    //   2 A计权   按 IEC 61672 的 A 曲线加权，中频最突出（"等响"那个）
    //   3 AGC     每列跟自己近期的均值比，15 列各自吃满 0~5（最活跃，也最容易显得乱跳）
    const double COMP_K = 0.50;
    const double THRESH_STEP_DB = 5.0;   // 每档 5dB：音乐起伏 10~20dB 能跨 2~4 档，纯噪声跨不过去
    const double NORM_RANGE_DB = 9.0;    // AGC 档：该列均值上下各 9dB 撑满 0~1
    const double AVG_ALPHA = 0.985;      // 每列均值的时间常数，约 2 秒（30 帧/秒）


    readonly Action<byte[]> pushRaw;
    readonly string deviceSpec;
    readonly bool auto;            // true = 自己查「播放器正挂在哪台设备上」，然后采那台
    readonly Func<string> appIdProvider;

    readonly byte[] latest = new byte[BARS];
    readonly ManualResetEvent stopEvt = new ManualResetEvent(false);
    Thread thPush, thAnalyze;

    // 每列的固定补偿量（由 balance 决定，运行中可以换）
    readonly double[] comp = new double[BARS];
    int balance;

    // 15 段的中心频率：A 计权要按段中心取曲线值
    static readonly double[] CenterHz = MakeCenters();

    static double[] MakeCenters()
    {
        var c = new double[BARS];
        double ratio = FMAX / FMIN;
        for (int b = 0; b < BARS; b++)
        {
            double f0 = FMIN * Math.Pow(ratio, (double)b / BARS);
            double f1 = FMIN * Math.Pow(ratio, (double)(b + 1) / BARS);
            c[b] = Math.Sqrt(f0 * f1);
        }
        return c;
    }

    // 四档横向权重：0 原始 / 1 粉红 / 2 A计权 / 3 AGC
    void BuildComp(int mode)
    {
        balance = mode;
        for (int b = 0; b < BARS; b++)
        {
            double x = b / (BARS - 1.0);
            if (mode == 1)
            {
                double span = 20 * Math.Log10(FMAX / FMIN);
                comp[b] = COMP_K * span * (x - 0.5);
            }
            else if (mode == 2)
            {
                comp[b] = AWeight(CenterHz[b]);
            }
            else
            {
                comp[b] = 0;
            }
        }
    }

    // IEC 61672 A 计权（1kHz 归一为 0）
    static double AWeight(double f)
    {
        double f2 = f * f;
        double num = 12194.0 * 12194.0 * f2 * f2;
        double den = (f2 + 20.6 * 20.6)
            * Math.Sqrt((f2 + 107.7 * 107.7) * (f2 + 737.9 * 737.9))
            * (f2 + 12194.0 * 12194.0);
        return 20 * Math.Log10(num / den) + 2.0;
    }

    // 运行中换档：只置一个待办标志，真正的清理交给分析线程自己做——
    // hist / THRESH / smooth 都只有那条线程在写，跨线程清会写出半截状态。
    // 采集与推帧完全不动，所以换档是即时的，不会卡。
    public void SetBalance(int mode)
    {
        if (mode < 0) mode = 0;
        if (mode > 3) mode = 3;
        _pendingBalance = mode;
    }

    volatile int _pendingBalance = -1;

    // 换档时要把跟档位有关的统计清掉：那是按旧补偿攒的，接着用会让阈值整体错位。
    void ApplyPendingBalance()
    {
        int m = _pendingBalance;
        if (m < 0) return;
        _pendingBalance = -1;
        int prev = balance;
        BuildComp(m);
        for (int b = 0; b < BARS; b++) smooth[b] = 0;
        for (int b = 0; b < BARS; b++) { bandAvg[b] = 0; avgInit[b] = false; }

        // 切到 AGC：它不用全局基准线，那份直方图和五档阈值就留着别清——
        // 清掉的代价是切回来时手里什么都没有，只能回硬编码初值再从零学，
        // 那段时间柱值位置全是错的，观感就是"基准怪怪的"。
        if (m == 3)
        {
            if (LogFn != null) LogFn("频谱权重 → AGC（当前基准线保留，切回时直接可用）");
            return;
        }

        // 从 AGC 切回：手里这份直方图还是上一个非 AGC 档攒的，直接重算落位，
        // 不必再等 8 秒冷启动、也不必再等攒够 3000 个样本
        if (prev == 3 && histTotal > 600)
        {
            RecomputeThresh(thTarget);
            for (int i = 0; i < 5; i++) THRESH[i] = thTarget[i];
            threshInited = true;
            lastThreshMs = Clock.Ms;
            if (LogFn != null) LogFn("频谱权重 → " + BalanceName(m) + "，沿用切换前的分布直接落位");
            return;
        }

        for (int i = 0; i < hist.Length; i++) hist[i] = 0;
        histTotal = 0;
        lastDecayMs = 0;
        lastThreshMs = 0;
        for (int i = 0; i < 5; i++) THRESH[i] = ThreshDefault(i);
        threshInited = false;   // 换了横向权重，基准线要按新分布重新落位
        if (LogFn != null) LogFn("频谱权重 → " + BalanceName(m) + "，基准线重新开始学");
    }

    // 四档的名字只留这一份：设置页的分段选择器、托盘状态栏、日志、ini 注释都从这里取，
    // 以后再改名只改这一行，不会出现三处写死、改漏一处的情况。
    internal static readonly string[] BALANCE_NAMES = { "原始", "粉红", "A计权", "AGC" };

    internal static string BalanceName(int m)
    {
        if (m < 0 || m >= BALANCE_NAMES.Length) return BALANCE_NAMES[0];
        return BALANCE_NAMES[m];
    }

    static double ThreshDefault(int i)
    {
        return -52.0 + THRESH_STEP_DB * i;
    }


    readonly List<Capture> caps = new List<Capture>();
    readonly object capsLock = new object();

    // ---- 长时自适应：带遗忘的全局 dB 直方图 ----
    // 统计的是"补偿后"的电平：三档横向权重各自拉平后，全局分位才落在每一列都够得着的范围。
    readonly double[] hist = new double[121];
    double histTotal = 0;
    static readonly double HIST_FLOOR = 0.5;
    long lastDecayMs = 0;
    long lastThreshMs = 0;
    readonly double[] THRESH = { -52.0, -47.0, -42.0, -37.0, -32.0 };
    readonly double[] thTarget = { -52.0, -47.0, -42.0, -37.0, -32.0 };
    bool threshInited;
    readonly double[] smooth = new double[BARS];
    readonly double[] bands = new double[BARS];
    // AGC 档用：每列自己的近期均值 + 有没有初始化过
    readonly double[] bandAvg = new double[BARS];
    readonly bool[] avgInit = new bool[BARS];

    readonly float[] re = new float[N];
    readonly float[] im = new float[N];

    public string LastError = "";
    public volatile string ActiveDevice = "";
    // 采到第一批段值了没有。建 AudioClient + 攒满一窗样本要几百毫秒，
    // 这期间推出去的 15 段全是 0，灯会整块黑一下再突然开始动——所以没数据就先不推。
    public volatile bool HaveBars;
    // 自测用：把柱值日志加密到 100ms 一行，并把推帧/分析的耗时也打出来，
    // 用来分辨"卡"到底是 HID 写被挡，还是段值在水位线上反复归零
    public bool Probe;

    // 柱值观测：每秒把 15 段当前值打一行，用来判断"灯只有一段在跳"是算法没出数还是帧没送到
    public Action<string> LogFn;
    long lastBarsLog;

    long startMs = Clock.Ms;

    public RhythmEngine(Action<byte[]> pushRaw, string deviceSpec, int balance, Func<string> appIdProvider = null)
    {
        this.pushRaw = pushRaw;
        this.deviceSpec = string.IsNullOrWhiteSpace(deviceSpec) ? "auto" : deviceSpec;
        this.appIdProvider = appIdProvider;
        this.auto = string.Equals(this.deviceSpec, "auto", StringComparison.OrdinalIgnoreCase);
        BuildComp(balance);
    }

    public void Start()
    {
        stopEvt.Reset();
        startMs = Clock.Ms;
        HaveBars = false;
        thPush = new Thread(PushLoop); thPush.IsBackground = true; thPush.Start();
        thAnalyze = new Thread(AnalyzeLoop); thAnalyze.IsBackground = true; thAnalyze.Start();
    }

    // 停的时候要把采集线程一起收掉：原来只置停止位，Capture 线程的 Alive 还是 true，
    // 它就在后台一直采着音。每开关一次律动就多一条泄漏的采集线程和一个 AudioClient。
    public void Stop()
    {
        stopEvt.Set();
        lock (capsLock)
        {
            for (int i = 0; i < caps.Count; i++) caps[i].Kill();
            caps.Clear();
        }
        try { if (thPush != null) thPush.Join(120); } catch { }
        try { if (thAnalyze != null) thAnalyze.Join(300); } catch { }
        thPush = null; thAnalyze = null;
    }

    // 给设置界面的预览读当前 15 段柱值：byte 单字节读是原子的，跟打日志那段一个用法，
    // 不值得为它加锁——预览慢一拍无所谓，卡住推帧才是大事。
    public void SnapshotBars(byte[] into)
    {
        if (into == null) return;
        int n = Math.Min(into.Length, BARS);
        for (int b = 0; b < n; b++) into[b] = latest[b];
    }

    // 给外层判"现在有没有出声"：取各路采集里最大的 RMS。
    // 没采集到 / 样本不足返回 -1，调用方必须把 -1 当"采集中"，不能当成安静。
    public double CurrentRms()
    {
        double best = -1;
        lock (capsLock)
        {
            for (int i = 0; i < caps.Count; i++)
            {
                double r = caps[i].Rms();
                if (r > best) best = r;
            }
        }
        return best;
    }

    void PushLoop()
    {
        var fe = new byte[65]; fe[1] = 0xFE; fe[2] = 0x0C;
        var d = new byte[65]; d[1] = 0x0D; d[8] = 0xF2;
        var sw = Stopwatch.StartNew();
        long probeMax = 0, probeFrom = Clock.Ms, probeSum = 0, probeN = 0;
        while (!stopEvt.WaitOne(0))
        {
            if (!HaveBars) { Thread.Sleep(8); continue; }   // 采集还没出数：别推一串 0 把灯推黑
            Array.Copy(latest, 0, d, 9, BARS);
            long t0 = Clock.Ms;
            pushRaw(fe);
            Thread.Sleep(8);
            pushRaw(d);
            long dt = Clock.Ms - t0;
            if (Probe)
            {
                probeN++;
                probeSum += dt;
                if (dt > probeMax) probeMax = dt;
                long now2 = Clock.Ms;
                if (now2 - probeFrom >= 1000)
                {
                    if (LogFn != null)
                        LogFn("推帧 1s 内 " + probeN + " 次，最大 " + probeMax + "ms，平均 "
                              + (probeN > 0 ? (probeSum / probeN) : 0) + "ms");
                    probeMax = 0; probeSum = 0; probeN = 0; probeFrom = now2;
                }
            }
            int rest = 40 - (int)(sw.ElapsedMilliseconds % 40);
            if (rest > 0) Thread.Sleep(rest);
        }
    }

    void AnalyzeLoop()
    {
        while (!stopEvt.WaitOne(0))
        {
            long a0 = Clock.Ms;
            try
            {
                if (auto && AutoChanged()) continue;
                if (caps.Count == 0) { BuildCaptures(); continue; }

                // --device 写了多个关键词时采多路，挑当前电平最大的那一路做分析：
                // 不做混音，避免"音乐在 Media、游戏音在 Game"时两股声音打架。
                Capture best = null;
                double bestRms = -1;
                lock (capsLock)
                {
                    for (int i = caps.Count - 1; i >= 0; i--)
                    {
                        var c = caps[i];
                        if (!c.Alive) { caps.RemoveAt(i); continue; }
                        double r = c.Rms();
                        if (r > bestRms) { bestRms = r; best = c; }
                    }
                }
                if (caps.Count == 0) { continue; }
                if (best == null) { Thread.Sleep(8); continue; }

                float[] buf;
                if (!best.Snapshot(out buf)) { Thread.Sleep(8); continue; }
                ActiveDevice = best.Name;

                for (int i = 0; i < N; i++)
                {
                    double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1));
                    re[i] = (float)(buf[i] * w);
                    im[i] = 0;
                }
                Fft.Run(re, im, N);

                int sr = best.SampleRate;
                for (int b = 0; b < BARS; b++)
                {
                    double f0 = FMIN * Math.Pow(FMAX / FMIN, (double)b / BARS);
                    double f1 = FMIN * Math.Pow(FMAX / FMIN, (double)(b + 1) / BARS);
                    int k0 = Math.Max(1, (int)(f0 * N / sr));
                    int k1 = Math.Min(N / 2 - 1, (int)(f1 * N / sr));
                    if (k1 < k0) k1 = k0;
                    double peak = 0;
                    for (int k = k0; k <= k1; k++)
                    {
                        double m = Math.Sqrt(re[k] * re[k] + im[k] * im[k]);
                        if (m > peak) peak = m;
                    }
                    bands[b] = peak;
                }

                long now = Clock.Ms;
                ApplyPendingBalance();

                // AGC 档不用全局基准线，那套直方图统计就整段不要跑了；
                // 直方图在这档是冻结的（不累加、不衰减），切回来能直接用。
                if (balance != 3)
                {
                    for (int b = 0; b < BARS; b++)
                    {
                        // 直方图统计"补偿后"的电平：三档横向权重各自拉平之后，
                        // 全局分位才落在每一列都够得着的范围里
                        double dbc = 20 * Math.Log10(bands[b] / (N * 0.25) + 1e-9) + comp[b];
                        if (dbc <= -80) continue;
                        int bin = (int)Math.Round(dbc) + 120;
                        if (bin < 0) bin = 0;
                        if (bin > 120) bin = 120;
                        hist[bin] += 1;
                        histTotal += 1;
                    }
                }

                double warm = Math.Min(1.0, (now - startMs) / 60000.0);
                double decay = 0.90 + 0.097 * warm;
                long threshIv = (long)(3000 + 27000 * warm);
                double adapt = 0.20 - 0.14 * warm;

                if (balance != 3 && now - lastDecayMs >= 1000)
                {
                    lastDecayMs = now;
                    for (int i = 0; i < hist.Length; i++)
                    {
                        hist[i] *= decay;
                        if (hist[i] < HIST_FLOOR) hist[i] = 0;
                    }
                    histTotal *= decay;
                }

                // 启动头 8 秒不重算基准线：这段时间直方图样本太少，一次重算就能把 15 段
                // 一起判成静音，观感是"刚开律动先整块灭几下才顺"。
                if (balance != 3 && now - startMs >= 8000 && now - lastThreshMs >= threshIv && histTotal > 3000)
                {
                    lastThreshMs = now;
                    RecomputeThresh(thTarget);
                    // 第一次算出来的基准直接落位：开机那套初值没有任何依据，
                    // 靠每帧 0.2 的比例慢慢爬要几十秒，那段时间柱值全在错的位置上
                    if (!threshInited)
                    {
                        threshInited = true;
                        for (int i = 0; i < 5; i++) THRESH[i] = thTarget[i];
                    }
                }

                // 基准线每次只挪一点点：一刀切会让柱值一夜之间全塌
                for (int i = 0; i < 5 && balance != 3; i++)
                {
                    double d = (thTarget[i] - THRESH[i]) * adapt;
                    if (d > 2.0) d = 2.0;
                    if (d < -2.0) d = -2.0;
                    THRESH[i] += d;
                }

                for (int b = 0; b < BARS; b++)
                {
                    double rawDb = 20 * Math.Log10(bands[b] / (N * 0.25) + 1e-9);

                    // 这一列本来就没能量（没放歌）：别让自适应把底噪放大成满格
                    if (rawDb < -72)
                    {
                        smooth[b] *= 0.75;
                        int v0 = (int)Math.Round(smooth[b] * 5.0);
                        latest[b] = (byte)(v0 < 0 ? 0 : (v0 > 5 ? 5 : v0));
                        continue;
                    }

                    double db = rawDb + comp[b];

                    // AGC 档：跟前三档完全不同的一套判级——不找全局基准，
                    // 每列拿自己的近期均值当 0 点，上下各 NORM_RANGE_DB 撑满 5 档。
                    // 所以安静的列也会被放大着动（"乱跳"就是这么来的），
                    // 平均值的跟踪做慢一点（约 2 秒），免得它自己把变化吃掉。
                    if (balance == 3)
                    {
                        if (!avgInit[b]) { bandAvg[b] = db; avgInit[b] = true; }
                        double rel = db - bandAvg[b];
                        double tn2 = (rel + NORM_RANGE_DB) / (2 * NORM_RANGE_DB);
                        if (tn2 < 0) tn2 = 0; else if (tn2 > 1) tn2 = 1;
                        double a2 = (tn2 > smooth[b]) ? 0.40 : 0.28;
                        smooth[b] = smooth[b] * (1 - a2) + tn2 * a2;
                        bandAvg[b] = bandAvg[b] * AVG_ALPHA + db * (1 - AVG_ALPHA);
                        int v2 = (int)Math.Round(smooth[b] * 5.0);
                        latest[b] = (byte)(v2 < 0 ? 0 : (v2 > 5 ? 5 : v2));
                        continue;
                    }

                    // 5 档阈值之间做线性过渡：柱值连续走，不会在两个档位之间干跳
                    double tnorm;
                    if (db < THRESH[0]) tnorm = 0;
                    else if (db >= THRESH[4]) tnorm = 1;
                    else
                    {
                        int i = 0;
                        while (i < 3 && db >= THRESH[i + 1]) i++;
                        double lo = THRESH[i], hi = THRESH[i + 1];
                        double frac = hi > lo ? (db - lo) / (hi - lo) : 0;
                        if (frac < 0) frac = 0; else if (frac > 1) frac = 1;
                        tnorm = (i + 1 + frac) / 5.0;
                    }

                    double a = (tnorm > smooth[b]) ? 0.65 : 0.35;
                    smooth[b] = smooth[b] * (1 - a) + tnorm * a;
                    int outLvl = (int)Math.Round(smooth[b] * 5.0);
                    if (outLvl < 0) outLvl = 0;
                    if (outLvl > 5) outLvl = 5;
                    latest[b] = (byte)outLvl;
                }
                HaveBars = true;    // 第一批段值出来了，推帧线程可以开始工作

                if (LogFn != null && now - lastBarsLog >= (Probe ? 100 : 1000))
                {
                    lastBarsLog = now;
                    string s = "";
                    for (int b = 0; b < BARS; b++) s += latest[b].ToString() + (b == BARS - 1 ? "" : ",");
                    LogFn("律动柱值 " + s + (Probe ? "  分析耗时 " + (Clock.Ms - a0) + "ms  基准 "
                        + (balance == 3 ? "每列自比" : ((int)THRESH[0] + "/" + (int)THRESH[4])) : "") + "  设备=" + ActiveDevice);
                }

                Thread.Sleep(8);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Thread.Sleep(500);
            }
        }
    }

    // ---------------- auto 模式：自己查播放器挂在哪台设备上 ----------------
    // Sonar 不存「应用→线路」的映射，它只是把应用路由到某台虚拟输出；
    // 于是「播放器有 Active 会话的那台设备」就等于「它当前所在的那条线」。
    string autoId = "";
    long lastAutoCheck = 0;

    AudioPick.DeviceRef FindMusicDevice()
    {
        string aumid = appIdProvider != null ? appIdProvider() : "";
        var pids = AudioPick.PidsForApp(aumid);
        if (pids.Count == 0) return null;

        // 一次枚举拿到「哪个进程挂在哪台设备上出声」，顺带拿到设备对象，不必再查一遍
        foreach (var s in AudioPick.Sessions())
        {
            if (s.State != 1) continue;          // 只认真正在出声的那条会话
            if (!pids.Contains(s.Pid)) continue;
            var r = new AudioPick.DeviceRef();
            r.Id = s.DeviceId;
            r.Name = s.DeviceName;
            r.Dev = s.Dev;
            return r;
        }
        return null;
    }

    bool AutoChanged()
    {
        long now = Clock.Ms;
        if (now - lastAutoCheck < 2000) return false;
        lastAutoCheck = now;
        var d = FindMusicDevice();
        if (d == null) return false;             // 暂停/查不到就维持现状
        if (d.Id == autoId) return false;
        SwitchTo(d, "自动");
        return true;
    }

    void SwitchTo(AudioPick.DeviceRef d, string why)    {
        string old = ActiveDevice;
        autoId = d.Id;
        ActiveDevice = d.Name;
        lock (capsLock)
        {
            foreach (Capture c in caps) c.Kill();
            caps.Clear();
            var c2 = new Capture(d);
            caps.Add(c2);
            c2.Begin();
        }
        if (LogFn != null) LogFn("[" + why + "] 采音切换到：" + d.Name +
                          (old == "" ? "" : "（原 " + old + "）"));
    }

    void BuildCaptures()
    {
        try
        {
            if (auto)
            {
                var d = FindMusicDevice();
                if (d == null)
                {
                    // SMTC 拿不到播放器（QQ 音乐这类偶尔不暴露会话）时不能干脆不采音，
                    // 否则律动整天推 0 段柱值，灯上只剩固件自己的残影。
                    // 退一步采系统默认输出的回环：只要在出声就能跟着动。
                    var defs = AudioPick.Resolve("default");
                    if (defs.Count == 0) { LastError = "还没找到播放器所在的设备"; Thread.Sleep(1500); return; }
                    d = defs[0];
                    if (d.Name == ActiveDevice) { LastError = ""; return; }
                }
                SwitchTo(d, autoId == "" ? "自动" : "自动（默认设备）");
                LastError = "";
                return;
            }

            var devs = AudioPick.Resolve(deviceSpec);
            if (devs.Count == 0) { LastError = "没有匹配的音频输出设备"; Thread.Sleep(1500); return; }
            lock (capsLock)
            {
                foreach (Capture c in caps) c.Kill();
                caps.Clear();
                foreach (var d in devs)
                {
                    var c = new Capture(d);
                    caps.Add(c);
                    c.Begin();
                }
            }
            ActiveDevice = caps.Count > 0 ? caps[0].Name : "";
            LastError = "";
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Thread.Sleep(1500);
        }
    }

    double HistPct(double p)
    {
        if (histTotal <= 0) return -120;
        double target = histTotal * p;
        if (target < 1) target = 1;
        double acc = 0;
        for (int i = 0; i < hist.Length; i++)
        {
            acc += hist[i];
            if (acc >= target) return i - 120.0;
        }
        return 0;
    }

    void RecomputeThresh(double[] outTh)
    {
        // 基准线按"中位数落在 2.5 档"来定，不是按低分位：
        // 频谱各列电平本来就差 20~30dB，按低分位落位会让全场整体偏亮（多数列挤在 4~5 档）。
        // 中位居中之后，上下都留出空间，音乐起伏才吃得到 0~5。
        //
        // 关键在 (i - 1.5) 这个偏移：阈值下标 0~4 对应输出档位 1~5（tnorm=(i+1+frac)/5），
        // 所以下标 1、2 之间正好是输出 1.5 → 中位数落在 2.5 档。写成 (i - 2.5) 时中位会落在
        // 3.5 档、四舍五入成 4，整排恒定比中点亮一档，上方只剩 1 档余量——"很容易整片点满"就是这么来的
        // （实测同一区间内 AGC 档全排 2.58 正坐中，粉红 3.0~3.9 系统性偏亮，可作对照）。
        double pMed = HistPct(0.5);
        for (int i = 0; i < 5; i++) outTh[i] = pMed + THRESH_STEP_DB * (i - 1.5);
        if (Probe && LogFn != null)
            LogFn("重算基准：中位=" + (int)pMed + " 样本=" + (int)histTotal + " 权重=" + BalanceName(balance));
    }

    // ---------------- 单路采集 ----------------
    class Capture
    {
        public readonly string Name;
        public int SampleRate = 48000;
        public volatile bool Alive = true;

        readonly AudioPick.DeviceRef dev;
        readonly float[] ring = new float[N * 4];
        readonly object ringLock = new object();
        int ringPos = 0, ringCount = 0;
        Thread th;

        public Capture(AudioPick.DeviceRef d)
        {
            dev = d;
            Name = d.Name;
        }

        public void Kill() { Alive = false; }

        public void Begin()
        {
            th = new Thread(Loop);
            th.IsBackground = true;
            th.Start();
        }

        public double Rms()
        {
            lock (ringLock)
            {
                if (ringCount < N) return -1;
                double s = 0;
                for (int i = 0; i < N; i++)
                {
                    int idx = (ringPos - N + i + ring.Length * 2) % ring.Length;
                    s += ring[idx] * ring[idx];
                }
                return Math.Sqrt(s / N);
            }
        }

        public bool Snapshot(out float[] buf)
        {
            buf = new float[N];
            lock (ringLock)
            {
                if (ringCount < N) return false;
                for (int i = 0; i < N; i++)
                {
                    int idx = (ringPos - N + i + ring.Length * 2) % ring.Length;
                    buf[i] = ring[idx];
                }
            }
            return true;
        }

        void Loop()
        {
            while (Alive)
            {
                AudioPick.WAVEFORMATEX fmt;
                AudioPick.IAudioClient client = null;
                AudioPick.IAudioCaptureClient cap = null;
                try
                {
                    cap = AudioPick.CreateOn(dev, out fmt, out client);
                    client.Start();
                    SampleRate = fmt.nSamplesPerSec;

                    int ch = fmt.nChannels;
                    bool isFloat = fmt.wFormatTag == 3 || ((ushort)fmt.wFormatTag == 0xFFFE && fmt.wBitsPerSample == 32);
                    bool isF32 = fmt.wBitsPerSample == 32;
                    int bps = fmt.wBitsPerSample / 8;
                    ringPos = 0; ringCount = 0;

                    while (Alive)
                    {
                        int pad;
                        cap.GetNextPacketSize(out pad);
                        while (pad > 0)
                        {
                            IntPtr data;
                            int frames, flags;
                            long pos, qpc;
                            if (cap.GetBuffer(out data, out frames, out flags, out pos, out qpc) != 0) break;

                            lock (ringLock)
                            {
                                for (int f = 0; f < frames; f++)
                                {
                                    float v = 0;
                                    for (int c = 0; c < ch; c++)
                                    {
                                        int off = (f * ch + c) * bps;
                                        float s = 0;
                                        if (isF32 && isFloat) s = (float)Marshal.PtrToStructure(IntPtr.Add(data, off), typeof(float));
                                        else if (bps == 2) s = (short)Marshal.ReadInt16(data, off) / 32768f;
                                        else if (bps == 4) s = Marshal.ReadInt32(data, off) / 2147483648f;
                                        if (Math.Abs(s) > Math.Abs(v)) v = s;
                                    }
                                    ring[ringPos] = v;
                                    ringPos = (ringPos + 1) % ring.Length;
                                    if (ringCount < ring.Length) ringCount++;
                                }
                            }
                            cap.ReleaseBuffer(frames);
                            cap.GetNextPacketSize(out pad);
                        }
                        Thread.Sleep(5);
                    }
                }
                catch
                {
                    // 设备被拔掉/切走：落到 finally 统一停手释放，再等一会儿重连
                }
                finally
                {
                    // 这次连接的 AudioClient / CaptureClient 显式释放，不然每重连一次就留一组 COM 对象
                    try { if (client != null) client.Stop(); } catch { }
                    try { if (cap != null) Marshal.ReleaseComObject(cap); } catch { }
                    try { if (client != null) Marshal.ReleaseComObject(client); } catch { }
                }
                if (!Alive) break;
                for (int i = 0; i < 10 && Alive; i++) Thread.Sleep(200);
            }
        }
    }

    // ---------------- FFT ----------------
    static class Fft
    {
        public static void Run(float[] re, float[] im, int n)
        {
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    float t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                float wr = (float)Math.Cos(ang), wi = (float)Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    float cr = 1, ci = 0;
                    int half = len >> 1;
                    for (int j = 0; j < half; j++)
                    {
                        int a = i + j, b = i + j + half;
                        float xr = re[b] * cr - im[b] * ci;
                        float xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                        float ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
        }
    }
}
