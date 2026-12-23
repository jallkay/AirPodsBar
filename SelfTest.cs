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
        p.link.AapOpen = true; says(p, 0x28, 2); ok("waits for the noise control mode", sent.Count == 0 && p.SmartOn);
        says(p, 0x0D, 2); ok("sent when they arrive: " + all(), all() == "28=1 26=1 0D=4" && p.smartPending == null);

        p = make(0x2027); says(p, 0x0D, 3); says(p, 0x1B, 2); p.aap.Parse(new byte[] { 4, 0, 4, 0, 6, 0, 0, 2 });
        p.SetListeningMode(2); ok("one AirPod in: noise cancelling is allowed first: " + all(), all() == "1B=1 0D=2");
        p = make(0x2027); says(p, 0x0D, 3); says(p, 0x1B, 2); p.aap.Parse(new byte[] { 4, 0, 4, 0, 6, 0, 0, 0 });
        p.SetListeningMode(2); ok("both in: only the mode is sent: " + all(), all() == "0D=2");

        ok("Smart listening: Pro 3 yes, AirPods 3 no", make(0x2027).SmartState == 1 && make(0x2013).SmartState == 0);
        p = make(0x2027); p.serviceUp = false; ok("without the hand-over service it says so", p.SmartState == 2);
        o.AppendLine(bad == 0 ? "all passed" : bad + " FAILED");
        System.IO.File.WriteAllText(file, o.ToString());
        return bad;
    }
}
