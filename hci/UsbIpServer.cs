// Ported from Gumko/airpods-native-win (MIT), crates/airpods-hci-service/src/usbip_server.rs
// (BLE proximity parsing ported from crates/airpods-hci-service/src/ble_reports.rs)
//
// Loopback-only USB/IP v1.1.1 server (127.0.0.1:3240, busid "1-1") that exposes the WinUSB-bound
// Bluetooth controller to usbip-win2, and sits in the HCI path:
//   EP0 control (bmRequestType 0x20)  = HCI commands        -> IHciMitm.OnHciCommand / RewriteHciCommand
//   interrupt IN                      = HCI events          -> IHciMitm.OnHciEvent (+ BLE proximity)
//   bulk IN                           = ACL from controller -> IHciMitm.OnAclRx
//   bulk OUT                          = ACL to controller, interleaved with IHciMitm.PopTxAcl()
//   isochronous IN/OUT (interface 1)  = SCO (HFP call audio)  [NEW: the Rust STALLs/rejects these]
//
// Wire format: every USB/IP header field is big-endian. pcap capture is not ported.
// C# 5 only (built with the .NET Framework 4 csc that ships with Windows).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Outcome of a single supervised USB/IP import epoch.
public sealed class EpochOutcome
{
    // Clean service stop requested (running() == false).
    public bool Stopped;
    // Otherwise the USB/IP session detached or the attach timed out; the supervisor should reopen
    // WinUSB and re-attach.
    public bool HadImport;
    public double DurationSeconds;
    public bool DeviceLost;

    public static EpochOutcome MakeStopped()
    {
        EpochOutcome o = new EpochOutcome();
        o.Stopped = true;
        return o;
    }

    public static EpochOutcome MakeDetached(bool hadImport, double durationSeconds, bool deviceLost)
    {
        EpochOutcome o = new EpochOutcome();
        o.HadImport = hadImport; o.DurationSeconds = durationSeconds; o.DeviceLost = deviceLost;
        return o;
    }

    public override string ToString()
    {
        if (Stopped) return "Stopped";
        return string.Format("Detached(hadImport={0}, duration={1:0.0}s, deviceLost={2})", HadImport, DurationSeconds, DeviceLost);
    }
}

public static class UsbIpServer
{
    public const int Port = 3240;
    public const string BusId = "1-1";
    const ushort USBIP_VERSION = 0x0111;

    const ushort OP_REQ_DEVLIST = 0x8005;
    const ushort OP_REP_DEVLIST = 0x0005;
    const ushort OP_REQ_IMPORT = 0x8003;
    const ushort OP_REP_IMPORT = 0x0003;

    internal const uint USBIP_CMD_SUBMIT = 1;
    internal const uint USBIP_CMD_UNLINK = 2;
    internal const uint USBIP_RET_SUBMIT = 3;
    internal const uint USBIP_RET_UNLINK = 4;

    const uint USBIP_DIR_OUT = 0;
    const uint USBIP_DIR_IN = 1;

    // Linux errno values used in USB/IP status fields (negated on the wire).
    internal const int ENODEV = 19, EXDEV = 18, EINVAL = 22, EPIPE = 32, ECOMM = 70, EPROTO = 71,
        EOVERFLOW = 75, EILSEQ = 84, ECONNRESET = 104;

    // Maximum consecutive WinUSB pipe stalls before treating the physical USB handle as reset/lost.
    const int MAX_CONSECUTIVE_PIPE_STALLS = 8;

    internal static readonly Stopwatch Clock = Stopwatch.StartNew();
    static long lastStatusPublishMs = -100000;
    static long a2dpOutLogCount, unlinkLogCount, urbTraceCount, lastBleLogMs = -100000;
    // once a minute: how many LE advertising events came in and how many Apple proximity adverts went to the app
    static long bleAdvEvents, bleOtherSub, bleProximity, bleStatsAtMs = -1; static int bleLastSub = -1;

    internal static long NowMs { get { return Clock.ElapsedMilliseconds; } }
    static string Elapsed { get { return (Clock.ElapsedMilliseconds / 1000.0).ToString("0.000"); } }

    // Binds the loopback-only USB/IP v1.1.1 listener (127.0.0.1:3240). Throws SocketException on
    // failure (e.g. port in use).
    public static TcpListener Bind()
    {
        TcpListener l = new TcpListener(IPAddress.Loopback, Port);
        l.ExclusiveAddressUse = true;
        l.Start();
        return l;
    }

    // Runs one USB/IP import epoch (OP_REQ_DEVLIST discovery followed by a single OP_REQ_IMPORT
    // session), joining all USB pipe workers before returning so the caller can safely reopen
    // WinUsbHost after Modern Standby (S0ix) or USB port resets. Gives up (Detached, no import)
    // after 15 s without an import or as soon as abortAttach() returns true.
    public static EpochOutcome RunEpoch(TcpListener l, WinUsbHost usb, IHciMitm mitm, object mitmLock, TxWaker waker,
        IHciSink sink, Func<bool> running, Func<bool> abortAttach)
    {
        Stopwatch waitStarted = Stopwatch.StartNew();
        SafeLog(sink, "USB/IP v1.1.1 server listening on 127.0.0.1:" + Port + " (busid=" + BusId + ")");

        while (Call(running) && !Call(abortAttach, false))
        {
            bool pending;
            try { pending = l.Pending(); }
            catch (Exception) { Thread.Sleep(50); continue; }
            if (!pending)
            {
                if (Call(abortAttach, false) || waitStarted.Elapsed.TotalSeconds >= 15)
                    return EpochOutcome.MakeDetached(false, 0, false);
                Thread.Sleep(20);
                continue;
            }

            Socket s;
            try { s = l.AcceptSocket(); }
            catch (Exception) { Thread.Sleep(50); continue; }

            bool handedOff = false;
            try
            {
                s.NoDelay = true;
                s.Blocking = true;
                s.ReceiveTimeout = 3000;
                s.SendTimeout = 10000;

                byte[] hdr = new byte[8];
                if (!ReadExactSimple(s, hdr, hdr.Length)) continue;
                ushort version = BE16(hdr, 0);
                ushort code = BE16(hdr, 2);
                if (version != USBIP_VERSION) continue;

                if (code == OP_REQ_DEVLIST)
                {
                    MemoryStream resp = new MemoryStream(340);
                    WriteBE16(resp, USBIP_VERSION);
                    WriteBE16(resp, OP_REP_DEVLIST);
                    WriteBE32(resp, 0); // status OK
                    WriteBE32(resp, 1); // 1 device
                    EncodeUsbIpDevice(resp, usb.Meta, true);
                    SendAllSimple(s, resp.ToArray());
                }
                else if (code == OP_REQ_IMPORT)
                {
                    byte[] busid = new byte[32];
                    if (!ReadExactSimple(s, busid, busid.Length)) continue;
                    int end = Array.IndexOf(busid, (byte)0);
                    if (end < 0) end = 32;
                    string reqBusId = Encoding.ASCII.GetString(busid, 0, end);

                    MemoryStream resp = new MemoryStream(320);
                    WriteBE16(resp, USBIP_VERSION);
                    WriteBE16(resp, OP_REP_IMPORT);
                    if (reqBusId != BusId)
                    {
                        WriteBE32(resp, 1); // status error
                        SendAllSimple(s, resp.ToArray());
                        continue;
                    }
                    WriteBE32(resp, 0); // status OK
                    EncodeUsbIpDevice(resp, usb.Meta, false);
                    if (!SendAllSimple(s, resp.ToArray())) continue;

                    SafeLog(sink, "USB/IP client attached to virtual Bluetooth adapter (" + reqBusId + ")");
                    Stopwatch importStarted = Stopwatch.StartNew();
                    handedOff = true;
                    bool deviceLost = RunUrbLoop(s, usb, mitm, mitmLock, waker, sink, running);
                    double duration = importStarted.Elapsed.TotalSeconds;
                    SafeLog(sink, "USB/IP client detached.");

                    if (!Call(running)) return EpochOutcome.MakeStopped();
                    return EpochOutcome.MakeDetached(true, duration, deviceLost);
                }
            }
            catch (Exception ex)
            {
                SafeLog(sink, "[usbip] connection error: " + ex.Message);
            }
            finally
            {
                if (!handedOff) CloseQuietly(s);
            }
        }

        if (!Call(running)) return EpochOutcome.MakeStopped();
        return EpochOutcome.MakeDetached(false, 0, false);
    }

    // ------------------------------------------------------------------------------------------
    // Session (one OP_REQ_IMPORT)
    // ------------------------------------------------------------------------------------------

    internal sealed class Session
    {
        public Socket Sock;
        public readonly object WriterLock = new object();
        volatile bool alive = true;
        volatile bool deviceLost;
        public WinUsbHost Usb;
        public IHciMitm Mitm;
        public object MitmLock;
        public IHciSink Sink;
        public Func<bool> RunningFn;

        public bool Alive { get { return alive; } }

        // Stall watchdog: when a bulk OUT write to the controller started (DateTime ticks, 0 = none pending).
        // The controller takes an ACL packet only when it has a free buffer; if it stops freeing them, every
        // later write (Windows' and ours) queues behind the stuck one and Bluetooth goes dead.
        public long HeldLogCount;
        public long OutWriteSince;
        public bool StallLogged, StallFreed;
        public byte[] OutWriteData;                 // the packet being written (for the stall report)
        public long InjectedDisconnectUntilMs;      // our own HCI_Disconnect: its Command Status is not for Windows
        public void OutWriteBegin(byte[] data) { StallLogged = false; StallFreed = false; OutWriteData = data; Interlocked.Exchange(ref OutWriteSince, DateTime.UtcNow.Ticks); }
        public void OutWriteEnd(int len)
        {
            long t0 = Interlocked.Exchange(ref OutWriteSince, 0);
            if (StallLogged && t0 != 0)
                Log(string.Format("[stall] bulk OUT write of {0} bytes completed after {1:0.0} s", len, (DateTime.UtcNow.Ticks - t0) / 1e7));
        }
        public bool DeviceLost { get { return deviceLost; } }
        public bool Running { get { return alive && Call(RunningFn); } }

        public void Log(string line) { SafeLog(Sink, line); }

        public void Kill()
        {
            alive = false;
            try { Sock.Shutdown(SocketShutdown.Both); } catch { }
        }

        public void FlagDeviceLost()
        {
            deviceLost = true;
            Kill();
        }

        // Writes one complete USB/IP message. A partial write would corrupt the TCP framing, so any
        // failure ends the session.
        public bool Send(byte[] buf, int len)
        {
            lock (WriterLock)
            {
                if (!alive) return false;
                try
                {
                    int off = 0;
                    while (off < len)
                    {
                        int n = Sock.Send(buf, off, len - off, SocketFlags.None);
                        if (n <= 0) { Kill(); return false; }
                        off += n;
                    }
                    return true;
                }
                catch (Exception)
                {
                    Kill();
                    return false;
                }
            }
        }

        public void SendRetSubmit(uint seqnum, int status, int actualLength, byte[] data, int dataLen)
        {
            byte[] buf = new byte[48 + dataLen];
            PutBE32(buf, 0, USBIP_RET_SUBMIT);
            PutBE32(buf, 4, seqnum);
            // devid, direction, ep = 0
            PutBE32(buf, 20, (uint)status);
            PutBE32(buf, 24, (uint)actualLength);
            // start_frame, number_of_packets, error_count, padding = 0
            if (dataLen > 0) Buffer.BlockCopy(data, 0, buf, 48, dataLen);
            Send(buf, buf.Length);
        }

        public void SendRetUnlink(uint seqnum, int status)
        {
            byte[] buf = new byte[48];
            PutBE32(buf, 0, USBIP_RET_UNLINK);
            PutBE32(buf, 4, seqnum);
            PutBE32(buf, 20, (uint)status);
            Send(buf, buf.Length);
        }

        public void SendRaw(byte[] buf) { Send(buf, buf.Length); }
    }

    sealed class Ep0Job
    {
        public uint Seqnum;
        public int TransferLen;
        public byte[] Setup;
        public byte[] OutData;
    }

    // Strict FIFO for EP0 (HCI commands & USB descriptor requests), executed by one worker.
    sealed class Ep0Queue
    {
        readonly object gate = new object();
        readonly Queue<Ep0Job> jobs = new Queue<Ep0Job>();
        bool closed;

        public void Add(Ep0Job j) { lock (gate) { jobs.Enqueue(j); Monitor.PulseAll(gate); } }
        public void Close() { lock (gate) { closed = true; Monitor.PulseAll(gate); } }

        public Ep0Job Take(Session ss)
        {
            lock (gate)
            {
                while (jobs.Count == 0)
                {
                    if (closed || !ss.Alive) return null;
                    Monitor.Wait(gate, 200);
                }
                return jobs.Dequeue();
            }
        }
    }

    sealed class BulkOutJob
    {
        public uint Seqnum;
        public byte PipeId;
        public byte[] Data;
    }

    enum OutNext { AapReady, Job, Exit }

    // FIFO queue for Bulk OUT URBs + zero-latency AAP TX / credit-release wakeups.
    // Lock order: queue gate -> mitm lock (never the other way round).
    sealed class BulkOutQueue
    {
        readonly object gate = new object();
        readonly Queue<BulkOutJob> jobs = new Queue<BulkOutJob>();
        long wakeGen;

        public void Push(BulkOutJob job)
        {
            lock (gate) { jobs.Enqueue(job); wakeGen++; Monitor.PulseAll(gate); }
        }

        public void NotifyAll()
        {
            lock (gate) { wakeGen++; Monitor.PulseAll(gate); }
        }

        public long CurrentGen() { lock (gate) { return wakeGen; } }

        public void WaitForCreditChange(long seenGen, int timeoutMs, Session ss)
        {
            lock (gate)
            {
                if (wakeGen == seenGen && ss.Running) Monitor.Wait(gate, timeoutMs);
            }
        }

        public OutNext WaitNext(Session ss, out BulkOutJob job)
        {
            job = null;
            lock (gate)
            {
                while (true)
                {
                    if (!ss.Running) return OutNext.Exit;
                    bool aapCanSend = false;
                    lock (ss.MitmLock)
                    {
                        try { aapCanSend = ss.Mitm.HasPendingAapTx() && !ss.Mitm.AtClassicCreditCap(); }
                        catch (Exception ex) { MitmFault(ss, "HasPendingAapTx", ex); }
                    }
                    if (aapCanSend) return OutNext.AapReady;
                    if (jobs.Count > 0) { job = jobs.Dequeue(); return OutNext.Job; }
                    Monitor.Wait(gate, 50);
                }
            }
        }
    }

    struct PendingInUrb
    {
        public uint Seqnum;
        public int TransferLen;
    }

    // Strict-FIFO queue of live (non-unlinked) USB IN URBs for a single USB endpoint.
    //
    // Prevents a subtle Windows bthusb.sys USB Selective Suspend bug: when Windows cancels a pending
    // Interrupt IN (0x81) or Bulk IN (0x82) URB via USBIP_CMD_UNLINK, removing its seqnum here
    // ensures our single persistent WinUsb_ReadPipe thread NEVER delivers an incoming HCI Event (like
    // HCI_Connection_Complete) to an already-unlinked URB.
    sealed class PendingInQueue
    {
        readonly object gate = new object();
        readonly LinkedList<PendingInUrb> urbs = new LinkedList<PendingInUrb>();

        public void Push(uint seqnum, int transferLen)
        {
            PendingInUrb u;
            u.Seqnum = seqnum; u.TransferLen = transferLen;
            lock (gate) { urbs.AddLast(u); Monitor.PulseAll(gate); }
        }

        public bool Remove(uint seqnum)
        {
            lock (gate)
            {
                for (LinkedListNode<PendingInUrb> n = urbs.First; n != null; n = n.Next)
                {
                    if (n.Value.Seqnum == seqnum) { urbs.Remove(n); return true; }
                }
                return false;
            }
        }

        public bool WaitFrontLen(Session ss, out int len)
        {
            len = 0;
            lock (gate)
            {
                while (urbs.Count == 0 && ss.Running) Monitor.Wait(gate, 200);
                if (!ss.Running || urbs.Count == 0) return false;
                len = urbs.First.Value.TransferLen;
                return true;
            }
        }

        public bool WaitPopLive(Session ss, out PendingInUrb urb)
        {
            urb = default(PendingInUrb);
            lock (gate)
            {
                while (urbs.Count == 0 && ss.Running) Monitor.Wait(gate, 200);
                if (!ss.Running || urbs.Count == 0) return false;
                urb = urbs.First.Value;
                urbs.RemoveFirst();
                return true;
            }
        }

        public bool TryPopLive(out PendingInUrb urb)
        {
            urb = default(PendingInUrb);
            lock (gate)
            {
                if (urbs.Count == 0) return false;
                urb = urbs.First.Value;
                urbs.RemoveFirst();
                return true;
            }
        }

        public void NotifyAll() { lock (gate) { Monitor.PulseAll(gate); } }
    }

    sealed class InPipe
    {
        public PendingInQueue Queue;
        public Thread Thread;
    }

    // Reads exactly len bytes, polling every 200 ms so session teardown / service stop is noticed.
    // (Poll + Receive instead of SO_RCVTIMEO: a Winsock receive timeout leaves the socket in an
    // indeterminate state.)
    static bool ReadExactWhileAlive(Session ss, byte[] buf, int len)
    {
        int off = 0;
        while (off < len)
        {
            if (!ss.Running) return false;
            try
            {
                if (!ss.Sock.Poll(200000, SelectMode.SelectRead)) continue;
                int n = ss.Sock.Receive(buf, off, len - off, SocketFlags.None);
                if (n <= 0) return false; // usbip peer closed
                off += n;
            }
            catch (SocketException ex)
            {
                if (ex.SocketErrorCode == SocketError.TimedOut || ex.SocketErrorCode == SocketError.WouldBlock
                    || ex.SocketErrorCode == SocketError.Interrupted) continue;
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
        return true;
    }

    static bool RunUrbLoop(Socket sock, WinUsbHost usb, IHciMitm mitm, object mitmLock, TxWaker waker, IHciSink sink, Func<bool> running)
    {
        Session ss = new Session();
        ss.Sock = sock; ss.Usb = usb; ss.Mitm = mitm; ss.MitmLock = mitmLock ?? new object(); ss.Sink = sink; ss.RunningFn = running;
        try { sock.ReceiveTimeout = 0; } catch { }

        // Dedicated strict-FIFO EP0 Control worker (HCI Commands & USB descriptor requests).
        Ep0Queue ep0 = new Ep0Queue();
        IsoManager iso = new IsoManager(ss);
        Thread ep0Worker = StartThread("usbip-ep0-fifo", delegate
        {
            Guard(ss, "EP0 worker", delegate
            {
                while (true)
                {
                    Ep0Job job = ep0.Take(ss);
                    if (job == null) break;
                    // Commands queued when the session died are dropped (Windows never got a reply).
                    if (!ss.Alive) break;
                    ExecuteEp0Control(ss, iso, job);
                }
            });
        });

        // Submit both sources (Windows bulk OUT + our injected AAP) from one worker. A mutex around
        // WritePipe alone cannot keep the completion ledger in wire order and cannot prevent AAP from
        // splitting a Windows L2CAP PDU.
        BulkOutQueue outQueue = new BulkOutQueue();
        // TxWaker bridge: IPC / service-side AAP enqueues wake the bulk OUT worker immediately.
        Thread wakeBridge = StartThread("usbip-txwaker", delegate
        {
            while (ss.Running)
            {
                bool woke = false;
                try { woke = waker != null && waker.Wait(100); }
                catch { Thread.Sleep(100); }
                if (!ss.Running) break;
                if (woke) outQueue.NotifyAll();
                CheckOutStall(ss, outQueue);
            }
        });
        Thread outWorker = StartThread("usbip-bulk-out-fifo", delegate
        {
            Guard(ss, "bulk OUT worker", delegate { RunBulkOutWorker(ss, outQueue); });
        });

        // One persistent reader thread + strict-FIFO PendingInQueue per USB IN endpoint (0x81, 0x82, ...).
        Dictionary<byte, InPipe> inPipes = new Dictionary<byte, InPipe>();

        try
        {
            byte[] cmdHdr = new byte[48];
            while (ss.Running)
            {
                if (!ReadExactWhileAlive(ss, cmdHdr, 48)) break;
                uint command = BE32(cmdHdr, 0);
                uint seqnum = BE32(cmdHdr, 4);
                uint direction = BE32(cmdHdr, 12);
                byte ep = (byte)BE32(cmdHdr, 16);

                if (command == USBIP_CMD_SUBMIT)
                {
                    int transferLenRaw = (int)BE32(cmdHdr, 24);
                    // USB Bluetooth traffic is much smaller than a megabyte. Reject malformed lengths
                    // before allocating or losing framing.
                    if (transferLenRaw < 0 || transferLenRaw > 1048576 || direction > USBIP_DIR_IN) break;
                    int transferLen = transferLenRaw;
                    // USB/IP encodes number_of_packets = -1 (0xFFFFFFFF, signed INT32) for all
                    // non-isochronous (Control, Interrupt, Bulk) transfers.
                    int numIsoRaw = (int)BE32(cmdHdr, 32);
                    if (numIsoRaw < -1 || numIsoRaw > 1024) break;
                    int numIso = ParseCmdSubmitIsoCount(numIsoRaw);
                    byte[] setup = new byte[8];
                    Buffer.BlockCopy(cmdHdr, 40, setup, 0, 8);

                    byte[] outData = new byte[0];
                    if (direction == USBIP_DIR_OUT && transferLen > 0)
                    {
                        outData = new byte[transferLen];
                        if (!ReadExactWhileAlive(ss, outData, transferLen)) break;
                    }

                    // Isochronous endpoint (SCO, interface 1): forwarded through WinUSB's isoch API on
                    // its own worker. ISO descriptors follow the (OUT) transfer buffer.
                    byte epAddr = (byte)((ep & 0x0F) | (direction == USBIP_DIR_IN ? 0x80 : 0x00));
                    if (ep != 0 && usb.Meta.IsIsochEndpoint(epAddr))
                    {
                        byte[] isoDesc = new byte[numIso * 16];
                        if (numIso > 0 && !ReadExactWhileAlive(ss, isoDesc, isoDesc.Length)) break;
                        iso.Submit(seqnum, epAddr, direction == USBIP_DIR_IN, transferLen, numIsoRaw, outData, isoDesc);
                        continue;
                    }

                    // ISO descriptors on a non-isochronous endpoint: consume them and short-circuit
                    // with a framing-valid USBIP_RET_SUBMIT (preserving TCP stream framing).
                    if (numIso > 0)
                    {
                        ss.Log(string.Format("[usbip] ISO URB on non-isoch ep={0} dir={1} packets={2} len={3} -> rejecting cleanly",
                            ep, direction, numIso, transferLen));
                        byte[] isoDesc = new byte[numIso * 16];
                        if (!ReadExactWhileAlive(ss, isoDesc, isoDesc.Length)) break;
                        ss.SendRaw(BuildIsoRejectRetSubmit(seqnum, numIso, isoDesc, -EPIPE));
                        continue;
                    }

                    if (ep == 0)
                    {
                        Ep0Job job = new Ep0Job();
                        job.Seqnum = seqnum; job.TransferLen = transferLen; job.Setup = setup; job.OutData = outData;
                        ep0.Add(job);
                        continue;
                    }

                    if (direction == USBIP_DIR_OUT)
                    {
                        BulkOutJob job = new BulkOutJob();
                        job.Seqnum = seqnum; job.PipeId = (byte)(ep & 0x7F); job.Data = outData;
                        outQueue.Push(job);
                        continue;
                    }

                    // USB IN endpoint (Interrupt IN 0x81 = HCI Events, Bulk IN 0x82 = ACL RX):
                    // enqueue into the endpoint's single persistent FIFO reader.
                    byte pipeId = (byte)(ep | 0x80);
                    InPipe p = EnsureInPipeReader(ss, inPipes, pipeId, outQueue);
                    p.Queue.Push(seqnum, transferLen);
                }
                else if (command == USBIP_CMD_UNLINK)
                {
                    uint unlinkSeq = BE32(cmdHdr, 20);
                    bool removed = false;
                    foreach (InPipe p in inPipes.Values)
                    {
                        if (p.Queue.Remove(unlinkSeq)) { removed = true; break; }
                    }
                    if (!removed) removed = iso.Unlink(unlinkSeq);
                    // USB/IP v1.1.1: -ECONNRESET (-104) confirms a pending URB was unlinked (no
                    // RET_SUBMIT will follow); 0 indicates it had already completed prior to CMD_UNLINK.
                    int status = removed ? -ECONNRESET : 0;
                    long ucount = Interlocked.Increment(ref unlinkLogCount) - 1;
                    if (ucount < 15)
                        ss.Log(string.Format("[usbip] UNLINK seq={0} target={1} removed={2} -> status={3}", seqnum, unlinkSeq, removed, status));
                    ss.SendRetUnlink(seqnum, status);
                }
                else
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            ss.Log("[usbip] URB loop error: " + ex);
        }

        // Teardown: stop every worker, abort WinUSB I/O, join, give SCO bandwidth back, forget link state.
        ss.Kill();
        ep0.Close();
        outQueue.NotifyAll();
        foreach (InPipe p in inPipes.Values) p.Queue.NotifyAll();
        iso.BeginShutdown();
        usb.AbortAllPipes();

        JoinQuietly(ss, ep0Worker, 10000);
        JoinQuietly(ss, outWorker, 10000);
        JoinQuietly(ss, wakeBridge, 2000);
        foreach (InPipe p in inPipes.Values) JoinQuietly(ss, p.Thread, 10000);
        iso.FinishShutdown();

        lock (ss.MitmLock)
        {
            try { mitm.ResetLink(); } catch (Exception ex) { MitmFault(ss, "ResetLink", ex); }
        }
        PublishStatusThrottled(ss, true);
        CloseQuietly(sock);
        return ss.DeviceLost;
    }

    static InPipe EnsureInPipeReader(Session ss, Dictionary<byte, InPipe> inPipes, byte pipeId, BulkOutQueue outQueue)
    {
        InPipe p;
        if (inPipes.TryGetValue(pipeId, out p)) return p;
        p = new InPipe();
        p.Queue = new PendingInQueue();
        PendingInQueue q = p.Queue;
        p.Thread = StartThread(string.Format("usbip-in-0x{0:x2}", pipeId), delegate
        {
            Guard(ss, string.Format("IN 0x{0:X2} reader", pipeId), delegate { RunInPipeReader(ss, pipeId, q, outQueue); });
        });
        inPipes[pipeId] = p;
        return p;
    }

    // ------------------------------------------------------------------------------------------
    // Bulk OUT: Windows ACL interleaved with our injected AAP ACL
    // ------------------------------------------------------------------------------------------

    // A stuck write means the controller's ACL buffers are full of packets for a link whose far end has stopped
    // taking them (the AirPods busy with the iPhone). Windows gives up on the write after 5 s anyway. So at 4 s
    // that one link is disconnected (HCI_Disconnect on the control endpoint, which never queues behind bulk OUT):
    // the controller drops its packets, the write goes through, Windows sees an ordinary disconnect and the
    // AirPods can connect again within a second. Only if that doesn't free it is the whole adapter re-attached.
    const double StallLogSeconds = 3, StallFreeSeconds = 4, StallKillSeconds = 15;
    static void CheckOutStall(Session ss, BulkOutQueue q)
    {
        long t0 = Interlocked.Read(ref ss.OutWriteSince);
        if (t0 == 0) return;
        double secs = (DateTime.UtcNow.Ticks - t0) / 1e7;
        byte[] stuck = ss.OutWriteData;
        int handle = stuck != null && stuck.Length >= 4 ? (stuck[0] | (stuck[1] << 8)) & 0x0FFF : -1;
        if (secs >= StallLogSeconds && !ss.StallLogged)
        {
            ss.StallLogged = true;
            int inFlight = -1;
            try { lock (ss.MitmLock) inFlight = ss.Mitm.TotalClassicInFlight(); } catch { }
            string what = stuck == null ? "?" : "handle 0x" + handle.ToString("X3") + ", " + stuck.Length + " bytes"
                + (stuck.Length >= 8 ? ", L2CAP CID 0x" + (stuck[6] | (stuck[7] << 8)).ToString("X4") : "")
                + ": " + BitConverter.ToString(stuck, 0, Math.Min(16, stuck.Length)).Replace("-", "");
            ss.Log(string.Format("[stall] controller has not taken a bulk OUT write for {0:0.0} s ({1}; Classic ACL in flight by our count: {2})", secs, what, inFlight));
        }
        if (secs >= StallFreeSeconds && !ss.StallFreed && handle >= 0)
        {
            ss.StallFreed = true;
            byte[] cmd = { 0x06, 0x04, 3, (byte)handle, (byte)(handle >> 8), 0x13 };   // HCI_Disconnect, remote user terminated
            byte[] setup = { 0x20, 0, 0, 0, ss.Usb.Meta.MainInterfaceNumber, 0, (byte)cmd.Length, 0 };
            Interlocked.Exchange(ref ss.InjectedDisconnectUntilMs, NowMs + 3000);
            int n; string err;
            bool ok = ss.Usb.ControlTransfer(setup, cmd, out n, out err);
            ss.Log("[stall] disconnecting link 0x" + handle.ToString("X3") + " to free the controller's buffers" + (ok ? "" : " FAILED: " + err));
        }
        if (secs >= StallKillSeconds)
        {
            ss.Log(string.Format("[stall] no progress for {0:0} s: ending this USB/IP session so the adapter is re-attached", secs));
            Interlocked.Exchange(ref ss.OutWriteSince, 0);
            ss.Kill();
            q.NotifyAll();
        }
    }

    static void RunBulkOutWorker(Session ss, BulkOutQueue q)
    {
        WinUsbHost usb = ss.Usb;
        using (PipeIo io = new PipeIo(4096))
        {
            while (ss.Running)
            {
                SendNextAapPdu(ss, q, io);
                BulkOutJob job;
                OutNext next = q.WaitNext(ss, out job);
                if (next == OutNext.AapReady) continue;
                if (next == OutNext.Exit) break;

                bool begun = false;
                if (job.PipeId == usb.Meta.BulkOutEp)
                {
                    if (job.Data.Length > 64)
                    {
                        long n = Interlocked.Increment(ref a2dpOutLogCount) - 1;
                        if (n < 5)
                            ss.Log(string.Format("[usbip] Bulk OUT A2DP/large frame #{0} len={1}B pipe=0x{2:X2}", n + 1, job.Data.Length, job.PipeId));
                    }
                    if (!BeginWindowsTxWhenAllowed(ss, q, job, io)) break; // session ending
                    begun = true;
                }
                else
                {
                    ss.Log(string.Format("[usbip] Non-default OUT pipe=0x{0:X2} seq={1} len={2}B", job.PipeId, job.Seqnum, job.Data.Length));
                }

                int written;
                UsbPipeError err;
                ss.OutWriteBegin(job.Data);
                bool ok = usb.WritePipe(job.PipeId, job.Data, job.Data.Length, io, out written, out err);
                ss.OutWriteEnd(job.Data.Length);
                if (begun && !(ok && written == job.Data.Length))
                {
                    // Roll back the credit / fragment ledger (a no-op for untracked handles).
                    lock (ss.MitmLock)
                    {
                        try { ss.Mitm.AbortTx(); } catch (Exception ex) { MitmFault(ss, "AbortTx", ex); }
                    }
                }
                if (ok)
                {
                    ss.SendRetSubmit(job.Seqnum, 0, written, null, 0);
                    continue;
                }
                if (err.Kind == UsbPipeErrorKind.Disconnected)
                {
                    ss.Log(string.Format("[usbip] PIPE OUT 0x{0:X2} seq={1} DISCONNECTED: {2}", job.PipeId, job.Seqnum, err.Message));
                    ss.SendRetSubmit(job.Seqnum, -ENODEV, 0, null, 0);
                    ss.FlagDeviceLost();
                    break;
                }
                if (err.Kind == UsbPipeErrorKind.Aborted) break;
                ss.Log(string.Format("[usbip] PIPE OUT 0x{0:X2} seq={1} STALL: {2}", job.PipeId, job.Seqnum, err.Message));
                usb.ResetPipe(job.PipeId);
                ss.SendRetSubmit(job.Seqnum, -EPROTO, 0, null, 0);
            }
        }
    }

    // IHciMitm.BeginWindowsTx returns false only when the Windows packet must wait: it is on the
    // AirPods link while one of the MITM's own fragmented L2CAP PDUs is part-way out (a Windows
    // fragment must never land inside it). Send the MITM's continuation fragments first, then ask
    // again. Returns false only if the session is ending.
    static bool BeginWindowsTxWhenAllowed(Session ss, BulkOutQueue q, BulkOutJob job, PipeIo io)
    {
        long heldSince = -1;
        while (true)
        {
            bool accepted;
            lock (ss.MitmLock)
            {
                try { accepted = ss.Mitm.BeginWindowsTx(job.Data); }
                catch (Exception ex) { MitmFault(ss, "BeginWindowsTx", ex); accepted = true; }
            }
            if (accepted) return true;
            if (!ss.Running) return false;

            long seenGen = q.CurrentGen();
            bool isCont = false;
            byte[] cont = null;
            lock (ss.MitmLock)
            {
                try
                {
                    isCont = ss.Mitm.NextIsContinuation();
                    if (isCont) cont = ss.Mitm.PopTxAcl();
                }
                catch (Exception ex) { MitmFault(ss, "PopTxAcl", ex); return true; }
            }
            if (cont != null)
            {
                // On failure TransmitAapAcl calls AbortTx, which drops the orphan continuations.
                TransmitAapAcl(ss, cont, io);
                if (!ss.Running) return false;
                continue;
            }
            // At the Classic credit cap: wait for Number_Of_Completed_Packets to free a slot. A slot that
            // never comes back (a completion we missed) must not freeze Bluetooth: after 2.5 s the ledger is
            // cleared and Windows goes ahead.
            bool atCap = false;
            lock (ss.MitmLock) { try { atCap = ss.Mitm.AtClassicCreditCap(); } catch { } }
            if (atCap)
            {
                long now = NowMs;
                if (heldSince < 0) heldSince = now;
                else if (now - heldSince > 2500)
                {
                    lock (ss.MitmLock) { try { ss.Mitm.ClearCreditLedger(); } catch (Exception ex) { MitmFault(ss, "ClearCreditLedger", ex); } }
                    ss.Log("[credits] Windows' packet waited 2.5 s for a free controller buffer: ledger cleared");
                    heldSince = -1;
                    continue;
                }
                long hs = Interlocked.Read(ref ss.HeldLogCount);
                if (hs < 20 && heldSince == now) { Interlocked.Increment(ref ss.HeldLogCount); }
            }
            q.WaitForCreditChange(seenGen, isCont || atCap ? 15 : 1, ss);
        }
    }

    // Submit one complete injected L2CAP PDU per turn in the Windows Bulk OUT worker.
    // No lock is held during WinUSB I/O, so the interrupt reader can still release credits.
    static void SendNextAapPdu(Session ss, BulkOutQueue q, PipeIo io)
    {
        bool first = true;
        while (true)
        {
            if (!ss.Running) return;
            long seenGen = q.CurrentGen();
            bool waitCredit = false;
            byte[] next = null;
            lock (ss.MitmLock)
            {
                try
                {
                    if (!first && !ss.Mitm.NextIsContinuation())
                        next = null;
                    else if (ss.Mitm.HasPendingAapTx() && ss.Mitm.AtClassicCreditCap())
                        waitCredit = true;
                    else
                        next = ss.Mitm.PopTxAcl();
                }
                catch (Exception ex) { MitmFault(ss, "PopTxAcl", ex); return; }
            }
            if (waitCredit)
            {
                // All Classic controller ACL slots are busy; wait briefly for Number_Of_Completed_
                // Packets (0x13) to free one so AAP takes the very next slot without overflowing the
                // controller buffer pool.
                q.WaitForCreditChange(seenGen, 15, ss);
                byte[] retry = null;
                lock (ss.MitmLock)
                {
                    try
                    {
                        if (first || ss.Mitm.NextIsContinuation()) retry = ss.Mitm.PopTxAcl();
                    }
                    catch (Exception ex) { MitmFault(ss, "PopTxAcl", ex); return; }
                }
                if (retry == null) return;
                if (!TransmitAapAcl(ss, retry, io)) return;
                first = false;
                continue;
            }
            if (next == null) return;
            if (!TransmitAapAcl(ss, next, io)) return;
            first = false;
        }
    }

    static bool TransmitAapAcl(Session ss, byte[] acl, PipeIo io)
    {
        int written;
        UsbPipeError err;
        ss.OutWriteBegin(acl);
        bool ok = ss.Usb.WritePipe(ss.Usb.Meta.BulkOutEp, acl, acl.Length, io, out written, out err);
        ss.OutWriteEnd(acl.Length);
        if (ok && written == acl.Length) return true;
        lock (ss.MitmLock)
        {
            try { ss.Mitm.AbortTx(); } catch (Exception ex) { MitmFault(ss, "AbortTx", ex); }
        }
        if (!ok && err.Kind == UsbPipeErrorKind.Disconnected)
        {
            ss.Log("[usbip] AAP Bulk OUT device disconnected (" + err.Message + ") - ending session");
            ss.FlagDeviceLost();
        }
        else if (ok || err.Kind != UsbPipeErrorKind.Aborted)
        {
            ss.Log(string.Format("[usbip] AAP Bulk OUT failed (expected {0} bytes): {1}", acl.Length,
                ok ? ("wrote " + written) : err.ToString()));
        }
        return false;
    }

    // ------------------------------------------------------------------------------------------
    // Interrupt IN (HCI events) / Bulk IN (ACL) readers
    // ------------------------------------------------------------------------------------------

    static void RunInPipeReader(Session ss, byte pipeId, PendingInQueue queue, BulkOutQueue outQueue)
    {
        WinUsbHost usb = ss.Usb;
        byte[] inBuf = new byte[0];
        int consecutiveStalls = 0;
        using (PipeIo io = new PipeIo(1024))
        {
            while (ss.Running)
            {
                int frontLen;
                if (!queue.WaitFrontLen(ss, out frontLen)) break;
                int readLen = Math.Max(1, frontLen);
                if (inBuf.Length < readLen) inBuf = new byte[readLen];

                int n;
                UsbPipeError err;
                if (!usb.ReadPipe(pipeId, inBuf, readLen, io, out n, out err))
                {
                    if (!ss.Running || err.Kind == UsbPipeErrorKind.Aborted) break;
                    if (err.Kind == UsbPipeErrorKind.Disconnected)
                    {
                        ss.Log(string.Format("[usbip] IN pipe 0x{0:X2} device disconnected ({1}) - triggering S0ix/USB recovery", pipeId, err.Message));
                        ss.FlagDeviceLost();
                        break;
                    }
                    consecutiveStalls++;
                    if (consecutiveStalls >= MAX_CONSECUTIVE_PIPE_STALLS)
                    {
                        ss.Log(string.Format("[usbip] IN pipe 0x{0:X2} stalled {1}x ({2}) - reopening WinUSB", pipeId, consecutiveStalls, err.Message));
                        ss.FlagDeviceLost();
                        break;
                    }
                    usb.ResetPipe(pipeId);
                    PendingInUrb failed;
                    if (queue.TryPopLive(out failed)) ss.SendRetSubmit(failed.Seqnum, -EPROTO, 0, null, 0);
                    Thread.Sleep(15);
                    continue;
                }
                consecutiveStalls = 0;
                byte[] slice = new byte[n];
                Buffer.BlockCopy(inBuf, 0, slice, 0, n);

                byte[] payload;
                if (pipeId == usb.Meta.InterruptInEp) payload = HandleHciEvent(ss, slice, outQueue);
                else if (pipeId == usb.Meta.BulkInEp) payload = HandleAclRx(ss, slice, outQueue);
                else payload = slice;
                if (payload == null) continue;

                // Deliver strictly to the next LIVE (non-unlinked) URB so an unlinked suspend URB can
                // NEVER swallow an incoming HCI Connection Complete or ACL packet.
                PendingInUrb urb;
                long waitStart = NowMs;
                if (!queue.WaitPopLive(ss, out urb)) break;
                long waited = NowMs - waitStart;
                if (waited > 250) ss.Log(string.Format("[usb] IN 0x{0:X2}: held a {1}-byte packet {2} ms waiting for Windows to ask for it", pipeId, payload.Length, waited));
                int sendLen = Math.Min(payload.Length, urb.TransferLen);
                ss.SendRetSubmit(urb.Seqnum, 0, sendLen, payload, sendLen);
            }
        }
    }

    static byte[] HandleHciEvent(Session ss, byte[] slice, BulkOutQueue outQueue)
    {
        // Observe advertisements already requested by Windows. Never consume or synthesize
        // controller events, or take ownership of Windows' scan state.
        TraceHciEvent(ss, slice);
        try
        {
            if (slice.Length >= 3 && slice[0] == 0x3E)
            {
                if (slice[2] == 0x02 || slice[2] == 0x0D) Interlocked.Increment(ref bleAdvEvents);
                else { Interlocked.Increment(ref bleOtherSub); bleLastSub = slice[2]; }
            }
            long nowMs = NowMs;
            if (bleStatsAtMs < 0) bleStatsAtMs = nowMs;
            else if (nowMs - bleStatsAtMs >= 60000)
            {
                bleStatsAtMs = nowMs;
                ss.Log("[ble] last minute: " + Interlocked.Exchange(ref bleAdvEvents, 0) + " LE advertising events, "
                    + Interlocked.Exchange(ref bleProximity, 0) + " AirPods proximity adverts passed to the app"
                    + (bleOtherSub > 0 ? ", " + Interlocked.Exchange(ref bleOtherSub, 0) + " other LE events (last 0x" + bleLastSub.ToString("X2") + ")" : ""));
            }
            BleProximityReports.Visit(slice, delegate(int rssi, ulong addr, byte[] tlv)
            {
                Interlocked.Increment(ref bleProximity);
                try { ss.Sink.BleProximity(rssi, addr, tlv); } catch { }
            });
        }
        catch (Exception ex)
        {
            ss.Log("[usbip] BLE report parse error: " + ex.Message);
        }

        // The Command Status for our own stall-recovery HCI_Disconnect is not Windows' to see.
        if (slice.Length >= 6 && slice[0] == 0x0F && slice[4] == 0x06 && slice[5] == 0x04
            && Interlocked.Read(ref ss.InjectedDisconnectUntilMs) > NowMs)
        {
            Interlocked.Exchange(ref ss.InjectedDisconnectUntilMs, 0);
            ss.Log("[stall] controller accepted the disconnect (status 0x" + slice[2].ToString("X2") + ")");
            return null;
        }
        MitmEventAction action = MitmEventAction.Forward(slice);
        bool stateChanged = false, wakeOut = false;
        lock (ss.MitmLock)
        {
            try
            {
                IHciMitm m = ss.Mitm;
                // Exclude LeScanEnabled from stateChanged so scan toggles piggyback on the 1500 ms
                // heartbeat without forcing immediate status broadcasts.
                bool pOpen = m.IsAapOpen; int pHandle = m.AclHandle; bool pSafe = m.IsSafeMode; int pReason = m.LastDisconnectReason;
                int prevInFlight = m.TotalClassicInFlight();
                action = m.OnHciEvent(slice);
                // The MITM reports IHciSink.IncomingAcl itself; just clear the latch here.
                m.TakeIncomingAclRequest();
                stateChanged = pOpen != m.IsAapOpen || pHandle != m.AclHandle || pSafe != m.IsSafeMode || pReason != m.LastDisconnectReason;
                // Wake the bulk OUT worker when AAP is waiting or credits were released.
                wakeOut = m.HasPendingAapTx() || m.TotalClassicInFlight() < prevInFlight;
            }
            catch (Exception ex)
            {
                MitmFault(ss, "OnHciEvent", ex);
                action = MitmEventAction.Forward(slice);
            }
        }
        if (wakeOut) outQueue.NotifyAll();
        PublishStatusThrottled(ss, stateChanged);
        if (action.Kind == MitmEventKind.Consume) return null;
        return action.Data ?? slice;
    }

    static byte[] HandleAclRx(Session ss, byte[] slice, BulkOutQueue outQueue)
    {
        MitmAclRxAction action = MitmAclRxAction.Forward();
        bool stateChanged = false, wakeOut = false;
        lock (ss.MitmLock)
        {
            try
            {
                IHciMitm m = ss.Mitm;
                bool pOpen = m.IsAapOpen; int pHandle = m.AclHandle; bool pSafe = m.IsSafeMode; int pReason = m.LastDisconnectReason;
                action = m.OnAclRx(slice);
                // The MITM delivers inbound AAP frames to IHciSink.AapFrame itself; drain the
                // (capped) queue so it never holds stale frames.
                for (int i = 0; i < 4096; i++)
                {
                    if (m.PopInboundAap() == null) break;
                }
                stateChanged = pOpen != m.IsAapOpen || pHandle != m.AclHandle || pSafe != m.IsSafeMode || pReason != m.LastDisconnectReason;
                wakeOut = m.HasPendingAapTx();
            }
            catch (Exception ex)
            {
                MitmFault(ss, "OnAclRx", ex);
                action = MitmAclRxAction.Forward();
            }
        }
        if (wakeOut) outQueue.NotifyAll();
        PublishStatusThrottled(ss, stateChanged);
        if (action.Kind == MitmAclRxKind.Consume) return null;
        if (action.Kind == MitmAclRxKind.ForwardRebuilt && action.Data != null) return action.Data;
        return slice;
    }

    // ------------------------------------------------------------------------------------------
    // EP0 control
    // ------------------------------------------------------------------------------------------

    static void ExecuteEp0Control(Session ss, IsoManager iso, Ep0Job job)
    {
        long traceN = Interlocked.Increment(ref urbTraceCount) - 1;
        byte[] setup = job.Setup;
        bool isIn = (setup[0] & 0x80) != 0;
        string setupHex = BitConverter.ToString(setup);

        // SET_INTERFACE on a secondary interface (interface 1 = SCO): quiesce its isochronous
        // streams, then select the alternate setting on the real adapter (alt 0 = no SCO).
        if (setup[0] == 0x01 && setup[1] == 0x0B && setup[4] != ss.Usb.Meta.MainInterfaceNumber)
        {
            int st = iso.SetAlternate(setup[4], setup[2]);
            ss.Log(string.Format("[usbip] SET_INTERFACE(iface={0}, alt={1}) seq={2} -> status={3}", setup[4], setup[2], job.Seqnum, st));
            ss.SendRetSubmit(job.Seqnum, st, 0, null, 0);
            return;
        }

        int n;
        string err;
        if (!isIn)
        {
            byte[] outData = job.OutData;
            if (setup[0] == 0x20)
            {
                lock (ss.MitmLock)
                {
                    try
                    {
                        ss.Mitm.OnHciCommand(outData);
                        ss.Mitm.RewriteHciCommand(outData);
                    }
                    catch (Exception ex) { MitmFault(ss, "OnHciCommand", ex); }
                }
                TraceHciCommand(ss, outData);
            }
            if (ss.Usb.ControlTransfer(setup, outData, out n, out err))
            {
                if (traceN < 30)
                    ss.Log(string.Format("[usbip] EP0 OUT seq={0} setup={1} len={2} -> OK({3})", job.Seqnum, setupHex, outData.Length, n));
                ss.SendRetSubmit(job.Seqnum, 0, n, null, 0);
            }
            else
            {
                ss.Log(string.Format("[usbip] EP0 OUT seq={0} setup={1} ERR: {2}", job.Seqnum, setupHex, err));
                ss.SendRetSubmit(job.Seqnum, -EPIPE, 0, null, 0);
            }
        }
        else
        {
            byte[] inBuf = new byte[job.TransferLen];
            if (ss.Usb.ControlTransfer(setup, inBuf, out n, out err))
            {
                n = Math.Min(n, job.TransferLen);
                if (traceN < 30)
                    ss.Log(string.Format("[usbip] EP0 IN  seq={0} setup={1} req={2} -> OK({3})", job.Seqnum, setupHex, job.TransferLen, n));
                ss.SendRetSubmit(job.Seqnum, 0, n, inBuf, n);
            }
            else
            {
                if (traceN < 40)
                    ss.Log(string.Format("[usbip] EP0 IN  seq={0} setup={1} ERR: {2}", job.Seqnum, setupHex, err));
                ss.SendRetSubmit(job.Seqnum, -EPIPE, 0, null, 0);
            }
        }
    }

    // ------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------

    // IHciSink.StatusChanged on any open/handle/safe-mode/disconnect change, plus a 1500 ms heartbeat
    // while traffic flows (carries LE scan state and packet counters).
    static void PublishStatusThrottled(Session ss, bool force)
    {
        long now = NowMs;
        if (!force)
        {
            long prev = Interlocked.Read(ref lastStatusPublishMs);
            if (now - prev < 1500) return;
        }
        Interlocked.Exchange(ref lastStatusPublishMs, now);
        try { ss.Sink.StatusChanged(); } catch { }
    }

    static long mitmFaultCount;
    internal static void MitmFault(Session ss, string what, Exception ex)
    {
        long c = Interlocked.Increment(ref mitmFaultCount);
        if (c <= 20 || c % 1000 == 0)
            ss.Log("[usbip] IHciMitm." + what + " threw (passing traffic through): " + ex);
    }

    static void TraceHciEvent(Session ss, byte[] ev)
    {
        if (ev.Length < 2) return;
        byte code = ev[0];
        int p = 2;
        int plen = ev.Length - 2;
        if (code == 0x03 && plen >= 3)
        {
            int handle = (ev[p + 1] | (ev[p + 2] << 8)) & 0x0FFF;
            ss.Log(string.Format("[hci +{0}s] EVT ConnComplete status=0x{1:X2} handle=0x{2:X4}", Elapsed, ev[p], handle));
        }
        else if (code == 0x04)
        {
            ss.Log("[hci +" + Elapsed + "s] EVT ConnRequest (incoming)");
        }
        else if (code == 0x05 && plen >= 4)
        {
            int handle = (ev[p + 1] | (ev[p + 2] << 8)) & 0x0FFF;
            ss.Log(string.Format("[hci +{0}s] EVT DisconnComplete status=0x{1:X2} handle=0x{2:X4} reason=0x{3:X2}", Elapsed, ev[p], handle, ev[p + 3]));
        }
        else if (code == 0x2C && plen >= 3)
        {
            int handle = (ev[p + 1] | (ev[p + 2] << 8)) & 0x0FFF;
            ss.Log(string.Format("[hci +{0}s] EVT SyncConnComplete (SCO/eSCO) status=0x{1:X2} handle=0x{2:X4}", Elapsed, ev[p], handle));
        }
        else
        {
            // Classic security and link events (rare: a few per connection).
            string n = null;
            switch (code)
            {
                case 0x06: n = "AuthComplete status=0x" + ev[p].ToString("X2"); break;
                case 0x08: case 0x59: n = "EncryptionChange status=0x" + ev[p].ToString("X2") + (plen >= 4 ? " on=" + ev[p + 3] : ""); break;
                case 0x30: n = "EncryptionKeyRefresh status=0x" + ev[p].ToString("X2"); break;
                case 0x16: n = "PinCodeRequest"; break;
                case 0x17: n = "LinkKeyRequest"; break;
                case 0x18: n = "LinkKeyNotification" + (plen >= 23 ? " type=" + ev[p + 22] : ""); break;
                case 0x31: n = "IoCapabilityRequest"; break;
                case 0x32: n = "IoCapabilityResponse"; break;
                case 0x33: n = "UserConfirmationRequest"; break;
                case 0x36: n = "SimplePairingComplete status=0x" + ev[p].ToString("X2"); break;
                case 0x12: n = "RoleChange status=0x" + ev[p].ToString("X2") + (plen >= 8 ? " role=" + ev[p + 7] : ""); break;
                case 0x14: n = "ModeChange status=0x" + ev[p].ToString("X2") + (plen >= 4 ? " mode=" + ev[p + 3] : ""); break;
                case 0x0F:
                    if (plen >= 4 && ev[p] != 0) n = "CommandStatus status=0x" + ev[p].ToString("X2") + " opcode=0x" + (ev[p + 2] | (ev[p + 3] << 8)).ToString("X4");
                    break;
                case 0x0E:
                    if (plen >= 4)
                    {
                        int op = ev[p + 1] | (ev[p + 2] << 8);
                        if (op >> 10 == 1 && op != 0x0419) n = "CommandComplete opcode=0x" + op.ToString("X4") + " status=0x" + ev[p + 3].ToString("X2");
                    }
                    break;
            }
            if (n != null) ss.Log("[hci +" + Elapsed + "s] EVT " + n);
        }
    }

    static void TraceHciCommand(Session ss, byte[] cmd)
    {
        if (cmd.Length < 3) return;
        int opcode = cmd[0] | (cmd[1] << 8);
        int plen = cmd.Length - 3;
        if (opcode == 0x200C && plen > 0)
            ss.Log("[hci +" + Elapsed + "s] CMD LE_Set_Scan_Enable enable=" + cmd[3]);
        else if (opcode == 0x2042 && plen > 0)
            ss.Log("[hci +" + Elapsed + "s] CMD LE_Set_Extended_Scan_Enable enable=" + cmd[3]);
        else if (opcode == 0x0405)
            ss.Log("[hci +" + Elapsed + "s] CMD Create_Connection (Classic page)" + (plen >= 6 ? " to " + string.Format("{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}", cmd[8], cmd[7], cmd[6], cmd[5], cmd[4], cmd[3]) : ""));
        else if (opcode == 0x0409)
            ss.Log("[hci +" + Elapsed + "s] CMD Accept_Connection_Request");
        else if (opcode == 0x0406 && plen >= 3)
            ss.Log("[hci +" + Elapsed + "s] CMD Disconnect reason=0x" + cmd[5].ToString("X2"));
        else if (opcode == 0x0411) ss.Log("[hci +" + Elapsed + "s] CMD Authentication_Requested");
        else if (opcode == 0x0413) ss.Log("[hci +" + Elapsed + "s] CMD Set_Connection_Encryption");
        else if (opcode == 0x040B) ss.Log("[hci +" + Elapsed + "s] CMD Link_Key_Request_Reply");
        else if (opcode == 0x040C) ss.Log("[hci +" + Elapsed + "s] CMD Link_Key_Request_Negative_Reply");
        else if (opcode == 0x042B) ss.Log("[hci +" + Elapsed + "s] CMD IO_Capability_Request_Reply");
        else if (opcode == 0x042C) ss.Log("[hci +" + Elapsed + "s] CMD User_Confirmation_Request_Reply");
        else if (opcode == 0x080B && plen >= 2) ss.Log("[hci +" + Elapsed + "s] CMD Role_Discovery/Switch");
    }

    // Builds a wire-valid USBIP_RET_SUBMIT rejection for an isochronous URB we cannot serve,
    // preserving exact 48 + num_iso * 16 TCP framing (actual_length = 0, number_of_packets =
    // num_iso, error_count = num_iso, and num_iso 16-byte descriptors keeping offset + length).
    internal static byte[] BuildIsoRejectRetSubmit(uint seqnum, int numIso, byte[] reqIsoDesc, int status)
    {
        byte[] buf = new byte[48 + numIso * 16];
        PutBE32(buf, 0, USBIP_RET_SUBMIT);
        PutBE32(buf, 4, seqnum);
        PutBE32(buf, 20, (uint)status);
        PutBE32(buf, 32, (uint)numIso); // number_of_packets
        PutBE32(buf, 36, (uint)numIso); // error_count
        for (int i = 0; i < numIso; i++)
        {
            int b = 48 + i * 16;
            if (i * 16 + 8 <= reqIsoDesc.Length) Buffer.BlockCopy(reqIsoDesc, i * 16, buf, b, 8);
            PutBE32(buf, b + 12, (uint)status);
        }
        return buf;
    }

    // Encodes the standard 312-byte USB/IP device record (+ 4 bytes per interface if requested).
    internal static void EncodeUsbIpDevice(MemoryStream o, UsbDeviceMetadata meta, bool includeInterfaces)
    {
        byte[] path = new byte[256];
        byte[] p = Encoding.ASCII.GetBytes("/sys/devices/pci0000:00/usb1/1-1");
        Buffer.BlockCopy(p, 0, path, 0, p.Length);
        o.Write(path, 0, path.Length);
        byte[] busid = new byte[32];
        byte[] b = Encoding.ASCII.GetBytes(BusId);
        Buffer.BlockCopy(b, 0, busid, 0, b.Length);
        o.Write(busid, 0, busid.Length);
        WriteBE32(o, 1); // busnum
        WriteBE32(o, 1); // devnum
        WriteBE32(o, meta.UsbSpeed); // USB_SPEED_FULL (2) / HIGH (3)
        WriteBE16(o, meta.VendorId);
        WriteBE16(o, meta.ProductId);
        WriteBE16(o, meta.BcdDevice);
        o.WriteByte(meta.DeviceClass);
        o.WriteByte(meta.DeviceSubClass);
        o.WriteByte(meta.DeviceProtocol);
        o.WriteByte(meta.ConfigurationValue);
        o.WriteByte(meta.NumConfigurations);
        o.WriteByte((byte)meta.Interfaces.Count);
        if (includeInterfaces)
        {
            foreach (UsbInterfaceSummary i in meta.Interfaces)
            {
                o.WriteByte(i.Class);
                o.WriteByte(i.SubClass);
                o.WriteByte(i.Protocol);
                o.WriteByte(0); // padding
            }
        }
    }

    // header_cmd_submit.number_of_packets (signed INT32). Non-isochronous transfers send -1
    // (0xFFFFFFFF), which means 0 ISO descriptors.
    static int ParseCmdSubmitIsoCount(int raw)
    {
        return (raw > 0 && raw <= 1024) ? raw : 0;
    }

    internal static ushort BE16(byte[] b, int o) { return (ushort)((b[o] << 8) | b[o + 1]); }
    internal static uint BE32(byte[] b, int o) { return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3]; }
    internal static void PutBE32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }
    static void WriteBE16(MemoryStream s, ushort v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
    static void WriteBE32(MemoryStream s, uint v)
    {
        s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v);
    }

    static bool ReadExactSimple(Socket s, byte[] buf, int len)
    {
        int off = 0;
        try
        {
            while (off < len)
            {
                int n = s.Receive(buf, off, len - off, SocketFlags.None);
                if (n <= 0) return false;
                off += n;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool SendAllSimple(Socket s, byte[] buf)
    {
        try
        {
            int off = 0;
            while (off < buf.Length)
            {
                int n = s.Send(buf, off, buf.Length - off, SocketFlags.None);
                if (n <= 0) return false;
                off += n;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void CloseQuietly(Socket s)
    {
        try { s.Shutdown(SocketShutdown.Both); } catch { }
        try { s.Close(); } catch { }
    }

    internal static bool Call(Func<bool> f) { return Call(f, true); }

    internal static bool Call(Func<bool> f, bool whenNull)
    {
        if (f == null) return whenNull;
        try { return f(); } catch { return !whenNull; }
    }

    internal static void SafeLog(IHciSink sink, string line)
    {
        try { if (sink != null) sink.Log(line); } catch { }
    }

    internal static Thread StartThread(string name, ThreadStart body)
    {
        Thread t = new Thread(body);
        t.IsBackground = true;
        t.Name = name;
        t.Start();
        return t;
    }

    // Runs a worker body; an unexpected exception ends the session (so the supervisor reconnects)
    // instead of silently leaving Windows waiting on URBs that will never complete.
    internal static void Guard(Session ss, string what, ThreadStart body)
    {
        try { body(); }
        catch (Exception ex)
        {
            ss.Log("[usbip] " + what + " crashed: " + ex);
            ss.Kill();
        }
    }

    static void JoinQuietly(Session ss, Thread t, int ms)
    {
        if (t == null) return;
        if (!t.Join(ms)) ss.Log("[usbip] worker '" + t.Name + "' did not stop within " + ms + " ms");
    }

    // ==========================================================================================
    // Isochronous (SCO) forwarding  -- NOT in the Rust original
    // ==========================================================================================
    //
    // Bluetooth USB controllers carry SCO/eSCO voice (HFP call audio) on interface 1, whose
    // alternate settings 1..N give the isochronous IN/OUT endpoints increasing bandwidth; alt 0
    // has none. bthusb.sys selects an alternate setting when a SCO link comes up and then streams
    // isochronous URBs continuously.
    //
    // Design:
    //   * SET_INTERFACE(iface=1, alt=N) arrives on EP0. IsoManager.SetAlternate quiesces every iso
    //     pipe of that interface (abort, wait for in-flight transfers, UNREGISTER their buffers,
    //     which belong to the old setting), then WinUsb_SetCurrentAlternateSetting on the
    //     associated interface handle, then resumes. alt 0 is always acknowledged.
    //   * Each isochronous endpoint (e.g. 0x83 IN, 0x03 OUT; parsed from the configuration
    //     descriptor, never hard-coded) has its own IsoPipe worker thread that owns a registered
    //     buffer of Slots slots and keeps up to Slots URBs in flight with WinUsb_ReadIsochPipeAsap /
    //     WinUsb_WriteIsochPipeAsap (ContinueStream once a stream is running, retried without it
    //     if the stream broke), completing URBs strictly in submission order. It never takes the
    //     mitm lock and never touches the bulk/interrupt pipes, so a failing SCO stream cannot
    //     stall ACL or events.
    //   * Any isoch failure (no bandwidth in the current alt, registration failure, transfer
    //     error) fails only that URB, every packet -EXDEV, after a short delay that mimics the URB's
    //     duration (so bthusb's resubmission cannot spin), logging once per pipe per alt setting.
    //   * RET_SUBMIT for isoch IN: data packed back to back, descriptors keep the CMD_SUBMIT
    //     offset/length with actual_length/status filled in, and every packet that carries data
    //     (or failed) is reported in the FIRST descriptors, in order: usbip-win2 copies the packed
    //     data from the buffer start to each descriptor's offset, so a data packet reported in a
    //     later descriptor would leave a stale copy at the start that bthusb reads as an extra SCO
    //     packet (call audio plays every frame twice). SCO over USB is a byte stream re-assembled
    //     by HCI SCO header, so moving a USB packet's bytes into an earlier slot is lossless.
    //   * The header's actual_length always equals the sum of descriptor actual_lengths (usbip-win2
    //     and Linux vhci reject the session otherwise), number_of_packets equals the request's,
    //     error_count = packets with nonzero status, and all packets failing fails the URB.

    internal sealed class IsoUrb
    {
        public uint Seqnum;
        public bool IsIn;
        public int N;
        public int[] Off;
        public int[] Len;
        public byte[] OutData;
        public int TransferLen;
        public uint StartFrame;
        // runtime state (Unlinked / Completed guarded by the owning IsoPipe's gate)
        public bool Unlinked;
        public bool Completed;
        public int Slot = -1;
        public int SubmittedPackets;
        public long DueMs;
        public int DeferredStatus;
    }

    struct IsoEvent
    {
        public byte[] Data;  // null = failed packet
        public int Status;
    }

    internal sealed class IsoManager
    {
        readonly Session ss;
        readonly WinUsbHost usb;
        readonly object gate = new object();
        readonly object altLock = new object();
        readonly Dictionary<byte, IsoPipe> pipes = new Dictionary<byte, IsoPipe>();
        readonly Dictionary<byte, int> generation = new Dictionary<byte, int>();
        readonly HashSet<byte> changing = new HashSet<byte>();
        volatile bool closed;
        long lastOutSubmitMs = -100000;

        public IsoManager(Session session)
        {
            ss = session;
            usb = session.Usb;
        }

        public Session Session { get { return ss; } }
        public WinUsbHost Usb { get { return usb; } }

        public int Generation(byte iface)
        {
            lock (gate)
            {
                int g;
                return generation.TryGetValue(iface, out g) ? g : 0;
            }
        }

        public void NoteOutSubmit() { Interlocked.Exchange(ref lastOutSubmitMs, NowMs); }

        // TODO(AirPods SCO quirk): while a SCO link is up and Windows sends nothing on the isoch
        // OUT pipe (only recording), the AirPods drop the call audio. Hook point: when IN URBs keep
        // completing on an interface whose current alt has bandwidth and no OUT URB was submitted
        // for ~20 ms, inject silent SCO packets OUT on the OUT pipe (HCI SCO header for the active
        // SCO handle + CVSD/mSBC silence payload). Needs the SCO handle and air codec from the HCI
        // event stream (Synchronous_Connection_Complete 0x2C), so it is deliberately not
        // implemented here; idleOutMs below is the measurement it would use.
        public void OnInCompleted(byte iface)
        {
            long idleOutMs = NowMs - Interlocked.Read(ref lastOutSubmitMs);
            if (idleOutMs < 0) { /* placeholder: silence injector goes here */ }
        }

        // CMD_SUBMIT on an isochronous endpoint. Never blocks on USB.
        public void Submit(uint seqnum, byte ep, bool isIn, int transferLen, int numIsoRaw, byte[] outData, byte[] isoDesc)
        {
            int n = numIsoRaw > 0 ? numIsoRaw : 0;
            IsoUrb u = new IsoUrb();
            u.Seqnum = seqnum; u.IsIn = isIn; u.N = n; u.TransferLen = transferLen; u.OutData = outData;
            u.Off = new int[n]; u.Len = new int[n];
            bool valid = n > 0;
            for (int i = 0; i < n; i++)
            {
                long off = (int)BE32(isoDesc, i * 16);
                long len = (int)BE32(isoDesc, i * 16 + 4);
                u.Off[i] = (int)off; u.Len[i] = (int)len;
                if (off < 0 || len < 0 || off + len > transferLen) valid = false;
            }
            if (!valid)
            {
                ss.Log(string.Format("[usbip] SCO: isoch URB seq={0} ep=0x{1:X2} packets={2} len={3} malformed -> -EINVAL", seqnum, ep, numIsoRaw, transferLen));
                SendIsoFailure(u, -EINVAL);
                return;
            }
            IsoPipe p = GetOrCreate(ep, isIn);
            if (p == null) { SendIsoFailure(u, -ENODEV); return; }
            if (!p.Enqueue(u)) SendIsoFailure(u, -EXDEV);
        }

        IsoPipe GetOrCreate(byte ep, bool isIn)
        {
            lock (gate)
            {
                if (closed) return null;
                IsoPipe p;
                if (pipes.TryGetValue(ep, out p)) return p;
                int iface = usb.Meta.InterfaceOfEndpoint(ep);
                if (iface < 0) return null;
                p = new IsoPipe(this, ep, (byte)iface, isIn, changing.Contains((byte)iface));
                pipes[ep] = p;
                p.Start();
                return p;
            }
        }

        public bool Unlink(uint seqnum)
        {
            List<IsoPipe> ws;
            lock (gate) { ws = new List<IsoPipe>(pipes.Values); }
            foreach (IsoPipe p in ws)
                if (p.Unlink(seqnum)) return true;
            return false;
        }

        // SET_INTERFACE(iface, alt) for a secondary interface. Returns the USB/IP status.
        public int SetAlternate(byte iface, byte alt)
        {
            lock (altLock)
            {
                if (closed) return alt == 0 ? 0 : -ENODEV;
                List<IsoPipe> ws;
                lock (gate)
                {
                    changing.Add(iface);
                    ws = pipes.Values.Where(x => x.Iface == iface).ToList();
                }
                foreach (IsoPipe w in ws) w.RequestQuiesce();
                Stopwatch sw = Stopwatch.StartNew();
                bool all = ws.Count == 0;
                while (!all && !closed && sw.ElapsedMilliseconds < 2000)
                {
                    all = true;
                    foreach (IsoPipe w in ws)
                    {
                        if (w.IsQuiesced) continue;
                        usb.AbortPipe(w.Ep);
                        if (!w.WaitQuiesced(50)) all = false;
                    }
                }
                if (!all && !closed)
                    ss.Log(string.Format("[usbip] SCO: iso pipes of iface {0} did not quiesce within 2 s; changing alt anyway", iface));

                string err = null;
                bool ok = !closed && usb.SetInterfaceAlternateSetting(iface, alt, out err);
                lock (gate)
                {
                    int g;
                    generation.TryGetValue(iface, out g);
                    generation[iface] = g + 1;
                    changing.Remove(iface);
                    ws = pipes.Values.Where(x => x.Iface == iface).ToList();
                }
                foreach (IsoPipe w in ws) w.Resume();

                if (ok)
                {
                    ss.Log(string.Format("[usbip] SCO: interface {0} -> alternate setting {1}", iface, alt));
                    return 0;
                }
                ss.Log(string.Format("[usbip] SCO: SET_INTERFACE(iface={0}, alt={1}) failed: {2}", iface, alt, err ?? "session closing"));
                // alt 0 (no bandwidth) is always acknowledged: STALLing it can make bthusb fail to
                // start the adapter. A non-zero alt we cannot select is STALLed so bthusb does not
                // stream into a setting that does not exist (the Rust behaviour for every alt != 0).
                return alt == 0 ? 0 : -EPIPE;
            }
        }

        public void BeginShutdown()
        {
            closed = true;
            List<IsoPipe> ws;
            lock (gate) { ws = new List<IsoPipe>(pipes.Values); }
            foreach (IsoPipe w in ws) w.Stop();
            foreach (IsoPipe w in ws) usb.AbortPipe(w.Ep);
        }

        public void FinishShutdown()
        {
            lock (altLock)
            {
                List<IsoPipe> ws;
                lock (gate) { ws = new List<IsoPipe>(pipes.Values); }
                HashSet<byte> stuck = new HashSet<byte>();
                foreach (IsoPipe w in ws)
                {
                    if (w.Join(3000)) continue;
                    usb.AbortPipe(w.Ep);
                    if (!w.Join(2000))
                    {
                        stuck.Add(w.Iface);
                        ss.Log(string.Format("[usbip] SCO: iso worker 0x{0:X2} did not stop; leaving its buffer registered", w.Ep));
                    }
                }
                // Give the SCO bandwidth back (alt 0), as Linux btusb does on close.
                foreach (byte iface in usb.AssociatedInterfaceNumbers)
                {
                    if (!usb.Meta.InterfaceHasIsoch(iface) || stuck.Contains(iface)) continue;
                    string err;
                    if (!usb.SetInterfaceAlternateSetting(iface, 0, out err))
                        ss.Log("[usbip] SCO: reset to alt 0 failed: " + err);
                }
            }
        }

        // Fails a URB immediately with every packet's status = status.
        public void SendIsoFailure(IsoUrb u, int status)
        {
            int[] actual = new int[u.N];
            int[] st = new int[u.N];
            for (int i = 0; i < u.N; i++) st[i] = status;
            SendIsoRet(u, status, actual, st, null, 0);
        }

        public void SendIsoRet(IsoUrb u, int urbStatus, int[] actual, int[] status, byte[] data, int dataLen)
        {
            int n = u.N;
            int sum = 0, errors = 0;
            for (int i = 0; i < n; i++)
            {
                sum += actual[i];
                if (status[i] != 0) errors++;
            }
            if (!u.IsIn || data == null) dataLen = 0;
            byte[] buf = new byte[48 + dataLen + n * 16];
            PutBE32(buf, 0, USBIP_RET_SUBMIT);
            PutBE32(buf, 4, u.Seqnum);
            PutBE32(buf, 20, (uint)urbStatus);
            PutBE32(buf, 24, (uint)sum);
            PutBE32(buf, 28, u.StartFrame);
            PutBE32(buf, 32, (uint)n);
            PutBE32(buf, 36, (uint)errors);
            if (dataLen > 0) Buffer.BlockCopy(data, 0, buf, 48, dataLen);
            int b = 48 + dataLen;
            for (int i = 0; i < n; i++)
            {
                PutBE32(buf, b, (uint)u.Off[i]);
                PutBE32(buf, b + 4, (uint)u.Len[i]);
                PutBE32(buf, b + 8, (uint)actual[i]);
                PutBE32(buf, b + 12, (uint)status[i]);
                b += 16;
            }
            ss.Send(buf, buf.Length);
        }
    }

    internal sealed class IsoPipe
    {
        const int Slots = 6;                // URBs in flight per pipe
        const int MaxPacketsPerSlot = 128;  // per URB (multiple of 8 for high speed)
        const int MaxCarryPackets = 32;     // IN packets kept for the next URB (high-speed rounding)
        const int DescSize = 12;            // USBD_ISO_PACKET_DESCRIPTOR: Offset, Length, Status

        readonly IsoManager mgr;
        readonly Session ss;
        readonly WinUsbHost usb;
        public readonly byte Ep;
        public readonly byte Iface;
        readonly bool isIn;

        readonly object gate = new object();
        readonly LinkedList<IsoUrb> queued = new LinkedList<IsoUrb>();
        readonly List<IsoUrb> inflight = new List<IsoUrb>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        bool stop, quiesceReq, quiesceAck, dead;
        Thread thread;

        // Registration & transfer resources: owned by the worker thread only.
        int regGen = -1;
        long lastRegAttemptMs = -100000;
        int loggedGen = -2;
        IntPtr regBuf = IntPtr.Zero;
        IntPtr regHandle = IntPtr.Zero;
        int slotBytes, mbpi, ppf = 1;
        bool available;
        readonly PipeIo[] slotIo = new PipeIo[Slots];
        readonly IntPtr[] slotDesc = new IntPtr[Slots];
        readonly bool[] slotBusy = new bool[Slots];
        int realInFlight;
        bool restartStream = true;
        readonly List<byte[]> carry = new List<byte[]>();
        int failLogs, carryDropLogs;

        public IsoPipe(IsoManager m, byte ep, byte iface, bool isInPipe, bool startQuiesced)
        {
            mgr = m; ss = m.Session; usb = m.Usb; Ep = ep; Iface = iface; isIn = isInPipe;
            quiesceReq = startQuiesced;
        }

        public void Start()
        {
            thread = StartThread(string.Format("usbip-iso-0x{0:x2}", Ep), Run);
        }

        public bool Join(int ms) { return thread == null || thread.Join(ms); }

        public bool Enqueue(IsoUrb u)
        {
            lock (gate)
            {
                if (dead || stop) return false;
                queued.AddLast(u);
            }
            wake.Set();
            return true;
        }

        // Returns true if the URB was still pending (no RET_SUBMIT will be sent for it).
        public bool Unlink(uint seqnum)
        {
            lock (gate)
            {
                for (LinkedListNode<IsoUrb> n = queued.First; n != null; n = n.Next)
                {
                    if (n.Value.Seqnum == seqnum) { queued.Remove(n); return true; }
                }
                foreach (IsoUrb u in inflight)
                {
                    if (u.Seqnum == seqnum && !u.Completed && !u.Unlinked)
                    {
                        u.Unlinked = true;
                        return true;
                    }
                }
            }
            return false;
        }

        public void Stop()
        {
            lock (gate) { stop = true; Monitor.PulseAll(gate); }
            wake.Set();
        }

        public void RequestQuiesce()
        {
            lock (gate) { quiesceReq = true; quiesceAck = false; Monitor.PulseAll(gate); }
            wake.Set();
        }

        public bool IsQuiesced { get { lock (gate) { return quiesceAck || dead; } } }

        public bool WaitQuiesced(int ms)
        {
            lock (gate)
            {
                if (!quiesceAck && !dead) Monitor.Wait(gate, ms);
                return quiesceAck || dead;
            }
        }

        public void Resume()
        {
            lock (gate) { quiesceReq = false; quiesceAck = false; Monitor.PulseAll(gate); }
            wake.Set();
        }

        void Run()
        {
            try
            {
                while (true)
                {
                    IsoUrb submit = null, head = null;
                    bool exit = false, release = false, hold = false;
                    lock (gate)
                    {
                        if (stop || quiesceReq)
                        {
                            hold = true;
                            if (inflight.Count == 0)
                            {
                                if (stop) exit = true;
                                else if (!quiesceAck) release = true;
                            }
                        }
                        if (!hold && queued.Count > 0 && inflight.Count < Slots)
                        {
                            submit = queued.First.Value;
                            queued.RemoveFirst();
                            inflight.Add(submit);
                        }
                        if (inflight.Count > 0) head = inflight[0];
                    }
                    if (exit) break;
                    if (release)
                    {
                        // The buffer belongs to the old alternate setting: unregister before it changes.
                        ReleaseRegistration();
                        lock (gate)
                        {
                            if (quiesceReq) quiesceAck = true;
                            Monitor.PulseAll(gate);
                        }
                        continue;
                    }
                    if (submit != null) { SubmitUrb(submit); continue; }
                    if (head == null) { wake.WaitOne(100); continue; }

                    if (head.Slot >= 0)
                    {
                        int r = WaitHandle.WaitAny(new WaitHandle[] { slotIo[head.Slot].WaitHandle, wake }, 100);
                        if (r == 0) CompleteReal(head);
                    }
                    else
                    {
                        long rem = head.DueMs - NowMs;
                        bool hurry;
                        lock (gate) { hurry = stop || quiesceReq; }
                        if (rem <= 0 || hurry) CompleteDeferred(head);
                        else wake.WaitOne((int)Math.Min(rem, 100));
                    }
                }
            }
            catch (Exception ex)
            {
                ss.Log(string.Format("[usbip] SCO: iso worker 0x{0:X2} crashed: {1}", Ep, ex));
                List<IsoUrb> orphans = new List<IsoUrb>();
                lock (gate)
                {
                    dead = true;
                    orphans.AddRange(queued);
                    queued.Clear();
                    foreach (IsoUrb u in inflight)
                    {
                        if (u.Slot < 0 && !u.Unlinked && !u.Completed) { u.Completed = true; orphans.Add(u); }
                    }
                    Monitor.PulseAll(gate);
                }
                foreach (IsoUrb u in orphans) mgr.SendIsoFailure(u, -EXDEV);
                // Real in-flight transfers may still reference our buffers: never free them then.
                if (realInFlight > 0) return;
            }
            ReleaseRegistration();
            for (int i = 0; i < Slots; i++)
            {
                if (slotIo[i] != null) { slotIo[i].Dispose(); slotIo[i] = null; }
                if (slotDesc[i] != IntPtr.Zero) { Marshal.FreeHGlobal(slotDesc[i]); slotDesc[i] = IntPtr.Zero; }
            }
        }

        void ReleaseRegistration()
        {
            if (realInFlight > 0) return; // never free memory the controller may still write
            if (regHandle != IntPtr.Zero) { usb.UnregisterIsochBuffer(regHandle); regHandle = IntPtr.Zero; }
            if (regBuf != IntPtr.Zero) { Marshal.FreeHGlobal(regBuf); regBuf = IntPtr.Zero; }
            available = false;
            regGen = -1;
            carry.Clear();
        }

        void EnsureRegistration()
        {
            int g = mgr.Generation(Iface);
            if (g == regGen && (available || NowMs - lastRegAttemptMs < 500)) return;
            if (realInFlight > 0) return;
            ReleaseRegistration();
            regGen = g;
            lastRegAttemptMs = NowMs;
            restartStream = true;

            byte alt = usb.CurrentAlternateSetting(Iface);
            string err;
            IsochPipeInfo info = usb.QueryIsochPipe(Iface, alt, Ep, out err);
            if (info == null)
            {
                LogOncePerGen(g, string.Format("[usbip] SCO: iso pipe 0x{0:X2} unavailable in iface {1} alt {2} ({3}); failing its URBs quietly", Ep, Iface, alt, err));
                return;
            }
            mbpi = info.MaximumBytesPerInterval;
            if (usb.Meta.UsbSpeed >= 3)
            {
                int interval = Math.Max(1, Math.Min(8, info.Interval));
                ppf = Math.Max(1, 8 / interval);
            }
            else ppf = 1;
            slotBytes = MaxPacketsPerSlot * mbpi;
            int total = Slots * slotBytes;
            regBuf = Marshal.AllocHGlobal(total);
            for (int i = 0; i + 4 <= total; i += 4) Marshal.WriteInt32(regBuf, i, 0);
            IntPtr h;
            int e;
            if (!usb.RegisterIsochBuffer(Iface, Ep, regBuf, total, out h, out e))
            {
                Marshal.FreeHGlobal(regBuf);
                regBuf = IntPtr.Zero;
                LogOncePerGen(g, string.Format("[usbip] SCO: WinUsb_RegisterIsochBuffer(0x{0:X2}, alt {1}) failed: {2}; failing its URBs quietly", Ep, alt, WinUsbHost.Win32Msg(e)));
                return;
            }
            regHandle = h;
            for (int i = 0; i < Slots; i++)
            {
                if (slotIo[i] == null) slotIo[i] = new PipeIo(0);
                if (slotDesc[i] == IntPtr.Zero) slotDesc[i] = Marshal.AllocHGlobal(MaxPacketsPerSlot * DescSize);
            }
            available = true;
            ss.Log(string.Format("[usbip] SCO: iso pipe 0x{0:X2} ready (iface {1} alt {2}, {3} bytes/interval, {4} packet(s)/frame)", Ep, Iface, alt, mbpi, ppf));
        }

        void LogOncePerGen(int g, string line)
        {
            if (loggedGen == g) return;
            loggedGen = g;
            ss.Log(line);
        }

        void LogFailure(string line)
        {
            failLogs++;
            if (failLogs <= 10 || failLogs % 1000 == 0) ss.Log(line + " (#" + failLogs + ")");
        }

        // Complete later (after roughly the URB's duration) with every packet = status.
        void Defer(IsoUrb u, int status)
        {
            u.Slot = -1;
            u.DeferredStatus = status;
            int frames = ppf > 1 ? (u.N + ppf - 1) / ppf : u.N;
            u.DueMs = NowMs + Math.Max(2, Math.Min(50, frames));
        }

        void SubmitUrb(IsoUrb u)
        {
            bool unlinked;
            lock (gate) { unlinked = u.Unlinked; }
            if (unlinked)
            {
                lock (gate) { inflight.Remove(u); }
                return;
            }
            EnsureRegistration();
            if (!available) { Defer(u, -EXDEV); return; }

            int slot = -1;
            for (int i = 0; i < Slots; i++) if (!slotBusy[i]) { slot = i; break; }
            if (slot < 0) { Defer(u, -EXDEV); return; } // cannot happen: inflight <= Slots

            uint frame;
            if (usb.GetCurrentFrameNumber(Iface, out frame)) u.StartFrame = frame;
            bool cont = realInFlight > 0 && !restartStream;
            int err = 0;
            bool started;
            int baseOff = slot * slotBytes;

            if (isIn)
            {
                // WinUSB packetizes reads by MaximumBytesPerInterval; on high speed the packet count
                // must be a multiple of the packets per frame, so round up (surplus data is carried
                // into the next URB).
                int nw = ((u.N + ppf - 1) / ppf) * ppf;
                if (nw > MaxPacketsPerSlot || nw > (usb.Meta.UsbSpeed >= 3 ? 1024 : 255))
                {
                    LogFailure(string.Format("[usbip] SCO: iso IN URB seq={0} has {1} packets (max {2}) -> -EINVAL", u.Seqnum, u.N, MaxPacketsPerSlot));
                    Defer(u, -EINVAL);
                    return;
                }
                IntPtr d = slotDesc[slot];
                for (int i = 0; i < nw * DescSize; i += 4) Marshal.WriteInt32(d, i, 0);
                started = usb.StartReadIsochAsap(regHandle, baseOff, nw * mbpi, cont, nw, d, slotIo[slot], out err);
                if (!started && cont)
                    started = usb.StartReadIsochAsap(regHandle, baseOff, nw * mbpi, false, nw, d, slotIo[slot], out err);
                u.SubmittedPackets = nw;
            }
            else
            {
                // SCO over USB is a byte stream: concatenate the packets' bytes in order; WinUSB
                // packetizes them by MaximumBytesPerInterval (bthusb normally sends full packets,
                // so the on-wire packets are identical).
                int total = 0;
                for (int i = 0; i < u.N; i++) total += u.Len[i];
                int packets = (total + mbpi - 1) / mbpi;
                if (total > slotBytes || packets > MaxPacketsPerSlot)
                {
                    LogFailure(string.Format("[usbip] SCO: iso OUT URB seq={0} too large ({1} bytes) -> -EINVAL", u.Seqnum, total));
                    Defer(u, -EINVAL);
                    return;
                }
                if (total == 0) { Defer(u, 0); return; }
                int w = baseOff;
                for (int i = 0; i < u.N; i++)
                {
                    if (u.Len[i] == 0) continue;
                    Marshal.Copy(u.OutData, u.Off[i], new IntPtr(regBuf.ToInt64() + w), u.Len[i]);
                    w += u.Len[i];
                }
                started = usb.StartWriteIsochAsap(regHandle, baseOff, total, cont, slotIo[slot], out err);
                if (!started && cont)
                    started = usb.StartWriteIsochAsap(regHandle, baseOff, total, false, slotIo[slot], out err);
                u.SubmittedPackets = packets;
                mgr.NoteOutSubmit();
            }

            if (!started)
            {
                restartStream = true;
                LogFailure(string.Format("[usbip] SCO: starting iso {0} 0x{1:X2} failed: {2}", isIn ? "read" : "write", Ep, WinUsbHost.Win32Msg(err)));
                Defer(u, -EXDEV);
                return;
            }
            u.Slot = slot;
            slotBusy[slot] = true;
            realInFlight++;
            restartStream = false;
        }

        void CompleteReal(IsoUrb u)
        {
            int slot = u.Slot;
            int err;
            bool ok = usb.WaitIsochIo(Iface, slotIo[slot], out err);
            slotBusy[slot] = false;
            realInFlight--;
            if (!ok)
            {
                restartStream = true;
                if (err != 995)
                    LogFailure(string.Format("[usbip] SCO: iso {0} 0x{1:X2} seq={2} failed: {3}", isIn ? "read" : "write", Ep, u.Seqnum, WinUsbHost.Win32Msg(err)));
            }

            bool unlinked;
            lock (gate) { unlinked = u.Unlinked; }

            int[] actual = new int[u.N];
            int[] status = new int[u.N];
            byte[] data = null;
            int dataLen = 0;
            if (!unlinked)
            {
                if (isIn)
                {
                    BuildInResult(u, ok, slot, actual, status, out data, out dataLen);
                    mgr.OnInCompleted(Iface);
                }
                else
                {
                    for (int i = 0; i < u.N; i++)
                    {
                        if (ok) actual[i] = u.Len[i];
                        else status[i] = -EXDEV;
                    }
                }
            }
            Finish(u, actual, status, data, dataLen);
        }

        void CompleteDeferred(IsoUrb u)
        {
            int[] actual = new int[u.N];
            int[] status = new int[u.N];
            for (int i = 0; i < u.N; i++) status[i] = u.DeferredStatus;
            Finish(u, actual, status, null, 0);
        }

        void Finish(IsoUrb u, int[] actual, int[] status, byte[] data, int dataLen)
        {
            int errors = 0;
            for (int i = 0; i < u.N; i++) if (status[i] != 0) errors++;
            int urbStatus = 0;
            if (u.N > 0 && errors == u.N) urbStatus = status[0] != 0 ? status[0] : -EXDEV;
            lock (gate)
            {
                inflight.Remove(u);
                if (u.Unlinked) return; // RET_UNLINK(-ECONNRESET) already answered it
                u.Completed = true;
                // Sent while holding the gate so a racing CMD_UNLINK answers 0 only after this.
                mgr.SendIsoRet(u, urbStatus, actual, status, data, dataLen);
            }
        }

        void BuildInResult(IsoUrb u, bool ok, int slot, int[] actual, int[] status, out byte[] data, out int dataLen)
        {
            List<IsoEvent> evs = new List<IsoEvent>();
            foreach (byte[] c in carry) { IsoEvent ce; ce.Data = c; ce.Status = 0; evs.Add(ce); }
            carry.Clear();

            if (ok)
            {
                IntPtr d = slotDesc[slot];
                long region = (long)u.SubmittedPackets * mbpi;
                long baseAddr = regBuf.ToInt64() + (long)slot * slotBytes;
                for (int j = 0; j < u.SubmittedPackets; j++)
                {
                    long off = (uint)Marshal.ReadInt32(d, j * DescSize);
                    long len = (uint)Marshal.ReadInt32(d, j * DescSize + 4);
                    uint st = (uint)Marshal.ReadInt32(d, j * DescSize + 8);
                    IsoEvent e;
                    if (IsUsbdSuccess(st))
                    {
                        if (len == 0) continue;
                        if (off + len > region || len > mbpi)
                        {
                            e.Data = null; e.Status = -EPROTO;
                        }
                        else
                        {
                            e.Data = new byte[len];
                            Marshal.Copy(new IntPtr(baseAddr + off), e.Data, 0, (int)len);
                            e.Status = 0;
                        }
                    }
                    else
                    {
                        e.Data = null; e.Status = MapUsbdStatus(st);
                    }
                    evs.Add(e);
                }
            }

            // More entries than this URB has packets: drop failed packets first (data is carried).
            for (int i = evs.Count - 1; i >= 0 && evs.Count > u.N; i--)
                if (evs[i].Data == null) evs.RemoveAt(i);

            MemoryStream packed = new MemoryStream();
            int k = 0;
            for (int i = 0; i < evs.Count; i++)
            {
                IsoEvent e = evs[i];
                if (e.Data != null) while (k < u.N && u.Len[k] == 0) k++;
                if (k >= u.N)
                {
                    if (e.Data != null) carry.Add(e.Data);
                    continue;
                }
                if (e.Data == null)
                {
                    status[k] = e.Status;
                    k++;
                    continue;
                }
                int take = Math.Min(e.Data.Length, u.Len[k]);
                packed.Write(e.Data, 0, take);
                actual[k] = take;
                k++;
                if (take < e.Data.Length)
                {
                    // Bytes beyond this slot's length continue in the next slot (byte stream).
                    IsoEvent rest;
                    rest.Data = new byte[e.Data.Length - take];
                    Buffer.BlockCopy(e.Data, take, rest.Data, 0, rest.Data.Length);
                    rest.Status = 0;
                    evs.Insert(i + 1, rest);
                }
            }
            if (!ok)
            {
                for (; k < u.N; k++) status[k] = -EXDEV;
            }
            if (carry.Count > MaxCarryPackets)
            {
                carryDropLogs++;
                if (carryDropLogs <= 5) ss.Log(string.Format("[usbip] SCO: iso IN 0x{0:X2} dropping {1} late packet(s)", Ep, carry.Count - MaxCarryPackets));
                carry.RemoveRange(0, carry.Count - MaxCarryPackets);
            }
            data = packed.ToArray();
            dataLen = data.Length;
        }

        static bool IsUsbdSuccess(uint st)
        {
            // USBD_STATUS_SUCCESS / pending-class values, or DATA_UNDERRUN (a short isoch packet is
            // not an error).
            return (st & 0xC0000000) != 0xC0000000 || st == 0xC0000009;
        }

        static int MapUsbdStatus(uint st)
        {
            switch (st)
            {
                case 0xC0000001: return -EILSEQ;    // CRC
                case 0xC0000002: return -EPROTO;    // BTSTUFF
                case 0xC0000004: return -EPIPE;     // STALL_PID
                case 0xC0000008: return -ECOMM;     // DATA_OVERRUN
                case 0xC0000012: return -EOVERFLOW; // BABBLE_DETECTED
                default: return -EXDEV;             // ISO_NOT_ACCESSED_*, ISO_TD_ERROR, late, ...
            }
        }
    }
}

// HCI LE Meta Event, Core Vol 4 Part E, sections 7.7.65.2 (LE Advertising Report) and 7.7.65.13
// (LE Extended Advertising Report). USB interrupt data starts with the event code (no H4 type).
// Only a whole Apple (company 0x004C) Proximity Pairing TLV (type 0x07, length >= 8, byte 2 == 1)
// is passed on: other Apple records may contain identifiers unrelated to the headset. The TLV
// (type, length, value) is what IHciSink.BleProximity receives as appleMfgData.
public static class BleProximityReports
{
    const int APPLE_COMPANY_ID = 0x004C;
    const byte CONTINUITY_TYPE_PROXIMITY_PAIRING = 0x07;

    public static void Visit(byte[] ev, Action<int, ulong, byte[]> emit)
    {
        if (ev == null || ev.Length < 4 || ev[0] != 0x3E) return;
        if (ev[1] + 2 != ev.Length) return;
        byte sub = ev[2];
        int count = ev[3];
        int p = 4; // start of the remaining reports
        for (int r = 0; r < count; r++)
        {
            int rem = ev.Length - p;
            int rssi, dataStart, dataLen;
            ulong addr;
            bool complete;
            if (sub == 0x02 && rem >= 10)
            {
                int end = 9 + ev[p + 8];
                if (end >= rem) return;
                addr = Addr(ev, p + 2);
                rssi = ev[p + end];
                dataStart = p + 9;
                dataLen = end - 9;
                p += end + 1;
                complete = true;
            }
            else if (sub == 0x0D && rem >= 24)
            {
                int end = 24 + ev[p + 23];
                if (end > rem) return;
                addr = Addr(ev, p + 3);
                rssi = ev[p + 13];
                dataStart = p + 24;
                dataLen = end - 24;
                complete = (ev[p] & 0x60) == 0;
                p += end;
            }
            else return;
            if (complete && rssi != 0x7F) VisitAdData(ev, dataStart, dataLen, (sbyte)(byte)rssi, addr, emit);
        }
    }

    // HCI carries the address little-endian: read as a little-endian 48-bit number it equals WinRT's BluetoothAddress.
    static ulong Addr(byte[] b, int o)
    {
        ulong a = 0;
        for (int i = 5; i >= 0; i--) a = a << 8 | b[o + i];
        return a;
    }

    static void VisitAdData(byte[] buf, int start, int len, int rssi, ulong addr, Action<int, ulong, byte[]> emit)
    {
        int q = start, lim = start + len;
        while (q < lim)
        {
            int l = buf[q];
            if (l == 0 || lim - (q + 1) < l) break;
            int ad = q + 1;
            q = ad + l;
            if (l < 3 || buf[ad] != 0xFF) continue;
            if ((buf[ad + 1] | (buf[ad + 2] << 8)) != APPLE_COMPANY_ID) continue;
            int b = ad + 3, bl = ad + l;
            while (bl - b >= 2)
            {
                int tag = buf[b], size = buf[b + 1];
                int tl = size + 2;
                if (tl > bl - b) break;
                if (tag == CONTINUITY_TYPE_PROXIMITY_PAIRING && size >= 8 && buf[b + 2] == 1)
                {
                    byte[] tlv = new byte[tl];
                    Buffer.BlockCopy(buf, b, tlv, 0, tl);
                    emit(rssi, addr, tlv);
                }
                b += tl;
            }
        }
    }
}
