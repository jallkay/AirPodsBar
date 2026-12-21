// AirPodsBar HCI service: Device ID rewrite for the AirPods link only.
//
// AirPods only use "two-host" mode (stay connected to the iPhone and this PC at once, hand audio over with
// "Moved to ...") with hosts whose Bluetooth Device ID record says vendor 0x004C (Apple, Bluetooth SIG source).
// Windows publishes Microsoft's id. Instead of changing it for every device (the BTHPORT DIDVendorID registry
// values), the proxy rewrites the two attribute values in Windows' SDP responses on the AirPods' link only.
//
// In an SDP attribute list each attribute is: 09 <id hi> <id lo> <value>. The values we touch are uint16
// (09 <hi> <lo>), so the rewrite keeps every length and continuation offset the same.
//   0x0201 VendorID        -> 0x004C
//   0x0205 VendorIDSource  -> 0x0001 (Bluetooth SIG)
using System;

static class SdpDid
{
    public const ushort AppleVendor = 0x004C;

    // Returns a rewritten copy, or null if nothing in this PDU needed changing.
    public static byte[] Rewrite(byte[] pdu)
    {
        if (pdu == null || pdu.Length < 7) return null;
        // only SDP responses that carry attribute lists: 0x05 ServiceAttributeResponse, 0x07 ServiceSearchAttributeResponse
        int start = FindSdpStart(pdu);
        if (start < 0) return null;
        byte[] r = null;
        for (int i = start; i + 6 <= pdu.Length; i++)
        {
            if (pdu[i] != 0x09 || pdu[i + 1] != 0x02 || pdu[i + 3] != 0x09) continue;
            byte id = pdu[i + 2];
            ushort want;
            if (id == 0x01) want = AppleVendor;
            else if (id == 0x05) want = 0x0001;
            else continue;
            if (pdu[i + 4] == (byte)(want >> 8) && pdu[i + 5] == (byte)want) continue;
            if (!InsideDidRecord(pdu, i)) continue;
            if (r == null) r = (byte[])pdu.Clone();
            r[i + 4] = (byte)(want >> 8); r[i + 5] = (byte)want;
            i += 5;
        }
        return r;
    }

    // The PDU may be given with or without the 4-byte L2CAP header; find the SDP PDU id.
    static int FindSdpStart(byte[] p)
    {
        if (IsAttrResponse(p, 0)) return 5;
        if (p.Length > 9 && IsAttrResponse(p, 4)) return 9;
        return -1;
    }
    static bool IsAttrResponse(byte[] p, int o)
    {
        if (p.Length < o + 5) return false;
        if (p[o] != 0x05 && p[o] != 0x07) return false;
        int len = p[o + 3] << 8 | p[o + 4];
        return o + 5 + len == p.Length;
    }

    // Guard against touching an unrelated attribute that happens to look the same: the DID record also has
    // 0x0200 SpecificationID (09 02 00 09 01 03) and 0x0204 PrimaryRecord (09 02 04 28 xx). Require one of them
    // within 40 bytes either side. (A fragment that splits the record still works through the registry fallback.)
    static bool InsideDidRecord(byte[] p, int i)
    {
        int lo = Math.Max(0, i - 40), hi = Math.Min(p.Length - 4, i + 40);
        for (int j = lo; j <= hi; j++)
        {
            if (p[j] != 0x09 || p[j + 1] != 0x02) continue;
            if (p[j + 2] == 0x00 && p[j + 3] == 0x09) return true;
            if (p[j + 2] == 0x04 && p[j + 3] == 0x28) return true;
        }
        return false;
    }

    public static string SelfTest()
    {
        // ServiceSearchAttributeResponse with a typical Windows DID record: spec 0x0103, vendor 0x0006, product 0x0001,
        // version 0x0A00, primary true, source 0x0001
        byte[] rec = {
            0x35, 0x26,
            0x09, 0x00, 0x00, 0x0A, 0x00, 0x01, 0x00, 0x02,
            0x09, 0x02, 0x00, 0x09, 0x01, 0x03,
            0x09, 0x02, 0x01, 0x09, 0x00, 0x06,
            0x09, 0x02, 0x02, 0x09, 0x00, 0x01,
            0x09, 0x02, 0x03, 0x09, 0x0A, 0x00,
            0x09, 0x02, 0x04, 0x28, 0x01,
            0x09, 0x02, 0x05, 0x09, 0x00, 0x02 };
        var body = new byte[2 + 2 + rec.Length + 1];
        body[0] = 0; body[1] = (byte)(rec.Length + 2);           // AttributeListsByteCount (approx; not checked)
        body[2] = 0x35; body[3] = (byte)rec.Length;
        Buffer.BlockCopy(rec, 0, body, 4, rec.Length);
        body[body.Length - 1] = 0;                               // no continuation
        var pdu = new byte[5 + body.Length];
        pdu[0] = 0x07; pdu[1] = 0x12; pdu[2] = 0x34; pdu[3] = (byte)(body.Length >> 8); pdu[4] = (byte)body.Length;
        Buffer.BlockCopy(body, 0, pdu, 5, body.Length);

        var r = Rewrite(pdu);
        if (r == null) return "FAIL: nothing rewritten";
        if (r.Length != pdu.Length) return "FAIL: length changed";
        int diff = 0; for (int i = 0; i < r.Length; i++) if (r[i] != pdu[i]) diff++;
        int v = Find(r, 0x01), s = Find(r, 0x05);
        if (v < 0 || r[v + 4] != 0x00 || r[v + 5] != 0x4C) return "FAIL: vendor not Apple";
        if (s < 0 || r[s + 4] != 0x00 || r[s + 5] != 0x01) return "FAIL: source not SIG";
        if (diff != 2) return "FAIL: changed " + diff + " bytes (expected 2)";
        if (Rewrite(r) != null) return "FAIL: not idempotent";
        // with an L2CAP header in front
        var l2 = new byte[4 + pdu.Length]; l2[0] = (byte)pdu.Length; l2[2] = 0x40; Buffer.BlockCopy(pdu, 0, l2, 4, pdu.Length);
        var r2 = Rewrite(l2);
        if (r2 == null || r2[4 + v + 5] != 0x4C) return "FAIL: with L2CAP header";
        // an unrelated response with a 09 02 01 09 pattern but no DID record nearby is left alone
        var other = new byte[] { 0x07, 0, 1, 0, 9, 0, 6, 0x35, 4, 0x09, 0x02, 0x01, 0x09, 0x00 };
        other[4] = (byte)(other.Length - 5);
        if (Rewrite(other) != null) return "FAIL: rewrote a non-DID attribute";
        // requests are never touched
        var req = (byte[])pdu.Clone(); req[0] = 0x06;
        if (Rewrite(req) != null) return "FAIL: rewrote a request";
        return "ok";
    }
    static int Find(byte[] p, byte id)
    {
        for (int i = 5; i + 6 <= p.Length; i++) if (p[i] == 0x09 && p[i + 1] == 0x02 && p[i + 2] == id && p[i + 3] == 0x09) return i;
        return -1;
    }
}
