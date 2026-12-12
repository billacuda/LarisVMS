using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace LarisVMS.Vision.Inference.Accelerators;

/// <summary>How an accelerator model's raw outputs become detections.</summary>
public enum AcceleratorDecoder
{
    /// <summary>TFLite <c>TFLite_Detection_PostProcess</c> (SSD / EfficientDet-Lite): boxes
    /// <c>[1,N,4]</c> ymin,xmin,ymax,xmax normalized, classes <c>[1,N]</c>, scores <c>[1,N]</c>, count <c>[1]</c>.
    /// NMS already done in the model.</summary>
    TfLiteSsd,

    /// <summary>Ultralytics-style YOLO head <c>[1, 4+nc, N]</c> (or its transpose), boxes cx,cy,w,h in
    /// input pixels or normalized 0-1 (detected). Class-aware NMS here. YOLOv8/11 Edge TPU exports.</summary>
    Yolo,

    /// <summary>HailoRT on-chip NMS output (HAILO_NMS_BY_CLASS, float32): per class a count, then that
    /// many <c>y_min,x_min,y_max,x_max,score</c>, normalized.</summary>
    HailoNms,

    /// <summary>Rockchip rknn_model_zoo YOLOv8 head: per stride a box branch <c>[1,64,h,w]</c> (DFL, 4 sides
    /// x 16 bins) and a class branch <c>[1,nc,h,w]</c> (optionally a score-sum branch <c>[1,1,h,w]</c>).</summary>
    RknnYolo,
}

/// <summary>One detection model for an AI accelerator module: the file, the square input size the
/// pipeline must scale frames to, the decoder, labels (a <c>"n/a"</c> label is a gap in the class map
/// and is never reported) and the input channel order.</summary>
public sealed record AcceleratorModel(
    string Name,
    DetectorDevice Device,
    string Path,
    int InputSize,
    AcceleratorDecoder Decoder,
    IReadOnlyList<string> Labels,
    bool Rgb = true,
    int MaxDetections = 100);

/// <summary>The 90-slot COCO label map TFLite/TensorFlow Object Detection API models use: the 80 COCO
/// classes at their original category ids, <c>"n/a"</c> in the ten unused slots. The names match
/// <see cref="DFineLabels.YoloXCoco"/>, so CocoCategoryMap maps them the same way.</summary>
public static class Coco90Labels
{
    public const string Gap = "n/a";

    public static readonly IReadOnlyList<string> All =
    [
        "person", "bicycle", "car", "motorcycle", "airplane", "bus", "train", "truck", "boat", "traffic light",
        "fire hydrant", Gap, "stop sign", "parking meter", "bench", "bird", "cat", "dog", "horse", "sheep",
        "cow", "elephant", "bear", "zebra", "giraffe", Gap, "backpack", "umbrella", Gap, Gap,
        "handbag", "tie", "suitcase", "frisbee", "skis", "snowboard", "sports ball", "kite", "baseball bat", "baseball glove",
        "skateboard", "surfboard", "tennis racket", "bottle", Gap, "wine glass", "cup", "fork", "knife", "spoon",
        "bowl", "banana", "apple", "sandwich", "orange", "broccoli", "carrot", "hot dog", "pizza", "donut",
        "cake", "chair", "couch", "potted plant", "bed", Gap, "dining table", Gap, Gap, "toilet",
        Gap, "tv", "laptop", "mouse", "remote", "keyboard", "cell phone", "microwave", "oven", "toaster",
        "sink", "refrigerator", Gap, "book", "clock", "vase", "scissors", "teddy bear", "hair drier", "toothbrush",
    ];
}

/// <summary>
/// The built-in model for each module (downloaded from the server through the node's model proxy,
/// SHA-pinned in DetectionModelDistributor) and the drop-in models found in the models folder.
/// </summary>
public static class AcceleratorModelCatalog
{
    /// <summary>The server's model family and variant for a device's built-in model, plus its cached
    /// file name — null for a device with no built-in model. Only the Coral has one: Hailo and RKNN
    /// run a model the user drops into the models folder (Hailo's ready-made Model Zoo HEFs are YOLO
    /// variants under GPL-3.0 upstream, so none is fetched).</summary>
    public sealed record BuiltIn(string Family, string Variant, string FileName, int InputSize,
        AcceleratorDecoder Decoder, IReadOnlyList<string> Labels, string DisplayName);

    public static BuiltIn? BuiltInFor(DetectorDevice device) => device switch
    {
        DetectorDevice.EdgeTpu => new BuiltIn("edgetpu", "ssdlite_mobiledet", "ssdlite_mobiledet_coco_qat_postprocess_edgetpu.tflite",
            320, AcceleratorDecoder.TfLiteSsd, Coco90Labels.All, "SSDLite MobileDet (COCO)"),
        _ => null,
    };

    /// <summary>For a device with no built-in model and no model named: the one usable drop-in model,
    /// so dropping a single <c>.hef</c> and its sidecar into the models folder just works. Null with
    /// <paramref name="error"/> when there are none or several (then one has to be picked as the
    /// node's Custom model).</summary>
    public static AcceleratorModel? OnlyUsable(
        IReadOnlyList<(AcceleratorModel? Model, string Name, IReadOnlyList<string> Problems)> scanned,
        DetectorDevice device, string modelsDirectory, out string? error)
    {
        var usable = scanned.Where(s => s.Model is not null).Select(s => s.Model!).ToList();
        error = usable.Count switch
        {
            1 => null,
            0 => $"The {DetectorDevices.DisplayName(device)} has no built-in model: put a {DetectorDevices.ModelExtension(device)} model " +
                 $"and its .json sidecar in {modelsDirectory}." +
                 (scanned.Count > 0 ? $" Found but not usable: {string.Join("; ", scanned.Select(s => $"{s.Name} ({string.Join(" ", s.Problems)})"))}" : ""),
            _ => $"Several {DetectorDevices.DisplayName(device)} models are in {modelsDirectory} ({string.Join(", ", usable.Select(m => m.Name))}) — " +
                 "pick one as the node's Custom model.",
        };
        return usable.Count == 1 ? usable[0] : null;
    }

    private static readonly JsonSerializerOptions SidecarJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>A drop-in model's same-name <c>.json</c> sidecar. Required for these formats: unlike
    /// ONNX they carry no metadata LarisVMS can read before loading them on the device.
    /// <code>{ "decoder": "TfLiteSsd" | "Yolo" | "HailoNms" | "RknnYolo", "inputSize": 320,
    ///   "labels": "coco90" | "coco80" | ["person", ...], "labelsFile": "labels.txt", "channelOrder": "RGB" }</code></summary>
    public sealed record Sidecar(string? Name, string? Decoder, int InputSize, JsonElement? Labels, string? LabelsFile,
        string? ChannelOrder, int? MaxDetections);

    /// <summary>Drop-in models for <paramref name="device"/> (<c>*.tflite</c>, <c>*.hef</c> or <c>*.rknn</c>
    /// in the models folder, top level), each with its problems listed rather than hidden.</summary>
    public static IReadOnlyList<(AcceleratorModel? Model, string Name, IReadOnlyList<string> Problems)> Scan(
        string modelsDirectory, DetectorDevice device, ILogger logger)
    {
        var results = new List<(AcceleratorModel?, string, IReadOnlyList<string>)>();
        if (device == DetectorDevice.Ort || !Directory.Exists(modelsDirectory)) return results;
        var extension = DetectorDevices.ModelExtension(device);
        foreach (var path in Directory.EnumerateFiles(modelsDirectory, "*" + extension, SearchOption.TopDirectoryOnly).OrderBy(p => p))
        {
            var (model, name, problems) = Load(path, modelsDirectory, device);
            if (problems.Count > 0) logger.LogWarning("Accelerator model {Name} isn't usable: {Problems}", name, string.Join(" ", problems));
            results.Add((model, name, problems));
        }
        return results;
    }

    internal static (AcceleratorModel? Model, string Name, IReadOnlyList<string> Problems) Load(
        string path, string modelsDirectory, DetectorDevice device)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var problems = new List<string>();
        var sidecarPath = System.IO.Path.Combine(modelsDirectory, name + ".json");
        if (!File.Exists(sidecarPath))
            return (null, name, [$"needs a {name}.json sidecar (decoder, inputSize, labels)."]);

        Sidecar? sidecar;
        try { sidecar = JsonSerializer.Deserialize<Sidecar>(File.ReadAllText(sidecarPath), SidecarJson); }
        catch (Exception ex) { return (null, name, [$"{name}.json could not be read: {ex.Message}"]); }
        if (sidecar is null) return (null, name, [$"{name}.json is empty."]);

        if (!Enum.TryParse<AcceleratorDecoder>(sidecar.Decoder, ignoreCase: true, out var decoder))
            problems.Add($"'decoder' must be TfLiteSsd, Yolo, HailoNms or RknnYolo (was \"{sidecar.Decoder}\").");
        if (sidecar.InputSize <= 0 || sidecar.InputSize % 2 != 0)
            problems.Add($"'inputSize' must be a positive even number (was {sidecar.InputSize}).");
        var rgb = !string.Equals(sidecar.ChannelOrder, "BGR", StringComparison.OrdinalIgnoreCase);
        var labels = ResolveLabels(sidecar, modelsDirectory, problems);
        if (problems.Count > 0) return (null, sidecar.Name ?? name, problems);

        return (new AcceleratorModel(sidecar.Name ?? name, device, path, sidecar.InputSize, decoder, labels!, rgb,
            MaxDetections: sidecar.MaxDetections is > 0 ? sidecar.MaxDetections.Value : 100), sidecar.Name ?? name, problems);
    }

    private static IReadOnlyList<string>? ResolveLabels(Sidecar sidecar, string modelsDirectory, List<string> problems)
    {
        if (sidecar.Labels is { ValueKind: JsonValueKind.String } s)
        {
            var shorthand = s.GetString();
            if (string.Equals(shorthand, "coco90", StringComparison.OrdinalIgnoreCase)) return Coco90Labels.All;
            if (string.Equals(shorthand, "coco80", StringComparison.OrdinalIgnoreCase)) return DFineLabels.YoloXCoco;
            problems.Add($"unknown 'labels' shorthand \"{shorthand}\" (use \"coco80\", \"coco90\" or an array).");
            return null;
        }
        if (sidecar.Labels is { ValueKind: JsonValueKind.Array } arr)
        {
            var list = arr.EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            if (list.Count == 0) problems.Add("'labels' is empty.");
            return list;
        }
        if (!string.IsNullOrWhiteSpace(sidecar.LabelsFile))
        {
            var root = System.IO.Path.GetFullPath(modelsDirectory);
            var file = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, sidecar.LabelsFile));
            if (!file.StartsWith(root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("'labelsFile' must be inside the models folder.");
                return null;
            }
            if (!File.Exists(file)) { problems.Add($"labels file not found: {sidecar.LabelsFile}"); return null; }
            return File.ReadLines(file).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        }
        problems.Add("provide 'labels' (\"coco80\", \"coco90\" or an array) or 'labelsFile'.");
        return null;
    }
}
