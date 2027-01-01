// 音频输出设备枚举与按设备创建 WASAPI 回环采集。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

static class AudioPick
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        int RegisterEndpointNotificationCallback(IntPtr client);
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDeviceCollection
    {
        int GetCount(out int count);
        int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDevice
    {
        int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        int OpenPropertyStore(int access, out IPropertyStore props);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPropertyStore
    {
        int GetCount(out int count);
        int GetAt(int index, out PROPERTYKEY key);
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        int Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROPERTYKEY { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Explicit)]
    public struct PROPVARIANT
    {
        [FieldOffset(0)] public short vt;
        [FieldOffset(8)] public IntPtr pointerValue;
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioClient
    {
        int Initialize(int shareMode, int streamFlags, long bufDur, long periodicity, IntPtr fmt, IntPtr sessionGuid);
        int GetBufferSize(out int frames);
        int GetStreamLatency(out long lat);
        int GetCurrentPadding(out int pad);
        int IsFormatSupported(int mode, IntPtr fmt, out IntPtr closest);
        int GetMixFormat(out IntPtr fmt);
        int GetDevicePeriod(out long def, out long min);
        int Start();
        int Stop();
        int Reset();
        int SetEventHandle(IntPtr ev);
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object svc);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioCaptureClient
    {
        int GetBuffer(out IntPtr data, out int frames, out int flags, out long pos, out long qpc);
        int ReleaseBuffer(int frames);
        int GetNextPacketSize(out int frames);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioSessionManager2
    {
        int GetAudioSessionControl(ref Guid guid, int flags, out IntPtr sessionControl);
        int GetSimpleAudioVolume(ref Guid guid, int flags, out IntPtr audioVolume);
        int GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
        int RegisterSessionNotification(IntPtr notify);
        int UnregisterSessionNotification(IntPtr notify);
        int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notify);
        int UnregisterDuckNotification(IntPtr notify);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioSessionEnumerator
    {
        int GetCount(out int count);
        int GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioSessionControl2
    {
        int GetState(out int state);
        int GetDisplayName(out IntPtr name);
        int SetDisplayName(IntPtr name, ref Guid eventContext);
        int GetIconPath(out IntPtr path);
        int SetIconPath(IntPtr path, ref Guid eventContext);
        int GetGroupingParam(out Guid param);
        int SetGroupingParam(ref Guid param, ref Guid eventContext);
        int RegisterAudioSessionNotification(IntPtr notify);
        int UnregisterAudioSessionNotification(IntPtr notify);
        int GetSessionIdentifier(out IntPtr id);
        int GetSessionInstanceIdentifier(out IntPtr id);
        int GetProcessId(out uint pid);
        int IsSystemSoundsSession();
        int SetDuckingPreference(bool optOut);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct WAVEFORMATEX
    {
        public short wFormatTag;
        public short nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public short nBlockAlign;
        public short wBitsPerSample;
        public short cbSize;
    }

    public class DeviceRef
    {
        public string Name;
        public string Id;
        public IMMDevice Dev;
        public bool IsDefault;
    }

    const int eRender = 0;
    const int eConsole = 0;
    const int DEVICE_STATE_ACTIVE = 1;
    const int LOOPBACK = 0x00020000;
    const int SHARED = 0;

    static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    static IMMDeviceEnumerator Enumerator()
    {
        return (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
    }

    static string NameOf(IMMDevice dev)
    {
        try
        {
            IPropertyStore ps;
            if (dev.OpenPropertyStore(0, out ps) != 0) return "(无名)";
            var pk = new PROPERTYKEY();
            pk.fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");
            pk.pid = 14;
            PROPVARIANT pv;
            if (ps.GetValue(ref pk, out pv) != 0) return "(无名)";
            if (pv.pointerValue == IntPtr.Zero) return "(无名)";
            return Marshal.PtrToStringUni(pv.pointerValue);
        }
        catch { return "(无名)"; }
    }

    /// 列出所有活动的输出设备
    public static List<DeviceRef> All()
    {
        var list = new List<DeviceRef>();
        var en = Enumerator();
        string defId = "";
        IMMDevice def;
        if (en.GetDefaultAudioEndpoint(eRender, eConsole, out def) == 0) def.GetId(out defId);

        IMMDeviceCollection coll;
        if (en.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out coll) != 0) return list;
        int n;
        coll.GetCount(out n);
        for (int i = 0; i < n; i++)
        {
            IMMDevice d;
            if (coll.Item(i, out d) != 0) continue;
            string id;
            d.GetId(out id);
            var r = new DeviceRef();
            r.Name = NameOf(d);
            r.Id = id;
            r.Dev = d;
            r.IsDefault = (id == defId);
            list.Add(r);
        }
        return list;
    }

    /// 按规则挑设备：
    ///   default      系统默认输出
    ///   all          所有 Sonar 虚拟输出 + 默认设备（去重）
    ///   <关键词>     名字里含该关键词的设备，多个用逗号分隔
    public static List<DeviceRef> Resolve(string spec)
    {
        var all = All();
        var picked = new List<DeviceRef>();
        spec = (spec ?? "all").Trim();

        if (spec.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var d in all) if (d.IsDefault) { picked.Add(d); break; }
            if (picked.Count == 0 && all.Count > 0) picked.Add(all[0]);
            return picked;
        }

        if (spec.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var d in all)
            {
                if (d.Name.IndexOf("Sonar", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    d.Name.IndexOf("Microphone", StringComparison.OrdinalIgnoreCase) < 0)
                    picked.Add(d);
            }
            // 系统默认也带上，防止 Sonar 没在用时采不到
            foreach (var d in all)
                if (d.IsDefault && !Contains(picked, d.Id)) picked.Add(d);
            if (picked.Count == 0 && all.Count > 0) picked.Add(all[0]);
            return picked;
        }

        var keys = spec.Split(new char[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var k in keys)
        {
            string kw = k.Trim();
            foreach (var d in all)
            {
                if (d.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0 && !Contains(picked, d.Id))
                    picked.Add(d);
            }
        }
        return picked;
    }

    static bool Contains(List<DeviceRef> list, string id)
    {
        foreach (var d in list) if (d.Id == id) return true;
        return false;
    }

    /// 在指定设备上打开回环采集
    public static IAudioCaptureClient CreateOn(DeviceRef dev, out WAVEFORMATEX fmt, out IAudioClient ac)
    {
        object o;
        Guid iid = IID_IAudioClient;
        int hr = dev.Dev.Activate(ref iid, 23, IntPtr.Zero, out o);
        if (hr != 0) throw new Exception("Activate 0x" + hr.ToString("X8"));
        ac = (IAudioClient)o;

        IntPtr pfmt;
        hr = ac.GetMixFormat(out pfmt);
        if (hr != 0) throw new Exception("GetMixFormat 0x" + hr.ToString("X8"));
        fmt = (WAVEFORMATEX)Marshal.PtrToStructure(pfmt, typeof(WAVEFORMATEX));

        hr = ac.Initialize(SHARED, LOOPBACK, 10000000, 0, pfmt, IntPtr.Zero);
        if (hr != 0)
        {
            Marshal.FreeCoTaskMem(pfmt);
            throw new Exception("Initialize 0x" + hr.ToString("X8"));
        }
        Marshal.FreeCoTaskMem(pfmt);

        object cap;
        Guid gi = IID_IAudioCaptureClient;
        hr = ac.GetService(ref gi, out cap);
        if (hr != 0) throw new Exception("GetService 0x" + hr.ToString("X8"));
        return (IAudioCaptureClient)cap;
    }

    /// 一台设备上的一条音频会话：谁（pid）正挂在这台设备上、状态如何
    public class SessionLoc
    {
        public string DeviceId = "";
        public string DeviceName = "";
        public IMMDevice Dev;          // 直接带上设备引用，省得调用方再枚举一遍
        public uint Pid;
        public int State;      // 1 = Active（真正在出声）
    }

    /// 枚举所有输出设备上的全部音频会话。
    /// Sonar 判断「某个应用在哪条线」靠的就是这份对应关系，所以直接读它比问 Sonar 更可靠。
    public static List<SessionLoc> Sessions()
    {
        var res = new List<SessionLoc>();
        var en = Enumerator();
        IMMDeviceCollection coll;
        if (en.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out coll) != 0) return res;
        int n;
        coll.GetCount(out n);
        for (int i = 0; i < n; i++)
        {
            IMMDevice d;
            if (coll.Item(i, out d) != 0) continue;
            string devId;
            d.GetId(out devId);
            string devName = NameOf(d);

            object o;
            Guid iid = IID_IAudioSessionManager2;
            if (d.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) continue;
            var mgr = (IAudioSessionManager2)o;
            IAudioSessionEnumerator se;
            if (mgr.GetSessionEnumerator(out se) != 0) continue;
            int cnt;
            se.GetCount(out cnt);
            for (int k = 0; k < cnt; k++)
            {
                IAudioSessionControl2 sc;
                if (se.GetSession(k, out sc) != 0) continue;
                uint pid;
                if (sc.GetProcessId(out pid) != 0) continue;
                int st;
                sc.GetState(out st);
                var s = new SessionLoc();
                s.DeviceId = devId;
                s.DeviceName = devName;
                s.Dev = d;
                s.Pid = pid;
                s.State = st;
                res.Add(s);
            }
        }
        return res;
    }

    // 从播放器给的 AUMID 反查进程号：AUMID 里通常含进程名（如 Tencent.QQMusic → QQMusic）
    public static HashSet<uint> PidsForApp(string aumid)
    {
        var set = new HashSet<uint>();
        if (string.IsNullOrEmpty(aumid)) return set;
        string a = aumid.ToLowerInvariant();
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                string nm = p.ProcessName;
                if (nm == null || nm.Length < 3) continue;
                if (a.IndexOf(nm.ToLowerInvariant(), StringComparison.Ordinal) >= 0)
                    set.Add((uint)p.Id);
            }
            catch { }
            finally { p.Dispose(); }   // 不留句柄，这个函数每两秒就要跑一次
        }
        return set;
    }
}
