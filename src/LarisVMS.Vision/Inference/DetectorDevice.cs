namespace LarisVMS.Vision.Inference;

/// <summary>
/// What runs object detection: ONNX Runtime (on whichever <see cref="VisionBackend"/> was resolved),
/// or an AI accelerator module with its own native runtime. Kept separate from
/// <see cref="VisionBackend"/>, which stays ONNX-Runtime-only: faces (and anything else using ONNX
/// Runtime) keep running on that backend even when detection runs on a module.
/// </summary>
public enum DetectorDevice
{
    Ort = 0,
    /// <summary>Google Coral Edge TPU (USB or PCIe/M.2): TFLite + libedgetpu, <c>*_edgetpu.tflite</c> models.</summary>
    EdgeTpu = 1,
    /// <summary>Hailo-8 / Hailo-8L: HailoRT, <c>.hef</c> models.</summary>
    Hailo = 2,
    /// <summary>Rockchip NPU: librknnrt, <c>.rknn</c> models. Experimental.</summary>
    Rknn = 3,
}

public static class DetectorDevices
{
    /// <summary>Vision__DetectorDevice to a device: "edgetpu", "hailo", "rknn"; anything else
    /// (null, "", "ort", unknown) is ONNX Runtime.</summary>
    public static DetectorDevice Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "edgetpu" or "coral" => DetectorDevice.EdgeTpu,
        "hailo" => DetectorDevice.Hailo,
        "rknn" => DetectorDevice.Rknn,
        _ => DetectorDevice.Ort,
    };

    /// <summary>The model file extension each device runs.</summary>
    public static string ModelExtension(DetectorDevice device) => device switch
    {
        DetectorDevice.EdgeTpu => ".tflite",
        DetectorDevice.Hailo => ".hef",
        DetectorDevice.Rknn => ".rknn",
        _ => ".onnx",
    };

    /// <summary>Display name for logs and the /backend report.</summary>
    public static string DisplayName(DetectorDevice device) => device switch
    {
        DetectorDevice.EdgeTpu => "Coral Edge TPU",
        DetectorDevice.Hailo => "Hailo",
        DetectorDevice.Rknn => "Rockchip NPU",
        _ => "ONNX Runtime",
    };
}
