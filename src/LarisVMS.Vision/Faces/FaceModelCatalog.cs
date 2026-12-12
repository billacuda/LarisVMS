using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace LarisVMS.Vision.Faces;

/// <summary>
/// The face models a node can use: the two built in (fetched through the node from the server on
/// first use, like YOLOX), and any dropped into <c>models/faces/</c> next to a same-named JSON sidecar:
/// <code>
/// { "task": "face-detection", "decoder": "scrfd", "inputSize": 640, "rgb": true, "mean": 127.5, "std": 128 }
/// { "task": "face-embedding", "rgb": true, "mean": 127.5, "std": 127.5, "embeddingModel": "buffalo_l-w600k_r50" }
/// </code>
/// That lets InsightFace's buffalo_l (det_10g.onnx and w600k_r50.onnx) be used where its licence
/// allows; it is never downloaded by LarisVMS. The <c>faces</c> subfolder keeps these out of the
/// object-model list (ModelDiscovery scans only the top folder).
/// </summary>
public static class FaceModelCatalog
{
    public const string BuiltInDetector = "yunet";
    public const string BuiltInEmbedder = "auraface";

    /// <summary>YuNet (OpenCV zoo, MIT): about 230 KB, five landmarks, fast on CPU.</summary>
    public static readonly FaceModelSpec YuNet = new(BuiltInDetector, FaceModelSpec.DetectionTask,
        "face_detection_yunet_2023mar.onnx", FaceDetectorKind.YuNet, FaceInputFormat.YuNet, 0, "");

    /// <summary>AuraFace v1 (fal, Apache-2.0): ArcFace ResNet100, 512-value embeddings.</summary>
    public static readonly FaceModelSpec AuraFace = new(BuiltInEmbedder, FaceModelSpec.EmbeddingTask,
        "auraface_v1_glintr100.onnx", FaceDetectorKind.YuNet, FaceInputFormat.ArcFace, 112, "auraface-v1");

    public static bool IsBuiltIn(string name) =>
        string.Equals(name, BuiltInDetector, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, BuiltInEmbedder, StringComparison.OrdinalIgnoreCase);

    public static string FacesDirectory(string modelsDirectory) => Path.Combine(modelsDirectory, "faces");

    private sealed class Sidecar
    {
        public string? Task { get; set; }
        public string? Decoder { get; set; }
        public int InputSize { get; set; }
        public bool? Rgb { get; set; }
        public float? Mean { get; set; }
        public float? Std { get; set; }
        public string? EmbeddingModel { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Drop-in face models found in <c>models/faces/</c>: each <c>.onnx</c> with a valid sidecar.
    /// One without is logged and skipped.</summary>
    public static List<FaceModelSpec> ScanDropIns(string modelsDirectory, ILogger logger)
    {
        var found = new List<FaceModelSpec>();
        var dir = FacesDirectory(modelsDirectory);
        if (!Directory.Exists(dir)) return found;

        foreach (var onnx in Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly).OrderBy(p => p))
        {
            var fileName = Path.GetFileName(onnx);
            if (string.Equals(fileName, YuNet.FileName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, AuraFace.FileName, StringComparison.OrdinalIgnoreCase))
                continue;

            var sidecarPath = Path.ChangeExtension(onnx, ".json");
            if (!File.Exists(sidecarPath))
            {
                logger.LogWarning("Face model {File} has no {Sidecar} sidecar, so it can't be used.", fileName, Path.GetFileName(sidecarPath));
                continue;
            }
            try
            {
                var s = JsonSerializer.Deserialize<Sidecar>(File.ReadAllText(sidecarPath), JsonOptions);
                if (ParseSidecar(Path.GetFileNameWithoutExtension(onnx), fileName, s) is { } spec) found.Add(spec);
                else logger.LogWarning("Face model sidecar {Sidecar} needs \"task\": \"face-detection\" or \"face-embedding\".", Path.GetFileName(sidecarPath));
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "Face model sidecar {Sidecar} isn't valid JSON.", Path.GetFileName(sidecarPath));
            }
        }
        return found;
    }

    private static FaceModelSpec? ParseSidecar(string name, string fileName, Sidecar? s)
    {
        if (s?.Task is not { } task) return null;
        if (string.Equals(task, FaceModelSpec.DetectionTask, StringComparison.OrdinalIgnoreCase))
        {
            var kind = string.Equals(s.Decoder, "scrfd", StringComparison.OrdinalIgnoreCase) ? FaceDetectorKind.Scrfd : FaceDetectorKind.YuNet;
            var defaults = kind == FaceDetectorKind.Scrfd ? FaceInputFormat.Scrfd : FaceInputFormat.YuNet;
            var input = new FaceInputFormat(s.Rgb ?? defaults.Rgb, s.Mean ?? defaults.Mean, s.Std is > 0 ? s.Std.Value : defaults.Std);
            return new FaceModelSpec(name, FaceModelSpec.DetectionTask, fileName, kind, input,
                s.InputSize > 0 ? s.InputSize : kind == FaceDetectorKind.Scrfd ? 640 : 0, "");
        }
        if (string.Equals(task, FaceModelSpec.EmbeddingTask, StringComparison.OrdinalIgnoreCase))
        {
            var d = FaceInputFormat.ArcFace;
            var input = new FaceInputFormat(s.Rgb ?? d.Rgb, s.Mean ?? d.Mean, s.Std is > 0 ? s.Std.Value : d.Std);
            return new FaceModelSpec(name, FaceModelSpec.EmbeddingTask, fileName, FaceDetectorKind.YuNet, input, 112,
                string.IsNullOrWhiteSpace(s.EmbeddingModel) ? name : s.EmbeddingModel.Trim());
        }
        return null;
    }
}
