using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LabelPrinter.Core.Printing;

/// <summary>
/// Software equivalent of unplugging and replugging the USB-to-parallel adapter.
///
/// Restarting a USB device needs administrator rights, so the installer registers a scheduled task
/// ("\RetroLabel\Reset USB adapter") that runs "RetroLabel.exe --reset-adapter" as SYSTEM and that signed-in users may
/// start. The app starts that task on demand: no UAC prompt, works for phone jobs while nobody is at the PC.
/// If the task is missing, it falls back to a one-time UAC prompt.
///
/// The elevated side power-cycles the adapter's USB port on its hub (closest to a physical replug); if the hub refuses,
/// it restarts the device with pnputil. Only USB printer-class devices are touched.
/// </summary>
public static class AdapterReset
{
    public const string TaskName = @"\RetroLabel\Reset USB adapter";
    public const string ResetArg = "--reset-adapter";
    public const string RegisterArg = "--register-reset-task";
    public const string UnregisterArg = "--unregister-reset-task";

    // ---------------------------------------------------------------- unelevated side (the app)

    /// <summary>Ask for an adapter restart and wait for Windows to bring it back. Returns a note for the log.</summary>
    public static string Replug(string preferredPath)
    {
        if (!OperatingSystem.IsWindows()) return "not Windows";
        string how;
        if (RunHidden("schtasks.exe", $"/Run /TN \"{TaskName}\"", 15000) == 0) how = "via the RetroLabel reset task";
        else
        {
            var exe = Environment.ProcessPath;
            if (exe == null || !Path.GetFileName(exe).Equals("RetroLabel.exe", StringComparison.OrdinalIgnoreCase))
                return "reset task not installed and no RetroLabel.exe to elevate";
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe, ResetArg) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
                if (p == null || !p.WaitForExit(60000)) return "UAC prompt not answered";
                how = "via a UAC prompt (reinstall RetroLabel to skip the prompt next time)";
            }
            catch (Exception ex) { return "could not elevate: " + ex.Message; }
        }
        // The port cycle makes the device vanish and come back; give it time, then wait until it opens again.
        Thread.Sleep(4000);
        var until = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < until)
        {
            try { var d = DirectUsb.Resolve(preferredPath); if (DirectUsb.GetStatus(d.Path) != null) return $"restarted {how}; adapter is back"; }
            catch (PrintException) { }
            Thread.Sleep(1000);
        }
        return $"restart requested {how}, but the adapter did not come back within 24 s";
    }

    static int RunHidden(string file, string args, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p == null) return -1;
            p.StandardOutput.ReadToEndAsync(); p.StandardError.ReadToEndAsync();
            return p.WaitForExit(timeoutMs) ? p.ExitCode : -1;
        }
        catch { return -1; }
    }

    // ---------------------------------------------------------------- elevated side (--reset-adapter, runs as SYSTEM)

    [DllImport("cfgmgr32.dll")] static extern int CM_Get_Parent(out int parent, int devInst, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID(int devInst, char[] buffer, int len, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_DevNode_Registry_Property(int devInst, int prop, out int type, byte[] buf, ref int len, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, int index, ref IfData d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref IfData d, IntPtr detail, int size, out int required, ref DirectUsb.SP_DEVINFO_DATA info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [StructLayout(LayoutKind.Sequential)] struct IfData { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    static Guid UsbHubGuid = new("f18a0e88-c30c-11d0-8815-00a0c906bed8");   // GUID_DEVINTERFACE_USB_HUB
    const uint IOCTL_USB_HUB_CYCLE_PORT = 0x220444;
    const int CM_DRP_ADDRESS = 0x1D;   // = SPDRP_ADDRESS + 1: for a USB device, its port number on the parent hub

    static string LogFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RetroLabel", "adapter-reset.log");
    static void ElevatedLog(string m)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
            if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 200_000) File.Move(LogFile, LogFile + ".old", true);
            File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {m}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>Entry point for "--reset-adapter". Exit code 0 = at least one adapter was restarted.</summary>
    public static int RunElevated()
    {
        var all = DirectUsb.Enumerate();
        var targets = all.Where(r => r.Device.LooksLikeZebra || r.Device.Name.Contains("1284") || r.Device.Name.Contains("Prolific", StringComparison.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0 && all.Count == 1) targets = all;
        if (targets.Count == 0) { ElevatedLog($"No adapter to reset ({all.Count} USB printer device(s) present)."); return 3; }
        int ok = 0;
        foreach (var t in targets)
        {
            // Walk up from the printer interface's device node to the node that sits directly on a USB hub port.
            int node = t.DevInst, depth = 0;
            string? hubPath = null;
            while (depth++ < 4 && CM_Get_Parent(out int parent, node, 0) == 0)
            {
                hubPath = HubInterfacePath(parent);
                if (hubPath != null) break;
                node = parent;
            }
            var id = DeviceId(node);
            int port = PortNumber(node);
            string why = hubPath == null ? "no parent USB hub found" : port <= 0 ? "port number unknown" : "";
            if (why == "" && CyclePort(hubPath!, port, out why)) { ElevatedLog($"Cycled hub port {port} for {t.Device.Name} [{id}]"); ok++; continue; }
            ElevatedLog($"Hub port cycle not done for {id} (port {port}): {why}; trying pnputil");
            if (id != null)
            {
                int rc = RunHidden(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), $"/restart-device \"{id}\"", 60000);
                ElevatedLog($"pnputil /restart-device {id} -> exit {rc}");
                if (rc == 0 || rc == 3010) ok++;
            }
        }
        return ok > 0 ? 0 : 1;
    }

    static string? HubInterfacePath(int devInst)
    {
        var set = SetupDiGetClassDevs(ref UsbHubGuid, IntPtr.Zero, IntPtr.Zero, 0x12);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new IfData { cbSize = Marshal.SizeOf<IfData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref UsbHubGuid, i, ref d)) return null;
                var info = new DirectUsb.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<DirectUsb.SP_DEVINFO_DATA>() };
                SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out int need, ref info);
                if (need <= 0 || info.DevInst != devInst) continue;
                var buf = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    return SetupDiGetDeviceInterfaceDetail(set, ref d, buf, need, out _, ref info) ? Marshal.PtrToStringUni(buf + 4) : null;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    static string? DeviceId(int devInst)
    {
        var b = new char[400];
        return CM_Get_Device_ID(devInst, b, b.Length, 0) == 0 ? new string(b).TrimEnd('\0') : null;
    }

    static int PortNumber(int devInst)
    {
        var b = new byte[4]; int len = 4;
        return CM_Get_DevNode_Registry_Property(devInst, CM_DRP_ADDRESS, out _, b, ref len, 0) == 0 && len == 4 ? BitConverter.ToInt32(b, 0) : 0;
    }

    static bool CyclePort(string hubPath, int port, out string why)
    {
        using var h = DirectUsb.CreateFile(hubPath, DirectUsb.GENERIC_WRITE, DirectUsb.SHARE_RW, IntPtr.Zero, DirectUsb.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) { why = $"open hub error {Marshal.GetLastWin32Error()}"; return false; }
        var p = new byte[8];
        BitConverter.GetBytes(port).CopyTo(p, 0);   // USB_CYCLE_PORT_PARAMS { ULONG ConnectionIndex; ULONG StatusReturned; }
        if (!DirectUsb.DeviceIoControl(h, IOCTL_USB_HUB_CYCLE_PORT, p, 8, p, 8, out _, IntPtr.Zero)) { why = $"error {Marshal.GetLastWin32Error()}"; return false; }
        why = "";
        return true;
    }

    // ---------------------------------------------------------------- installer helpers (run elevated by the installer)

    /// <summary>"--register-reset-task": create the SYSTEM task that any signed-in user may start (read + execute only).</summary>
    public static int RegisterTask()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No process path");
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>RetroLabel LP2443</Author>
                <Description>Lets RetroLabel restart its USB-to-parallel printer adapter (the same as unplugging and replugging it) when the adapter stops responding, without a UAC prompt. Only USB printer-class devices are touched.</Description>
                <SecurityDescriptor>D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;AU)</SecurityDescriptor>
              </RegistrationInfo>
              <Triggers />
              <Principals><Principal id="Author"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT2M</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{System.Security.SecurityElement.Escape(exe)}</Command><Arguments>{ResetArg}</Arguments></Exec></Actions>
            </Task>
            """;
        var tmp = Path.Combine(Path.GetTempPath(), $"retrolabel-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tmp, xml, Encoding.Unicode);
            return RunHidden("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{tmp}\" /F", 30000);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    public static int UnregisterTask() => RunHidden("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F", 30000);
}
