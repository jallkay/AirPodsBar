// PodPC: the AAP side of the app (only active while the PodPCProxy service is running).
//
// With the service, this PC speaks Apple's AirPods protocol and, with Apple's vendor id in its Bluetooth
// Device ID, the AirPods stay connected to the iPhone AND this PC at once ("two-host" mode, like a Mac).
// Who plays is then decided by ownership messages instead of connecting and disconnecting:
//   take      -> we claim ownership and ask the iPhone to let go: it shows "Moved to ..."
//   iPhone    -> it claims ownership; we get OwnsConnection=0, pause and move Windows' output off the AirPods
//   give back -> we release ownership; the iPhone takes over as soon as it plays
// Without the service (or before the AirPods report ownership) everything works as before.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Media;

partial class App
{
    AapLink link; readonly AapState aap = new AapState();
    static readonly Dictionary<string, int> ModeVerbs = new Dictionary<string, int> { { "off", 1 }, { "anc", 2 }, { "transparency", 3 }, { "adaptive", 4 } };
    // The iPhone's "Moved to ..." does not print this name: it maps it to an Apple device type ("Mac", "iPad";
    // anything it doesn't recognise reads "iPhone"). Can be changed with handoff_name= in settings.txt.
    string selfMac, selfName = "Mac", handoffName = "Mac";

    // This PC's maker and model ("Razer Blade 14"), as Windows reads it from the firmware.
    static string DefaultHandoffName()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
            {
                string maker = ((k == null ? null : k.GetValue("SystemManufacturer") as string) ?? "").Trim();
                string model = ((k == null ? null : k.GetValue("SystemProductName") as string) ?? "").Trim();
                int cut = model.IndexOf(" - "); if (cut > 0) model = model.Substring(0, cut).Trim();
                foreach (var junk in new[] { "Inc.", "Inc", "Corporation", "Corp.", "Co., Ltd.", "Ltd.", "Technology", "International" })
                    if (maker.EndsWith(" " + junk)) maker = maker.Substring(0, maker.Length - junk.Length - 1).Trim();
                if (model.Length == 0 || model.IndexOf("filled", StringComparison.OrdinalIgnoreCase) >= 0 || model.IndexOf("System Product", StringComparison.OrdinalIgnoreCase) >= 0)
                    return "Windows PC";
                string name = maker.Length > 0 && !model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) && maker.IndexOf("filled", StringComparison.OrdinalIgnoreCase) < 0
                    ? maker + " " + model : model;
                return name.Length > 40 ? name.Substring(0, 40).Trim() : name;
            }
        }
        catch { return "Windows PC"; }
    }
    readonly HashSet<string> greetedHosts = new HashSet<string>();
    string prevDefault;                       // Windows' output before we moved it to the AirPods
    internal DateTime pipeBleAt = DateTime.MinValue;
    DateTime takeSentAt = DateTime.MinValue, releaseSentAt = DateTime.MinValue;
    bool keysRequested;

    // AAP channel open and the AirPods have told us who owns the audio route.
    bool TwoHost { get { return link != null && link.AapOpen && aap.OwnsConnection >= 0; } }
    bool AapFresh { get { return link != null && link.AapOpen; } }

    void StartAap()
    {
        string n; selfMac = Radio.Address(out n); radioSeen = selfMac;
        Log("this PC's Bluetooth address " + (selfMac == null ? "unknown" : "known") + "; AAP service pipe: " + AapLink.PipeName);
        link = new AapLink();
        link.Log += s => Log(s);
        link.ServiceUp += up => ui.BeginInvoke(new Action(() =>
        {
            Log(up ? "PodPCProxy service connected" : "PodPCProxy service gone (BLE-only mode)");
            if (!up) { aap.OwnsConnection = -1; keysRequested = false; }
            RefreshTray(); if (popup.IsVisible) RenderPopup();
        }));
        link.Status += s => ui.BeginInvoke(new Action(() => OnLinkStatus()));
        link.Frame += f => ui.BeginInvoke(new Action(() => { NoteAapFrame(f); try { aap.Parse(f); } catch (Exception ex) { Log("aap parse: " + ex.Message); } }));
        // The service sees every advert the radio receives (Windows' own scanner may not deliver them while the
        // radio is behind the proxy): use those, and skip the duplicates from Windows while they flow.
        link.Ble += (rssi, addr, d) =>
        {
            var st = PodState.Parse(d, model, rssi, addr);
            if (st == null) return;
            pipeBleAt = DateTime.Now;
            ui.BeginInvoke(new Action(() => OnAdvert(st)));
        };
        link.IncomingAcl += () => ui.BeginInvoke(new Action(() => Log("AirPods are connecting (ACL request)")));
        aap.Changed += what => OnAap(what);
        aap.RelayFromHost += (sender, giveUp) =>
        {
            Log("relay from " + HostName(sender) + ": " + (giveUp ? "wants the audio" : "show nearby UI"));
            // You moved the audio on the iPhone: whatever take this PC had in progress is over. Without this the
            // next "hosts" update re-sent our take-over and the audio bounced straight back to the PC.
            if (giveUp) EndTake();
        };
        link.Start();
    }

    bool lastAapOpen;
    void OnLinkStatus()
    {
        if (link.AapOpen == lastAapOpen) return;
        lastAapOpen = link.AapOpen;
        Log("AAP channel " + (link.AapOpen ? "open" : "closed"));
        if (!link.AapOpen) { aap.OwnsConnection = -1; greetedHosts.Clear(); }
        else
        {
            link.Send(AapPackets.RequestConnectedDevices());
            if (!keysRequested)
            {
                keysRequested = true;
                if (fpIrk == null) link.Send(AapPackets.RequestProximityKeys());
            }
            if (TakePending) { var w = pendingTakeWhy; System.Threading.Tasks.Task.Run(() => SendTakeSignals(w)); }
        }
        RefreshTray(); if (popup.IsVisible) RenderPopup();
    }

    string HostName(string m)
    {
        string k; if (m != null && aap.HostKind.TryGetValue(m, out k)) return "your " + k;
        return "your iPhone";
    }

    // The other host to talk to: whoever is playing, else the first other connected device.
    string OtherHost()
    {
        if (aap.AudioSourceMac != null && aap.AudioSourceType > 0 && aap.AudioSourceMac != selfMac) return aap.AudioSourceMac;
        foreach (var h in aap.Connected) if (h != selfMac) return h;
        return null;
    }

    void OnAap(string what)
    {
        var now = DateTime.Now;
        switch (what)
        {
            case "owns":
                Log("audio route: " + (aap.OwnsConnection == 1 ? "this PC" : "another device"));
                // The take is over once it arrived, or when another device has the route well after we asked
                if (aap.OwnsConnection == 1 || (now - takeSentAt).TotalSeconds > 3) EndTake();
                if (aap.OwnsConnection == 1) OnRouteToPc();
                else OnRouteAway();
                break;
            case "devices":
                foreach (var h in aap.Connected)
                {
                    if (h == selfMac || selfMac == null || greetedHosts.Contains(h)) continue;
                    greetedHosts.Add(h);
                    // like a Mac does when another Apple device joins: say who we are (two-host mode)
                    link.Send(AapPackets.MediaInformationNewDevice(h, selfMac, handoffName));
                    link.Send(AapPackets.AddTiPi(h, selfMac, handoffName));
                    Log("greeted another host connected to the AirPods");
                }
                Log("hosts on the AirPods: " + aap.Connected.Count + (OtherHost() != null ? " (" + HostName(OtherHost()) + " too)" : ""));
                if (TakePending || (DateTime.Now - takeSentAt).TotalSeconds < 30) SendTakeRelay();
                break;
            case "ear":
                OnAapEar(now);
                break;
            case "battery":
                RefreshTray(); if (popup.IsVisible) RenderPopup();
                break;
            case "mode":
                if (popup.IsVisible) RenderPopup();
                break;
            case "keys":
                if (aap.Irk != null && aap.EncKey != null) { fpIrk = aap.Irk; fpEnc = aap.EncKey; SaveSettings(); Log("proximity keys saved (exact identity + 1% battery from BLE)"); }
                break;
            case "conversation":
                break;
        }
    }

    // ---- ear detection from AAP (<50 ms, instead of the ~1 s BLE adverts)
    int aapEarPrev = -1;
    void OnAapEar(DateTime now)
    {
        int count = aap.InEarCount;
        if (mine != null)
        {
            // keep the BLE state in step so the next advert doesn't fire the same event again
            bool primaryLeft = mine.LeftSrc;
            mine.LEar = (primaryLeft ? aap.Primary : aap.Secondary) == 0;
            mine.REar = (primaryLeft ? aap.Secondary : aap.Primary) == 0;
            int l = primaryLeft ? aap.Primary : aap.Secondary, r = primaryLeft ? aap.Secondary : aap.Primary;
            mine.BothInCase = l == 2 && r == 2;
        }
        if (aapEarPrev >= 0 && count != aapEarPrev)
        {
            EarPause(aapEarPrev, count, now);
            eventMsg = count > aapEarPrev ? (count == 2 ? "Both in ear" : "AirPod in ear") : (count == 0 ? "Both out of ear" : "AirPod out of ear");
            eventUntil = now.AddSeconds(4.5);
            Log("event (AAP): " + eventMsg);
            RenderPopup(); popup.ShowNear(false, 4.5);
        }
        aapEarPrev = count;
    }

    // ---- taking and giving back in two-host mode
    // returns false if two-host mode isn't available (caller falls back to connect/disconnect)
    // A connect pressed before the AAP channel exists (the AirPods are on the iPhone, so there is no link to the
    // PC yet) goes through Windows' own connect; the Apple take-over messages are then sent as soon as the
    // channel opens, and the relay to the iPhone once the AirPods have said which host it is.
    string relayLogged;
    DateTime pendingTakeAt = DateTime.MinValue; string pendingTakeWhy; string relayedTo; DateTime relayedAt = DateTime.MinValue;
    bool TakePending { get { return (DateTime.Now - pendingTakeAt).TotalSeconds < 30; } }
    void EndTake() { pendingTakeAt = DateTime.MinValue; takeSentAt = DateTime.MinValue; }

    void SendTakeSignals(string why)
    {
        if (link == null || !link.AapOpen) return;
        link.Send(AapPackets.OwnsConnection(true));
        SendTakeRelay();
        Log("take-over sent to the AirPods (" + why + ")");
    }

    void SendTakeRelay()
    {
        string target = OtherHost();
        if (target == null || selfMac == null) return;
        if (target == relayedTo && (DateTime.Now - relayedAt).TotalSeconds < 20) return;
        relayedTo = target; relayedAt = DateTime.Now;
        link.Send(AapPackets.MediaInformation(target, selfMac, handoffName, false));
        if (relayLogged != handoffName + target) { relayLogged = handoffName + target; Log("hand-over details sent: name \"" + handoffName + "\", this PC " + selfMac); }
        link.Send(AapPackets.ShowNearbyUI(target));
        link.Send(AapPackets.HijackRequest(target));
        Log("told " + HostName(target) + " the audio is moving to this PC");
    }

    bool HandoffTake(string why)
    {
        if (!TwoHost)
        {
            if (link != null) { pendingTakeAt = DateTime.Now; pendingTakeWhy = why; }
            return false;
        }
        string target = OtherHost();
        takeSentAt = DateTime.Now;
        relayedTo = null;          // every press tells the other host again
        Log("taking the audio route (" + why + ")" + (target == null ? "" : " from " + HostName(target)));
        // The Apple messages go out first, on a thread of their own: nothing (media controls, the thread pool)
        // may hold them up. If the AirPods haven't moved the route a moment later, they are sent again.
        DateTime mark = takeSentAt;
        var tx = new System.Threading.Thread(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            link.Send(AapPackets.OwnsConnection(true));
            SendTakeRelay();
            if (sw.ElapsedMilliseconds > 300) Log("take-over messages took " + sw.ElapsedMilliseconds + " ms to hand to the service");
            foreach (int wait in new[] { 1500, 2500, 4000 })
            {
                System.Threading.Thread.Sleep(wait);
                if (takeSentAt != mark || aap.OwnsConnection == 1 || link == null || !link.AapOpen) return;
                relayedTo = null;
                link.Send(AapPackets.OwnsConnection(true));
                SendTakeRelay();
                Log("route not moved yet: take-over sent again");
            }
        }) { IsBackground = true, Name = "take" };
        tx.Start();
        Task.Run(() =>
        {
            if (why != "auto")
            {
                string n0; var p0 = MediaCtl.PausePlaying(out n0);
                if (p0.Count > 0) Log("paused " + n0 + " while switching");
            }
            else if (resumeOnConnect == null)
            {
                string n; var p = MediaCtl.PausePlaying(out n);
                if (p.Count > 0) { resumeOnConnect = p; resumeSetAt = DateTime.Now; }
            }
            // Windows' stereo link may have been dropped while the iPhone played: bring it back
            if (AudioRouting.FindA2dp(container) == null)
            {
                BeginConnectMute();
                Log("stereo link: " + Native.KsAll(Native.FindBtFilters(mac, container), true));
            }
        });
        return true;
    }

    bool HandoffRelease()
    {
        if (!TwoHost) return false;
        Log("giving the audio route back");
        releaseSentAt = DateTime.Now;
        Task.Run(() =>
        {
            Away("handing the AirPods back");
            MoveOutputOffAirPods();
            link.Send(AapPackets.OwnsConnection(false));
        });
        return true;
    }

    void OnRouteToPc()
    {
        Task.Run(() =>
        {
            string ep = AudioRouting.FindA2dp(container);
            if (ep != null)
            {
                string cur = AudioRouting.DefaultRender();
                if (cur != ep) { if (cur != null) prevDefault = cur; Log("sound output -> AirPods" + (AudioRouting.SetDefault(ep) ? "" : " FAILED")); }
                EndConnectMute();
            }
            ui.BeginInvoke(new Action(() =>
            {
                if (popup.Phase == 1 && ep != null) SetConnPhase(2);
                RefreshTray(); RenderPopup();
            }));
            var r = resumeOnConnect; resumeOnConnect = null;
            if (ep != null && r != null && r.Count > 0 && (DateTime.Now - resumeSetAt).TotalSeconds < 40)
            {
                System.Threading.Thread.Sleep(600);
                selfMediaUntil = DateTime.Now.AddSeconds(4);
                MediaCtl.Resume(r); Log("resumed on AirPods");
                System.Threading.Thread.Sleep(1500);
                if (MediaCtl.ResumeIfStillPaused(r) > 0) Log("resumed again (AirPods paused it on connect)");
            }
        });
    }

    // The iPhone (or another Apple device) took the audio route.
    void OnRouteAway()
    {
        if ((DateTime.Now - releaseSentAt).TotalSeconds < 5) { RefreshTray(); RenderPopup(); return; }   // our own release
        eventMsg = "Moved to " + HostName(OtherHost()).Replace("your ", ""); eventUntil = DateTime.Now.AddSeconds(5);
        Task.Run(() => { Away("AirPods moved to " + HostName(OtherHost())); MoveOutputOffAirPods(); });
        if (popup.Phase == 1) SetConnPhase(0);
        RefreshTray(); RenderPopup(); popup.ShowNear(false, 5);
    }

    // Windows keeps the AirPods' stereo output while the iPhone plays: move the default back to where it was,
    // so nothing plays into AirPods that aren't listening. (Paused first by Away, so no speaker blast.)
    void MoveOutputOffAirPods()
    {
        string ep = AudioRouting.FindA2dp(container);
        if (ep == null || AudioRouting.DefaultRender() != ep) return;
        string to = null;
        if (prevDefault != null && prevDefault != ep && AudioRouting.ActiveRender().Contains(prevDefault)) to = prevDefault;
        if (to == null) foreach (var id in AudioRouting.ActiveRender()) if (id != ep) { to = id; break; }
        if (to != null) Log("sound output -> " + (to == prevDefault ? "previous device" : "speakers") + (AudioRouting.SetDefault(to) ? "" : " FAILED"));
    }

    // ---- noise control
    public void SetListeningMode(int mode)
    {
        if (!AapFresh) return;
        link.Send(AapPackets.ListeningMode(mode));
        aap.ListeningMode = mode;
        RenderPopup();
    }

    // AAP battery (1%) when it's recent, else the BLE values
    PodState WithAapBattery(PodState s)
    {
        if (!AapFresh || (DateTime.Now - aap.BatteryAt).TotalMinutes > 10) return s;
        var m = s != null ? s.Clone() : new PodState { At = DateTime.Now };
        if (aap.L >= 0) { m.L = aap.L; m.LChg = aap.LChg; }
        if (aap.R >= 0) { m.R = aap.R; m.RChg = aap.RChg; }
        if (aap.Case >= 0) { m.Case = aap.Case; m.CaseChg = aap.CaseChg; }
        return m;
    }
}
