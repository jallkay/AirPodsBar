// btaudio.exe - user-mode helper for iPhone <-> PC AirPods switching.
// No kernel driver, no Test Mode, no admin.
//
//   btaudio connect    <MAC>  - make Windows connect the headset (AirPods leave the iPhone)
//   btaudio disconnect <MAC>  - drop it (AirPods fall back to the iPhone)
//   btaudio sessions          - one line per audio session that is producing sound:
//                               "<peak> <pid> <process>"   (nothing printed = PC silent)
//
// connect/disconnect use KSPROPERTY_ONESHOT_RECONNECT / _DISCONNECT of the Windows
// Bluetooth A2DP driver, sent straight to the A2DP KS filter's "SRC" interface. That
// interface stays enabled while the headset is disconnected, unlike the audio endpoint.
// MAC is the classic Bluetooth address without colons, e.g. A1B2C3D4E5F6.
using System;
using System.Runtime.InteropServices;

static class BtAudio
{
    // ---------- KS property path (connect / disconnect) ----------
    [StructLayout(LayoutKind.Sequential)] struct KSPROPERTY { public Guid Set; public int Id; public int Flags; }
    static readonly Guid KSPROPSETID_BtAudio = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
    const int KSPROPERTY_ONESHOT_RECONNECT = 0, KSPROPERTY_ONESHOT_DISCONNECT = 1, KSPROPERTY_TYPE_GET = 1;
    const uint IOCTL_KS_PROPERTY = 0x002F0003;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr h, uint code, ref KSPROPERTY inBuf, int inLen, IntPtr outBuf, int outLen, out int ret, IntPtr ov);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static string FindA2dpFilter(string mac)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("pnputil",
            "/enum-interfaces /class {6994AD04-93EF-11D0-A3CC-00A0C9223196}")
        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        var pr = System.Diagnostics.Process.Start(psi);
        string all = pr.StandardOutput.ReadToEnd(); pr.WaitForExit();
        foreach (var raw in all.Split('\n'))
        {
            string line = raw.Trim();
            int at = line.IndexOf("\\\\?\\");
            if (at < 0) continue;
            string path = line.Substring(at);
            if (path.ToUpperInvariant().Contains(mac) && path.ToLowerInvariant().Contains("{0000110b-") && path.EndsWith("\\SRC"))
                return path;
        }
        return null;
    }

    static int Ks(string op, string mac)
    {
        mac = mac.Replace(":", "").Replace("-", "").ToUpperInvariant();
        string path = FindA2dpFilter(mac);
        if (path == null) { Console.WriteLine("error no-a2dp-interface " + mac); return 2; }
        IntPtr h = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);
        if (h == new IntPtr(-1)) { Console.WriteLine("error open " + Marshal.GetLastWin32Error()); return 3; }
        var p = new KSPROPERTY
        {
            Set = KSPROPSETID_BtAudio,
            Id = op == "connect" ? KSPROPERTY_ONESHOT_RECONNECT : KSPROPERTY_ONESHOT_DISCONNECT,
            Flags = KSPROPERTY_TYPE_GET
        };
        int ret;
        bool ok = DeviceIoControl(h, IOCTL_KS_PROPERTY, ref p, Marshal.SizeOf(p), IntPtr.Zero, 0, out ret, IntPtr.Zero);
        int err = Marshal.GetLastWin32Error();
        CloseHandle(h);
        Console.WriteLine(ok ? "ok " + op : "error ioctl " + err);
        return ok ? 0 : 1;
    }

    // ---------- Core Audio path (is the PC playing anything?) ----------
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator { int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection c); }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection { int GetCount(out int n); int Item(int i, out IMMDevice d); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice { int Activate(ref Guid iid, int ctx, IntPtr prm, [MarshalAs(UnmanagedType.IUnknown)] out object o); }
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        int GetAudioSessionControl(IntPtr a, int b, out IntPtr c);
        int GetSimpleAudioVolume(IntPtr a, int b, out IntPtr c);
        int GetSessionEnumerator(out IAudioSessionEnumerator e);
    }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator { int GetCount(out int n); int GetSession(int i, out IAudioSessionControl2 s); }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        int GetState(out int s); int GetDisplayName(out IntPtr s); int SetDisplayName(string s, ref Guid g);
        int GetIconPath(out IntPtr s); int SetIconPath(string s, ref Guid g); int GetGroupingParam(out Guid g);
        int SetGroupingParam(ref Guid g, ref Guid c); int RegisterAudioSessionNotification(IntPtr n);
        int UnregisterAudioSessionNotification(IntPtr n);
        int GetSessionIdentifier(out IntPtr s); int GetSessionInstanceIdentifier(out IntPtr s);
        int GetProcessId(out int pid);
        [PreserveSig] int IsSystemSoundsSession();
    }
    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation { int GetPeakValue(out float p); }

    static int Sessions()
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
        IMMDeviceCollection col; en.EnumAudioEndpoints(0 /*eRender*/, 1 /*ACTIVE*/, out col);
        int n; col.GetCount(out n);
        for (int i = 0; i < n; i++)
        {
            try
            {
                IMMDevice d; col.Item(i, out d);
                object o; var iid = typeof(IAudioSessionManager2).GUID;
                d.Activate(ref iid, 23, IntPtr.Zero, out o);
                IAudioSessionEnumerator se; ((IAudioSessionManager2)o).GetSessionEnumerator(out se);
                int sc; se.GetCount(out sc);
                for (int j = 0; j < sc; j++)
                {
                    IAudioSessionControl2 s; se.GetSession(j, out s);
                    int st; s.GetState(out st);
                    if (st != 1 /*Active*/ || s.IsSystemSoundsSession() == 0) continue;
                    float peak = 0;
                    try { float pk; ((IAudioMeterInformation)s).GetPeakValue(out pk); peak = pk; } catch { }
                    int pid; s.GetProcessId(out pid);
                    string proc = "?";
                    try { proc = System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch { }
                    Console.WriteLine(peak.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) + " " + pid + " " + proc);
                }
            }
            catch { }
        }
        return 0;
    }

    static int Main(string[] a)
    {
        string cmd = a.Length > 0 ? a[0].ToLowerInvariant() : "";
        if ((cmd == "connect" || cmd == "disconnect") && a.Length == 2) return Ks(cmd, a[1]);
        if (cmd == "sessions") return Sessions();
        Console.WriteLine("usage: btaudio connect|disconnect <MAC>   |   btaudio sessions");
        return 1;
    }
}
