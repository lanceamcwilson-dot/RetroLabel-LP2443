using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LabelPrinter.Core.Printing;

public record UsbPrinterDevice(string Path, string Name, string DeviceId1284, bool LooksLikeZebra);

/// <summary>Why a direct USB write failed. Drives the automatic recovery in <see cref="DirectUsbBackend"/>.</summary>
public enum UsbFault { OpenFailed, Busy, WriteError, Stalled, Aborted }

/// <summary>A direct USB write failure. <see cref="BytesSent"/> = bytes the adapter accepted before it failed.</summary>
public class UsbWriteException : PrintException
{
    public UsbFault Fault { get; }
    public long BytesSent { get; }
    public UsbWriteException(UsbFault fault, long bytesSent, string message, string hint = "") : base(message, hint) { Fault = fault; BytesSent = bytesSent; }
    /// <summary>Faults that an adapter reset (soft reset, or a software unplug/replug) can clear.</summary>
    public bool Recoverable => Fault is UsbFault.OpenFailed or UsbFault.WriteError or UsbFault.Stalled;
}

/// <summary>
/// Parallel-port status byte the adapter reports (USB printer class GET_PORT_STATUS, IEEE 1284 lines).
/// Cheap USB-to-parallel bridges sometimes report it loosely, so it is used for messages and logs, never to block a print.
/// </summary>
public readonly record struct LptStatus(byte Raw)
{
    public bool PaperEmpty => (Raw & 0x20) != 0;
    public bool Selected => (Raw & 0x10) != 0;
    public bool NoError => (Raw & 0x08) != 0;
    public string? Problem => PaperEmpty ? "out of labels (or it can't see the gap between labels)"
        : !NoError ? "showing an error (head open, out of labels, or a jam)"
        : !Selected ? "offline (paused or still starting up)"
        : null;
    public override string ToString() => $"0x{Raw:X2} ({Problem ?? "ready"})";
}

/// <summary>
/// "Custom driver": writes printer-language bytes straight to the USB printer-class device that Windows' built-in
/// usbprint.sys creates for the StarTech ICUSB1284 (the same device that backs the USB001 port). No print queue,
/// no Zebra driver, and it does not care which USB socket the adapter is in.
/// </summary>
public static class DirectUsb
{
    static Guid UsbPrintGuid = new("28d78fad-5a12-11d1-ae5b-0000f803a8c2");   // GUID_DEVINTERFACE_USBPRINT

    [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] internal struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }

    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, int index, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, int size, out int required, ref SP_DEVINFO_DATA info);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA info, int prop, out int regType, byte[] buf, int size, out int required);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] internal static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? inBuf, int inSize, byte[]? outBuf, int outSize, out int returned, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);

    internal const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, SHARE_RW = 3, OPEN_EXISTING = 3;
    // usbprint.h: CTL_CODE(FILE_DEVICE_UNKNOWN, USBPRINT_IOCTL_INDEX + n, METHOD_BUFFERED, FILE_ANY_ACCESS)
    const uint IOCTL_USBPRINT_GET_LPT_STATUS = 0x220030, IOCTL_USBPRINT_GET_1284_ID = 0x220034, IOCTL_USBPRINT_SOFT_RESET = 0x220040;

    /// <summary>A usbprint device as seen by SetupAPI, including its device-node handle (used by the adapter reset).</summary>
    internal record RawDevice(UsbPrinterDevice Device, int DevInst);

    public static List<UsbPrinterDevice> List() => Enumerate().Select(r => r.Device).ToList();

    internal static List<RawDevice> Enumerate()
    {
        var res = new List<RawDevice>();
        if (!OperatingSystem.IsWindows()) return res;
        var set = SetupDiGetClassDevs(ref UsbPrintGuid, IntPtr.Zero, IntPtr.Zero, 0x12 /*PRESENT|DEVICEINTERFACE*/);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return res;
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref UsbPrintGuid, i, ref d)) break;
                var info = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out int need, ref info);
                if (need <= 0) continue;
                var buf = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);   // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref d, buf, need, out _, ref info)) continue;
                    var path = Marshal.PtrToStringUni(buf + 4) ?? "";
                    var name = RegString(set, ref info, 0x0C) ?? RegString(set, ref info, 0x00) ?? "USB printer";
                    var id = Read1284Id(path);
                    bool zebra = (id + " " + name).Contains("Zebra", StringComparison.OrdinalIgnoreCase) || (id + name).Contains("Eltron", StringComparison.OrdinalIgnoreCase) || id.Contains("EPL", StringComparison.OrdinalIgnoreCase) || id.Contains("2443");
                    res.Add(new RawDevice(new UsbPrinterDevice(path, name, id, zebra), info.DevInst));
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return res;
    }

    static string? RegString(IntPtr set, ref SP_DEVINFO_DATA info, int prop)
    {
        var b = new byte[1024];
        return SetupDiGetDeviceRegistryProperty(set, ref info, prop, out _, b, b.Length, out int n) && n > 2 ? Encoding.Unicode.GetString(b, 0, n).TrimEnd('\0') : null;
    }

    /// <summary>IEEE-1284 Device ID reported by the printer through the adapter (e.g. "MFG:Zebra;MDL:...;CMD:EPL2;"). Empty if none.</summary>
    public static string Read1284Id(string path)
    {
        try
        {
            using var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return "";
            var b = new byte[1024];
            if (!DeviceIoControl(h, IOCTL_USBPRINT_GET_1284_ID, null, 0, b, b.Length, out int n, IntPtr.Zero) || n <= 2) return "";
            int len = Math.Min(n, (b[0] << 8) | b[1]);
            return Encoding.ASCII.GetString(b, 2, Math.Max(0, len - 2)).Trim('\0', ' ');
        }
        catch { return ""; }
    }

    /// <summary>Parallel-port status (paper out / error / online) as reported through the adapter. Null if it can't be read.</summary>
    public static LptStatus? GetStatus(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return null;
            var b = new byte[1];
            return DeviceIoControl(h, IOCTL_USBPRINT_GET_LPT_STATUS, null, 0, b, 1, out int n, IntPtr.Zero) && n >= 1 ? new LptStatus(b[0]) : null;
        }
        catch { return null; }
    }

    /// <summary>USB printer-class SOFT_RESET: flushes the adapter's buffers and resets its USB pipes. No admin rights needed.</summary>
    public static bool SoftReset(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return false;
            return DeviceIoControl(h, IOCTL_USBPRINT_SOFT_RESET, null, 0, null, 0, out _, IntPtr.Zero);
        }
        catch { return false; }
    }

    /// <summary>Pick the device: the saved one if present, else the Zebra-looking one, else the only one.</summary>
    public static UsbPrinterDevice Resolve(string preferredPath) => Pick(List(), preferredPath);

    internal static UsbPrinterDevice Pick(List<UsbPrinterDevice> all, string preferredPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PrintException("Direct USB printing works only on Windows.");
        if (all.Count == 0)
            throw new PrintException("No USB printer adapter found.", "Check the StarTech adapter is plugged into the PC and the LP 2443 is on. In Device Manager it should appear as 'USB Printing Support'.");
        var hit = all.FirstOrDefault(d => string.Equals(d.Path, preferredPath, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(d => d.LooksLikeZebra)
               ?? (all.Count == 1 ? all[0] : null);
        if (hit == null) throw new PrintException($"{all.Count} USB printers are connected and none identifies as a Zebra.", "Pick the right one in Settings → Printer.");
        return hit;
    }

    static SafeFileHandle? _current;
    static volatile bool _abort;

    /// <summary>True once Stop was pressed for the current job. Cleared by <see cref="BeginJob"/>.</summary>
    public static bool AbortRequested => _abort;
    /// <summary>Call once at the start of a job (not per attempt), so Stop pressed during an automatic retry is honoured.</summary>
    public static void BeginJob() => _abort = false;

    /// <summary>Stop button: cancel the transfer in progress. (Data the printer already received stays in its buffer; power-cycle to clear.)</summary>
    public static bool AbortCurrent()
    {
        _abort = true;
        var h = _current;
        if (h == null || h.IsInvalid || h.IsClosed) return false;
        try { return CancelIoEx(h, IntPtr.Zero); } catch { return false; }
    }

    /// <summary>
    /// Send bytes to the adapter. Fails with <see cref="UsbWriteException"/> if it can't be opened, a write errors,
    /// or no data moves for <paramref name="stallTimeout"/> (a whole label normally takes ~15 s and moves continuously).
    /// </summary>
    public static void Write(string path, byte[] data, TimeSpan stallTimeout)
    {
        if (_abort) throw new UsbWriteException(UsbFault.Aborted, 0, "Stopped by you.");
        using var h = CreateFile(path, GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid)
        {
            int e = Marshal.GetLastWin32Error();
            bool busy = e == 5 || e == 32;
            throw new UsbWriteException(busy ? UsbFault.Busy : UsbFault.OpenFailed, 0, $"Could not open the USB printer (error {e}).", busy ? "Another program (or a Windows print job) is using it right now. Wait and retry." : "Re-plug the adapter and retry.");
        }
        _current = h;
        long sent = 0;
        try
        {
            using var fs = new FileStream(h, FileAccess.Write, 1, false);
            var t = Task.Run(() =>
            {
                for (int off = 0; off < data.Length && !_abort; off += 4096)
                {
                    int n = Math.Min(4096, data.Length - off);
                    fs.Write(data, off, n);
                    Interlocked.Add(ref sent, n);
                }
                fs.Flush();
            });
            long lastSent = 0;
            var lastMove = DateTime.UtcNow;
            while (!t.IsCompleted)
            {
                t.Wait(TimeSpan.FromMilliseconds(250));
                long now = Interlocked.Read(ref sent);
                if (now != lastSent) { lastSent = now; lastMove = DateTime.UtcNow; }
                else if (DateTime.UtcNow - lastMove > stallTimeout)
                {
                    _current = null;
                    CancelIoEx(h, IntPtr.Zero);
                    try { t.Wait(TimeSpan.FromSeconds(5)); } catch { }
                    throw new UsbWriteException(UsbFault.Stalled, Interlocked.Read(ref sent), "The printer stopped accepting data (timed out).", "Check it is on, has labels, the head is closed, and the parallel cable is seated. Then press FEED once and retry.");
                }
            }
            if (_abort) throw new UsbWriteException(UsbFault.Aborted, Interlocked.Read(ref sent), "Stopped by you. Part of the label may already be in the printer.", "Turn the printer off and on to clear it.");
            if (t.Exception != null)
                throw new UsbWriteException(UsbFault.WriteError, Interlocked.Read(ref sent), "Writing to the printer failed: " + t.Exception.InnerException?.Message, "Re-plug the adapter and retry.");
        }
        finally { _current = null; }
    }
}

/// <summary>The direct-USB operations the backend needs. Swappable so the recovery logic can be tested without hardware.</summary>
public interface IUsbIo
{
    UsbPrinterDevice Resolve(string preferredPath);
    void Write(string path, byte[] data);
    LptStatus? Status(string path);
    bool SoftReset(string path);
    /// <summary>Software unplug/replug of the adapter. Returns a short note on what happened.</summary>
    string Replug(string preferredPath);
    bool AbortRequested { get; }
    void BeginJob();
}

public class WindowsUsbIo : IUsbIo
{
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(20);
    public UsbPrinterDevice Resolve(string preferredPath) => DirectUsb.Resolve(preferredPath);
    public void Write(string path, byte[] data) => DirectUsb.Write(path, data, StallTimeout);
    public LptStatus? Status(string path) => DirectUsb.GetStatus(path);
    public bool SoftReset(string path) { bool ok = DirectUsb.SoftReset(path); Thread.Sleep(1500); return ok; }
    public string Replug(string preferredPath) => AdapterReset.Replug(preferredPath);
    public bool AbortRequested => DirectUsb.AbortRequested;
    public void BeginJob() => DirectUsb.BeginJob();
}

/// <summary>
/// Sends EPL2 straight to the adapter. If the adapter wedges (the failure that used to need a manual unplug/replug)
/// it heals itself: 1) USB soft reset and retry, 2) software unplug/replug of the adapter and retry.
/// A retry only happens when the adapter accepted none of the label, so a label is never printed twice or half-merged.
/// </summary>
public class DirectUsbBackend : IPrintBackend
{
    readonly IUsbIo _io;
    public DirectUsbBackend() : this(new WindowsUsbIo()) { }
    public DirectUsbBackend(IUsbIo io) { _io = io; }

    public SendResult SendLabel(AppSettings st, string docName, Imaging.LabelRaster raster, int copies)
        => SendRawEpl(st, docName, Epl.Epl2Builder.BuildRasterJob(raster, st, copies));

    public SendResult SendRawEpl(AppSettings st, string docName, byte[] epl)
    {
        _io.BeginJob();
        var dev = _io.Resolve(st.DirectDevicePath);
        var recovered = new List<string>();
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                _io.Write(dev.Path, epl);
                if (recovered.Count > 0) Log.Info($"Printed after automatic recovery ({string.Join(", then ", recovered)})");
                var how = recovered.Count == 0 ? "" : $" (after {string.Join(" and ", recovered)})";
                return new SendResult(0, $"Sent {epl.Length:N0} bytes of EPL2 directly to {dev.Name}{how}");
            }
            catch (UsbWriteException ex) when (ex.Recoverable)
            {
                var status = _io.Status(dev.Path);
                Log.Warn($"USB write failed on attempt {attempt + 1}: {ex.Fault}, {ex.BytesSent:N0} of {epl.Length:N0} bytes accepted, port status {(status?.ToString() ?? "unreadable")}: {ex.Message}");

                if (ex.BytesSent > 0)
                {
                    // Part of the label reached the printer; resending could merge with it. Unstick the adapter, then let the user decide.
                    _io.SoftReset(dev.Path);
                    throw new PrintException("The adapter stopped partway through the label.", "RetroLabel reset the adapter. Turn the printer off and on to clear the partial label, then press Reprint." + StatusHint(status));
                }
                if (_io.AbortRequested) throw new PrintException("Stopped by you.", "Nothing was sent to the printer.");
                if (attempt == 0)
                {
                    Log.Info("Recovery 1/2: USB soft reset of the adapter");
                    _io.SoftReset(dev.Path);
                    recovered.Add("resetting the adapter");
                }
                else if (attempt == 1)
                {
                    Log.Info("Recovery 2/2: software unplug/replug of the adapter");
                    var note = _io.Replug(st.DirectDevicePath);
                    Log.Info("Replug: " + note);
                    recovered.Add("restarting the USB adapter");
                }
                else
                {
                    throw new PrintException("The printer still won't take data, even after RetroLabel reset and restarted the USB adapter.",
                        StatusHint(status, always: true) + " If the light is green, unplug and replug the StarTech adapter (try a rear USB port, not a hub) and press Reprint.");
                }
                if (_io.AbortRequested) throw new PrintException("Stopped by you.", "Nothing was sent to the printer.");
                try { dev = _io.Resolve(st.DirectDevicePath); }
                catch (PrintException) when (attempt == 1)
                {
                    throw new PrintException("RetroLabel restarted the USB adapter, but Windows hasn't found it again yet.", "Wait a few seconds and press Reprint. If it still isn't found, unplug and replug the StarTech adapter.");
                }
            }
        }
    }

    static string StatusHint(LptStatus? s, bool always = false)
    {
        if (s?.Problem is string p) return $" The printer reports it is {p}.";
        return always ? " Check the printer's light: it should be solid green, with labels loaded and the head latched." : "";
    }
}
