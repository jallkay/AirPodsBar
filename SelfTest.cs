// PodPC.exe --selftest <out>: checks the noise control and Smart listening rules against a pretend pair of AirPods.
// Needs no Bluetooth and changes no settings. Exit code = number of failures.
using System;
using System.Collections.Generic;
using System.Linq;

partial class App
{
    bool testing;
    static int RunSelfTest(string file)
    {
        var o = new System.Text.StringBuilder(); int bad = 0;
        Action<string, bool> ok = (what, good) => { o.AppendLine((good ? "ok    " : "FAIL  ") + what); if (!good) bad++; };
        var sent = new List<string>();
        Func<int, App> make = m =>
        {
            sent.Clear();
            var a = new App { testing = true, model = m, popup = new Popup(), serviceUp = true };
            a.link = new AapLink { AapOpen = true };
            a.link.Tap = b => { if (b.Length > 7 && b[4] == 0x09) sent.Add(b[6].ToString("X2") + "=" + b[7]); };
            a.aap.Changed += w => a.OnAap(w);
            return a;
        };
        Action<App, int, int> says = (a, id, v) => a.aap.Parse(new byte[] { 4, 0, 4, 0, 9, 0, (byte)id, (byte)v, 0, 0, 0 });
        Func<string> all = () => string.Join(" ", sent);

        var p = make(0x2027);
        ok("nothing shown until the AirPods report a mode", !p.ModesShown);
        says(p, 0x0D, 2); ok("then the picker shows", p.ModesShown);
        ok("Pro 3: Off hidden while unknown", !p.OffOk);
        says(p, 0x34, 2); ok("Pro 3: Off hidden when the iPhone doesn't allow it", !p.OffOk);
        says(p, 0x34, 1); ok("Pro 3: Off shown when allowed", p.OffOk);
        says(p, 0x34, 2); says(p, 0x0D, 1); ok("Off shown while it's the current mode", p.OffOk);
        ok("AirPods 4 (ANC): Off shown", make(0x201B).OffOk);
        ok("AirPods Pro: no Adaptive", !make(0x200E).AdaptiveOk);
        ok("shortcut skips Off and Adaptive", Next(false, false, 3) == 2 && Next(false, true, 4) == 2 && Next(true, true, 4) == 1 && Next(true, false, 3) == 1);

        p = make(0x2027); says(p, 0x0D, 3); says(p, 0x26, 2); says(p, 0x28, 2);
        p.SetSmart(true); ok("Smart listening on: " + all(), all() == "28=1 26=1 0D=4" && p.SmartOn);
        sent.Clear(); p.SetSmart(false); ok("off puts back what was there: " + all(), all() == "28=2 26=2 0D=3" && !p.SmartOn);
        p = make(0x2027); says(p, 0x0D, 2); says(p, 0x26, 1); says(p, 0x28, 2);
        p.SetSmart(true); sent.Clear(); p.SetSmart(false); ok("volume setting that was already on stays on: " + all(), all() == "28=2 0D=2");
        p = make(0x2027); says(p, 0x0D, 4); says(p, 0x28, 1); ok("follows the iPhone: on", p.SmartOn);
        says(p, 0x28, 2); ok("follows the iPhone: off", !p.SmartOn);
        ok("nothing is sent just for following", sent.Count == 0);
        p = make(0x2027); p.link.AapOpen = false; p.SetSmart(true); ok("AirPods away: remembered, nothing sent", sent.Count == 0 && p.SmartOn);
        p.link.AapOpen = true; says(p, 0x0D, 2); says(p, 0x28, 2); ok("waits until they've reported everything", sent.Count == 0 && p.SmartOn);
        says(p, 0x26, 1); ok("then sent, and still shown as on: " + all(), all() == "28=1 26=1 0D=4" && p.smartPending == null && p.SmartOn && p.smartSaved && p.smartWasVolume == 1);
        p.lastAapOpen = true; p.link.AapOpen = false; p.OnLinkStatus(); ok("their settings are asked afresh after a disconnect", !p.SmartReady && p.SmartOn);

        p = make(0x2027); says(p, 0x0D, 3); says(p, 0x1B, 2); p.aap.Parse(new byte[] { 4, 0, 4, 0, 6, 0, 0, 2 });
        p.SetListeningMode(2); ok("one AirPod in: noise cancelling is allowed first: " + all(), all() == "1B=1 0D=2");
        p = make(0x2027); says(p, 0x0D, 3); says(p, 0x1B, 2); p.aap.Parse(new byte[] { 4, 0, 4, 0, 6, 0, 0, 0 });
        p.SetListeningMode(2); ok("both in: only the mode is sent: " + all(), all() == "0D=2");

        ok("Smart listening: Pro 3 yes, AirPods 3 no", make(0x2027).SmartState == 1 && make(0x2013).SmartState == 0);
        p = make(0x2027); p.serviceUp = false; ok("without the hand-over service it says so", p.SmartState == 2);
        string ui = new Popup().ClickThrough();
        ok("settings page: " + ui, ui == "mode 4, open, same size, auto False, smart True, report, shows false/true, closed");

        // every setting survives being saved and read back, with an ignore= line in the middle and one broken line
        string td = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "podpc-selftest-" + Guid.NewGuid().ToString("N")); System.IO.Directory.CreateDirectory(td);
        string set = System.IO.Path.Combine(td, "settings.txt");
        var w1 = new App { dir = td, mac = "001122334455", model = 0x202D, auto = false, releaseAfter = 77.5, minRssi = -71, earPause = false, earPauseMode = "both", trayBattery = true, hfMode = "on",
            smartSaved = true, smartPending = true, smartWasMode = 3, smartWasVolume = 1, fpL = 70, fpR = 60, fpC = 20, fpAt = new DateTime(2026, 12, 23, 11, 59, 28), handoffName = "iPad", colour = "red", form = "overear",
            wornBit = "5:02", smartCaseBit = "8:10", reportDir = "C:\\x", fpIrk = new byte[16], fpEnc = new byte[16] };
        w1.fpIrk[3] = 9; w1.ignored.Add("Spotify"); w1.SaveSettings();
        System.IO.File.WriteAllLines(set, new[] { "min_rssi=rubbish" }.Concat(System.IO.File.ReadAllLines(set)));
        var r1 = new App { dir = td }; r1.LoadSettings();
        Func<App, string> dump = a => string.Join("|", new object[] { a.mac, a.model, a.auto, a.releaseAfter, a.minRssi, a.earPause, a.earPauseMode, a.trayBattery, a.hfMode, a.smartSaved, a.smartPending, a.smartWasMode, a.smartWasVolume,
            a.fpL, a.fpR, a.fpC, a.fpAt.Ticks, a.handoffName, a.colour, a.form, a.wornBit, a.smartCaseBit, a.reportDir, a.fpIrk == null ? "" : BitConverter.ToString(a.fpIrk), string.Join(",", a.ignored) });
        ok("all settings come back after a restart", dump(w1) == dump(r1)); if (dump(w1) != dump(r1)) o.AppendLine("  saved " + dump(w1) + "\r\n  read  " + dump(r1));
        var r2 = new App { dir = td, mac = "AABBCCDDEEFF" }; r2.LoadSettings(); ok("another pair's key isn't used", r2.fpIrk == null);
        try { System.IO.Directory.Delete(td, true); } catch { }

        // identity key: the example in the Bluetooth specification (Core, "ah" sample data)
        var irk = AapLink.Hex("ec0234a357c8ad05341010a60a397d9b"); Array.Reverse(irk);
        ok("recognises an address by its key", ResolvesTo(irk, 0x7081940dfbaaUL) && !ResolvesTo(irk, 0x7081940dfbabUL));

        o.AppendLine(bad == 0 ? "all passed" : bad + " FAILED");
        System.IO.File.WriteAllText(file, o.ToString());
        return bad;
    }
}
