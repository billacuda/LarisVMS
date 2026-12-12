using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using LarisVMS.Core.Localization;

namespace LarisVMS.Web.Services;

/// <summary>
/// Serves detection-model files (<c>.onnx</c>, and the Coral's built-in <c>.tflite</c>) to recorder nodes (<c>GET /api/nodes/detection-model/{family}/{variant}</c>).
/// YOLOX models aren't bundled in the node package — a node fetches the size it needs from here on
/// first use and caches it locally. The server keeps its own cache directory and, on a miss, fetches
/// once from the pinned upstream URL for that family+variant. The server is the only tier that needs
/// outbound access to the model host; nodes only ever talk to the server.
///
/// Upstream URLs default to the pinned values below, each checked against its SHA-256, and can be
/// overridden per variant (HTTPS only) via configuration — <c>DetectionModels:yolox:s</c>, etc. — e.g. to point at an internal mirror or a
/// re-export. An operator with no outbound access seeds the file directly into the cache dir
/// (<c>{contentRoot}/detection-models/yolox_s.onnx</c>); <c>tools/export-models/fetch_yolox.py</c>
/// produces exactly those filenames.
/// </summary>
public sealed class DetectionModelDistributor(
    IHttpClientFactory httpFactory, IConfiguration config, IWebHostEnvironment env, ILogger<DetectionModelDistributor> logger)
{
    private readonly record struct ModelSource(string FileName, string DefaultUrl, string Sha256);

    // Megvii's own 0.1.1rc0 release ONNX: the standard export, a single 1 x N x 85 output with raw box
    // columns, and YoloXDecoder does the grid decode and NMS. yolox_s is confirmed working (34 MB, CUDA
    // loads it). The other five are the same tag; verify each by switching the node's size and watching
    // its log. Override any that 404 with the DetectionModels:yolox:<size> setting, or seed the cache folder.
    private static readonly Dictionary<string, Dictionary<string, ModelSource>> Sources = new(StringComparer.OrdinalIgnoreCase)
    {
        ["yolox"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["nano"] = new("yolox_nano.onnx", "https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_nano.onnx",
                "C789161ED43C8269FCD4E67C67EEEB4E80C622DA2EB296A20BC6007BD18A0B7D"),
            ["tiny"] = new("yolox_tiny.onnx", "https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_tiny.onnx",
                "427CC366D34E27FF7A03E2899B5E3671425C262EA2291F88BB942BC1CC70B0F7"),
            ["s"] = new("yolox_s.onnx", "https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_s.onnx",
                "C5C2D13E59AE883E6AF3B45DAEA64AF4833A4951C92D116EC270D9DDBE998063"),
            ["m"] = new("yolox_m.onnx", "https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_m.onnx",
                "21FF6CFDEB53B013BAC2249599E55F00BFF3CFDFDAB37ED7A4620818C1D15B3F"),
            ["l"] = new("yolox_l.onnx", "https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_l.onnx",
                "7860AE79DE6C89A3C1EB72AE9A2756C0CCFBE04B7791BB5880AFABD97855A411"),
            ["x"] = new("yolox_x.onnx", "https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_x.onnx",
                "C892D7AAF1C4746D8A4D675BEC669A4DB4F434B4EE1EFB654BC9B353379C7C55"),
        },
        // Face detection and recognition (Faces.Enabled), fetched only once a node has a camera with
        // faces on. Both pinned to a Hugging Face commit and checked against their SHA-256. YuNet is
        // OpenCV's (MIT); AuraFace v1 is fal's ArcFace-style recognizer (Apache-2.0) — only its
        // recognizer, never the SCRFD detector its repository also carries (that one is non-commercial).
        // Override with DetectionModels:face:yunet / DetectionModels:face:auraface (+ -sha256).
        ["face"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["yunet"] = new("face_detection_yunet_2023mar.onnx",
                "https://huggingface.co/opencv/face_detection_yunet/resolve/3cc26e7f1014a5ee5d74a42acee58bafc9d0a310/face_detection_yunet_2023mar.onnx",
                "8F2383E4DD3CFBB4553EA8718107FC0423210DC964F9F4280604804ED2552FA4"),
            ["auraface"] = new("auraface_v1_glintr100.onnx",
                "https://huggingface.co/fal/AuraFace-v1/resolve/af6d057c9b0ec4071d4c49c80e3539258798b609/glintr100.onnx",
                "A7933EA5330113B01C9B60351D8F4C33003F145D8470AC5F0E52EE2EFFE25C60"),
        },
        // AI accelerator modules' built-in detection models (AiAccelerator.EdgeTpu / Hailo), fetched
        // only once a node runs detection on one.
        // Google Coral Edge TPU: SSDLite MobileDet (COCO, 320x320, quantization-aware trained, with the
        // TFLite detection postprocess built in) — Frigate's default, Apache-2.0, from google-coral/
        // test_data pinned to commit 104342d2. Its labels are the 90-slot COCO map, built into the
        // Vision Service (Coco90Labels). Override with DetectionModels:edgetpu:ssdlite_mobiledet.
        ["edgetpu"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ssdlite_mobiledet"] = new("ssdlite_mobiledet_coco_qat_postprocess_edgetpu.tflite",
                "https://raw.githubusercontent.com/google-coral/test_data/104342d2d3480b3e66203073dac24f4e2dbb4c41/ssdlite_mobiledet_coco_qat_postprocess_edgetpu.tflite",
                "B69E508EF2A670E06B80BD3E5559A827D5CD8D557C95D5E332CBF1D31D434A2E"),
        },
        // Hailo-8 / 8L deliberately has no built-in model: the Model Zoo's ready-made HEFs are YOLO
        // variants under GPL-3.0 upstream, so the server never fetches one. Users drop their own .hef
        // (and its .json sidecar) into the node's models folder.
    };

    private readonly SemaphoreSlim _fetchGate = new(1, 1);

    private string CacheDirectory => LarisVMS.Core.LarisPaths.RuntimeFolder(env.ContentRootPath, "detection-models");

    public static bool IsKnown(string family, string variant)
        => Sources.TryGetValue(family, out var v) && v.ContainsKey(variant);

    /// <summary>An open read stream for the model file, or null if the family/variant isn't known.
    /// Throws if it isn't cached and can't be fetched.</summary>
    public async Task<Stream?> OpenAsync(string family, string variant, CancellationToken ct)
    {
        if (!Sources.TryGetValue(family, out var byVariant) || !byVariant.TryGetValue(variant, out var source))
            return null;

        var path = Path.Combine(CacheDirectory, source.FileName);
        if (TryOpen(path) is { } hit) return hit;

        await _fetchGate.WaitAsync(ct);
        try
        {
            if (TryOpen(path) is { } hitAfterWait) return hitAfterWait;

            // The default download must be the exact file pinned above, so a swapped upstream file
            // never reaches the nodes. An override (a mirror, a re-export) must be HTTPS, and is checked
            // when its SHA-256 is set too (DetectionModels:<family>:<size>-sha256).
            var overrideUrl = config[$"DetectionModels:{family}:{variant}"];
            var url = overrideUrl ?? source.DefaultUrl;
            if (overrideUrl is not null
                && (!Uri.TryCreate(overrideUrl, UriKind.Absolute, out var overrideUri) || overrideUri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException(Loc.T("server.detectionModelDistributor.detectionmodelsMustBeAnHttps", new { family, variant }));
            var expectedSha256 = overrideUrl is null ? source.Sha256 : config[$"DetectionModels:{family}:{variant}-sha256"]?.Trim();
            if (string.IsNullOrEmpty(expectedSha256)) expectedSha256 = null;
            Directory.CreateDirectory(CacheDirectory);
            logger.LogInformation("Fetching detection model {Family}/{Variant} from {Url} (one-time; will be cached).", family, variant, url);

            var http = httpFactory.CreateClient();
            http.Timeout = TimeSpan.FromMinutes(10);
            var tmp = path + ".tmp";
            try
            {
                await using (var upstream = await http.GetStreamAsync(url, ct))
                await using (var file = File.Create(tmp))
                    await upstream.CopyToAsync(file, ct);
                if (new FileInfo(tmp).Length == 0) throw new InvalidOperationException(Loc.T("server.detectionModelDistributor.upstreamReturnedAnEmptyFile"));
                if (expectedSha256 is not null)
                {
                    string actual;
                    await using (var downloaded = File.OpenRead(tmp))
                        actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(downloaded, ct));
                    if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(Loc.T("server.detectionModelDistributor.fromIsntTheExpectedFile", new { fileName = source.FileName, url, actual, expectedSha256 }));
                }
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) { try { File.Delete(tmp); } catch { /* best effort */ } }
            }

            logger.LogInformation("Cached detection model {Family}/{Variant} to {Path} ({Bytes} bytes).",
                family, variant, path, new FileInfo(path).Length);
            return File.OpenRead(path);
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    private static Stream? TryOpen(string path)
        => File.Exists(path) && new FileInfo(path).Length > 0 ? File.OpenRead(path) : null;
}
