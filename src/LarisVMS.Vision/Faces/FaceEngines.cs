using System.Diagnostics;
using LarisVMS.Vision.Inference;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace LarisVMS.Vision.Faces;

/// <summary>
/// A face detector on ONNX Runtime. One per process, shared by every camera (faces are looked for a
/// few times a second per person, not every frame), so runs are serialized with a lock. Built with
/// the camera's own execution provider (CUDA, DirectML, OpenVINO, or CPU) but never TensorRT: the
/// models are small, and a TensorRT build would cost minutes for no real gain.
/// </summary>
public sealed class FaceDetectorEngine : IDisposable
{
    /// <summary>Square input used when the model accepts any size (YuNet). A person crop is small, so
    /// 320 keeps faces of 10 px and up while staying cheap.</summary>
    public const int DefaultInputSize = 320;

    private static readonly string[] YuNetOutputOrder =
        ["cls_8", "cls_16", "cls_32", "obj_8", "obj_16", "obj_32", "bbox_8", "bbox_16", "bbox_32", "kps_8", "kps_16", "kps_32"];

    private readonly InferenceSession _session;
    private readonly FaceModelSpec _spec;
    private readonly string _inputName;
    private readonly int _inputWidth;
    private readonly int _inputHeight;
    private readonly Lock _runGate = new();
    private readonly float[] _tensorBuffer;

    public FaceDetectorEngine(FaceModelSpec spec, EngineOptions options, ILogger logger)
    {
        _spec = spec;
        var stopwatch = Stopwatch.StartNew();
        var sessionOptions = OrtSessionFactory.Create(options with { EnableTensorRt = false, TensorRtCacheKey = null, GpuPreprocessing = false }, logger);
        _session = new InferenceSession(options.ModelPath, sessionOptions);
        var input = _session.InputMetadata.First();
        _inputName = input.Key;
        var dims = input.Value.Dimensions;
        var fixedSize = spec.InputSize > 0 ? spec.InputSize : DefaultInputSize;
        _inputHeight = dims.Length == 4 && dims[2] > 0 ? dims[2] : fixedSize;
        _inputWidth = dims.Length == 4 && dims[3] > 0 ? dims[3] : fixedSize;
        _tensorBuffer = new float[3 * _inputWidth * _inputHeight];
        logger.LogInformation("Loaded face detector {Model} ({Kind}, input {W}x{H}) from {Path} in {Ms} ms.",
            spec.Name, spec.DetectorKind, _inputWidth, _inputHeight, options.ModelPath, stopwatch.ElapsedMilliseconds);
    }

    public string Name => _spec.Name;

    /// <summary>Faces in <paramref name="image"/>, in its own pixel space, best first. The image is
    /// scaled to fit the model's input (up to 2× for a small crop) and padded at the bottom and right.</summary>
    public List<FaceBox> Detect(BgraImage image, float scoreThreshold)
    {
        var scale = Math.Min(2f, Math.Min(_inputWidth / (float)image.Width, _inputHeight / (float)image.Height));
        if (scale <= 0) return [];

        lock (_runGate)
        {
            Pack(image, scale);
            var tensor = new DenseTensor<float>(_tensorBuffer, [1, 3, _inputHeight, _inputWidth]);
            using var outputs = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);

            List<FaceBox> faces;
            if (_spec.DetectorKind == FaceDetectorKind.YuNet)
            {
                var byName = outputs.ToDictionary(o => o.Name, o => o.AsTensor<float>().ToArray(), StringComparer.Ordinal);
                // A re-export may rename the outputs; the order (cls, obj, bbox, kps for strides 8, 16,
                // 32) is the same as OpenCV's, so fall back to it.
                if (!byName.ContainsKey("cls_8") && outputs.Count == YuNetOutputOrder.Length)
                {
                    var arrays = byName.Values.ToList();
                    byName = YuNetOutputOrder.Select((name, i) => (name, arrays[i])).ToDictionary(p => p.name, p => p.Item2, StringComparer.Ordinal);
                }
                faces = FaceDecoders.DecodeYuNet(byName, _inputWidth, _inputHeight, scoreThreshold);
            }
            else
            {
                faces = FaceDecoders.DecodeScrfd([.. outputs.Select(o => o.AsTensor<float>().ToArray())],
                    _inputWidth, _inputHeight, scoreThreshold);
            }
            return [.. faces.Select(f => f.Offset(0, 0, 1f / scale))];
        }
    }

    private void Pack(BgraImage image, float scale)
    {
        var plane = _inputWidth * _inputHeight;
        var format = _spec.Input;
        var padValue = (0f - format.Mean) / format.Std;
        var w = Math.Min(_inputWidth, (int)Math.Round(image.Width * scale));
        var h = Math.Min(_inputHeight, (int)Math.Round(image.Height * scale));
        for (var y = 0; y < _inputHeight; y++)
        {
            for (var x = 0; x < _inputWidth; x++)
            {
                var i = y * _inputWidth + x;
                if (x >= w || y >= h)
                {
                    _tensorBuffer[i] = _tensorBuffer[plane + i] = _tensorBuffer[2 * plane + i] = padValue;
                    continue;
                }
                var sx = x / scale;
                var sy = y / scale;
                var b = image.Sample(sx, sy, 0);
                var g = image.Sample(sx, sy, 1);
                var r = image.Sample(sx, sy, 2);
                var (c0, c1, c2) = format.Rgb ? (r, g, b) : (b, g, r);
                _tensorBuffer[i] = (c0 - format.Mean) / format.Std;
                _tensorBuffer[plane + i] = (c1 - format.Mean) / format.Std;
                _tensorBuffer[2 * plane + i] = (c2 - format.Mean) / format.Std;
            }
        }
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>A face recognizer on ONNX Runtime: an aligned 112×112 face in, an L2-normalized embedding
/// out (512 values for AuraFace and InsightFace's ArcFace models). Shared and serialized like
/// <see cref="FaceDetectorEngine"/>.</summary>
public sealed class FaceEmbedderEngine : IDisposable
{
    private readonly InferenceSession _session;
    private readonly FaceModelSpec _spec;
    private readonly string _inputName;
    private readonly Lock _runGate = new();

    public FaceEmbedderEngine(FaceModelSpec spec, EngineOptions options, ILogger logger)
    {
        _spec = spec;
        var stopwatch = Stopwatch.StartNew();
        var sessionOptions = OrtSessionFactory.Create(options with { EnableTensorRt = false, TensorRtCacheKey = null, GpuPreprocessing = false }, logger);
        _session = new InferenceSession(options.ModelPath, sessionOptions);
        _inputName = _session.InputMetadata.First().Key;
        logger.LogInformation("Loaded face recognizer {Model} from {Path} in {Ms} ms.", spec.Name, options.ModelPath, stopwatch.ElapsedMilliseconds);
    }

    public string EmbeddingModel => _spec.EmbeddingModel;

    /// <summary>The embedding of the face with <paramref name="landmarks"/> in <paramref name="image"/>
    /// (L2-normalized), its aligned gray copy (for <see cref="FaceQuality.Sharpness"/>), and the
    /// embedding's length before normalizing. ArcFace-family recognizers give a short embedding for
    /// something that isn't a recognizable face (the back of a head, a blur), so the length is a
    /// measure of how much face the recognizer saw.</summary>
    public (float[] Embedding, float[] AlignedGray, float Norm) Embed(BgraImage image, IReadOnlyList<PointF2> landmarks)
    {
        var (tensor, gray) = FaceAlignment.Align(image, landmarks, _spec.Input);
        lock (_runGate)
        {
            var input = new DenseTensor<float>(tensor, [1, 3, FaceAlignment.Size, FaceAlignment.Size]);
            using var outputs = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, input)]);
            var embedding = outputs.First().AsTensor<float>().ToArray();
            double sumSq = 0;
            foreach (var v in embedding) sumSq += (double)v * v;
            FaceGallery.Normalize(embedding);
            return (embedding, gray, (float)Math.Sqrt(sumSq));
        }
    }

    public void Dispose() => _session.Dispose();
}
