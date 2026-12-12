using LarisVMS.Core.Enums;

namespace LarisVMS.Node;

/// <summary>
/// Probes this node's own hardware for which AI-detection accelerators are actually present —
/// object detection plan decision 2's local half of accelerator resolution, mirroring
/// FfmpegCapabilityProber's own shape exactly: probe once at node startup, cache, report on every
/// heartbeat via Node.DetectedAcceleratorsJson, never itself the thing a node acts on (see
/// AccelSelection for how the node's own resolved value actually gets used — always its own
/// freshest local probe, never a value fetched back from the server).
///
/// GPU vendor is read from Win32_VideoController (WMI) on Windows, and on Linux from the PCI vendor
/// ID of each display device under /sys/class/drm (plus /proc/driver/nvidia, for an NVIDIA card whose
/// driver registers no DRM device). This reports which
/// vendor's display adapter is present, a reasonable proxy for "an execution provider for that
/// vendor is worth trying," but not a guarantee one will actually bind — Nvidia's CUDA path still
/// needs cuDNN discoverable, Intel/AMD's OpenVINO/DirectML paths need their own runtime
/// prerequisites this probe doesn't verify (the same caveat EngineFactory's own PrependToPath doc
/// comment already makes about cuDNN/TensorRT specifically — detected hardware is a necessary, not
/// sufficient, signal).
/// </summary>
public static class AccelCapabilityProber
{
    /// <summary>Never throws — a probe failure (WMI unavailable, non-Windows, permissions) just
    /// means this node reports no detected accelerators this run, the same "capability detection
    /// failing must not be able to stop the node from starting" stance FfmpegCapabilityProber's own
    /// doc comment already takes.</summary>
    public static Task<IReadOnlyList<AiAccelerator>> ProbeAsync()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var found = ParseAccelerators(QueryVideoControllerNames()).ToList();
                if (SafeQuery(HasWindowsIntelNpu)) found.Add(AiAccelerator.IntelNpu);
                return Task.FromResult<IReadOnlyList<AiAccelerator>>(found);
            }
            if (OperatingSystem.IsLinux())
            {
                var found = ParseAccelerators(QueryLinuxGpuVendors("/sys/class/drm", "/proc/driver/nvidia")).ToList();
                // Separately guarded: a module probe failing must not lose the GPUs already found.
                try { found.AddRange(QueryLinuxModules("/dev", "/sys")); }
                catch { /* no modules reported this run */ }
                return Task.FromResult<IReadOnlyList<AiAccelerator>>(found);
            }
            return Task.FromResult<IReadOnlyList<AiAccelerator>>([]);
        }
        catch
        {
            return Task.FromResult<IReadOnlyList<AiAccelerator>>([]);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<string> QueryVideoControllerNames()
    {
        using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
        var names = new List<string>();
        foreach (var obj in searcher.Get())
        {
            if (obj["Name"] is string name && !string.IsNullOrWhiteSpace(name)) names.Add(name);
        }
        return names;
    }

    /// <summary>Vendor names (in the same form WMI gives, so <see cref="ParseAccelerators"/> reads
    /// them unchanged) for each GPU under <paramref name="drmRoot"/>: every <c>cardN</c> entry's
    /// <c>device/vendor</c> file holds the PCI vendor ID. Connector entries (<c>card0-HDMI-A-1</c>) are
    /// skipped. Parameters are folders so tests can point them at a fake tree.</summary>
    internal static List<string> QueryLinuxGpuVendors(string drmRoot, string nvidiaProcDir)
    {
        var names = new List<string>();
        if (Directory.Exists(drmRoot))
        {
            foreach (var card in Directory.EnumerateFileSystemEntries(drmRoot, "card*"))
            {
                var name = Path.GetFileName(card);
                if (name.Contains('-')) continue;
                var vendorFile = Path.Combine(card, "device", "vendor");
                string vendor;
                try { vendor = File.ReadAllText(vendorFile).Trim(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (VendorName(vendor) is { } vendorName) names.Add(vendorName);
            }
        }
        if (Directory.Exists(nvidiaProcDir) && !names.Contains("NVIDIA")) names.Add("NVIDIA");
        return names;
    }

    /// <summary>Google Coral USB accelerator IDs: as it first enumerates (no firmware yet), and as it
    /// re-enumerates once libedgetpu has loaded its firmware. Both mean a Coral is plugged in.</summary>
    internal static readonly (string Vendor, string Product)[] CoralUsbIds = [("1a6e", "089a"), ("18d1", "9302")];

    /// <summary>AI accelerator modules on Linux, from device nodes and sysfs. Roots are parameters so
    /// tests can point them at a fake tree.
    /// <list type="bullet">
    /// <item>Coral PCIe/M.2: <c>/dev/apex_N</c> (the gasket/apex driver).</item>
    /// <item>Coral USB: a USB device with one of <see cref="CoralUsbIds"/> under <c>/sys/bus/usb/devices</c>.</item>
    /// <item>Hailo-8/8L: <c>/dev/hailoN</c> (hailort-pcie-driver).</item>
    /// <item>Intel NPU: <c>/dev/accel/accelN</c> whose driver is <c>intel_vpu</c>.</item>
    /// <item>Rockchip NPU: <c>/dev/rknpu</c>, or the rknpu entry in <c>/sys/kernel/debug</c>.</item>
    /// </list></summary>
    internal static List<AiAccelerator> QueryLinuxModules(string devRoot, string sysRoot)
    {
        var found = new List<AiAccelerator>();

        var hasApex = Directory.Exists(devRoot) && Directory.EnumerateFileSystemEntries(devRoot, "apex_*").Any();
        if (hasApex || HasCoralUsb(Path.Combine(sysRoot, "bus", "usb", "devices"))) found.Add(AiAccelerator.EdgeTpu);

        if (Directory.Exists(devRoot) && Directory.EnumerateFileSystemEntries(devRoot, "hailo*").Any())
            found.Add(AiAccelerator.Hailo);

        if (HasIntelNpu(Path.Combine(devRoot, "accel"), Path.Combine(sysRoot, "class", "accel")))
            found.Add(AiAccelerator.IntelNpu);

        if (File.Exists(Path.Combine(devRoot, "rknpu")) || Directory.Exists(Path.Combine(devRoot, "rknpu"))
            || Directory.Exists(Path.Combine(sysRoot, "kernel", "debug", "rknpu")))
            found.Add(AiAccelerator.Rknn);

        return found;
    }

    private static bool HasCoralUsb(string usbDevices)
    {
        if (!Directory.Exists(usbDevices)) return false;
        foreach (var device in Directory.EnumerateFileSystemEntries(usbDevices))
        {
            var vendor = ReadTrimmed(Path.Combine(device, "idVendor"));
            var product = ReadTrimmed(Path.Combine(device, "idProduct"));
            if (vendor is null || product is null) continue;
            if (CoralUsbIds.Any(id => id.Vendor.Equals(vendor, StringComparison.OrdinalIgnoreCase)
                                      && id.Product.Equals(product, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    /// <summary>An accel device bound to the intel_vpu driver. The driver is the name of the
    /// <c>device/driver</c> link's target; in a fake test tree it can also be a plain folder or a
    /// <c>driver</c> text file naming it.</summary>
    private static bool HasIntelNpu(string devAccel, string sysClassAccel)
    {
        if (!Directory.Exists(devAccel)) return false;
        foreach (var node in Directory.EnumerateFileSystemEntries(devAccel, "accel*"))
        {
            var driverPath = Path.Combine(sysClassAccel, Path.GetFileName(node), "device", "driver");
            string? driver = null;
            try
            {
                var info = new DirectoryInfo(driverPath);
                if (info.LinkTarget is { } target) driver = Path.GetFileName(target.TrimEnd('/', '\\'));
                else if (info.Exists) driver = info.Name;
                else driver = ReadTrimmed(driverPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (string.Equals(driver, "intel_vpu", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string? ReadTrimmed(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool SafeQuery(Func<bool> query)
    {
        try { return query(); }
        catch { return false; }
    }

    /// <summary>Intel NPU on Windows: the "Intel(R) AI Boost" device (Core Ultra), from WMI.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool HasWindowsIntelNpu()
    {
        using var searcher = new System.Management.ManagementObjectSearcher(
            "SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%AI Boost%' OR Name LIKE '%Intel% NPU%'");
        return searcher.Get().Count > 0;
    }

    /// <summary>PCI vendor ID ("0x10de") to the vendor name WMI would report.</summary>
    internal static string? VendorName(string pciVendorId) => pciVendorId.ToLowerInvariant() switch
    {
        "0x10de" => "NVIDIA",
        "0x8086" => "Intel",
        "0x1002" or "0x1022" => "AMD",
        _ => null,
    };

    /// <summary>Pure parsing, extracted so it's testable without touching WMI — same
    /// internal-for-testability pattern FfmpegCapabilityProber.ParseEncodersOutput uses (public
    /// here rather than internal, since there's no ByteTrack-style encapsulation reason to hide
    /// it). A machine can report more than one vendor (an Intel iGPU alongside a discrete NVIDIA
    /// card is common), which is exactly why AccelSelection's own Auto priority order exists —
    /// this just reports everything actually present.</summary>
    public static IReadOnlyList<AiAccelerator> ParseAccelerators(IReadOnlyList<string> videoControllerNames)
    {
        var result = new List<AiAccelerator>();
        if (videoControllerNames.Any(n => n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))
            result.Add(AiAccelerator.Nvidia);
        if (videoControllerNames.Any(n => n.Contains("Intel", StringComparison.OrdinalIgnoreCase)))
            result.Add(AiAccelerator.Intel);
        if (videoControllerNames.Any(n => n.Contains("AMD", StringComparison.OrdinalIgnoreCase) || n.Contains("Radeon", StringComparison.OrdinalIgnoreCase)))
            result.Add(AiAccelerator.Amd);
        return result;
    }
}
