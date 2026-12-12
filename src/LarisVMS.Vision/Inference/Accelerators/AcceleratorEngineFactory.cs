using Microsoft.Extensions.Logging;

namespace LarisVMS.Vision.Inference.Accelerators;

/// <summary>Builds the <see cref="AcceleratorEngine"/> for an accelerator model: the runtime for its
/// device, shared per device and model (<see cref="SharedAcceleratorRuntimes"/>), behind that device's
/// <see cref="DeviceScheduler"/>. One device of each kind per node for now (the first Coral libedgetpu
/// finds, Hailo's default virtual device, the board's NPU).</summary>
public static class AcceleratorEngineFactory
{
    public static IDetectionEngine Create(AcceleratorModel model, InferenceProfile profile, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger<AcceleratorEngine>();
        return model.Device switch
        {
            DetectorDevice.EdgeTpu => new AcceleratorEngine(model, profile, "edgetpu:0", () =>
            {
                var runtime = new EdgeTpuRuntime(model.Path, device: "");
                if (!model.Path.Contains("edgetpu", StringComparison.OrdinalIgnoreCase))
                    logger.LogWarning("Model {Model} has no \"edgetpu\" in its name — if it wasn't compiled with edgetpu_compiler, " +
                        "it runs on the CPU, not the Coral.", model.Name);
                return runtime;
            }, logger),
            DetectorDevice.Hailo => new AcceleratorEngine(model, profile, "hailo:0",
                () => new HailoRuntime([model.Path], profile.NetworkWidth, profile.NetworkHeight), logger),
            DetectorDevice.Rknn => new AcceleratorEngine(model, profile, "rknn:0", () => new RknnRuntime(model.Path), logger),
            _ => throw new ArgumentOutOfRangeException(nameof(model), model.Device, "Not an AI accelerator module."),
        };
    }
}
