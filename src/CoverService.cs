﻿// CoverService —— 原 CoverLamp 的主体逻辑，改造成可启停的服务：
// 不再自带 Main，也不再有死循环卡住进程；由 TrayContext 在托盘程序里拉起/停止。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Neon75ExtremeTool
{
    // ---------------- HID 通道 ----------------
    // 切档、侧灯、主灯（封面跟色）共用 Hid.cs 的 HidKeyboard：同一个句柄、同一把锁。
    // 分成两个句柄时，Feature report 的设备级缓冲会互相覆盖，
    // 表现为一方 GetFeature 读到自己刚写的请求，误判成设备掉线。

    // ---------------- SMTC：当前在播的曲目与封面 ----------------
    internal sealed class Track
    {
        public string App = "", Title = "", Artist = "", Album = "", Status = "";
        public byte[] Thumb = null;
        public IRandomAccessStreamReference ThumbRef = null;   // 只持引用，不读字节
        public string Key { get { return Artist + "|" + Title + "|" + Album; } }
    }

    internal static class Media
    {
        // SMTC 管理器建一次就够，每轮重建纯属白花时间
        static GlobalSystemMediaTransportControlsSessionManager mgr;

        public static GlobalSystemMediaTransportControlsSessionManager Mgr()
        {
            if (mgr == null)
                mgr = GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().Result;
            return mgr;
        }

        static GlobalSystemMediaTransportControlsSession PickPlaying()
        {
            var sessions = Mgr().GetSessions();
            if (sessions.Count == 0) return null;

            // 只按 SMTC 自己报的播放状态挑：第一个 Playing。
            // 一个 Playing 都没有就返回 null —— 保持现状，不要退而求其次去选暂停中的那个，
            // 否则视频一暂停，灯就跳到别的歌的白封面上去了。
            foreach (var s in sessions)
            {
                string st = "";
                try { st = s.GetPlaybackInfo().PlaybackStatus.ToString(); } catch { }
                if (st == "Playing") return s;
            }
            return null;
        }

        /// 轻量查询：只拿元信息，不碰缩略图。
        public static Track Peek()
        {
            var pick = PickPlaying();
            if (pick == null) return null;

            var t = new Track();
            try { t.App = pick.SourceAppUserModelId; } catch { }
            t.Status = "Playing";
            var props = pick.TryGetMediaPropertiesAsync().AsTask().Result;
            t.Title = props.Title ?? "";
            t.Artist = props.Artist ?? "";
            t.Album = props.AlbumTitle ?? "";
            t.ThumbRef = props.Thumbnail;
            return t;
        }

        /// 真正要发色时才读封面字节（解流这一步明显比读元信息贵）
        public static byte[] ReadThumb(Track t)
        {
            if (t == null || t.ThumbRef == null) return null;
            try
            {
                IRandomAccessStreamWithContentType ras = t.ThumbRef.OpenReadAsync().AsTask().Result;
                using (Stream st2 = WindowsRuntimeStreamExtensions.AsStreamForRead(ras))
                using (var ms = new MemoryStream())
                {
                    st2.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            catch { return null; }
        }

        public static Track Current()
        {
            var t = Peek();
            if (t == null) return null;
            t.Thumb = ReadThumb(t);
            return t;
        }
    }

    // ---------------- 服务本体 ----------------
    internal sealed class CoverService
    {
        // ---- 可调参数（由设置界面写入）----
        public int Lum = 4;              // 亮度 0~4
        public bool Rhythm = true;       // true = 主灯跟着节拍闪，false = 常亮
        // 是否按封面换色。关掉它不等于关掉整个服务：律动还能单独跑，
        // 只是没有封面色可用，基色固定白光（用户明确说过这两个开关不互斥）。
        public bool CoverOn = true;
        public string DeviceSpec = "auto";
        // 频谱权重：0 原始 / 1 粉红 / 2 A计权 / 3 AGC。只影响横向倾斜，换档不用重启采集。
        public int Balance = 1;
        // 自测：把柱值/推帧/分析耗时打到日志里
        public static bool Probe = false;

        // ---- 运行状态 ----
        // HID 通道由 TrayContext 持有的 HidKeyboard 提供：只引用，不负责开关句柄
        HidKeyboard hk;
        RhythmEngine engine;
        Thread pump;
        volatile bool running;
        public volatile string CurrentAppId = "";   // RhythmEngine 回调要用

        public volatile string StatusText = "";     // 给托盘显示「正在跟随：歌手 - 歌名」
        public volatile string LastError = "";

        // ---- 最近一次取色结果（给设置窗口的预览块读）----
        // 整体替换一个不可变对象，不做锁：UI 只会读到一个完整的快照，不会读到写了一半的字段
        internal sealed class CoverShot
        {
            public string Track = "";
            public int SR, SG, SB;      // 封面里代表的那块屏幕色
            public int R, G, B;         // 真正发给主灯的颜色
            public byte[] Thumb;        // 封面原始字节，UI 自己转图
            public long AtMs;
            public bool Valid;
        }

        public volatile CoverShot Last;

        // 设置窗口保存/即时修改后调用：按新配置重启（Stop/Start 会重记主灯快照，所以参数换掉也能正确接管）
        public void Apply(Settings s)
        {
            if (s == null) return;

            int lum = s.CoverLum;
            bool rhythm = s.CoverRhythm;
            bool cover = s.CoverEnabled;
            string dev = string.IsNullOrEmpty(s.CoverDevice) ? "auto" : s.CoverDevice;
            int bal = s.RhythmBalance;
            if (bal < 0) bal = 0;
            if (bal > 3) bal = 3;
            bool wantRun = cover || rhythm;

            // 待机中被用户主动开启/改参数：先退出待机，按新配置接管
            if (wantRun && IsRunning && standby) ExitStandby();

            // 两个开关都关了：这时才真的交还主灯（把开跟色之前记下的原灯效写回去）
            if (!wantRun)
            {
                if (IsRunning) Stop(true);
                Lum = lum; Rhythm = rhythm; CoverOn = cover; DeviceSpec = dev; Balance = bal;
                return;
            }

            // 服务没跑、或者换了采集设备：只能整体重启（建采集要几百毫秒，躲不掉）
            if (!IsRunning || !dev.Equals(DeviceSpec, StringComparison.OrdinalIgnoreCase))
            {
                if (IsRunning) Stop(false);
                Lum = lum; Rhythm = rhythm; CoverOn = cover; DeviceSpec = dev; Balance = bal;
                Start();
                return;
            }

            // 服务已经在跑、设备没变：就地改参数，不 Stop/Start。
            // 这里原来是无条件重启，结果是拨一下亮度就要重建采集、还要先把灯还回去再重新接管，
            // 中间那 0.5~1 秒灯是静止的——看起来就是"切过去先卡一下才动"。
            bool rhythmChanged = rhythm != Rhythm;
            bool coverChanged = cover != CoverOn;
            bool lumChanged = lum != Lum;
            bool balChanged = bal != Balance;

            if (!rhythmChanged && !coverChanged && !lumChanged && !balChanged)
            {
                // 只改了设备名之类还没生效的东西，仍旧落一次，别让配置和内存对不上
                Lum = lum; CoverOn = cover; Rhythm = rhythm;
                return;
            }

            if (rhythmChanged && !rhythm) StopEngine();   // 先停推帧，否则常亮帧会被段值帧盖掉

            Rhythm = rhythm; CoverOn = cover; Lum = lum; Balance = bal;

            // 频谱权重只动滤波曲线：分析线程自己清基准线重学，采集和推帧都不停
            if (balChanged && engine != null) engine.SetBalance(bal);

            ResetSendState();

            if (rhythmChanged || coverChanged || lumChanged)
            {
                int r = 255, g = 255, b = 255;
                CoverShot last = Last;
                if (CoverOn && last != null && last.Valid) { r = last.R; g = last.G; b = last.B; }
                OfferColor(r, g, b);                      // 亮度/模式/颜色这一帧立刻发
            }

            if (rhythmChanged && rhythm) StartEngine();
        }

        // 参数变了就不能再用"上次发了什么"当判据，否则颜色没变时那一帧会被直接吞掉
        void ResetSendState()
        {
            lock (gate)
            {
                lastR = -1; lastMode = -1; lastLum = -1;
                lastPushMs = -900000;
                holdUntilMs = 0; lastChangeMs = 0;
            }
        }

        public static Action<string> Logger;

        static void Log(string s)
        {
            var l = Logger;
            if (l != null) l(s);
        }

        public bool IsRunning { get { return running; } }
        public bool KeyboardOpen { get { return hk != null && hk.IsOpen; } }

        // 预览要画的 15 段柱值。服务没跑或没开律动时给全 0，别留着上一次的残影。
        public void CopyBars(byte[] into)
        {
            if (into == null) return;
            RhythmEngine e = engine;
            if (e == null || !running)
            {
                for (int i = 0; i < into.Length; i++) into[i] = 0;
                return;
            }
            e.SnapshotBars(into);
        }

        // 由 Program 把 TrayContext 的键盘通道交进来，之后主灯读写都走它
        public void Bind(HidKeyboard channel)
        {
            hk = channel;
        }

        // 让路闸门：官方客户端进程在跑（前后台都算）或升级/校准工具在场时为 true，
        // 期间不重开句柄、不发帧。网页版驱动不调灯效，不挡这一路。
        // 启动等待闸门：开机启动后头 3 秒先不碰键盘，好让自启的官方驱动先起来。
        public Func<bool> YieldCheck;
        public Func<bool> StartupHold;

        bool BlockedOut()
        {
            if (hk == null) return true;
            if (YieldCheck != null && YieldCheck()) return true;
            if (StartupHold != null && StartupHold()) return true;
            return false;
        }

        // ---- 写熔断：连续失败说明键盘不在了，猛刷没有意义 ----
        int failStreak = 0;
        long muteUntilMs = 0;
        bool muteNotified = false;
        const int FAIL_LIMIT = 12;
        const int MUTE_MS = 2000;

        bool MutedNow()
        {
            if (muteUntilMs == 0) return false;
            if (Clock.Ms < muteUntilMs) return true;
            muteUntilMs = 0;
            if (muteNotified) { muteNotified = false; Log("键盘写入已恢复"); }
            return false;
        }

        bool AfterWrite(bool ok)
        {
            if (ok) { failStreak = 0; return true; }
            if (++failStreak >= FAIL_LIMIT)
            {
                failStreak = 0;
                muteUntilMs = Clock.Ms + MUTE_MS;
                if (!muteNotified)
                {
                    muteNotified = true;
                    Log("键盘连续写入失败，暂停 " + (MUTE_MS / 1000) + " 秒后自动重试");
                }
            }
            return false;
        }

        bool SendMain(byte[] d)
        {
            if (BlockedOut()) return false;
            if (MutedNow()) return false;
            return AfterWrite(hk.SendMainLight(d));
        }

        bool SendMainRaw(byte[] buf65)
        {
            if (BlockedOut()) return false;
            if (MutedNow()) return false;
            return AfterWrite(hk.SendRawFrame(buf65));
        }

        // 进入让路：停律动引擎、丢掉排队中的颜色，先把接管前记下的原灯效写回去，
        // 再撒手让官方驱动从干净状态接手。服务线程不拆，让路结束原地恢复。
        public void OnYieldEntered()
        {
            if (!running) return;
            StopEngine();
            DropPending();
            RestoreMain();
        }

        // 让路结束：按配置恢复律动引擎（常亮模式本来就没起引擎）。
        // 处于待机时不强行起引擎：等新播放/出声由 ExitStandby 接管。
        public void OnYieldResumed()
        {
            if (!running) return;
            if (Rhythm && !standby) StartEngine();
        }

        // 进入待机：停推帧、还回原灯。快照保留不清——恢复时沿用，不重记。
        void EnterStandby()
        {
            if (standby) return;
            standby = true;
            StopEngine();
            DropPending();
            RestoreMain();
            StatusText = "";
            Log("持续无声音，已还回原灯效，待机等待新播放");
        }

        // 退出待机：检测到新的在播会话或电平重新起来，重新接管主灯。
        void ExitStandby()
        {
            if (!standby) return;
            standby = false;
            quietSinceMs = 0;
            if (Rhythm) StartEngine();

            int r = 255, g = 255, b = 255;
            CoverShot last = Last;
            if (CoverOn && last != null && last.Valid) { r = last.R; g = last.G; b = last.B; }
            OfferColor(r, g, b);
            Log("检测到新的播放或声音，重新接管主灯");
        }

        // ---- 换色闸门（原逻辑原样保留）----
        const int PUSH_MIN_MS = 220;
        const int BURST_WINDOW_MS = 2000;
        const int SAME_TOL = 3;
        int holdMs = 400;

        readonly object gate = new object();
        int pendR = -1, pendG, pendB;
        long lastChangeMs = 0;
        long holdUntilMs = 0;
        int burst = 0;
        long lastPushMs = 0;
        int lastR = -1, lastG, lastB;
        int lastMode = -1, lastLum = -1;   // 上次发出去的模式与亮度，参与"要不要重发"的判断
        bool pendQueued = false;

        // 主灯帧模式号（实测）：律动 22，常亮 1；常亮帧 byte4 为 7。
        const byte RHYTHM_MODE = 22;
        const byte RHYTHM_BYTE4 = 4;
        const byte STEADY_MODE = 1;
        const byte STEADY_BYTE4 = 7;

        // 自动还灯（待机）：只看电平，不看 SMTC 会话。电平持续安静这么久就还回原灯；
        // 这段时长同时兼任切歌/刷新、段落静音的宽限——前几秒安静不算退出。
        const long LEAVE_QUIET_MS = 6000;
        // 安静电平阈值（采样幅值 RMS，范围约 -1~1）。低于此算安静；取值偏保守，真机按灯感再调。
        const double RMS_QUIET = 0.015;
        // 采样不足（RMS=-1）的采集宽限：启动/切设备后这段时间内不算安静，超过仍采不到样本才按没出声处理。
        const long COLLECT_GRACE_MS = 10000;

        // 接管前的原主灯快照：模式/速度/亮度/byte4/R/G/B。null 表示没读到（或原灯是律动，不回存）。
        byte[] savedMain;
        // 已经尝试过快照：读不到时不要每拍重试，否则每次读锁 150ms 会把推帧全堵住
        bool snapshotDone;
        // 欠一次交还：Stop 时键盘不在，等重连后补
        bool oweRestore;

        // 快照落盘：纯内存快照关机即丢，重启后读不到接管前那档灯效。把最早一次接管前的
        // 原灯效写进 exe 同目录的独立小文件，真正交还成功后删除；不碰 settings.ini。
        // 文件已存在就不覆盖——保护最早那次原始快照，别被开机默认/自己刚写的帧冲掉。
        const string SNAPSHOT_FILE = ".lamp-snapshot";
        // 快照有效期 7 天：超过就丢弃重记，免得隔了很久还把早已变过的旧灯效还回去。
        static readonly long SNAPSHOT_TTL_TICKS = TimeSpan.FromDays(7).Ticks;

        // 待机态：持续无声音后已把主灯还回原样，但采集和快照保留，
        // 检测到新播放或重新出声再接管。和手动 Stop 不同：不清快照、不拆服务线程。
        volatile bool standby;
        long quietSinceMs;
        long collectSinceMs;   // 采集宽限起点：RMS=-1 期间用它判断是否已过宽限
        public bool IsStandby { get { return standby; } }

        public void Start()
        {
            if (running) return;
            running = true;
            standby = false;
            quietSinceMs = 0;
            collectSinceMs = Clock.Ms;

            // 先记原主灯，再起引擎。ReadFeature 要拿那把 HID 锁，和 25Hz 的推帧抢起来
            // 一次能卡一百多毫秒；原来放在 pump 第一轮里做，正好和引擎同时开跑，
            // 表现就是"刚切到律动先顿一下"。
            if (hk != null && hk.IsOpen && !snapshotDone)
            {
                snapshotDone = true;
                if (oweRestore) RestoreMain();
                if (savedMain == null && !LoadSnapshotFile()) SnapshotMain();
            }

            // 律动开着才起引擎：关掉律动后引擎还活着、25Hz 的段值帧一直盖在常亮帧上，
            // 表现就是"做了个开关但怎么点灯都在闪"。关掉必须真的把推帧停掉。
            if (Rhythm) StartEngine();

            pump = new Thread(Pump);
            pump.IsBackground = true;
            pump.Start();

            // 起来先给一帧明确状态：采集就绪要几百毫秒，那段时间灯别停在上一档的灯效上
            int r = 255, g = 255, b = 255;
            CoverShot last = Last;
            if (CoverOn && last != null && last.Valid) { r = last.R; g = last.G; b = last.B; }
            ResetSendState();
            OfferColor(r, g, b);

            Log("主灯服务已启动；跟封面=" + (CoverOn ? "开" : "关")
                + "，律动=" + (Rhythm ? "开" : "关") + " 亮度=" + Lum);
        }

        void StartEngine()
        {
            if (engine != null) return;
            collectSinceMs = Clock.Ms;
            engine = new RhythmEngine(delegate (byte[] buf) { SendMainRaw(buf); }, DeviceSpec, Balance,
                                      delegate { return CurrentAppId; });
            engine.LogFn = delegate (string m) { Log(m); };
            engine.Probe = Probe;
            engine.Start();
            Log("律动已启动；采音=" + (DeviceSpec.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? "自动跟随播放器所在设备" : DeviceSpec)
                + "，频谱权重=" + RhythmEngine.BalanceName(Balance));
        }

        void StopEngine()
        {
            if (engine == null) return;
            try { engine.Stop(); } catch { }
            engine = null;
        }

        public void Stop() { Stop(true); }

        // restore=false 用在"参数改了要重启服务"的场景：不还灯、也不重记快照。
        // 原来每次点开关都走一遍"还回原样 → 重新接管"，结果
        // ① 灯要闪一下；② 新快照记到的其实是我们自己刚写的帧，
        //    于是最后真关掉时"还原"的不是用户原来的灯效。
        public void Stop(bool restore)
        {
            if (!running) return;
            running = false;

            if (pump != null)
            {
                try { pump.Join(1200); } catch { }
                pump = null;
            }
            StopEngine();

            if (restore)
            {
                // 推帧全停了才能还灯，否则刚写回就被下一帧盖掉
                RestoreMain();
                if (!oweRestore)
                {
                    savedMain = null;
                    DeleteSnapshotFile();   // 已真正交还，落盘快照一并清掉
                }
                snapshotDone = false;
                standby = false;
                quietSinceMs = 0;
            }
            // 句柄归 TrayContext 所有，这里不关
            StatusText = "";
            Log(restore ? "封面跟随已停止，主灯已还回原样" : "封面跟随已暂停，原灯效快照继续留着");
        }

        bool Push(int r, int g, int b)
        {
            int mode = Rhythm ? RHYTHM_MODE : STEADY_MODE;
            int byte4 = Rhythm ? RHYTHM_BYTE4 : STEADY_BYTE4;
            var d = new byte[] { 7, (byte)mode, 2, (byte)Lum, (byte)byte4, (byte)r, (byte)g, (byte)b };
            return SendMain(d);
        }

        void NoteChange()
        {
            long now = Clock.Ms;
            bool fast = (now - lastChangeMs) < BURST_WINDOW_MS;
            burst = fast ? burst + 1 : 1;
            lastChangeMs = now;

            int h;
            if (holdMs == 0) h = 0;
            else if (!fast) h = holdMs;
            else if (burst >= 4) h = 1400;
            else h = 900;

            holdUntilMs = now + h;
        }

        bool OfferColor(int r, int g, int b)
        {
            // 没开“跟随封面换主灯颜色”时一律压成白光：
            // 否则 SMTC 照样能取到封面，律动的基色会跟着歌偷偷变色，跟开关状态不符
            if (!CoverOn) { r = 255; g = 255; b = 255; }
            lock (gate) { pendR = r; pendG = g; pendB = b; pendQueued = false; }
            bool sent = FlushColor();
            if (!sent) lock (gate) { pendQueued = true; }
            return sent;
        }

        void DropPending()
        {
            lock (gate) { pendR = -1; pendQueued = false; }
        }

        bool FlushColor()
        {
            int r, g, b, mode;
            bool wasQueued, wasMeta;
            lock (gate)
            {
                mode = Rhythm ? RHYTHM_MODE : STEADY_MODE;
                // 模式或亮度变了也算"有新状态要发"：原来只比颜色，
                // 白光切成律动/改亮度档时颜色一模一样，那一帧就被吞了，开关因此看着像坏的
                bool meta = mode != lastMode || Lum != lastLum;

                int nr, ng, nb;
                if (pendR >= 0) { nr = pendR; ng = pendG; nb = pendB; }
                else if (lastR >= 0) { nr = lastR; ng = lastG; nb = lastB; }
                else return true;              // 既没排队的色、也没发过：没东西可发

                long now = Clock.Ms;

                if (now < holdUntilMs) return false;
                if (now - lastPushMs < PUSH_MIN_MS) return false;

                if (!meta &&
                    Math.Abs(nr - lastR) <= SAME_TOL &&
                    Math.Abs(ng - lastG) <= SAME_TOL &&
                    Math.Abs(nb - lastB) <= SAME_TOL)
                {
                    pendR = -1;
                    pendQueued = false;
                    return true;
                }

                r = nr; g = ng; b = nb;
                wasQueued = pendQueued;
                wasMeta = meta;
                pendR = -1;
                pendQueued = false;
                lastR = r; lastG = g; lastB = b;
                lastMode = mode; lastLum = Lum;
                lastPushMs = now;
            }

            if (!Push(r, g, b))
            {
                lock (gate) { lastR = -1; lastMode = -1; }
                return false;
            }
            if (wasQueued) Log("手停了，补发排队中的颜色 (" + r + "," + g + "," + b + ")");
            if (wasMeta) Log("主灯模式/亮度已下发：模式 " + mode + " 亮度 " + Lum
                + " 颜色 " + r + "," + g + "," + b);
            return true;
        }

        static string Fmt(Track t)
        {
            string s = (t.Artist == "" ? "?" : t.Artist) + " - " + (t.Title == "" ? "?" : t.Title);
            return s.Length > 44 ? s.Substring(0, 44) : s;
        }

        // 键盘可能晚到（刚开机、刚插线）。句柄由 HidKeyboard 自己维护和重连，
        // 这里只在它可用时做一次快照。
        bool EnsureKb()
        {
            if (hk == null || !hk.IsOpen) return false;
            if (!snapshotDone)
            {
                snapshotDone = true;
                // 上次没还成的账先补上，再判断要不要重新记
                bool wasOwe = oweRestore;
                if (oweRestore) RestoreMain();
                // 欠账补还成功，说明快照已交还，落盘文件可以删掉
                if (wasOwe && !oweRestore) DeleteSnapshotFile();
                if (savedMain == null && !LoadSnapshotFile()) SnapshotMain();
            }
            return true;
        }

        string SnapshotFilePath()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, SNAPSHOT_FILE);
        }

        // 把内存里的原灯快照写到独立小文件，跨关机重启仍能换回接管前那档灯效。
        // 写失败不影响内存快照：这次运行内交还照常，只是重启后丢这一层。
        void SaveSnapshotFile()
        {
            if (savedMain == null) return;
            try
            {
                string path = SnapshotFilePath();
                if (File.Exists(path)) return;   // 已有最早快照，不覆盖
                var sb = new StringBuilder();
                sb.Append(DateTime.UtcNow.Ticks);
                foreach (byte b in savedMain) sb.Append(',').Append(b);
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                Log("原灯快照已存入本地文件");
            }
            catch (Exception ex)
            {
                Log("快照写本地文件失败：" + ex.Message);
            }
        }

        // 启动/接管时优先从落盘文件恢复原灯快照。文件损坏、字段越界或过期都当作没有，
        // 删掉坏文件后回到现场读键盘；返回是否载入成功。
        bool LoadSnapshotFile()
        {
            try
            {
                string path = SnapshotFilePath();
                if (!File.Exists(path)) return false;
                string[] parts = File.ReadAllText(path, Encoding.UTF8).Split(',');
                if (parts.Length < 8) { DeleteSnapshotFile(); return false; }

                long ticks;
                if (!long.TryParse(parts[0], out ticks)) { DeleteSnapshotFile(); return false; }
                if (DateTime.UtcNow.Ticks - ticks > SNAPSHOT_TTL_TICKS)
                {
                    DeleteSnapshotFile();
                    Log("本地原灯快照已过期，重新读取键盘当前灯效");
                    return false;
                }

                var b = new byte[7];
                for (int i = 0; i < 7; i++)
                {
                    int v;
                    if (!int.TryParse(parts[i + 1], out v)) { DeleteSnapshotFile(); return false; }
                    b[i] = (byte)v;
                }
                savedMain = b;
                Log("已从本地文件恢复原灯快照：模式 " + b[0] + " 颜色 " + b[4] + "," + b[5] + "," + b[6]);
                return true;
            }
            catch
            {
                DeleteSnapshotFile();
                return false;
            }
        }

        void DeleteSnapshotFile()
        {
            try
            {
                string path = SnapshotFilePath();
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        // 接管前把主灯原样记下来：板载档位不存灯效，除此之外没别的地方能查回来。
        // 自己的律动模式号不回存：接管前要是律动，快照记下来，关掉时会把律动模式还给键盘，
        // 等于没还干净；这种情况快照留空，RestoreMain 兜底写静态常亮。
        void SnapshotMain()
        {
            var r = hk == null ? null : hk.ReadFeature(135, 150);
            if (r == null)
            {
                savedMain = null;
                Log("读不到原主灯，交还时按静态常亮兜底");
                return;
            }
            if (r[2] == RHYTHM_MODE)
            {
                savedMain = null;
                Log("原主灯是律动模式，不回存；交还时按静态常亮兜底");
                return;
            }
            savedMain = new byte[] { r[2], r[3], r[4], r[5], r[6], r[7], r[8] };
            Log("已记录原主灯：模式 " + r[2] + " 速度 " + r[3] + " 亮度 " + r[4]
                + " byte4 " + r[5] + " 颜色 " + r[6] + "," + r[7] + "," + r[8]);
            SaveSnapshotFile();
        }

        // 把主灯还给键盘：有快照就按快照原样写一帧；快照为空（读不到 / 原灯是律动）
        // 兜底一帧静态常亮、白光、当前亮度，别把灯留在自己最后推的律动帧上。
        // 这一帧是让路时的“撒手帧”，必须绕过推帧闸门直接写——闸门此刻已判定让路中，
        // 走 SendMain 会把它自己挡掉，等于没还灯。
        void RestoreMain()
        {
            byte[] d;
            if (savedMain != null)
            {
                var s = savedMain;
                d = new byte[] { 7, s[0], s[1], s[2], s[3], s[4], s[5], s[6] };
            }
            else
            {
                d = new byte[] { 7, STEADY_MODE, 2, (byte)Lum, STEADY_BYTE4, 255, 255, 255 };
                Log("原灯快照为空，按静态常亮兜底还灯");
            }
            bool ok = hk != null && hk.SendMainLight(d);
            if (ok)
            {
                oweRestore = false;
                Log("已把主灯还回原样");
            }
            else
            {
                oweRestore = true;
                Log("交还失败，下次键盘连上时补还");
            }
        }

        void Pump()
        {
            string seenKey = "";
            string doneKey = "";
            byte[] lastThumb = null;
            string waitKey = "";
            long noneSinceMs = 0;
            bool noneReported = false;

            while (running)
            {
                try
                {
                    if (!EnsureKb())
                    {
                        StatusText = "";
                        Thread.Sleep(500);
                        continue;
                    }

                    Track head = Media.Peek();
                    double rms = engine != null ? engine.CurrentRms() : -1;

                    // 安静判定（进入待机只看电平，不看 SMTC 会话）：
                    //  常亮模式引擎为 null —— 没有电平信号，不参与自动还灯；
                    //  采到样本（rms>=0）—— 低于阈值算安静；
                    //  采样不足（rms=-1）—— 采集宽限内不算安静，超过宽限仍采不到才按没出声。
                    bool quiet;
                    if (engine == null) quiet = false;
                    else if (rms >= 0) quiet = rms < RMS_QUIET;
                    else quiet = Clock.Ms - collectSinceMs >= COLLECT_GRACE_MS;

                    // 自动还灯（待机）：
                    //  待机中 —— 出现在播会话，或电平重新起来就接管回去。待机后引擎已拆、电平取不到，
                    //  所以退出要靠会话兜底，否则会一直卡在待机；
                    //  非待机 —— 持续安静满宽限时长后还灯待机。游戏/视频出声靠电平压住，静音过场够久才会还。
                    if (standby)
                    {
                        if (head != null || rms > RMS_QUIET) ExitStandby();
                    }
                    else if (quiet)
                    {
                        if (quietSinceMs == 0) quietSinceMs = Clock.Ms;
                        if (Clock.Ms - quietSinceMs >= LEAVE_QUIET_MS) EnterStandby();
                    }
                    else
                    {
                        quietSinceMs = 0;
                    }

                    if (head != null && head.App != CurrentAppId)
                    {
                        Log("播放器：" + head.App + " (" + head.Status + ")");
                        CurrentAppId = head.App;
                    }

                    if (head == null)
                    {
                        if (seenKey != "<none>") seenKey = "<none>";
                        if (noneSinceMs == 0) noneSinceMs = Clock.Ms;
                        if (!noneReported && Clock.Ms - noneSinceMs > 1500)
                        {
                            Log("无媒体会话");
                            noneReported = true;
                            StatusText = "";
                        }
                    }
                    else
                    {
                        noneSinceMs = 0;
                        noneReported = false;
                        if (head.Key != seenKey)
                        {
                            seenKey = head.Key;
                            NoteChange();
                        }
                    }

                    if (head != null && head.Key != doneKey && Clock.Ms >= holdUntilMs)
                    {
                        byte[] thumb = Media.ReadThumb(head);
                        bool sameThumb = (thumb != null && lastThumb != null &&
                                          thumb.Length == lastThumb.Length && Same(thumb, lastThumb));

                        if (sameThumb && head.Key != waitKey)
                        {
                            waitKey = head.Key;
                        }
                        else if (thumb == null || thumb.Length == 0)
                        {
                            DropPending();
                            doneKey = head.Key;
                            waitKey = "";
                        }
                        else
                        {
                            int R = 255, G = 175, B = 120, SR = 255, SG = 255, SB = 255;
                            string dbg = "";
                            bool ok = CoverThemeCore.ExtractLedColor(thumb, out R, out G, out B, out SR, out SG, out SB, out dbg);
                            if (!ok)
                            {
                                Log("取色失败 " + dbg);
                                DropPending();
                                doneKey = head.Key;
                            }
                            else
                            {
                                bool sent = OfferColor(R, G, B);
                                Log("[" + Fmt(head) + "] #" + Hex(SR, SG, SB) + " -> (" + R + "," + G + "," + B + ")"
                                    + (sent ? "" : "  已排队"));
                                StatusText = Fmt(head);

                                // 给设置窗口的预览块留一份快照（不可变对象，整体替换）
                                CoverShot shot = new CoverShot();
                                shot.Track = Fmt(head);
                                shot.SR = SR; shot.SG = SG; shot.SB = SB;
                                // 这里要存“真正发给灯的颜色”。没开跟封面时灯上是白光，
                                // 存取色结果会让预览显示封面紫、灯上却是白的，看着像坏了
                                shot.R = CoverOn ? R : 255;
                                shot.G = CoverOn ? G : 255;
                                shot.B = CoverOn ? B : 255;
                                shot.Thumb = thumb;
                                shot.AtMs = Clock.Ms;
                                shot.Valid = true;
                                Last = shot;

                                doneKey = head.Key;
                                waitKey = "";
                                lastThumb = thumb;
                            }
                        }
                    }

                    // 待机中不主动发我们的颜色帧：灯已还回原灯，别再推帧盖掉
                    if (!standby) FlushColor();
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    Log("ERR " + ex.Message);
                }

                Thread.Sleep(100);
            }
        }

        static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        static string Hex(int r, int g, int b)
        {
            return r.ToString("X2") + g.ToString("X2") + b.ToString("X2");
        }
    }
}
