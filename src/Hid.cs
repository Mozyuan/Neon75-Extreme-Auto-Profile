﻿using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Neon75ExtremeTool
{
    // ============================ Win32 ============================
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDD_ATTRIBUTES
        {
            public int Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [DllImport("hid.dll", SetLastError = true)]
        public static extern void HidD_GetHidGuid(out Guid guid);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES attr);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buffer, int length);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buffer, int length);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr enumerator, IntPtr hwnd, int flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, int index, ref SP_DEVICE_INTERFACE_DATA data);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int detailSize, out int required, IntPtr devInfo);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern int GetWindowThreadProcessId(IntPtr hWnd, out int pid);

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder s, int n);
    }

    // ============================ HID 通道 ============================
    //
    // 键盘只有一条通道真正在说话：USB 直连（PID 5054）或 2.4G 接收器（PID 5055）。
    // 切档、侧灯、主灯、律动帧、读回包全部从这一条通道出去。
    //
    // 为什么必须同一个句柄：Feature report 的缓冲区是设备级的，不是进程级的。
    // 两个句柄各发各的时，一方的 GetFeature 会读到另一方的请求回显，
    // 表现为"设备无响应"，进而被误判成掉线。
    //
    // 有线 / 无线的差异只有两处，都收敛在下面：
    //   1. 通道探测（ProbeWired / ProbeDongle）
    //   2. 发命令前要不要等接收器确认键盘醒着（LinkReady）
    // 其余帧格式、校验位置两边完全一致。
    internal sealed class HidKeyboard
    {
        // ---------------- 协议常量 ----------------
        private const ushort Vid = 12625;          // 0x3151
        private const ushort PidWired = 20564;     // 0x5054
        private const ushort PidDongle = 20565;    // 0x5055

        private const int ReportLen = 65;          // ReportId + 64 字节载荷
        private const int PacketLen = 64;
        private const int SumIndex = 7;            // 绝大多数命令的校验位（帧内偏移）

        private const byte CmdSetConfig = 4;
        private const byte CmdGetConfig = 132;
        private const byte CmdSetSideLight = 8;
        private const byte CmdDongleStatus = 247;
        private const byte CmdDongleFetch = 252;

        /// <summary>侧灯亮度满档。固件把大于 4 的值一律按最高档处理。</summary>
        public const byte SideBrightnessFull = 4;

        // ---------------- 链路状态 ----------------
        private bool _wireless;
        private SafeFileHandle _handle;

        // 当前真正在用的那条通道（有线 5054 / 2.4G 5055）
        private string _openPath;

        // 通道选择结果：线和接收器同时插着时，靠探测决定用哪条
        private DateTime _lastSync = DateTime.MinValue;

        // 上一次枚举到的通道集合；变了（插线/拔线）才需要重新探测
        private string _chanSig;

        // 上一次读写失败过，说明这条通道可能没在说话，下一轮要重新探一次
        private bool _ioFailed;

        // 设备同一时刻只能被一个线程操作（后台读档线程 vs 界面线程切档）
        private readonly object _io = new object();

        // 接收器状态包第 5 字节：0 = 键盘在线，1 = 键盘休眠/未开机（实测）
        private int _linkFlag = -1;

        // 无线链路探测的有效期（Ticks）。期内不再重复跑 247，写失败就清零。
        private long _linkOkUntilTicks;

        /// <summary>通道刚被换过：调用方需要丢掉旧的档位缓存重新读。</summary>
        public bool ChannelJustSwitched { get; set; }

        /// <summary>最近一次接收器状态包的 link 标志；有线连接下无意义。</summary>
        public int LinkFlag { get { return _linkFlag; } }

        public bool IsOpen
        {
            get { return _handle != null && !_handle.IsInvalid && !_handle.IsClosed; }
        }

        public bool IsWireless
        {
            get
            {
                // 还没打开过设备时先探一次，否则会默认当成有线，界面文案就错了
                if (!IsOpen)
                {
                    try { SyncChannel(false); } catch { }
                }
                return _wireless;
            }
        }

        public void Close()
        {
            if (_handle != null)
            {
                try { _handle.Dispose(); } catch { }
                _handle = null;
            }
            _openPath = null;
            _linkOkUntilTicks = 0;
        }

        public bool IsDevicePresent()
        {
            return FindChannels().Count > 0;
        }

        // ---------------- 帧原语 ----------------
        //
        // 所有命令都是同一套壳：payload（命令码 + 参数）→ 补校验 → ReportId 前置成 65 字节。
        // 校验位不统一（多数在帧内第 7 字节，侧灯在第 8），所以显式传 sumIndex。

        private static byte[] Frame(byte[] payload, int sumIndex)
        {
            byte[] pkt = new byte[PacketLen];
            Array.Copy(payload, pkt, payload.Length);
            int sum = 0;
            for (int i = 0; i < sumIndex; i++) sum += pkt[i];
            pkt[sumIndex] = (byte)(255 - (sum & 255));

            byte[] buf = new byte[ReportLen];
            buf[0] = 0;
            Array.Copy(pkt, 0, buf, 1, PacketLen);
            return buf;
        }

        private bool Write(byte[] frame)
        {
            bool ok = Native.HidD_SetFeature(_handle, frame, ReportLen);
            // 2.4G 写失败多半是链路掉了（键盘休眠/超出范围），作废有效期让下次重探
            if (!ok && _wireless) _linkOkUntilTicks = 0;
            return ok;
        }

        private byte[] Read()
        {
            byte[] resp = new byte[ReportLen];
            resp[0] = 0;
            if (!Native.HidD_GetFeature(_handle, resp, ReportLen)) return null;
            return resp;
        }

        // 无线要先确认接收器在、键盘醒着；有线永远就绪。
        // 这是有线和无线之间唯一的行为差异，后面的无线模式细化也只需要动这里。
        //
        // 但探测本身要 220ms 起、还要 Read 一包，律动模式下每帧都探就等于每帧都被推翻：
        // 所以探通一次就记个有效期，期内直接放行；写失败立刻作废，下次重探。
        private bool LinkReady()
        {
            if (!_wireless) return true;
            if (DateTime.UtcNow.Ticks < _linkOkUntilTicks) return true;
            if (!WaitDongleReady()) return false;
            _linkOkUntilTicks = DateTime.UtcNow.AddMilliseconds(LinkOkMs).Ticks;
            return true;
        }

        private const int LinkOkMs = 8000;

        // ---------------- 通道选择 ----------------

        private struct Channel
        {
            public string Path;
            public bool Wireless;
        }

        private List<Channel> FindChannels()
        {
            List<Channel> list = new List<Channel>();
            Guid hidGuid;
            Native.HidD_GetHidGuid(out hidGuid);
            IntPtr set = Native.SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, 0x12);
            if (set == IntPtr.Zero || set.ToInt64() == -1) return list;
            try
            {
                for (int i = 0; ; i++)
                {
                    Native.SP_DEVICE_INTERFACE_DATA did = new Native.SP_DEVICE_INTERFACE_DATA();
                    did.cbSize = Marshal.SizeOf(typeof(Native.SP_DEVICE_INTERFACE_DATA));
                    if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref did)) break;

                    int required = 0;
                    Native.SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out required, IntPtr.Zero);
                    if (required <= 0) continue;

                    IntPtr detail = Marshal.AllocHGlobal(required);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!Native.SetupDiGetDeviceInterfaceDetail(set, ref did, detail, required, out required, IntPtr.Zero)) continue;
                        string path = Marshal.PtrToStringAuto(new IntPtr(detail.ToInt64() + 4));
                        if (path == null || path.IndexOf("mi_02", StringComparison.OrdinalIgnoreCase) < 0) continue;

                        SafeFileHandle h = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                        if (h.IsInvalid) { h.Dispose(); continue; }
                        try
                        {
                            Native.HIDD_ATTRIBUTES attr = new Native.HIDD_ATTRIBUTES();
                            attr.Size = Marshal.SizeOf(typeof(Native.HIDD_ATTRIBUTES));
                            if (!Native.HidD_GetAttributes(h, ref attr) || attr.VendorID != Vid) continue;
                            if (attr.ProductID != PidWired && attr.ProductID != PidDongle) continue;

                            Channel c = new Channel();
                            c.Path = path;
                            c.Wireless = (attr.ProductID == PidDongle);
                            list.Add(c);
                        }
                        finally { h.Dispose(); }
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { Native.SetupDiDestroyDeviceInfoList(set); }
            return list;
        }

        // 读写权限都试一遍：有的系统上只给其中一种
        private static SafeFileHandle OpenChannel(string path)
        {
            SafeFileHandle h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                h.Dispose();
                h = Native.CreateFile(path, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            }
            if (h.IsInvalid) { h.Dispose(); return null; }
            return h;
        }

        private bool EnsureOpen()
        {
            if (IsOpen) return true;
            if (_openPath == null)
            {
                SyncChannel(true);
                if (_openPath == null) return false;
            }
            SafeFileHandle h = OpenChannel(_openPath);
            if (h == null)
            {
                _openPath = null;
                return false;
            }
            _handle = h;
            return true;
        }

        // 有线通道：真在有线模式下，键盘的厂商接口会回 GetConfig
        private static bool ProbeWired(string path)
        {
            SafeFileHandle h = OpenChannel(path);
            if (h == null) return false;
            try
            {
                byte[] req = Frame(new byte[] { CmdGetConfig }, SumIndex);
                for (int t = 0; t < 2; t++)
                {
                    if (!Native.HidD_SetFeature(h, req, ReportLen)) return false;
                    Thread.Sleep(100);

                    byte[] resp = new byte[ReportLen];
                    if (Native.HidD_GetFeature(h, resp, ReportLen) && resp[1] == CmdGetConfig && resp[2] <= 3)
                        return true;
                }
                return false;
            }
            finally { h.Dispose(); }
        }

        // 2.4G 通道：接收器报「键盘在线」才算这条通道可用
        private static bool ProbeDongle(string path)
        {
            SafeFileHandle h = OpenChannel(path);
            if (h == null) return false;
            try
            {
                byte[] req = Frame(new byte[] { CmdDongleStatus }, SumIndex);
                for (int t = 0; t < 4; t++)
                {
                    if (!Native.HidD_SetFeature(h, req, ReportLen)) return false;
                    Thread.Sleep(120);

                    byte[] resp = new byte[ReportLen];
                    if (Native.HidD_GetFeature(h, resp, ReportLen) && resp[1] == CmdDongleStatus)
                    {
                        if (resp[5] != 0) return resp[4] == 0;   // r[5] 非 0 表示链路在，r[4]==0 表示键盘醒着
                    }
                }
                return false;
            }
            finally { h.Dispose(); }
        }

        // 重新选一次通道。
        // 只在「有必要」时探测：强制、句柄没开、上一次读写失败、枚举到的通道集合变了。
        // 平时（句柄好着、通道没变）一律不碰设备——探测要另开句柄发 feature 报告，
        // 探得太勤会把读档的回包搅乱，表现成"写的是板载2、读回来还是旧的板载3"。
        public bool SyncChannel(bool force)
        {
            List<Channel> list = FindChannels();
            string sig = "";
            for (int i = 0; i < list.Count; i++) sig += list[i].Path + "|";

            bool needProbe = force || !IsOpen || _ioFailed || (sig != _chanSig);
            if (!needProbe) return true;
            if (!force && (DateTime.UtcNow - _lastSync).TotalSeconds < 3) return true;

            _lastSync = DateTime.UtcNow;
            _ioFailed = false;
            _chanSig = sig;

            Channel wired = new Channel();
            Channel dongle = new Channel();
            bool hasWired = false, hasDongle = false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Wireless) { dongle = list[i]; hasDongle = true; }
                else { wired = list[i]; hasWired = true; }
            }

            Channel pick = new Channel();
            bool picked = false;

            // 判据：接收器说「键盘在线」＝键盘真在走 2.4G，优先它；
            // 否则看有线接口会不会回 GetConfig；两条都不说话就沿用上次那条。
            if (hasDongle && ProbeDongle(dongle.Path)) { pick = dongle; picked = true; }
            else if (hasWired && ProbeWired(wired.Path)) { pick = wired; picked = true; }
            else if (_openPath != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Path == _openPath) { pick = list[i]; picked = true; break; }
                }
            }
            if (!picked && hasDongle) { pick = dongle; picked = true; }
            else if (!picked && hasWired) { pick = wired; picked = true; }

            if (!picked)
            {
                if (_openPath != null) ChannelJustSwitched = true;
                Close();
                return false;
            }

            if (_openPath == pick.Path)
            {
                _wireless = pick.Wireless;
                return true;
            }

            if (_openPath != null) ChannelJustSwitched = true;
            Close();
            _openPath = pick.Path;
            _wireless = pick.Wireless;
            return true;
        }

        // ---------------- 档位 ----------------

        public bool SetProfile(int profile)
        {
            // 后台正在读档就最多等 50ms；拿不到直接返回 false，由调用方下一个 tick 重试，
            // 绝不让界面线程陪着等满那几百毫秒。
            if (!Monitor.TryEnter(_io, 50)) return false;
            try
            {
                if (!EnsureOpen()) return false;
                if (!LinkReady()) return false;
                if (!Write(Frame(new byte[] { CmdSetConfig, (byte)profile }, SumIndex)))
                {
                    _ioFailed = true;
                    Close();
                    return false;
                }
                return true;
            }
            finally { Monitor.Exit(_io); }
        }

        /// <summary>读回真实档位；读不到返回 -1。</summary>
        public int GetProfile()
        {
            lock (_io) { return GetProfileCore(); }
        }

        private int GetProfileCore()
        {
            if (!EnsureOpen()) return -1;
            if (!LinkReady()) { _ioFailed = true; return -1; }

            if (_wireless)
            {
                // 2.4G：132 只回接收器状态，真正的回包要用 252 从接收器缓存里取。
                // 走和主灯同一个读取实现，顺带拿到无线时的重试。
                byte[] respW = ReadFeature(CmdGetConfig, 250);
                if (respW == null) { _ioFailed = true; return -1; }
                int pw = respW[2];
                return (pw >= 0 && pw <= 3) ? pw : -1;
            }
            else
            {
                if (!Write(Frame(new byte[] { CmdGetConfig }, SumIndex))) { _ioFailed = true; Close(); return -1; }
                Thread.Sleep(120);
            }

            byte[] resp = Read();
            if (resp == null) { _ioFailed = true; return -1; }
            // resp[0]=reportId, resp[1]=命令回显, resp[2]=档位
            if (resp[1] != CmdGetConfig) { _ioFailed = true; return -1; }
            int profile = resp[2];
            if (profile < 0 || profile > 3) return -1;
            return profile;
        }

        // ---------------- 侧灯 ----------------

        /// <summary>侧灯：开关 + 灯效（常亮） + 亮度 + 速度 + RGB。校验位在帧内第 8 字节。</summary>
        public bool SetSideLight(byte r, byte g, byte b, int level)
        {
            if (!Monitor.TryEnter(_io, 50)) return false;
            try
            {
                if (!EnsureOpen()) return false;
                if (!LinkReady()) return false;

                if (level < 0) level = 0;
                if (level > SideBrightnessFull) level = SideBrightnessFull;

                byte[] payload = new byte[] { CmdSetSideLight, 1, 4, (byte)level, 7, r, g, b };
                return Write(Frame(payload, 8));
            }
            finally { Monitor.Exit(_io); }
        }

        // ---------------- 主灯 ----------------

        /// <summary>主灯帧：[7, 模式, 速度, 亮度, byte4, R, G, B]，校验紧随最后一个参数。</summary>
        public bool SendMainLight(byte[] data)
        {
            lock (_io)
            {
                if (!EnsureOpen()) return false;
                if (!LinkReady()) return false;
                return Write(Frame(data, data.Length));
            }
        }

        /// <summary>律动帧（0xFE / 0x0D）自带完整格式和校验，原样写入。</summary>
        public bool SendRawFrame(byte[] buf65)
        {
            lock (_io)
            {
                if (!EnsureOpen()) return false;
                if (!LinkReady()) return false;
                return Write(buf65);
            }
        }

        /// <summary>
        /// 读回包：SetFeature 发请求 → 等固件填缓冲 → GetFeature 取回。
        /// 整段必须在锁内，否则中途插进一帧推色就把回包冲掉了。
        /// </summary>
        public byte[] ReadFeature(byte cmd, int waitMs)
        {
            if (!Monitor.TryEnter(_io, 250)) return null;
            try
            {
                if (!EnsureOpen()) return null;
                if (!LinkReady()) return null;

                // 2.4G 走空口，往返比有线慢，等的下限抬到 250ms
                if (_wireless && waitMs < 250) waitMs = 250;

                // 无线偶发丢包（回包没进缓存 / 252 取早了），同一命令再试一次
                int tries = _wireless ? 2 : 1;
                for (int t = 0; t < tries; t++)
                {
                    // 读命令的校验位在 buffer[7]（＝帧内第 6 字节），跟写命令不同，实测只有这样才通
                    byte[] req = new byte[ReportLen];
                    req[1] = cmd;
                    req[7] = (byte)((255 - cmd) & 255);
                    if (!Write(req)) return null;

                    Thread.Sleep(waitMs);

                    // 2.4G：键盘的回包先进接收器缓存，得再用 252 把它拉出来（和读档位同一套）
                    if (_wireless)
                    {
                        byte[] fetch = Frame(new byte[] { CmdDongleFetch }, SumIndex);
                        if (!Write(fetch)) return null;
                        Thread.Sleep(120);
                    }

                    byte[] resp = Read();
                    if (resp != null && resp[1] == cmd) return resp;
                    if (!_wireless) return null;
                }
                return null;
            }
            catch { return null; }
            finally { Monitor.Exit(_io); }
        }

        // ---------------- 2.4G 链路 ----------------

        // 确认接收器已应答（247 反复问，直到第 6 字节非 0）
        private bool WaitDongleReady()
        {
            byte[] req = Frame(new byte[] { CmdDongleStatus }, SumIndex);
            for (int i = 0; i < 8; i++)
            {
                if (!Write(req)) return false;
                Thread.Sleep(120);

                byte[] r = Read();
                if (r != null && r[5] != 0)
                {
                    _linkFlag = r[4];
                    return true;
                }
                Thread.Sleep(100);
            }
            return false;
        }
    }
}
