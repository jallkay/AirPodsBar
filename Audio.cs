// Audio.cs - output routing and media control for AirPodsBar.
//   AudioRouting: find the AirPods' stereo (A2DP) output, make it the Windows default,
//                 mute/unmute an output, and get told the instant an output appears/disappears.
//   MediaCtl:     pause / resume whatever is playing, via Windows' media sessions (the same
//                 ones the media flyout and keyboard media keys control: browsers, Spotify, ...).
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

static class AudioRouting
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection c);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice d);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice d);
        int RegisterEndpointNotificationCallback(IMMNotificationClient c);
        int UnregisterEndpointNotificationCallback(IMMNotificationClient c);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection { int GetCount(out int n); int Item(int i, out IMMDevice d); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        int Activate(ref Guid iid, int ctx, IntPtr prm, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        int OpenPropertyStore(int access, out IPropertyStore ps);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetState(out int state);
    }
    [StructLayout(LayoutKind.Sequential)] public struct PROPERTYKEY { public Guid fmtid; public int pid; }
    [StructLayout(LayoutKind.Sequential)] struct PROPVARIANT { public ushort vt, r1, r2, r3; public IntPtr p; public IntPtr p2; }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore { int GetCount(out int c); int GetAt(int i, out PROPERTYKEY k); int GetValue(ref PROPERTYKEY k, out PROPVARIANT v); }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMNotificationClient
    {
        void OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, int state);
        void OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
        void OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
        void OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string id);
        void OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PROPERTYKEY key);
    }

    // Undocumented but long-stable interface behind the Sound control panel's "Set Default"
    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] class PolicyConfigCo { }
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string a, IntPtr b);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string a, int b, IntPtr c);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string a);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string a, IntPtr b, IntPtr c);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string a, IntPtr b);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string a, IntPtr b);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string a, IntPtr b);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string a, IntPtr b, IntPtr c);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string a, IntPtr b, IntPtr c);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string a, int b);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr n); int UnregisterControlChangeNotify(IntPtr n); int GetChannelCount(out int c);
        int SetMasterVolumeLevel(float l, IntPtr ctx); int SetMasterVolumeLevelScalar(float l, IntPtr ctx);
        int GetMasterVolumeLevel(out float l); int GetMasterVolumeLevelScalar(out float l);
        int SetChannelVolumeLevel(int ch, float l, IntPtr ctx); int SetChannelVolumeLevelScalar(int ch, float l, IntPtr ctx);
        int GetChannelVolumeLevel(int ch, out float l); int GetChannelVolumeLevelScalar(int ch, out float l);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr ctx);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    static readonly PROPERTYKEY PKEY_ContainerId = new PROPERTYKEY { fmtid = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), pid = 2 };
    static readonly PROPERTYKEY PKEY_FormFactor = new PROPERTYKEY { fmtid = new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), pid = 0 };
    static readonly PROPERTYKEY PKEY_FriendlyName = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };

    static IMMDeviceEnumerator En() { return (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))); }

    // The AirPods' stereo output ("Headphones", form factor 3), not the hands-free one.
    public static string FindA2dp(Guid container, int mask = 1)
    {
        if (container == Guid.Empty) return null;
        IMMDeviceCollection col; En().EnumAudioEndpoints(0, mask, out col);
        int n; col.GetCount(out n);
        string fallback = null;
        for (int i = 0; i < n; i++)
        {
            try
            {
                IMMDevice d; col.Item(i, out d);
                IPropertyStore ps; d.OpenPropertyStore(0, out ps);
                var k = PKEY_ContainerId; PROPVARIANT v; ps.GetValue(ref k, out v);
                if (v.vt != 72 /*VT_CLSID*/ || v.p == IntPtr.Zero) continue;
                var g = (Guid)Marshal.PtrToStructure(v.p, typeof(Guid));
                if (g != container) continue;
                string id; d.GetId(out id);
                var kf = PKEY_FormFactor; PROPVARIANT f; ps.GetValue(ref kf, out f);
                if (f.vt == 19 /*VT_UI4*/ && (f.p.ToInt64() & 0xFFFFFFFF) == 3) return id;
                var kn = PKEY_FriendlyName; PROPVARIANT nm; ps.GetValue(ref kn, out nm);
                string name = nm.vt == 31 ? Marshal.PtrToStringUni(nm.p) : "";
                if (!name.Contains("Hands-Free") && fallback == null) fallback = id;
            }
            catch { }
        }
        return fallback;
    }

    public static List<string> ActiveRender()
    {
        var ids = new List<string>();
        try
        {
            IMMDeviceCollection col; En().EnumAudioEndpoints(0, 1, out col);
            int n; col.GetCount(out n);
            for (int i = 0; i < n; i++) { IMMDevice d; col.Item(i, out d); string id; d.GetId(out id); ids.Add(id); }
        }
        catch { }
        return ids;
    }

    // The AirPods' call endpoints, which only exist while hands-free is on and connected:
    // render = "Headset (... Hands-Free)", capture = the AirPods microphone.
    public static void FindHandsFree(Guid container, out string render, out string capture)
    {
        render = null; capture = null;
        if (container == Guid.Empty) return;
        for (int flow = 0; flow < 2; flow++)
        {
            try
            {
                IMMDeviceCollection col; En().EnumAudioEndpoints(flow, 1, out col);
                int n; col.GetCount(out n);
                for (int i = 0; i < n; i++)
                {
                    IMMDevice d; col.Item(i, out d);
                    IPropertyStore ps; d.OpenPropertyStore(0, out ps);
                    var k = PKEY_ContainerId; PROPVARIANT v; ps.GetValue(ref k, out v);
                    if (v.vt != 72 || v.p == IntPtr.Zero) continue;
                    if ((Guid)Marshal.PtrToStructure(v.p, typeof(Guid)) != container) continue;
                    string id; d.GetId(out id);
                    if (flow == 1) { capture = id; continue; }
                    var kn = PKEY_FriendlyName; PROPVARIANT nm; ps.GetValue(ref kn, out nm);
                    if (nm.vt == 31 && Marshal.PtrToStringUni(nm.p).Contains("Hands-Free")) render = id;
                }
            }
            catch { }
        }
    }

    public static string DefaultEndpoint(int flow, int role)
    {
        try { IMMDevice d; if (En().GetDefaultAudioEndpoint(flow, role, out d) != 0 || d == null) return null; string id; d.GetId(out id); return id; }
        catch { return null; }
    }

    public static bool SetDefaultRole(string id, int role)
    {
        return ((IPolicyConfig)new PolicyConfigCo()).SetDefaultEndpoint(id, role) == 0;
    }

    public static string DefaultRender()
    {
        try { IMMDevice d; if (En().GetDefaultAudioEndpoint(0, 1, out d) != 0 || d == null) return null; string id; d.GetId(out id); return id; }
        catch { return null; }
    }

    public static bool SetDefault(string id)
    {
        var pc = (IPolicyConfig)new PolicyConfigCo();
        bool ok = true;
        for (int role = 0; role < 3; role++) ok &= pc.SetDefaultEndpoint(id, role) == 0;   // console, multimedia, communications
        return ok;
    }

    static IAudioEndpointVolume Vol(string id)
    {
        IMMDevice d; En().GetDevice(id, out d);
        object o; var iid = typeof(IAudioEndpointVolume).GUID;
        d.Activate(ref iid, 23, IntPtr.Zero, out o);
        return (IAudioEndpointVolume)o;
    }
    public static bool IsMuted(string id) { try { bool m; Vol(id).GetMute(out m); return m; } catch { return true; } }
    public static void SetMute(string id, bool mute) { try { Vol(id).SetMute(mute, IntPtr.Zero); } catch { } }

    // ---- notifications (arrive on a Windows audio thread)
    public static event Action<string, int> StateChanged;
    public static event Action<string> DefaultChanged;
    class Client : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string id, int state) { var h = StateChanged; if (h != null) h(id, state); }
        public void OnDeviceAdded(string id) { }
        public void OnDeviceRemoved(string id) { var h = StateChanged; if (h != null) h(id, 8); }
        public void OnDefaultDeviceChanged(int flow, int role, string id) { var h = DefaultChanged; if (h != null && flow == 0 && role == 1) h(id); }
        public void OnPropertyValueChanged(string id, PROPERTYKEY key) { }
    }
    static Client client; static IMMDeviceEnumerator notifyEn;
    public static void Listen()
    {
        if (client != null) return;
        client = new Client(); notifyEn = En();
        notifyEn.RegisterEndpointNotificationCallback(client);
    }
}

static class MediaCtl
{
    static global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager mgr;

    static global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager Mgr()
    {
        if (mgr != null) return mgr;
        var op = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var t0 = DateTime.Now;
        while (op.Status == global::Windows.Foundation.AsyncStatus.Started && (DateTime.Now - t0).TotalSeconds < 3) Thread.Sleep(5);
        if (op.Status != global::Windows.Foundation.AsyncStatus.Completed) return null;
        mgr = op.GetResults();
        return mgr;
    }

    // Pauses every session that is currently playing; returns them so they can be resumed.
    public static List<global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession> PausePlaying(out string names)
    {
        var list = new List<global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession>();
        names = "";
        var m = Mgr(); if (m == null) return list;
        foreach (var s in m.GetSessions())
        {
            try
            {
                if (s.GetPlaybackInfo().PlaybackStatus == global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    s.TryPauseAsync();
                    list.Add(s);
                    names += (names == "" ? "" : ", ") + s.SourceAppUserModelId;
                }
            }
            catch { }
        }
        return list;
    }

    public static void Resume(List<global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession> list)
    {
        if (list == null) return;
        foreach (var s in list) { try { s.TryPlayAsync(); } catch { } }
    }

    public static string Describe()
    {
        var m = Mgr(); if (m == null) return "media controls unavailable";
        string r = "";
        foreach (var s in m.GetSessions()) { try { r += s.SourceAppUserModelId + "=" + s.GetPlaybackInfo().PlaybackStatus + "; "; } catch { } }
        return r == "" ? "no media sessions" : r;
    }

    // Resume only sessions that are still paused (if you've pressed play yourself, or closed it, skip).
    public static int ResumeIfStillPaused(List<global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession> list)
    {
        if (list == null) return 0;
        int n = 0;
        lock (list)
            foreach (var s in list)
            {
                try
                {
                    if (s.GetPlaybackInfo().PlaybackStatus == global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)
                    { s.TryPlayAsync(); n++; }
                }
                catch { }
            }
        return n;
    }

    // You played something we paused (or it went away): it's yours now, so we won't resume it later.
    public static void DropUserChanged(List<global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession> list)
    {
        lock (list)
            list.RemoveAll(s =>
            {
                try { return s.GetPlaybackInfo().PlaybackStatus != global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused; }
                catch { return true; }
            });
    }

    public static bool AnythingPlaying()
    {
        var m = Mgr(); if (m == null) return false;
        foreach (var s in m.GetSessions())
        {
            try { if (s.GetPlaybackInfo().PlaybackStatus == global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) return true; }
            catch { }
        }
        return false;
    }
}

// ---------------------------------------------------------------- hands-free (AirPods microphone)
static class HandsFree
{
    [StructLayout(LayoutKind.Sequential)] struct SYSTEMTIME { public ushort a, b, c, d, e, f, g, h; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct BLUETOOTH_DEVICE_INFO
    {
        public int dwSize; public ulong Address; public uint ulClassofDevice;
        public int fConnected, fRemembered, fAuthenticated;
        public SYSTEMTIME stLastSeen, stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }
    [DllImport("bthprops.cpl")] static extern int BluetoothGetDeviceInfo(IntPtr radio, ref BLUETOOTH_DEVICE_INFO info);
    [DllImport("bthprops.cpl")] static extern int BluetoothEnumerateInstalledServices(IntPtr radio, ref BLUETOOTH_DEVICE_INFO info, ref int count, [Out] Guid[] guids);
    static readonly Guid Service = new Guid("0000111E-0000-1000-8000-00805F9B34FB");

    // Is the Hands-Free service switched on for this device? (reading needs no admin)
    public static bool IsOn(string mac)
    {
        var info = new BLUETOOTH_DEVICE_INFO { dwSize = Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_INFO)), Address = Convert.ToUInt64(mac, 16) };
        if (BluetoothGetDeviceInfo(IntPtr.Zero, ref info) != 0) return false;
        int n = 32; var list = new Guid[32];
        if (BluetoothEnumerateInstalledServices(IntPtr.Zero, ref info, ref n, list) != 0) return false;
        return Array.IndexOf(list, Service, 0, n) >= 0;
    }

    // Changing it needs admin: done by scheduled tasks that setup-handsfree.ps1 creates once,
    // so no prompt appears mid-call. Falls back to an admin prompt if they're missing.
    public static string Switch(bool on, string mac, string dir)
    {
        string task = on ? "\\AirPodsBar\\HandsFree On" : "\\AirPodsBar\\HandsFree Off";
        var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", "/run /tn \"" + task + "\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using (var p = System.Diagnostics.Process.Start(psi))
        {
            p.WaitForExit(10000);
            if (p.ExitCode == 0) return "task";
        }
        var e = new System.Diagnostics.ProcessStartInfo(System.IO.Path.Combine(dir, "hfp.exe"), (on ? "on " : "off ") + mac)
        { UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
        try { System.Diagnostics.Process.Start(e); return "prompt"; } catch { return "declined"; }
    }
}

// Which call app is using the microphone right now? (from the active capture streams)
static class MicUse
{
    public static string[] CallApps = {
        "teams", "zoom", "whatsapp", "discord", "slack", "skype", "webex", "telegram", "signal", "messenger",
        "facetime", "chrome", "msedge", "firefox", "brave", "opera", "arc", "wfica", "cdviewer", "ringcentral", "gotomeeting" };

    public static string CallAppInUse(out string anyApp)
    {
        anyApp = null;
        foreach (var p in AudioActivity.MicUsers())
        {
            if (anyApp == null) anyApp = Friendly(p);
            string low = p.ToLowerInvariant();
            foreach (var c in CallApps) if (low.Contains(c)) return Friendly(p);
        }
        return null;
    }

    static string Friendly(string p)
    {
        string low = p.ToLowerInvariant();
        if (low == "msedge") return "Edge";
        if (low.Contains("teams")) return "Teams";
        if (low == "wfica32" || low == "cdviewer") return "Citrix";
        return p.Length > 0 ? char.ToUpperInvariant(p[0]) + p.Substring(1) : p;
    }
}
