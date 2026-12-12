using LarisVMS.Core.Enums;
using LarisVMS.Node;

namespace LarisVMS.Tests;

/// <summary>AI accelerator modules (Intel NPU, Coral, Hailo, RKNN): Auto never picks one, an explicit
/// choice needs that device detected, and the Vision Service is started with the right settings —
/// detection on the module, faces on an ONNX Runtime fallback.</summary>
public class AcceleratorModuleSelectionTests
{
    [Fact]
    public void AutoIgnoresModulesEvenWhenTheyAreTheOnlyThingFound()
    {
        Assert.Null(AccelSelection.Choose(AiAccelerator.Auto, [AiAccelerator.EdgeTpu, AiAccelerator.Hailo, AiAccelerator.IntelNpu]));
        Assert.Equal(AiAccelerator.Intel, AccelSelection.Choose(AiAccelerator.Auto, [AiAccelerator.EdgeTpu, AiAccelerator.Intel]));
    }

    [Theory]
    [InlineData(AiAccelerator.IntelNpu)]
    [InlineData(AiAccelerator.EdgeTpu)]
    [InlineData(AiAccelerator.Hailo)]
    [InlineData(AiAccelerator.Rknn)]
    public void AnExplicitModuleNeedsThatDeviceDetected(AiAccelerator module)
    {
        Assert.Equal(module, AccelSelection.Choose(module, [module]));
        Assert.Null(AccelSelection.Choose(module, [AiAccelerator.Nvidia]));
        Assert.Null(AccelSelection.Choose(module, []));
    }

    [Fact]
    public void TheRefinementBranchesStillNeedTheirVendor()
    {
        Assert.Equal(AiAccelerator.TensorRt, AccelSelection.Choose(AiAccelerator.TensorRt, [AiAccelerator.Nvidia]));
        Assert.Null(AccelSelection.Choose(AiAccelerator.TensorRt, [AiAccelerator.Intel]));
        Assert.Equal(AiAccelerator.OpenVino, AccelSelection.Choose(AiAccelerator.OpenVino, [AiAccelerator.Intel]));
        Assert.Null(AccelSelection.Choose(AiAccelerator.OpenVino, [AiAccelerator.Nvidia]));
        Assert.Null(AccelSelection.Choose(AiAccelerator.MIGraphX, [AiAccelerator.Amd]));
    }

    [Fact]
    public void FacesFallBackToTheBestGpuElseCpu()
    {
        Assert.Equal(AiAccelerator.Nvidia, AccelSelection.ChooseOrtFallback([AiAccelerator.EdgeTpu, AiAccelerator.Nvidia, AiAccelerator.Intel]));
        Assert.Equal(AiAccelerator.Cpu, AccelSelection.ChooseOrtFallback([AiAccelerator.EdgeTpu]));
    }

    [Fact]
    public void ACoralRunsDetectionThereAndFacesOnTheGpu()
    {
        var launch = AccelSelection.LaunchFor(AiAccelerator.EdgeTpu, [AiAccelerator.EdgeTpu, AiAccelerator.Nvidia]);

        Assert.Equal("edgetpu", launch.DetectorDevice);
        Assert.Equal(AiAccelerator.Nvidia, launch.OrtAccelerator);
        Assert.False(launch.EnableTensorRt);
        Assert.Null(launch.OpenVinoDevice);
    }

    [Fact]
    public void AHailoWithoutAGpuKeepsFacesOnTheCpu()
    {
        var launch = AccelSelection.LaunchFor(AiAccelerator.Hailo, [AiAccelerator.Hailo]);

        Assert.Equal("hailo", launch.DetectorDevice);
        Assert.Equal(AiAccelerator.Cpu, launch.OrtAccelerator);
    }

    [Fact]
    public void TheIntelNpuIsOpenVinoOnItsNpuDevice()
    {
        var launch = AccelSelection.LaunchFor(AiAccelerator.IntelNpu, [AiAccelerator.IntelNpu, AiAccelerator.Intel]);

        Assert.Equal(AiAccelerator.OpenVino, launch.OrtAccelerator);
        Assert.Equal("openvino", launch.BackendOverride);
        Assert.Equal("NPU", launch.OpenVinoDevice);
        Assert.Null(launch.DetectorDevice);
    }

    [Fact]
    public void GpuChoicesLaunchAsBefore()
    {
        Assert.Equal(new VisionLaunch(AiAccelerator.TensorRt, EnableTensorRt: true), AccelSelection.LaunchFor(AiAccelerator.TensorRt, [AiAccelerator.Nvidia]));
        Assert.Equal(new VisionLaunch(AiAccelerator.OpenVino, BackendOverride: "openvino"), AccelSelection.LaunchFor(AiAccelerator.OpenVino, [AiAccelerator.Intel]));
        Assert.Equal(new VisionLaunch(AiAccelerator.Nvidia), AccelSelection.LaunchFor(AiAccelerator.Nvidia, [AiAccelerator.Nvidia]));
    }
}

/// <summary>Linux probing of AI accelerator modules, against a fake /dev and /sys tree.</summary>
public sealed class AcceleratorModuleProberTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "larisvms-npu-" + Guid.NewGuid().ToString("N"));
    private string Dev => Path.Combine(_root, "dev");
    private string Sys => Path.Combine(_root, "sys");

    public AcceleratorModuleProberTests()
    {
        Directory.CreateDirectory(Dev);
        Directory.CreateDirectory(Sys);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private void Touch(params string[] parts)
    {
        var path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    private void AddUsb(string name, string vendor, string product)
    {
        var device = Path.Combine(Sys, "bus", "usb", "devices", name);
        Directory.CreateDirectory(device);
        File.WriteAllText(Path.Combine(device, "idVendor"), vendor + "\n");
        File.WriteAllText(Path.Combine(device, "idProduct"), product + "\n");
    }

    [Fact]
    public void NothingFoundOnAPlainMachine()
    {
        AddUsb("1-1", "046d", "c52b"); // a keyboard receiver
        Assert.Empty(AccelCapabilityProber.QueryLinuxModules(Dev, Sys));
    }

    [Theory]
    [InlineData("1a6e", "089a")] // before its firmware loads
    [InlineData("18d1", "9302")] // after
    public void ACoralUsbIsFoundUnderEitherId(string vendor, string product)
    {
        AddUsb("2-1", vendor, product);
        Assert.Equal([AiAccelerator.EdgeTpu], AccelCapabilityProber.QueryLinuxModules(Dev, Sys));
    }

    [Fact]
    public void PcieCoralHailoAndRockchipAreFoundByTheirDeviceNodes()
    {
        Touch("dev", "apex_0");
        Touch("dev", "hailo0");
        Touch("dev", "rknpu");

        Assert.Equal([AiAccelerator.EdgeTpu, AiAccelerator.Hailo, AiAccelerator.Rknn], AccelCapabilityProber.QueryLinuxModules(Dev, Sys));
    }

    [Fact]
    public void AnAccelDeviceCountsAsAnIntelNpuOnlyWithTheIntelVpuDriver()
    {
        Touch("dev", "accel", "accel0");
        Directory.CreateDirectory(Path.Combine(Sys, "class", "accel", "accel0", "device", "driver"));
        Assert.Empty(AccelCapabilityProber.QueryLinuxModules(Dev, Sys)); // the driver folder is named "driver"

        Directory.Delete(Path.Combine(Sys, "class", "accel", "accel0", "device", "driver"));
        File.WriteAllText(Path.Combine(Sys, "class", "accel", "accel0", "device", "driver"), "intel_vpu");
        Assert.Equal([AiAccelerator.IntelNpu], AccelCapabilityProber.QueryLinuxModules(Dev, Sys));
    }
}
