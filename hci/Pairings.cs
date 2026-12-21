// PodPCProxy: protects the PC's Bluetooth pairings while the radio is behind the proxy.
//
// Behind the proxy Windows sees the radio as a new adapter and installs every paired device again. For a
// classic HID device (game controller, classic keyboard/mouse) that install starts with an "initial connection";
// if the device is switched off it fails and HidBth REMOVES the pairing (System log: HidBth 4 + BTHUSB 10).
//
// So:
//   * by default the proxy doesn't start while a classic HID device is paired (--allow-classic-hid overrides);
//   * before every takeover the link keys and cached SDP records are saved (SYSTEM/Administrators only);
//   * when the radio goes back to its own driver, pairings that Windows removed for exactly that reason during
//     the session (matched by the HidBth/BTHUSB events) are written back before the native stack starts.
//     A device the user removed in Settings has no HidBth event and stays removed.
// Also carries LE devices' Device ID into their pairing (Windows only records it on the native adapter; without
// it an LE keyboard/mouse's HID part may fail to start on the virtual one).
using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

public static class Pairings
{
    public static bool AllowClassicHid;
    const string Bth = @"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters";
    static string SnapshotPath { get { return Path.Combine(DriverSwap.StateDir, "pairings.bin"); } }
    // Fixed key from before the PodPC rename: changing it would make saved pairings unreadable.
    static readonly byte[] Entropy = Encoding.ASCII.GetBytes("AirPodsBar pairings v1");
    static readonly Regex Addr12 = new Regex("^[0-9a-fA-F]{12}$");

    public sealed class Device { public string Address, Name; public int Cod; public bool Classic, Le; }

    // Paired devices from the registry (SYSTEM can read the link keys; others see only Devices).
    public static List<Device> List()
    {
        var res = new Dictionary<string, Device>();
        using (RegistryKey keys = Registry.LocalMachine.OpenSubKey(Bth + @"\Keys"))
        {
            if (keys == null) return res.Values.ToList();
            foreach (string radio in keys.GetSubKeyNames())
                using (RegistryKey r = keys.OpenSubKey(radio))
                {
                    if (r == null) continue;
                    foreach (string v in r.GetValueNames())
                        if (Addr12.IsMatch(v)) Get(res, v).Classic = true;
                    foreach (string le in r.GetSubKeyNames())
                        if (Addr12.IsMatch(le)) Get(res, le).Le = true;
                }
        }
        foreach (Device d in res.Values)
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Bth + @"\Devices\" + d.Address))
            {
                if (k == null) continue;
                object cod = k.GetValue("COD"); if (cod is int) d.Cod = (int)cod;
                d.Name = NameOf(k);
            }
        return res.Values.ToList();
    }
    static Device Get(Dictionary<string, Device> m, string a)
    {
        a = a.ToLowerInvariant(); Device d;
        if (!m.TryGetValue(a, out d)) { d = new Device { Address = a }; m[a] = d; }
        return d;
    }
    static string NameOf(RegistryKey k)
    {
        object n = k.GetValue("FriendlyName") as byte[] != null ? k.GetValue("FriendlyName") : k.GetValue("Name");
        var b = n as byte[];
        if (b != null) return Encoding.UTF8.GetString(b).TrimEnd('\0');
        return n as string;
    }

    // Classic (BR/EDR) devices of the Peripheral major class: keyboards, mice, game controllers.
    public static List<Device> AtRisk()
    {
        return List().Where(d => d.Classic && ((d.Cod >> 8) & 0x1F) == 0x05).ToList();
    }

    // Read-only preflight, before anything changes.
    public static void Preflight()
    {
        List<Device> risk = AtRisk();
        if (risk.Count == 0) return;
        string names = string.Join(", ", risk.Select(d => d.Name ?? d.Address));
        if (!AllowClassicHid)
            throw new InvalidOperationException("Not starting: " + names + " (classic Bluetooth controller/keyboard) is paired, and Windows "
                + "unpairs such devices if they are switched off when the proxy starts. Nothing was changed. "
                + "Start with --allow-classic-hid to accept that (their pairings are put back when the proxy stops).");
        HciLog.Info("[pairings] classic HID paired (" + names + "); allowed: removals will be undone when the proxy stops");
    }

    // ---------------------------------------------------------------- snapshot
    // Lines: K|<radio>|<sub or ->|<value>|<kind>|<hex>   (Keys)   C|<addr>|<value>|<kind>|<hex>   (CachedServices)
    public static void Snapshot()
    {
        var sb = new StringBuilder();
        sb.Append("T|").Append(DateTime.UtcNow.Ticks).Append('\n');
        int n = 0;
        var classic = new HashSet<string>();
        using (RegistryKey keys = Registry.LocalMachine.OpenSubKey(Bth + @"\Keys"))
        {
            if (keys != null)
                foreach (string radio in keys.GetSubKeyNames())
                    using (RegistryKey r = keys.OpenSubKey(radio))
                    {
                        if (r == null) continue;
                        foreach (string v in r.GetValueNames())
                        { n++; Put(sb, "K|" + radio + "|-|" + v, r, v); if (Addr12.IsMatch(v)) classic.Add(v.ToLowerInvariant()); }
                        foreach (string le in r.GetSubKeyNames())
                            using (RegistryKey l = r.OpenSubKey(le))
                                if (l != null) foreach (string v in l.GetValueNames()) { n++; Put(sb, "K|" + radio + "|" + le + "|" + v, l, v); }
                    }
        }
        foreach (string a in classic)
            using (RegistryKey c = Registry.LocalMachine.OpenSubKey(Bth + @"\Devices\" + a + @"\CachedServices"))
                if (c != null) foreach (string v in c.GetValueNames()) Put(sb, "C|" + a + "|" + v, c, v);
        byte[] blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(sb.ToString()), Entropy, DataProtectionScope.LocalMachine);
        DriverSwap.EnsureStateDir();
        string tmp = SnapshotPath + ".tmp";
        File.WriteAllBytes(tmp, blob);
        var fs = new FileSecurity();
        fs.SetSecurityDescriptorSddlForm("D:P(A;;FA;;;SY)(A;;FA;;;BA)");     // not readable by normal users
        File.SetAccessControl(tmp, fs);
        if (File.Exists(SnapshotPath)) File.Delete(SnapshotPath);
        File.Move(tmp, SnapshotPath);
        HciLog.Info("[pairings] saved " + n + " pairing values for " + classic.Count + " classic devices");
    }
    static void Put(StringBuilder sb, string head, RegistryKey k, string v)
    {
        RegistryValueKind kind = k.GetValueKind(v);
        object o = k.GetValue(v, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        byte[] data;
        if (o is byte[]) data = (byte[])o;
        else if (o is int) data = BitConverter.GetBytes((int)o);
        else if (o is long) data = BitConverter.GetBytes((long)o);
        else if (o is string) data = Encoding.UTF8.GetBytes((string)o);
        else return;
        sb.Append(head).Append('|').Append((int)kind).Append('|').Append(BitConverter.ToString(data).Replace("-", "")).Append('\n');
    }

    // ---------------------------------------------------------------- undo removals
    // Call while no Bluetooth stack is running on the radio (after detach, before the native driver starts).
    public static string RestoreRemovedDuringSession()
    {
        if (!File.Exists(SnapshotPath)) return null;
        string bad = DriverSwap.CheckTrusted(SnapshotPath, false);
        if (bad != null) { HciLog.Info("[pairings] not using snapshot: " + bad); return null; }
        string[] lines;
        try { lines = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(SnapshotPath), Entropy, DataProtectionScope.LocalMachine)).Split('\n'); }
        catch (Exception e) { HciLog.Info("[pairings] snapshot unreadable: " + e.Message); return null; }
        long ticks = 0;
        if (lines.Length > 0 && lines[0].StartsWith("T|")) long.TryParse(lines[0].Substring(2), out ticks);
        if (ticks == 0) return null;
        HashSet<string> removed = RemovedByHidBth(new DateTime(ticks, DateTimeKind.Utc).AddSeconds(-5));
        if (removed.Count == 0) return null;
        var restored = new List<string>();
        foreach (string a in removed)
        {
            int wrote = 0;
            foreach (string line in lines)
            {
                string[] f = line.Split('|');
                if (f.Length == 6 && f[0] == "K" && f[3].Equals(a, StringComparison.OrdinalIgnoreCase) && f[2] == "-")
                    wrote += Write(Bth + @"\Keys\" + f[1], f[3], f[4], f[5]);
                else if (f.Length == 5 && f[0] == "C" && f[1].Equals(a, StringComparison.OrdinalIgnoreCase))
                    wrote += Write(Bth + @"\Devices\" + a + @"\CachedServices", f[2], f[3], f[4]);
            }
            if (wrote > 0)
            {
                string name = a;
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Bth + @"\Devices\" + a)) if (k != null) name = NameOf(k) ?? a;
                restored.Add(name);
            }
        }
        if (restored.Count == 0) return null;
        string msg = "put back pairing removed by Windows during the session: " + string.Join(", ", restored);
        HciLog.Info("[pairings] " + msg);
        return msg;
    }

    // Writes a value only if it's missing (never overwrites what Windows has now).
    static int Write(string keyPath, string name, string kind, string hex)
    {
        using (RegistryKey k = Registry.LocalMachine.CreateSubKey(keyPath))
        {
            if (k.GetValue(name) != null) return 0;
            var data = new byte[hex.Length / 2];
            for (int i = 0; i < data.Length; i++) data[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            var rk = (RegistryValueKind)int.Parse(kind);
            if (rk == RegistryValueKind.DWord) k.SetValue(name, BitConverter.ToInt32(data, 0), rk);
            else if (rk == RegistryValueKind.QWord) k.SetValue(name, BitConverter.ToInt64(data, 0), rk);
            else if (rk == RegistryValueKind.String || rk == RegistryValueKind.ExpandString) k.SetValue(name, Encoding.UTF8.GetString(data), rk);
            else if (rk == RegistryValueKind.Binary) k.SetValue(name, data, rk);
            else return 0;
            return 1;
        }
    }

    // Addresses Windows unpaired because an HID device's initial connection failed: HidBth 4, with the matching
    // BTHUSB 10 ("... (aa:bb:..) is no longer a paired device ...") within 3 s.
    public static HashSet<string> RemovedByHidBth(DateTime sinceUtc)
    {
        var res = new HashSet<string>();
        var hid = new List<DateTime>();
        var gone = new List<KeyValuePair<DateTime, string>>();
        string t = sinceUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        string q = "*[System[(Provider[@Name='HidBth'] and EventID=4) or (Provider[@Name='BTHUSB'] and EventID=10)][TimeCreated[@SystemTime>='" + t + "']]]";
        var mac = new Regex("([0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2}");
        try
        {
            using (var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, q)))
                for (EventRecord e = reader.ReadEvent(); e != null; e = reader.ReadEvent())
                    using (e)
                    {
                        DateTime when = e.TimeCreated.HasValue ? e.TimeCreated.Value.ToUniversalTime() : DateTime.MinValue;
                        if (e.ProviderName == "HidBth") { hid.Add(when); continue; }
                        string text = string.Join(" ", e.Properties.Select(p => Convert.ToString(p.Value)));
                        Match m = mac.Match(text);
                        if (!m.Success) { try { m = mac.Match(e.FormatDescription() ?? ""); } catch { } }
                        if (m.Success) gone.Add(new KeyValuePair<DateTime, string>(when, m.Value.Replace(":", "").ToLowerInvariant()));
                    }
        }
        catch (Exception ex) { HciLog.Info("[pairings] event log: " + ex.Message); }
        foreach (var g in gone)
            if (hid.Any(h => Math.Abs((h - g.Key).TotalSeconds) <= 3)) res.Add(g.Value);
        return res;
    }

    // ---------------------------------------------------------------- LE Device ID carry
    // Windows names an LE device's node ..._Dev_VID&<src><vid>_PID&<pid>_REV&<rev>_<address> but records the
    // Device ID in the pairing only on the adapter it was paired on. Adds it where it is missing (never changes
    // existing values). Returns how many devices got it.
    static readonly Regex LeNode = new Regex(@"_Dev_VID&([0-9a-f]{2})([0-9a-f]{4})_PID&([0-9a-f]{4})_REV&([0-9a-f]{4})_([0-9a-f]{12})$", RegexOptions.IgnoreCase);
    public static int CarryLeDeviceIds()
    {
        int n = 0;
        using (RegistryKey le = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\BTHLEDevice"))
        using (RegistryKey devs = Registry.LocalMachine.OpenSubKey(Bth + @"\Devices", true))
        {
            if (le == null || devs == null) return 0;
            foreach (string node in le.GetSubKeyNames())
            {
                Match m = LeNode.Match(node);
                if (!m.Success) continue;
                using (RegistryKey d = devs.OpenSubKey(m.Groups[5].Value.ToLowerInvariant(), true))
                {
                    if (d == null || d.GetValue("VID") != null) continue;
                    d.SetValue("VIDType", Convert.ToInt32(m.Groups[1].Value, 16), RegistryValueKind.DWord);
                    d.SetValue("VID", Convert.ToInt32(m.Groups[2].Value, 16), RegistryValueKind.DWord);
                    d.SetValue("PID", Convert.ToInt32(m.Groups[3].Value, 16), RegistryValueKind.DWord);
                    d.SetValue("Version", Convert.ToInt32(m.Groups[4].Value, 16), RegistryValueKind.DWord);
                    n++;
                }
            }
        }
        if (n > 0) HciLog.Info("[pairings] carried the Device ID of " + n + " LE devices into their pairing");
        return n;
    }

    public static string SelfTest()
    {
        // event matching: HidBth 4 at t pairs with BTHUSB 10 within 3 s only
        var a = new List<DateTime> { new DateTime(2026, 1, 1, 12, 0, 0) };
        var g = new KeyValuePair<DateTime, string>(new DateTime(2026, 1, 1, 12, 0, 2), "0a1b2c3d4e5f");
        var far = new KeyValuePair<DateTime, string>(new DateTime(2026, 1, 1, 12, 0, 9), "0f1e2d3c4b5a");
        if (!a.Any(h => Math.Abs((h - g.Key).TotalSeconds) <= 3)) return "FAIL: near event";
        if (a.Any(h => Math.Abs((h - far.Key).TotalSeconds) <= 3)) return "FAIL: far event";
        if (!LeNode.IsMatch(@"{00001812-0000-1000-8000-00805f9b34fb}_Dev_VID&02046d_PID&b023_REV&0006_c1a2b3c4d5e6")) return "FAIL: LE node";
        if (((0x002508 >> 8) & 0x1F) != 0x05) return "FAIL: COD gamepad";
        if (((0x240404 >> 8) & 0x1F) == 0x05) return "FAIL: COD headset";
        return "ok";
    }
}
