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
{    // ============================ HID 下发 ============================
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

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vk);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    }

    internal sealed class HidKeyboard
    {
        private const ushort Vid = 12625;
        private static readonly ushort[] Pids = new ushort[] { 20564, 20565 };
        private const int ReportLen = 65;
        private const byte CmdSetConfig = 4;
        private const byte CmdSetSideLight = 8;
        private const byte CmdGetConfig = 132;
        private const byte CmdDongleStatus = 247;
        private const byte CmdDongleFetch = 252;
        private const int PacketLen = 64;

        private bool _wireless;

        private SafeFileHandle _handle;

        // 当前真正在用的那条通道（有线 20564 / 2.4G 20565）
        private string _openPath;

        // 通道选择结果：线和接收器同时插着时，靠探测决定用哪条
        private DateTime _lastSync = DateTime.MinValue;

        // 上一次枚举到的通道集合；变了（插线/拔线）才需要重新探测
        private string _chanSig;

        // 上一次读写失败过，说明这条通道可能没在说话，下一轮要重新探一次
        private bool _ioFailed;

        public void NotifyIoFailed()
        {
            _ioFailed = true;
        }

        public bool ChannelJustSwitched { get; set; }

        public bool IsOpen
        {
            get { return _handle != null && !_handle.IsInvalid && !_handle.IsClosed; }
        }

        public void Close()
        {
            if (_handle != null)
            {
                try { _handle.Dispose(); } catch { }
                _handle = null;
            }
            _openPath = null;
        }

        public bool IsDevicePresent()
        {
            return FindChannels().Count > 0;
        }

        private bool EnsureOpen()
        {
            if (IsOpen) return true;
            if (_openPath == null)
            {
                SyncChannel(true);
                if (_openPath == null) return false;
            }
            string path = _openPath;
            SafeFileHandle h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                h.Dispose();
                h = Native.CreateFile(path, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            }
            if (h.IsInvalid)
            {
                h.Dispose();
                _openPath = null;
                return false;
            }
            _handle = h;
            return true;
        }

        private string FindPath()
        {
            System.Collections.Generic.List<Channel> list = FindChannels();
            return list.Count > 0 ? list[0].Path : null;
        }

        // ============ 通道选择 ============
        // 线和 2.4G 接收器同时插着时，系统里会同时存在两条 mi_02 厂商接口，
        // 但其中只有一条是键盘当前真在用的：键盘在有线模式就连有线，
        // 只有接收器在工作时才有 2.4G。靠探测说话的那一条，而不是抓枚举第一条。

        private struct Channel
        {
            public string Path;
            public bool Wireless;
        }

        private System.Collections.Generic.List<Channel> FindChannels()
        {
            System.Collections.Generic.List<Channel> list = new System.Collections.Generic.List<Channel>();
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
                        if (h.IsInvalid) continue;
                        try
                        {
                            Native.HIDD_ATTRIBUTES attr = new Native.HIDD_ATTRIBUTES();
                            attr.Size = Marshal.SizeOf(typeof(Native.HIDD_ATTRIBUTES));
                            if (Native.HidD_GetAttributes(h, ref attr) && attr.VendorID == Vid)
                            {
                                for (int k = 0; k < Pids.Length; k++)
                                {
                                    if (attr.ProductID == Pids[k])
                                    {
                                        Channel c = new Channel();
                                        c.Path = path;
                                        c.Wireless = (attr.ProductID == 20565);
                                        list.Add(c);
                                        break;
                                    }
                                }
                            }
                        }
                        finally { h.Dispose(); }
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { Native.SetupDiDestroyDeviceInfoList(set); }
            return list;
        }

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

        // 有线通道：真在有线模式下，键盘的厂商接口会回 GetConfig
        private static bool ProbeWired(string path)
        {
            SafeFileHandle h = OpenChannel(path);
            if (h == null) return false;
            try
            {
                for (int t = 0; t < 2; t++)
                {
                    byte[] pkt = new byte[PacketLen];
                    pkt[0] = CmdGetConfig;
                    int sum = 0;
                    for (int i = 0; i < 8; i++) sum += pkt[i];
                    pkt[7] = (byte)(255 - (sum & 255));

                    byte[] buf = new byte[ReportLen];
                    buf[0] = 0;
                    Array.Copy(pkt, 0, buf, 1, PacketLen);
                    if (!Native.HidD_SetFeature(h, buf, ReportLen)) return false;
                    Thread.Sleep(100);

                    byte[] resp = new byte[ReportLen];
                    resp[0] = 0;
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
                for (int t = 0; t < 4; t++)
                {
                    byte[] pkt = new byte[PacketLen];
                    pkt[0] = CmdDongleStatus;
                    int sum = 0;
                    for (int i = 0; i < 8; i++) sum += pkt[i];
                    pkt[7] = (byte)(255 - (sum & 255));

                    byte[] buf = new byte[ReportLen];
                    buf[0] = 0;
                    Array.Copy(pkt, 0, buf, 1, PacketLen);
                    if (!Native.HidD_SetFeature(h, buf, ReportLen)) return false;
                    Thread.Sleep(120);

                    byte[] resp = new byte[ReportLen];
                    resp[0] = 0;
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
            System.Collections.Generic.List<Channel> list = FindChannels();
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

        // 设备同一时刻只能被一个线程操作（后台读档线程 vs 界面线程切档）
        private readonly object _io = new object();

        public bool SetProfile(int profile)
        {
            // 后台正在读档就最多等 50ms；拿不到直接返回 false，由调用方下一个 tick 重试，
            // 绝不让界面线程陪着等满那几百毫秒。
            if (!Monitor.TryEnter(_io, 50)) return false;
            try
            {
                if (!EnsureOpen()) return false;
                if (_wireless && !WaitDongleReady()) return false;
                if (!SendCmd(CmdSetConfig, (byte)profile))
                {
                    _ioFailed = true;
                    Close();
                    return false;
                }
                return true;
            }
            finally { Monitor.Exit(_io); }
        }

        // 读回真实档位
        // 有线：GetConfig(132) 的回包第 3 字节即档位
        // 2.4G：132 只回接收器状态，真正的回包要用 252 取
        public int GetProfile()
        {
            lock (_io) { return GetProfileCore(); }
        }

        private int GetProfileCore()
        {
            if (!EnsureOpen()) return -1;

            if (_wireless)
            {
                if (!WaitDongleReady()) { _ioFailed = true; return -1; }
                if (!SendCmd(CmdGetConfig, 0)) { _ioFailed = true; Close(); return -1; }
                Thread.Sleep(250);
                if (!SendCmd(CmdDongleFetch, 0)) { _ioFailed = true; Close(); return -1; }
                Thread.Sleep(120);
                byte[] wr = new byte[ReportLen];
                wr[0] = 0;
                if (!Native.HidD_GetFeature(_handle, wr, ReportLen)) { _ioFailed = true; return -1; }
                if (wr[1] != CmdGetConfig) { _ioFailed = true; return -1; }
                int wp = wr[2];
                return (wp >= 0 && wp <= 3) ? wp : -1;
            }

            if (!SendCmd(CmdGetConfig, 0)) { _ioFailed = true; Close(); return -1; }
            Thread.Sleep(120);

            byte[] resp = new byte[ReportLen];
            resp[0] = 0;
            if (!Native.HidD_GetFeature(_handle, resp, ReportLen)) { _ioFailed = true; return -1; }

            // resp[0]=reportId, resp[1]=命令回显, resp[2]=档位
            if (resp[1] != CmdGetConfig) { _ioFailed = true; return -1; }
            int profile = resp[2];
            if (profile < 0 || profile > 3) return -1;
            return profile;
        }

        private bool SendCmd(byte cmd, byte arg)
        {
            byte[] pkt = new byte[PacketLen];
            pkt[0] = cmd;
            pkt[1] = arg;
            int sum = 0;
            for (int i = 0; i < 8; i++) sum += pkt[i];
            pkt[7] = (byte)(255 - (sum & 255));

            byte[] buf = new byte[ReportLen];
            buf[0] = 0;
            Array.Copy(pkt, 0, buf, 1, PacketLen);

            return Native.HidD_SetFeature(_handle, buf, ReportLen);
        }

        // 侧灯：命令 08 + 开关01 + 灯效04(常亮) + 亮度 + 速度07 + R G B，校验在 [8]
        // 很长的 payload，校验位不在常见的 [7]，实测必须是 [8] 才会被键盘接受
        //
        // 注意：这条命令只有「颜色 + 开关」是真实可用的。亮度字节实测只在 0 附近才把灯压灭，
        // 1~20 之间肉眼分辨不出档位差；灯效编号也不是驱动那套（驱动里随波逐流=4，
        // 这里写 4 仍是常亮）。所以亮度一律写满 20，调暗靠上层按比例缩 RGB。
        public bool SetSideLight(byte r, byte g, byte b)
        {
            return SetSideLight(r, g, b, SideBrightnessFull);
        }

        public const byte SideBrightnessFull = 20;

        public bool SetSideLight(byte r, byte g, byte b, byte level)
        {
            if (!Monitor.TryEnter(_io, 50)) return false;
            try
            {
                if (!EnsureOpen()) return false;
                if (_wireless && !WaitDongleReady()) return false;

                if (level < 0) level = 0;
                if (level > SideBrightnessFull) level = SideBrightnessFull;

                byte[] pkt = new byte[PacketLen];
                pkt[0] = CmdSetSideLight;
                pkt[1] = 1;    // 开
                pkt[2] = 4;    // 灯效：常亮
                pkt[3] = level; // 亮度档（1 最暗）
                pkt[4] = 7;    // 速度，常亮下无意义，沿用键盘原值
                pkt[5] = r;
                pkt[6] = g;
                pkt[7] = b;
                int sum = 0;
                for (int i = 0; i <= 8; i++) sum += pkt[i];
                pkt[8] = (byte)(255 - (sum & 255));

                byte[] buf = new byte[ReportLen];
                buf[0] = 0;
                Array.Copy(pkt, 0, buf, 1, PacketLen);
                return Native.HidD_SetFeature(_handle, buf, ReportLen);
            }
            finally { Monitor.Exit(_io); }
        }

        // 2.4G：确认接收器已应答（247 反复问，直到第 6 字节非 0）
        // 同时记下状态包第 5 字节：0 = 键盘在线，1 = 键盘休眠/未开机（实测）
        private int _linkFlag = -1;

        public int LinkFlag
        {
            get { return _linkFlag; }
        }

        private bool WaitDongleReady()
        {
            for (int i = 0; i < 8; i++)
            {
                if (!SendCmd(CmdDongleStatus, 0)) return false;
                Thread.Sleep(120);
                byte[] r = new byte[ReportLen];
                r[0] = 0;
                if (Native.HidD_GetFeature(_handle, r, ReportLen) && r[5] != 0)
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
