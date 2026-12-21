// Ported from Gumko/airpods-native-win (MIT), crates/airpods-hci-service/src/winusb_host.rs
//
// WinUSB wrapper for a USB Bluetooth controller (Qualcomm, Intel, Realtek, MediaTek, ...) bound to the
// inbox Microsoft winusb.inf. P/Invokes winusb.dll, setupapi.dll and kernel32.dll directly.
//
// Additions over the Rust original:
//   * Bulk / interrupt pipe I/O uses explicit OVERLAPPED I/O (PipeIo) so a stuck transfer can be
//     cancelled with CancelIoEx after AbortAllPipes, instead of blocking a thread forever.
//   * The full configuration descriptor is parsed into UsbDeviceMetadata.Endpoints (every interface /
//     alternate setting), and the associated WinUSB interfaces (interface 1 = SCO isochronous on a
//     Bluetooth controller) are opened with WinUsb_GetAssociatedInterface so SET_INTERFACE(1, alt)
//     and isochronous transfers (WinUsb_RegisterIsochBuffer / Read/WriteIsochPipeAsap) can be
//     forwarded. The Rust STALLs these; that breaks call audio (HFP/SCO) on every headset.
//
// C# 5 only (built with the .NET Framework 4 csc that ships with Windows).
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

public enum UsbPipeErrorKind { Aborted, Disconnected, PipeStall }

// Classified WinUSB pipe I/O failure so the USB/IP bridge can distinguish clean shutdown aborts,
// recoverable endpoint halts (WinUsb_ResetPipe), and S0ix / physical USB resets.
public sealed class UsbPipeError
{
    public readonly UsbPipeErrorKind Kind;
    public readonly string Message;
    public readonly int Win32Error;

    public UsbPipeError(UsbPipeErrorKind kind, string message, int win32Error)
    {
        Kind = kind; Message = message; Win32Error = win32Error;
    }

    public static UsbPipeError Classify(int win32Error, string message)
    {
        switch (win32Error)
        {
            // ERROR_OPERATION_ABORTED (995)
            case 995:
                return new UsbPipeError(UsbPipeErrorKind.Aborted, message, win32Error);
            // ERROR_FILE_NOT_FOUND (2), ERROR_ACCESS_DENIED (5), ERROR_INVALID_HANDLE (6),
            // ERROR_BAD_COMMAND (22, seen on S0ix resume), ERROR_NO_SUCH_DEVICE (433),
            // ERROR_DEVICE_NOT_CONNECTED (1167), ERROR_DEVICE_REMOVED (1617)
            case 2: case 5: case 6: case 22: case 433: case 1167: case 1617:
                return new UsbPipeError(UsbPipeErrorKind.Disconnected, message, win32Error);
            default:
                return new UsbPipeError(UsbPipeErrorKind.PipeStall, message, win32Error);
        }
    }

    public override string ToString()
    {
        switch (Kind)
        {
            case UsbPipeErrorKind.Aborted: return "pipe operation aborted";
            case UsbPipeErrorKind.Disconnected: return "device disconnected: " + Message;
            default: return "pipe stall: " + Message;
        }
    }
}

public sealed class UsbInterfaceSummary
{
    public byte Class;
    public byte SubClass;
    public byte Protocol;
}

// One endpoint descriptor from the configuration descriptor, with the interface / alternate
// setting it belongs to.
public sealed class UsbEndpointInfo
{
    public byte InterfaceNumber;
    public byte AlternateSetting;
    public byte Address;          // bEndpointAddress (bit 7 = IN)
    public byte Attributes;       // bmAttributes (bits 1..0: 0 control, 1 isoch, 2 bulk, 3 interrupt)
    public ushort WMaxPacketSize; // raw, including the high-bandwidth multiplier bits 12..11
    public byte Interval;         // bInterval
    public bool IsIn { get { return (Address & 0x80) != 0; } }
    public bool IsIsoch { get { return (Attributes & 0x03) == 1; } }
    // Bytes per service interval as the descriptor states it (WinUsb_QueryPipeEx is preferred).
    public int BytesPerInterval
    {
        get { return (WMaxPacketSize & 0x7FF) * (1 + ((WMaxPacketSize >> 11) & 0x03)); }
    }
}

public sealed class UsbDeviceMetadata
{
    public ushort VendorId;
    public ushort ProductId;
    public ushort BcdDevice;
    public uint UsbSpeed;              // USB/IP speed: 2 = full, 3 = high
    public byte DeviceClass;
    public byte DeviceSubClass;
    public byte DeviceProtocol;
    public byte NumConfigurations;
    public byte ConfigurationValue;
    public List<UsbInterfaceSummary> Interfaces = new List<UsbInterfaceSummary>();
    public byte InterruptInEp;
    public byte BulkInEp;
    public byte BulkOutEp;
    public byte MainInterfaceNumber;   // the interface WinUsb_Initialize opened (normally 0)
    public List<UsbEndpointInfo> Endpoints = new List<UsbEndpointInfo>();
    public byte[] ConfigDescriptor = new byte[0];

    // Interface number owning endpoint address ep (any alternate setting), or -1.
    public int InterfaceOfEndpoint(byte ep)
    {
        foreach (UsbEndpointInfo e in Endpoints)
            if (e.Address == ep) return e.InterfaceNumber;
        return -1;
    }

    // True if ep is an isochronous endpoint in any alternate setting.
    public bool IsIsochEndpoint(byte ep)
    {
        foreach (UsbEndpointInfo e in Endpoints)
            if (e.Address == ep && e.IsIsoch) return true;
        return false;
    }

    public bool InterfaceHasIsoch(byte iface)
    {
        foreach (UsbEndpointInfo e in Endpoints)
            if (e.InterfaceNumber == iface && e.IsIsoch) return true;
        return false;
    }

    public UsbEndpointInfo FindEndpoint(byte iface, byte alt, byte ep)
    {
        foreach (UsbEndpointInfo e in Endpoints)
            if (e.InterfaceNumber == iface && e.AlternateSetting == alt && e.Address == ep) return e;
        return null;
    }
}

// Isochronous pipe parameters for the currently selected alternate setting.
public sealed class IsochPipeInfo
{
    public byte PipeId;
    public int MaximumBytesPerInterval;  // bytes per (micro)frame service interval
    public int Interval;                 // WINUSB_PIPE_INFORMATION_EX.Interval
}

// One OVERLAPPED + manual-reset event + unmanaged data buffer. Owned by exactly one thread; must
// only be disposed once no I/O using it is pending.
public sealed class PipeIo : IDisposable
{
    internal IntPtr Overlapped;
    internal IntPtr Buffer;
    internal int Capacity;
    internal readonly ManualResetEvent Event;

    public PipeIo(int capacity)
    {
        Event = new ManualResetEvent(false);
        Overlapped = Marshal.AllocHGlobal(OverlappedSize);
        Capacity = Math.Max(0, capacity);
        Buffer = Capacity > 0 ? Marshal.AllocHGlobal(Capacity) : IntPtr.Zero;
        Prepare();
    }

    internal static int OverlappedSize { get { return 2 * IntPtr.Size + 8 + IntPtr.Size; } }

    public WaitHandle WaitHandle { get { return Event; } }
    public IntPtr OverlappedPtr { get { return Overlapped; } }

    // Grow the data buffer; only call while no I/O is pending on this PipeIo.
    internal void Ensure(int n)
    {
        if (n <= Capacity) return;
        int cap = Math.Max(n, Math.Max(64, Capacity * 2));
        if (Buffer != IntPtr.Zero) Marshal.FreeHGlobal(Buffer);
        Buffer = Marshal.AllocHGlobal(cap);
        Capacity = cap;
    }

    // Zero the OVERLAPPED and point it at our (reset) event.
    public void Prepare()
    {
        Event.Reset();
        for (int i = 0; i < OverlappedSize; i += 4) Marshal.WriteInt32(Overlapped, i, 0);
        Marshal.WriteIntPtr(Overlapped, 2 * IntPtr.Size + 8, Event.SafeWaitHandle.DangerousGetHandle());
    }

    public void Dispose()
    {
        if (Overlapped != IntPtr.Zero) { Marshal.FreeHGlobal(Overlapped); Overlapped = IntPtr.Zero; }
        if (Buffer != IntPtr.Zero) { Marshal.FreeHGlobal(Buffer); Buffer = IntPtr.Zero; }
        Capacity = 0;
        Event.Close();
    }
}

// Thread-safe WinUSB wrapper for any USB Bluetooth controller.
public sealed class WinUsbHost : IDisposable
{
    // Inbox Microsoft winusb.inf [VMREDIR.NT] Device Interface GUID, registered automatically
    // with zero custom INF.
    public static readonly Guid GUID_DEVINTERFACE_WINUSB_VMREDIR = new Guid("92EC86E3-6F40-4BE2-9FFC-E3A0542073EC");
    // Standard USB Device Interface Class GUID.
    public static readonly Guid GUID_DEVINTERFACE_USB_DEVICE = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    const byte USB_DESCRIPTOR_TYPE_DEVICE = 0x01;
    const byte USB_DESCRIPTOR_TYPE_CONFIGURATION = 0x02;
    const byte USB_DESCRIPTOR_TYPE_INTERFACE = 0x04;
    const byte USB_DESCRIPTOR_TYPE_ENDPOINT = 0x05;

    // UsbdPipeTypeBulk / UsbdPipeTypeInterrupt numeric values from Windows usb.h.
    const int USBD_PIPE_ISOCH = 1;
    const int USBD_PIPE_BULK = 2;
    const int USBD_PIPE_INTERRUPT = 3;

    const int ERROR_IO_PENDING = 997;
    const int ERROR_NO_MORE_ITEMS = 259;
    const int ERROR_INVALID_HANDLE = 6;

    IntPtr fileHandle;
    IntPtr winusbHandle;
    readonly Dictionary<byte, IntPtr> assocHandles = new Dictionary<byte, IntPtr>();
    readonly Dictionary<byte, byte> currentAlt = new Dictionary<byte, byte>();
    readonly HashSet<long> isochBuffers = new HashSet<long>();
    public readonly UsbDeviceMetadata Meta;
    readonly object bulkOutLock = new object();
    readonly object controlLock = new object();
    // Diagnostics sink (set by the service): slow control transfers and slow lock waits are reported here.
    public static Action<string> Trace;
    static void Slow(string what, long ms) { var t = Trace; if (t != null) try { t("[usb] " + what + " took " + ms + " ms"); } catch { } }
    PipeIo controlIo;   // used under controlLock only
    // Guards every handle-using call against Dispose (WinUsb_Free / CloseHandle).
    readonly object handleLock = new object();
    volatile bool disposed;
    int abortGeneration;

    WinUsbHost(IntPtr file, IntPtr winusb, UsbDeviceMetadata meta)
    {
        fileHandle = file; winusbHandle = winusb; Meta = meta;
    }

    public bool IsDisposed { get { return disposed; } }

    // Opens the WinUSB-bound USB Bluetooth adapter matching targetInstanceId
    // (e.g. USB\VID_XXXX&PID_YYYY\...). Throws InvalidOperationException with a readable message.
    public static WinUsbHost OpenByInstanceId(string targetInstanceId)
    {
        List<Guid> guids = CollectCandidateInterfaceGuids(targetInstanceId);
        string devPath = null;
        foreach (Guid g in guids)
        {
            devPath = FindDeviceInterfacePath(targetInstanceId, g);
            if (devPath != null) break;
        }
        if (devPath == null)
            throw new InvalidOperationException("WinUSB device interface not found for " + targetInstanceId
                + " (checked " + guids.Count + " GUIDs)");

        IntPtr file = Native.CreateFileW(devPath, Native.GENERIC_READ | Native.GENERIC_WRITE,
            Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING,
            Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (file == IntPtr.Zero || file == Native.INVALID_HANDLE_VALUE)
            throw new InvalidOperationException("CreateFileW(" + devPath + ") failed: " + Win32Msg(Marshal.GetLastWin32Error()));

        IntPtr winusb;
        if (!Native.WinUsb_Initialize(file, out winusb))
        {
            int e = Marshal.GetLastWin32Error();
            Native.CloseHandle(file);
            throw new InvalidOperationException("WinUsb_Initialize failed on " + devPath
                + " (ensure adapter is bound to WinUSB): " + Win32Msg(e));
        }

        // Keep the physical Bluetooth radio out of WinUSB auto-suspend so incoming AirPods
        // case-open HCI_Connection_Request (0x04) and BLE advertisements arrive without delay.
        byte disableAutoSuspend = 0;
        Native.WinUsb_SetPowerPolicy(winusb, Native.AUTO_SUSPEND, 1, ref disableAutoSuspend);

        UsbDeviceMetadata meta;
        try
        {
            meta = ReadDeviceMetadata(winusb);
        }
        catch
        {
            Native.WinUsb_Free(winusb);
            Native.CloseHandle(file);
            throw;
        }

        WinUsbHost host = new WinUsbHost(file, winusb, meta);
        host.OpenAssociatedInterfaces();
        return host;
    }

    // Associated interfaces (interface 1 = SCO isochronous on Bluetooth controllers). Failure is not
    // fatal: without them SCO is refused exactly like the Rust original.
    void OpenAssociatedInterfaces()
    {
        for (int i = 0; i < 32; i++)
        {
            IntPtr h;
            // ERROR_NO_MORE_ITEMS ends the list; any other failure also just means "no more".
            if (!Native.WinUsb_GetAssociatedInterface(winusbHandle, (byte)i, out h)) break;
            Native.USB_INTERFACE_DESCRIPTOR d;
            byte num = (byte)(i + 1);
            if (Native.WinUsb_QueryInterfaceSettings(h, 0, out d)) num = d.bInterfaceNumber;
            if (num == Meta.MainInterfaceNumber || assocHandles.ContainsKey(num))
            {
                Native.WinUsb_Free(h);
                continue;
            }
            assocHandles[num] = h;
            currentAlt[num] = 0;
        }
    }

    public IList<byte> AssociatedInterfaceNumbers
    {
        get { return new List<byte>(assocHandles.Keys); }
    }

    IntPtr HandleForInterface(int iface)
    {
        if (iface < 0 || iface == Meta.MainInterfaceNumber) return winusbHandle;
        IntPtr h;
        if (assocHandles.TryGetValue((byte)iface, out h)) return h;
        return IntPtr.Zero;
    }

    IntPtr HandleForPipe(byte pipeId)
    {
        int iface = Meta.InterfaceOfEndpoint(pipeId);
        IntPtr h = HandleForInterface(iface);
        return h == IntPtr.Zero ? winusbHandle : h;
    }

    // Executes one USB control transfer for the USB/IP client. setup = the 8 raw setup bytes;
    // buffer = OUT data, or an IN buffer of wLength bytes. Returns false with error on failure
    // (the caller answers -EPIPE / STALL).
    public bool ControlTransfer(byte[] setup, byte[] buffer, out int transferred, out string error)
    {
        transferred = 0; error = null;
        if (buffer == null) buffer = new byte[0];
        lock (controlLock)
        {
            Native.WINUSB_SETUP_PACKET pkt;
            pkt.RequestType = setup[0];
            pkt.Request = setup[1];
            pkt.Value = (ushort)(setup[2] | (setup[3] << 8));
            pkt.Index = (ushort)(setup[4] | (setup[5] << 8));
            pkt.Length = (ushort)(setup[6] | (setup[7] << 8));

            // WinUSB owns USB address & configuration 1 automatically; raw standard device
            // requests (SET_ADDRESS, SET_CONFIGURATION, SET/CLEAR_FEATURE on Device) are
            // rejected by winusb.sys from user-mode, so acknowledge them cleanly for usbip-win2.
            if (pkt.RequestType == 0x00 && (pkt.Request == 0x01 || pkt.Request == 0x03 || pkt.Request == 0x05 || pkt.Request == 0x09))
                return true;

            // SET_INTERFACE (bmRequestType=0x01, bRequest=0x0B).
            if (pkt.RequestType == 0x01 && pkt.Request == 0x0B)
            {
                byte iface = (byte)(pkt.Index & 0xFF);
                byte alt = (byte)(pkt.Value & 0xFF);
                if (iface == Meta.MainInterfaceNumber)
                {
                    lock (handleLock)
                    {
                        if (!disposed) Native.WinUsb_SetCurrentAlternateSetting(winusbHandle, alt);
                    }
                    return true;
                }
                // Secondary interface (SCO isochronous). The USB/IP server intercepts this first so it
                // can quiesce isochronous streams; this path is the plain fallback.
                string err;
                if (SetInterfaceAlternateSetting(iface, alt, out err)) return true;
                if (alt == 0) return true; // acknowledging alt 0 is always safe (no bandwidth)
                error = err;
                return false;
            }

            // CLEAR_FEATURE(ENDPOINT_HALT) (bmRequestType=0x02, bRequest=0x01, wValue=0):
            // reset the underlying WinUSB pipe directly.
            if (pkt.RequestType == 0x02 && pkt.Request == 0x01 && pkt.Value == 0)
            {
                byte pipeId = (byte)(pkt.Index & 0xFF);
                if (pipeId != 0) ResetPipe(pipeId);
                return true;
            }

            // Route standard GET_DESCRIPTOR (0x80/0x06) through WinUsb_GetDescriptor for maximum
            // compatibility with Windows 11 winusb.sys & usbip-win2 enumeration.
            if (pkt.RequestType == 0x80 && pkt.Request == 0x06 && buffer.Length > 0)
            {
                byte descType = (byte)(pkt.Value >> 8);
                byte descIndex = (byte)(pkt.Value & 0xFF);
                ushort langId = pkt.Index;
                uint got;
                bool ok;
                int e = 0;
                lock (handleLock)
                {
                    if (disposed) { error = "device closed"; return false; }
                    ok = Native.WinUsb_GetDescriptor(winusbHandle, descType, descIndex, langId, buffer, (uint)buffer.Length, out got);
                    if (!ok) e = Marshal.GetLastWin32Error();
                }
                if (!ok)
                {
                    error = string.Format("WinUsb_GetDescriptor(type=0x{0:X2}, idx={1}, lang=0x{2:X4}) failed: {3}",
                        descType, descIndex, langId, Win32Msg(e));
                    return false;
                }
                int n = (int)Math.Min(got, (uint)buffer.Length);
                if (descType == USB_DESCRIPTOR_TYPE_CONFIGURATION)
                {
                    // USB/IP v1.1.1 has no hardware USB Remote Wakeup line: clear bmAttributes bit 5
                    // (Remote Wakeup) so Windows bthusb.sys NEVER puts the virtual BT adapter into
                    // USB Selective Suspend (which otherwise unlinks IN URBs and misses incoming
                    // AirPods HCI_Connection_Request 0x04 on case open).
                    SanitizeConfigDescriptorForUsbIp(buffer, n);
                }
                transferred = n;
                return true;
            }

            // Overlapped, and waited for OUTSIDE handleLock: a synchronous control transfer held the lock for as
            // long as the controller took to accept an HCI command (up to WinUSB's 5 s timeout), and while it was
            // held no bulk OUT write and no IN read could even be started - Bluetooth froze for everything.
            uint xfer;
            bool ok2;
            int e2 = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (controlIo == null) controlIo = new PipeIo(4096);
            PipeIo cio = controlIo;
            cio.Ensure(Math.Max(1, buffer.Length));
            cio.Prepare();
            bool isIn = (pkt.RequestType & 0x80) != 0;
            if (!isIn && buffer.Length > 0) Marshal.Copy(buffer, 0, cio.Buffer, buffer.Length);
            int gen = Thread.VolatileRead(ref abortGeneration);
            lock (handleLock)
            {
                if (disposed) { error = "device closed"; return false; }
                ok2 = Native.WinUsb_ControlTransferPtr(winusbHandle, pkt, cio.Buffer, (uint)buffer.Length, IntPtr.Zero, cio.Overlapped);
                if (!ok2) e2 = Marshal.GetLastWin32Error();
            }
            if (!ok2 && e2 != ERROR_IO_PENDING)
            {
                error = "WinUsb_ControlTransfer failed: " + Win32Msg(e2);
                return false;
            }
            if (!WaitIo(winusbHandle, cio, gen, out xfer, out e2))
            {
                error = "WinUsb_ControlTransfer failed: " + Win32Msg(e2);
                return false;
            }
            if (sw.ElapsedMilliseconds > 250)
                Slow(string.Format("control transfer {0:X2}/{1:X2} len {2}{3}", pkt.RequestType, pkt.Request, buffer.Length,
                    pkt.RequestType == 0x20 && buffer.Length >= 2 ? " (HCI command 0x" + (buffer[0] | (buffer[1] << 8)).ToString("X4") + ")" : ""), sw.ElapsedMilliseconds);
            if (isIn && xfer > 0) Marshal.Copy(cio.Buffer, buffer, 0, (int)Math.Min(xfer, (uint)buffer.Length));
            int n2 = (int)Math.Min(xfer, (uint)buffer.Length);
            // Keep GET_STATUS(Device) consistent with Remote Wakeup disabled (clear bit 1).
            if (pkt.RequestType == 0x80 && pkt.Request == 0x00 && n2 >= 2)
                buffer[0] = (byte)(buffer[0] & ~0x02);
            transferred = n2;
            return true;
        }
    }

    // Bulk / interrupt IN read into dst[0..len). Blocks until the transfer completes or is aborted.
    public bool ReadPipe(byte pipeId, byte[] dst, int len, PipeIo io, out int transferred, out UsbPipeError error)
    {
        transferred = 0; error = null;
        io.Ensure(Math.Max(1, len));
        io.Prepare();
        IntPtr h = HandleForPipe(pipeId);
        bool ok;
        int e = 0;
        int gen = Thread.VolatileRead(ref abortGeneration);
        lock (handleLock)
        {
            if (disposed) { error = new UsbPipeError(UsbPipeErrorKind.Aborted, "device closed", 995); return false; }
            ok = Native.WinUsb_ReadPipe(h, pipeId, io.Buffer, (uint)len, IntPtr.Zero, io.Overlapped);
            if (!ok) e = Marshal.GetLastWin32Error();
        }
        if (!ok && e != ERROR_IO_PENDING)
        {
            error = UsbPipeError.Classify(e, string.Format("WinUsb_ReadPipe(0x{0:X2}) failed: {1}", pipeId, Win32Msg(e)));
            return false;
        }
        uint n;
        if (!WaitIo(h, io, gen, out n, out e))
        {
            error = UsbPipeError.Classify(e, string.Format("WinUsb_ReadPipe(0x{0:X2}) failed: {1}", pipeId, Win32Msg(e)));
            return false;
        }
        int count = (int)Math.Min(n, (uint)len);
        if (count > 0) Marshal.Copy(io.Buffer, dst, 0, count);
        transferred = count;
        return true;
    }

    // Bulk / interrupt OUT write. Serialised (bulk_out_lock) like the Rust original.
    public bool WritePipe(byte pipeId, byte[] data, int len, PipeIo io, out int transferred, out UsbPipeError error)
    {
        transferred = 0; error = null;
        var lw = System.Diagnostics.Stopwatch.StartNew();
        lock (bulkOutLock)
        {
            if (lw.ElapsedMilliseconds > 250) Slow("waiting for the bulk OUT lock", lw.ElapsedMilliseconds);
            io.Ensure(Math.Max(1, len));
            io.Prepare();
            if (len > 0) Marshal.Copy(data, 0, io.Buffer, len);
            IntPtr h = HandleForPipe(pipeId);
            bool ok;
            int e = 0;
            int gen = Thread.VolatileRead(ref abortGeneration);
            lw.Restart();
            lock (handleLock)
            {
                if (lw.ElapsedMilliseconds > 250) Slow("waiting for the handle lock to start a bulk OUT write", lw.ElapsedMilliseconds);
                if (disposed) { error = new UsbPipeError(UsbPipeErrorKind.Aborted, "device closed", 995); return false; }
                ok = Native.WinUsb_WritePipe(h, pipeId, io.Buffer, (uint)len, IntPtr.Zero, io.Overlapped);
                if (!ok) e = Marshal.GetLastWin32Error();
            }
            if (!ok && e != ERROR_IO_PENDING)
            {
                error = UsbPipeError.Classify(e, string.Format("WinUsb_WritePipe(0x{0:X2}) failed: {1}", pipeId, Win32Msg(e)));
                return false;
            }
            uint n;
            if (!WaitIo(h, io, gen, out n, out e))
            {
                error = UsbPipeError.Classify(e, string.Format("WinUsb_WritePipe(0x{0:X2}) failed: {1}", pipeId, Win32Msg(e)));
                return false;
            }
            transferred = (int)n;
            return true;
        }
    }

    // Waits for an overlapped WinUSB operation. If AbortAllPipes has been called since the I/O was
    // started and it is still pending, it is cancelled with CancelIoEx (belt and braces: the pipe
    // abort normally completes it with ERROR_OPERATION_ABORTED). Never returns while the I/O is
    // still pending, so the caller can safely reuse or free the PipeIo afterwards.
    bool WaitIo(IntPtr iface, PipeIo io, int startGeneration, out uint transferred, out int win32Error)
    {
        transferred = 0; win32Error = 0;
        int timeouts = 0;
        while (!io.Event.WaitOne(250))
        {
            timeouts++;
            bool abortRequested = Thread.VolatileRead(ref abortGeneration) != startGeneration || disposed;
            if (abortRequested && timeouts % 4 == 1)
            {
                lock (handleLock)
                {
                    if (fileHandle != IntPtr.Zero) Native.CancelIoEx(fileHandle, io.Overlapped);
                }
            }
        }
        // The event is signalled: the I/O is complete. Read its result straight from the OVERLAPPED
        // (Internal = NTSTATUS, InternalHigh = bytes) when the handle is already gone.
        bool ok;
        int e = 0;
        lock (handleLock)
        {
            if (disposed)
            {
                long status = Marshal.ReadIntPtr(io.Overlapped, 0).ToInt64() & 0xFFFFFFFFL;
                transferred = (uint)Marshal.ReadIntPtr(io.Overlapped, IntPtr.Size).ToInt64();
                if (status == 0) return true;
                win32Error = 995;
                return false;
            }
            ok = Native.WinUsb_GetOverlappedResult(iface, io.Overlapped, out transferred, false);
            if (!ok) e = Marshal.GetLastWin32Error();
        }
        if (!ok) { win32Error = e; return false; }
        return true;
    }

    // Public wait for isochronous transfers started on an interface's handle.
    public bool WaitIsochIo(byte iface, PipeIo io, out int win32Error)
    {
        uint n;
        IntPtr h = HandleForInterface(iface);
        if (h == IntPtr.Zero) h = winusbHandle;
        return WaitIo(h, io, Thread.VolatileRead(ref abortGeneration), out n, out win32Error);
    }

    public void ResetPipe(byte pipeId)
    {
        lock (handleLock)
        {
            if (disposed) return;
            Native.WinUsb_ResetPipe(HandleForPipe(pipeId), pipeId);
        }
    }

    public void AbortPipe(byte pipeId)
    {
        lock (handleLock)
        {
            if (disposed) return;
            Native.WinUsb_AbortPipe(HandleForPipe(pipeId), pipeId);
        }
    }

    public bool SetPipePolicy(byte pipeId, uint policyType, uint value)
    {
        lock (handleLock)
        {
            if (disposed) return false;
            uint v = value;
            return Native.WinUsb_SetPipePolicy(HandleForPipe(pipeId), pipeId, policyType, 4, ref v);
        }
    }

    public void AbortAllPipes()
    {
        Interlocked.Increment(ref abortGeneration);
        lock (handleLock)
        {
            if (disposed) return;
            Native.WinUsb_AbortPipe(winusbHandle, Meta.InterruptInEp);
            Native.WinUsb_AbortPipe(winusbHandle, Meta.BulkInEp);
            Native.WinUsb_AbortPipe(winusbHandle, Meta.BulkOutEp);
            Native.WinUsb_ResetPipe(winusbHandle, Meta.InterruptInEp);
            Native.WinUsb_ResetPipe(winusbHandle, Meta.BulkInEp);
            Native.WinUsb_ResetPipe(winusbHandle, Meta.BulkOutEp);
            foreach (UsbEndpointInfo ep in Meta.Endpoints)
            {
                if (!ep.IsIsoch) continue;
                IntPtr h = HandleForInterface(ep.InterfaceNumber);
                if (h != IntPtr.Zero && h != winusbHandle) Native.WinUsb_AbortPipe(h, ep.Address);
            }
        }
    }

    // ---- Alternate settings & isochronous transfers (SCO) ----

    public byte CurrentAlternateSetting(byte iface)
    {
        lock (handleLock)
        {
            byte a;
            return currentAlt.TryGetValue(iface, out a) ? a : (byte)0;
        }
    }

    // WinUsb_SetCurrentAlternateSetting on an associated interface (interface 1 = SCO). The caller
    // must have stopped all isochronous I/O on that interface and unregistered its buffers first.
    public bool SetInterfaceAlternateSetting(byte iface, byte alt, out string error)
    {
        error = null;
        lock (handleLock)
        {
            if (disposed) { error = "device closed"; return false; }
            IntPtr h = HandleForInterface(iface);
            if (h == IntPtr.Zero)
            {
                error = "no WinUSB handle for interface " + iface;
                return false;
            }
            if (!Native.WinUsb_SetCurrentAlternateSetting(h, alt))
            {
                int e = Marshal.GetLastWin32Error();
                error = string.Format("WinUsb_SetCurrentAlternateSetting(iface={0}, alt={1}) failed: {2}", iface, alt, Win32Msg(e));
                return false;
            }
            currentAlt[iface] = alt;
            return true;
        }
    }

    // Looks up the isochronous pipe ep in the given alternate setting of iface. Returns null with an
    // error when the pipe does not exist or has no bandwidth (wMaxPacketSize 0, e.g. alt 0 of SCO).
    public IsochPipeInfo QueryIsochPipe(byte iface, byte alt, byte ep, out string error)
    {
        error = null;
        lock (handleLock)
        {
            if (disposed) { error = "device closed"; return null; }
            IntPtr h = HandleForInterface(iface);
            if (h == IntPtr.Zero) { error = "no WinUSB handle for interface " + iface; return null; }

            // Find the alternate-setting index whose bAlternateSetting == alt.
            int altIndex = -1;
            Native.USB_INTERFACE_DESCRIPTOR d = new Native.USB_INTERFACE_DESCRIPTOR();
            for (int i = 0; i < 32; i++)
            {
                Native.USB_INTERFACE_DESCRIPTOR t;
                if (!Native.WinUsb_QueryInterfaceSettings(h, (byte)i, out t)) break;
                if (t.bAlternateSetting == alt) { altIndex = i; d = t; break; }
            }
            if (altIndex >= 0)
            {
                for (int p = 0; p < d.bNumEndpoints; p++)
                {
                    try
                    {
                        Native.WINUSB_PIPE_INFORMATION_EX info;
                        if (!Native.WinUsb_QueryPipeEx(h, (byte)altIndex, (byte)p, out info)) continue;
                        if (info.PipeId != ep) continue;
                        if (info.PipeType != USBD_PIPE_ISOCH) { error = "pipe is not isochronous"; return null; }
                        if (info.MaximumBytesPerInterval == 0) { error = "no bandwidth in this alternate setting"; return null; }
                        IsochPipeInfo r = new IsochPipeInfo();
                        r.PipeId = info.PipeId;
                        r.MaximumBytesPerInterval = (int)info.MaximumBytesPerInterval;
                        r.Interval = info.Interval == 0 ? 1 : info.Interval;
                        return r;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        break; // pre-8.1 winusb.dll: fall back to the descriptor below
                    }
                }
            }
            // Fallback: configuration descriptor values.
            UsbEndpointInfo e = Meta.FindEndpoint(iface, alt, ep);
            if (e == null || !e.IsIsoch) { error = string.Format("endpoint 0x{0:X2} not present in iface {1} alt {2}", ep, iface, alt); return null; }
            if (e.BytesPerInterval == 0) { error = "no bandwidth in this alternate setting"; return null; }
            if (altIndex < 0) { error = "alternate setting not found"; return null; }
            IsochPipeInfo f = new IsochPipeInfo();
            f.PipeId = ep;
            f.MaximumBytesPerInterval = e.BytesPerInterval;
            f.Interval = Meta.UsbSpeed >= 3 ? (1 << Math.Max(0, Math.Min(3, e.Interval - 1))) : 1;
            return f;
        }
    }

    public bool RegisterIsochBuffer(byte iface, byte pipeId, IntPtr buffer, int length, out IntPtr bufferHandle, out int win32Error)
    {
        bufferHandle = IntPtr.Zero; win32Error = 0;
        lock (handleLock)
        {
            if (disposed) { win32Error = ERROR_INVALID_HANDLE; return false; }
            IntPtr h = HandleForInterface(iface);
            if (h == IntPtr.Zero) { win32Error = ERROR_INVALID_HANDLE; return false; }
            try
            {
                if (!Native.WinUsb_RegisterIsochBuffer(h, pipeId, buffer, (uint)length, out bufferHandle))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    bufferHandle = IntPtr.Zero;
                    return false;
                }
            }
            catch (EntryPointNotFoundException)
            {
                win32Error = 120; // ERROR_CALL_NOT_IMPLEMENTED
                return false;
            }
            isochBuffers.Add(bufferHandle.ToInt64());
            return true;
        }
    }

    // Idempotent; safe after Dispose (Dispose unregisters whatever is still registered).
    public void UnregisterIsochBuffer(IntPtr bufferHandle)
    {
        if (bufferHandle == IntPtr.Zero) return;
        lock (handleLock)
        {
            if (!isochBuffers.Remove(bufferHandle.ToInt64())) return;
            if (disposed) return;
            try { Native.WinUsb_UnregisterIsochBuffer(bufferHandle); } catch (EntryPointNotFoundException) { }
        }
    }

    // Starts WinUsb_WriteIsochPipeAsap. Returns true if the transfer is pending or completed (wait on
    // io), false with the Win32 error if it was not started.
    public bool StartWriteIsochAsap(IntPtr bufferHandle, int offset, int length, bool continueStream, PipeIo io, out int win32Error)
    {
        win32Error = 0;
        io.Prepare();
        lock (handleLock)
        {
            if (disposed || !isochBuffers.Contains(bufferHandle.ToInt64())) { win32Error = ERROR_INVALID_HANDLE; return false; }
            try
            {
                if (Native.WinUsb_WriteIsochPipeAsap(bufferHandle, (uint)offset, (uint)length, continueStream, io.Overlapped)) return true;
            }
            catch (EntryPointNotFoundException)
            {
                win32Error = 120;
                return false;
            }
            int e = Marshal.GetLastWin32Error();
            if (e == ERROR_IO_PENDING) return true;
            win32Error = e;
            return false;
        }
    }

    // Starts WinUsb_ReadIsochPipeAsap; isoPackets points at numberOfPackets USBD_ISO_PACKET_DESCRIPTORs
    // (12 bytes each: Offset, Length, Status) that stay valid until the transfer completes.
    public bool StartReadIsochAsap(IntPtr bufferHandle, int offset, int length, bool continueStream, int numberOfPackets,
        IntPtr isoPackets, PipeIo io, out int win32Error)
    {
        win32Error = 0;
        io.Prepare();
        lock (handleLock)
        {
            if (disposed || !isochBuffers.Contains(bufferHandle.ToInt64())) { win32Error = ERROR_INVALID_HANDLE; return false; }
            try
            {
                if (Native.WinUsb_ReadIsochPipeAsap(bufferHandle, (uint)offset, (uint)length, continueStream,
                    (uint)numberOfPackets, isoPackets, io.Overlapped)) return true;
            }
            catch (EntryPointNotFoundException)
            {
                win32Error = 120;
                return false;
            }
            int e = Marshal.GetLastWin32Error();
            if (e == ERROR_IO_PENDING) return true;
            win32Error = e;
            return false;
        }
    }

    public bool GetCurrentFrameNumber(byte iface, out uint frame)
    {
        frame = 0;
        lock (handleLock)
        {
            if (disposed) return false;
            IntPtr h = HandleForInterface(iface);
            if (h == IntPtr.Zero) return false;
            try
            {
                long ts;
                return Native.WinUsb_GetCurrentFrameNumber(h, out frame, out ts);
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        AbortAllPipes();
        lock (handleLock)
        {
            if (disposed) return;
            // Isoch buffers belong to the current alternate setting: unregister them first, then
            // give the SCO bandwidth back (alt 0, as Linux btusb does) before closing.
            foreach (long b in isochBuffers)
            {
                try { Native.WinUsb_UnregisterIsochBuffer(new IntPtr(b)); } catch (EntryPointNotFoundException) { }
            }
            isochBuffers.Clear();
            foreach (KeyValuePair<byte, IntPtr> kv in assocHandles)
            {
                byte a;
                if (currentAlt.TryGetValue(kv.Key, out a) && a != 0)
                    Native.WinUsb_SetCurrentAlternateSetting(kv.Value, 0);
            }
            foreach (KeyValuePair<byte, IntPtr> kv in assocHandles) Native.WinUsb_Free(kv.Value);
            assocHandles.Clear();
            Native.WinUsb_Free(winusbHandle);
            Native.CloseHandle(fileHandle);
            winusbHandle = IntPtr.Zero;
            fileHandle = IntPtr.Zero;
            disposed = true;
        }
    }

    // ---- Discovery ----

    static Guid? ParseGuid(string raw)
    {
        if (raw == null) return null;
        string s = raw.Trim().TrimStart('{').TrimEnd('}');
        string[] parts = s.Split('-');
        if (parts.Length != 5 || parts[3].Length != 4 || parts[4].Length != 12) return null;
        try { return new Guid(s); } catch { return null; }
    }

    static List<Guid> ReadRegistryDeviceInterfaceGuids(string instanceId)
    {
        List<Guid> result = new List<Guid>();
        try
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey("SYSTEM\\CurrentControlSet\\Enum\\" + instanceId + "\\Device Parameters"))
            {
                if (k == null) return result;
                foreach (string name in new string[] { "DeviceInterfaceGUIDs", "DeviceInterfaceGUID" })
                {
                    object v = k.GetValue(name);
                    List<string> texts = new List<string>();
                    string[] multi = v as string[];
                    if (multi != null) texts.AddRange(multi);
                    else if (v is string) texts.AddRange(((string)v).Split('\0'));
                    foreach (string t in texts)
                    {
                        if (string.IsNullOrEmpty(t)) continue;
                        Guid? g = ParseGuid(t);
                        if (g.HasValue && !result.Contains(g.Value)) result.Add(g.Value);
                    }
                }
            }
        }
        catch { }
        return result;
    }

    static List<Guid> CollectCandidateInterfaceGuids(string instanceId)
    {
        List<Guid> guids = ReadRegistryDeviceInterfaceGuids(instanceId);
        if (!guids.Contains(GUID_DEVINTERFACE_WINUSB_VMREDIR)) guids.Add(GUID_DEVINTERFACE_WINUSB_VMREDIR);
        if (!guids.Contains(GUID_DEVINTERFACE_USB_DEVICE)) guids.Add(GUID_DEVINTERFACE_USB_DEVICE);
        return guids;
    }

    static string FindDeviceInterfacePath(string targetInstanceId, Guid interfaceGuid)
    {
        Guid g = interfaceGuid;
        IntPtr devInfo = Native.SetupDiGetClassDevsW(ref g, IntPtr.Zero, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
        if (devInfo == IntPtr.Zero || devInfo == Native.INVALID_HANDLE_VALUE) return null;
        string matched = null;
        try
        {
            for (uint idx = 0; idx < 4096; idx++)
            {
                Native.SP_DEVICE_INTERFACE_DATA iface = new Native.SP_DEVICE_INTERFACE_DATA();
                iface.cbSize = (uint)Marshal.SizeOf(typeof(Native.SP_DEVICE_INTERFACE_DATA));
                if (!Native.SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref g, idx, ref iface)) break;

                uint required = 0;
                Native.SetupDiGetDeviceInterfaceDetailSize(devInfo, ref iface, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required == 0 || required > 4096) continue;

                IntPtr detail = Marshal.AllocHGlobal((int)required + 4);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize: 8 on x64, 6 on x86.
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    Native.SP_DEVINFO_DATA dev = new Native.SP_DEVINFO_DATA();
                    dev.cbSize = (uint)Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA));
                    if (!Native.SetupDiGetDeviceInterfaceDetailW(devInfo, ref iface, detail, required, IntPtr.Zero, ref dev)) continue;

                    StringBuilder id = new StringBuilder(512);
                    if (!Native.SetupDiGetDeviceInstanceIdW(devInfo, ref dev, id, (uint)id.Capacity, IntPtr.Zero)) continue;
                    if (string.Equals(id.ToString(), targetInstanceId, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + 4));
                        break;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(devInfo);
        }
        return matched;
    }

    static UsbDeviceMetadata ReadDeviceMetadata(IntPtr handle)
    {
        UsbDeviceMetadata m = new UsbDeviceMetadata();
        byte[] dev = new byte[18];
        uint got;
        if (!Native.WinUsb_GetDescriptor(handle, USB_DESCRIPTOR_TYPE_DEVICE, 0, 0, dev, (uint)dev.Length, out got) || got < 18)
            throw new InvalidOperationException("WinUsb_GetDescriptor(Device) failed: " + Win32Msg(Marshal.GetLastWin32Error()));

        // Query real USB speed from WinUSB:
        //   WinUSB DEVICE_SPEED returns 1 (LowSpeed) for BOTH Low-Speed AND Full-Speed devices,
        //   and 3 for High-Speed (480 Mbps). Bluetooth HCI controllers have Bulk endpoints (forbidden
        //   on USB 2.0 Low-Speed), so 1 MUST map to USB_SPEED_FULL (2), never USB_SPEED_LOW (1).
        byte speed = 1;
        uint speedLen = 1;
        Native.WinUsb_QueryDeviceInformation(handle, Native.DEVICE_SPEED, ref speedLen, out speed);
        m.UsbSpeed = speed == 3 ? 3u : 2u;

        // Header of the configuration descriptor to discover wTotalLength, then the whole thing.
        byte[] hdr = new byte[9];
        uint hdrLen;
        Native.WinUsb_GetDescriptor(handle, USB_DESCRIPTOR_TYPE_CONFIGURATION, 0, 0, hdr, 9, out hdrLen);
        int totalLen = hdr[2] | (hdr[3] << 8);
        totalLen = Math.Max(9, Math.Min(4096, totalLen));
        byte cfgValue = hdr[5];
        byte[] full = new byte[totalLen];
        uint fullLen;
        int max = 0;
        if (Native.WinUsb_GetDescriptor(handle, USB_DESCRIPTOR_TYPE_CONFIGURATION, 0, 0, full, (uint)full.Length, out fullLen))
            max = (int)Math.Min(fullLen, (uint)full.Length);
        byte[] cfg = new byte[max];
        Array.Copy(full, cfg, max);
        m.ConfigDescriptor = cfg;

        List<byte> seen = new List<byte>();
        int pos = 0;
        int curIface = -1, curAlt = 0;
        while (pos + 2 <= max)
        {
            int len = cfg[pos];
            byte dtype = cfg[pos + 1];
            if (len < 2 || pos + len > max) break;
            if (dtype == USB_DESCRIPTOR_TYPE_INTERFACE && len >= 9)
            {
                byte ifaceNum = cfg[pos + 2];
                byte alt = cfg[pos + 3];
                curIface = ifaceNum; curAlt = alt;
                if (alt == 0 && !seen.Contains(ifaceNum))
                {
                    seen.Add(ifaceNum);
                    UsbInterfaceSummary s = new UsbInterfaceSummary();
                    s.Class = cfg[pos + 5]; s.SubClass = cfg[pos + 6]; s.Protocol = cfg[pos + 7];
                    m.Interfaces.Add(s);
                }
            }
            else if (dtype == USB_DESCRIPTOR_TYPE_ENDPOINT && len >= 7 && curIface >= 0)
            {
                UsbEndpointInfo e = new UsbEndpointInfo();
                e.InterfaceNumber = (byte)curIface;
                e.AlternateSetting = (byte)curAlt;
                e.Address = cfg[pos + 2];
                e.Attributes = cfg[pos + 3];
                e.WMaxPacketSize = (ushort)(cfg[pos + 4] | (cfg[pos + 5] << 8));
                e.Interval = cfg[pos + 6];
                m.Endpoints.Add(e);
            }
            pos += len;
        }

        Native.USB_INTERFACE_DESCRIPTOR ifaceDesc;
        if (!Native.WinUsb_QueryInterfaceSettings(handle, 0, out ifaceDesc))
            throw new InvalidOperationException("WinUsb_QueryInterfaceSettings failed: " + Win32Msg(Marshal.GetLastWin32Error()));
        m.MainInterfaceNumber = ifaceDesc.bInterfaceNumber;

        if (m.Interfaces.Count == 0)
        {
            UsbInterfaceSummary s = new UsbInterfaceSummary();
            s.Class = ifaceDesc.bInterfaceClass; s.SubClass = ifaceDesc.bInterfaceSubClass; s.Protocol = ifaceDesc.bInterfaceProtocol;
            m.Interfaces.Add(s);
        }

        // Standard Bluetooth HCI USB defaults (overridden from the actual pipes below).
        m.InterruptInEp = 0x81; m.BulkInEp = 0x82; m.BulkOutEp = 0x02;
        for (byte p = 0; p < ifaceDesc.bNumEndpoints; p++)
        {
            Native.WINUSB_PIPE_INFORMATION pipe;
            if (!Native.WinUsb_QueryPipe(handle, 0, p, out pipe)) continue;
            bool isIn = (pipe.PipeId & 0x80) != 0;
            if (pipe.PipeType == USBD_PIPE_INTERRUPT && isIn) m.InterruptInEp = pipe.PipeId;
            else if (pipe.PipeType == USBD_PIPE_BULK && isIn) m.BulkInEp = pipe.PipeId;
            else if (pipe.PipeType == USBD_PIPE_BULK) m.BulkOutEp = pipe.PipeId;
        }

        m.VendorId = (ushort)(dev[8] | (dev[9] << 8));
        m.ProductId = (ushort)(dev[10] | (dev[11] << 8));
        m.BcdDevice = (ushort)(dev[12] | (dev[13] << 8));
        m.DeviceClass = dev[4];
        m.DeviceSubClass = dev[5];
        m.DeviceProtocol = dev[6];
        m.NumConfigurations = Math.Max((byte)1, dev[17]);
        m.ConfigurationValue = Math.Max((byte)1, cfgValue);
        return m;
    }

    // Clears USB 2.0 Configuration Descriptor bmAttributes bit 5 (Remote Wakeup = 0x20).
    // Prevents bthusb.sys from suspending the virtual usbip-win2 adapter on idle so incoming
    // AirPods case-open HCI_Connection_Request (0x04) events are accepted immediately.
    public static void SanitizeConfigDescriptorForUsbIp(byte[] buf, int len)
    {
        if (len >= 8 && buf[0] == 9 && buf[1] == USB_DESCRIPTOR_TYPE_CONFIGURATION)
            buf[7] = (byte)(buf[7] & ~0x20);
    }

    public static string Win32Msg(int e)
    {
        return new System.ComponentModel.Win32Exception(e).Message + " (" + e + ")";
    }

    static class Native
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 1;
        public const uint FILE_SHARE_WRITE = 2;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        public static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        public const uint DIGCF_PRESENT = 0x02;
        public const uint DIGCF_DEVICEINTERFACE = 0x10;
        public const uint AUTO_SUSPEND = 0x81;
        public const uint DEVICE_SPEED = 0x01;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct WINUSB_SETUP_PACKET
        {
            public byte RequestType;
            public byte Request;
            public ushort Value;
            public ushort Index;
            public ushort Length;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct USB_INTERFACE_DESCRIPTOR
        {
            public byte bLength;
            public byte bDescriptorType;
            public byte bInterfaceNumber;
            public byte bAlternateSetting;
            public byte bNumEndpoints;
            public byte bInterfaceClass;
            public byte bInterfaceSubClass;
            public byte bInterfaceProtocol;
            public byte iInterface;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINUSB_PIPE_INFORMATION
        {
            public int PipeType;
            public byte PipeId;
            public ushort MaximumPacketSize;
            public byte Interval;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINUSB_PIPE_INFORMATION_EX
        {
            public int PipeType;
            public byte PipeId;
            public ushort MaximumPacketSize;
            public byte Interval;
            public uint MaximumBytesPerInterval;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CancelIoEx(IntPtr h, IntPtr overlapped);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, uint index, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetDeviceInterfaceDetailW")]
        public static extern bool SetupDiGetDeviceInterfaceDetailSize(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint size, out uint required, IntPtr devInfo);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint size, IntPtr required, ref SP_DEVINFO_DATA devInfo);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA devInfo, StringBuilder id, uint size, IntPtr required);
        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_Initialize(IntPtr file, out IntPtr handle);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_Free(IntPtr handle);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_GetAssociatedInterface(IntPtr handle, byte index, out IntPtr assoc);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_SetPowerPolicy(IntPtr handle, uint policy, uint len, ref byte value);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_SetPipePolicy(IntPtr handle, byte pipe, uint policy, uint len, ref uint value);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_QueryDeviceInformation(IntPtr handle, uint infoType, ref uint len, out byte value);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_GetDescriptor(IntPtr handle, byte type, byte index, ushort lang, byte[] buffer, uint len, out uint transferred);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_QueryInterfaceSettings(IntPtr handle, byte altIndex, out USB_INTERFACE_DESCRIPTOR desc);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_QueryPipe(IntPtr handle, byte alt, byte pipeIndex, out WINUSB_PIPE_INFORMATION info);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_QueryPipeEx(IntPtr handle, byte alt, byte pipeIndex, out WINUSB_PIPE_INFORMATION_EX info);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_SetCurrentAlternateSetting(IntPtr handle, byte alt);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_ControlTransfer(IntPtr handle, WINUSB_SETUP_PACKET setup, byte[] buffer, uint len, out uint transferred, IntPtr overlapped);
        [DllImport("winusb.dll", SetLastError = true, EntryPoint = "WinUsb_ControlTransfer")]
        public static extern bool WinUsb_ControlTransferPtr(IntPtr handle, WINUSB_SETUP_PACKET setup, IntPtr buffer, uint len, IntPtr transferred, IntPtr overlapped);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_ReadPipe(IntPtr handle, byte pipe, IntPtr buffer, uint len, IntPtr transferred, IntPtr overlapped);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_WritePipe(IntPtr handle, byte pipe, IntPtr buffer, uint len, IntPtr transferred, IntPtr overlapped);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_GetOverlappedResult(IntPtr handle, IntPtr overlapped, out uint transferred, bool wait);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_ResetPipe(IntPtr handle, byte pipe);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_AbortPipe(IntPtr handle, byte pipe);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_RegisterIsochBuffer(IntPtr handle, byte pipe, IntPtr buffer, uint len, out IntPtr bufferHandle);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_UnregisterIsochBuffer(IntPtr bufferHandle);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_WriteIsochPipeAsap(IntPtr bufferHandle, uint offset, uint len, bool continueStream, IntPtr overlapped);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_ReadIsochPipeAsap(IntPtr bufferHandle, uint offset, uint len, bool continueStream, uint packets, IntPtr isoPackets, IntPtr overlapped);
        [DllImport("winusb.dll", SetLastError = true)]
        public static extern bool WinUsb_GetCurrentFrameNumber(IntPtr handle, out uint frame, out long timestamp);
    }
}
