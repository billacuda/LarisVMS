using System.Collections.Concurrent;
using LarisVMS.Core.Dtos;
using LarisVMS.Vision.Faces;
using LarisVMS.Vision.Inference;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LarisVMS.Vision.Service;

/// <summary>
/// The face models and the named-people gallery for this whole process. Engines are built once per
/// model on first use and shared by every camera with faces on (each run is short and serialized
/// inside the engine). Built-in models are fetched through the node's model proxy, like YOLOX, into
/// <c>models/faces/</c>.
/// </summary>
public sealed class FaceEngineHost : IDisposable
{
    private readonly VisionServiceOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<FaceEngineHost> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task<FaceDetectorEngine>>> _detectors = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<FaceEmbedderEngine>>> _embedders = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _downloadGate = new(1, 1);

    public FaceEngineHost(IOptions<VisionServiceOptions> options, IHttpClientFactory httpClientFactory, ILogger<FaceEngineHost> logger)
    {
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public FaceGallery Gallery { get; } = new();

    /// <summary>Raised after the gallery is replaced, so running pipelines can rename live tracks.</summary>
    public event Action? GalleryChanged;

    public void ReplaceGallery(VisionFaceGallery gallery)
    {
        var people = gallery.People
            .Select(p => new GalleryPerson(p.PersonId, p.Name,
                [.. p.Embeddings.Select(DecodeEmbedding).Where(e => e.Length > 0)]))
            .Where(p => p.Embeddings.Count > 0)
            .ToList();
        Gallery.Replace(gallery.Version, gallery.EmbeddingModel, people);
        _logger.LogInformation("Face gallery {Version}: {People} named people, {References} reference faces ({Model}).",
            gallery.Version, people.Count, people.Sum(p => p.Embeddings.Count), gallery.EmbeddingModel);
        GalleryChanged?.Invoke();
    }

    internal static float[] DecodeEmbedding(string base64)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64);
            var values = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, values, 0, values.Length * 4);
            return values;
        }
        catch (FormatException)
        {
            return [];
        }
    }

    private string ModelsDirectory => CameraPipelineManager.ModelsDirectoryFor(_options.ModelPath);

    /// <summary>Built-in and drop-in face models on this node, for the Admin model picker.</summary>
    public List<FaceModelSpec> ListModels()
    {
        var all = new List<FaceModelSpec> { FaceModelCatalog.YuNet, FaceModelCatalog.AuraFace };
        all.AddRange(FaceModelCatalog.ScanDropIns(ModelsDirectory, _logger));
        return all;
    }

    // The node's callback address and the models cameras asked for last, for enrolling a photo (which
    // arrives with no camera of its own).
    private volatile string? _lastCallbackBaseUrl;
    private volatile string _lastDetector = FaceModelCatalog.BuiltInDetector;
    private volatile string _lastEmbedder = FaceModelCatalog.BuiltInEmbedder;

    /// <summary>Finds and recognizes every face in a photo (an upload to enroll a person): the image is
    /// decoded, cut down to 1600 px on its long edge, and run through the same models the cameras use.</summary>
    public async Task<List<EnrollFaceItem>> EnrollPhotoAsync(byte[] image)
    {
        if (_lastCallbackBaseUrl is not { } callback)
            throw new InvalidOperationException("Face detection isn't running on this node yet. Turn it on for one of its cameras first.");
        var detector = await GetDetectorAsync(_lastDetector, callback);
        var embedder = await GetEmbedderAsync(_lastEmbedder, callback);

        var photo = DecodePhoto(image, 1600) ?? throw new InvalidDataException("The file isn't a picture this node can read.");
        var result = new List<EnrollFaceItem>();
        foreach (var face in detector.Detect(photo, 0.5f).Where(f => f.Height >= FaceWorker.MinFacePixels).Take(10))
        {
            var (embedding, _, _) = embedder.Embed(photo, face.Landmarks);
            result.Add(new EnrollFaceItem(face.X / photo.Width, face.Y / photo.Height, face.Width / photo.Width, face.Height / photo.Height,
                face.Score, embedding, embedder.EmbeddingModel, FaceWorker.EncodeThumbnail(photo, face)));
        }
        return result;
    }

    /// <summary>
    /// Recognizes the face in each stored face thumbnail again with the named models, so a person's
    /// reference faces carry over to a new recognizer. A thumbnail is the face with a margin around
    /// it, so the face nearest its centre is the one. Uses the named models without making them the
    /// ones photo enrollment uses.
    /// </summary>
    public async Task<List<EmbedFaceResult>> EmbedThumbnailsAsync(EmbedFacesRequest request)
    {
        // Only a built-in model that isn't on this node yet needs the callback (to fetch it).
        var callback = _lastCallbackBaseUrl ?? "";
        var detector = await GetDetectorCoreAsync(request.DetectorModel, callback);
        var embedder = await GetEmbedderCoreAsync(request.EmbedderModel, callback);

        var results = new List<EmbedFaceResult>(request.Items.Count);
        foreach (var item in request.Items)
        {
            var image = item.Image is { Length: > 0 and <= MaxThumbnailBytes } ? DecodePhoto(item.Image, 640) : null;
            var face = image is null ? null : CentralFace(detector.Detect(image, ThumbnailScoreThreshold), image.Width, image.Height);
            if (image is null || face is null)
            {
                results.Add(new EmbedFaceResult(item.Key, null, embedder.EmbeddingModel));
                continue;
            }
            var (embedding, _, _) = embedder.Embed(image, face.Landmarks);
            results.Add(new EmbedFaceResult(item.Key, embedding, embedder.EmbeddingModel));
        }
        return results;
    }

    private const int MaxThumbnailBytes = 256 * 1024;

    /// <summary>The thumbnail was cut around a face the camera's detector already accepted, so a
    /// lower bar than live detection is safe.</summary>
    private const float ThumbnailScoreThreshold = 0.3f;

    internal static FaceBox? CentralFace(IReadOnlyList<FaceBox> faces, int width, int height) =>
        faces.Where(f => f.Height >= FaceWorker.MinFacePixels / 2f)
            .OrderBy(f => Math.Pow(f.X + f.Width / 2 - width / 2.0, 2) + Math.Pow(f.Y + f.Height / 2 - height / 2.0, 2))
            .ThenByDescending(f => f.Width * f.Height)
            .FirstOrDefault();

    private static BgraImage? DecodePhoto(byte[] bytes, int maxEdge)
    {
        using var decoded = SkiaSharp.SKBitmap.Decode(bytes);
        if (decoded is null) return null;
        var scale = Math.Min(1.0, maxEdge / (double)Math.Max(decoded.Width, decoded.Height));
        var info = new SkiaSharp.SKImageInfo(Math.Max(1, (int)(decoded.Width * scale)), Math.Max(1, (int)(decoded.Height * scale)),
            SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
        using var resized = decoded.Resize(info, SkiaSharp.SKSamplingOptions.Default);
        if (resized is null) return null;
        var pixels = new byte[info.Width * info.Height * 4];
        System.Runtime.InteropServices.Marshal.Copy(resized.GetPixels(), pixels, 0, pixels.Length);
        return new BgraImage(pixels, info.Width, info.Height);
    }

    public Task<FaceDetectorEngine> GetDetectorAsync(string name, string nodeCallbackBaseUrl)
    {
        _lastCallbackBaseUrl = nodeCallbackBaseUrl;
        _lastDetector = name;
        return GetDetectorCoreAsync(name, nodeCallbackBaseUrl);
    }

    public Task<FaceEmbedderEngine> GetEmbedderAsync(string name, string nodeCallbackBaseUrl)
    {
        _lastEmbedder = name;
        return GetEmbedderCoreAsync(name, nodeCallbackBaseUrl);
    }

    private Task<FaceDetectorEngine> GetDetectorCoreAsync(string name, string nodeCallbackBaseUrl) =>
        _detectors.GetOrAdd(name, n => new Lazy<Task<FaceDetectorEngine>>(() => Task.Run(async () =>
        {
            var spec = await ResolveAsync(n, FaceModelSpec.DetectionTask, nodeCallbackBaseUrl);
            return new FaceDetectorEngine(spec.Spec, OptionsFor(spec.Path), _logger);
        }))).Value;

    private Task<FaceEmbedderEngine> GetEmbedderCoreAsync(string name, string nodeCallbackBaseUrl) =>
        _embedders.GetOrAdd(name, n => new Lazy<Task<FaceEmbedderEngine>>(() => Task.Run(async () =>
        {
            var spec = await ResolveAsync(n, FaceModelSpec.EmbeddingTask, nodeCallbackBaseUrl);
            return new FaceEmbedderEngine(spec.Spec, OptionsFor(spec.Path), _logger);
        }))).Value;

    /// <summary>A failed build is forgotten, so the next camera start tries again (the server may
    /// have been unreachable for the download).</summary>
    public void ForgetFailed()
    {
        foreach (var (key, lazy) in _detectors)
            if (lazy.IsValueCreated && lazy.Value.IsFaulted) _detectors.TryRemove(key, out _);
        foreach (var (key, lazy) in _embedders)
            if (lazy.IsValueCreated && lazy.Value.IsFaulted) _embedders.TryRemove(key, out _);
    }

    private EngineOptions OptionsFor(string modelPath) => new()
    {
        ModelPath = modelPath,
        GpuId = _options.GpuId,
        CudnnPath = _options.CudnnPath,
        EnableTensorRt = false,
        TensorRtLibPath = _options.TensorRtLibPath,
        OpenVinoDeviceType = _options.OpenVinoDeviceType,
        OpenVinoCachePath = _options.OpenVinoCachePath,
    };

    private async Task<(FaceModelSpec Spec, string Path)> ResolveAsync(string name, string task, string nodeCallbackBaseUrl)
    {
        var facesDir = FaceModelCatalog.FacesDirectory(ModelsDirectory);
        Directory.CreateDirectory(facesDir);

        FaceModelSpec? builtIn = task == FaceModelSpec.DetectionTask
            ? (string.Equals(name, FaceModelCatalog.BuiltInDetector, StringComparison.OrdinalIgnoreCase) ? FaceModelCatalog.YuNet : null)
            : (string.Equals(name, FaceModelCatalog.BuiltInEmbedder, StringComparison.OrdinalIgnoreCase) ? FaceModelCatalog.AuraFace : null);
        if (builtIn is not null)
        {
            var path = Path.Combine(facesDir, builtIn.FileName);
            if (!File.Exists(path) || new FileInfo(path).Length == 0) await DownloadAsync(builtIn, path, nodeCallbackBaseUrl);
            return (builtIn, path);
        }

        var dropIn = FaceModelCatalog.ScanDropIns(ModelsDirectory, _logger)
            .FirstOrDefault(m => m.Task == task && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException(
                $"Face model '{name}' isn't in {facesDir} (or has no sidecar marking it \"task\": \"{task}\").");
        return (dropIn, Path.Combine(facesDir, dropIn.FileName));
    }

    private async Task DownloadAsync(FaceModelSpec spec, string path, string nodeCallbackBaseUrl)
    {
        await _downloadGate.WaitAsync();
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0) return;
            var url = $"{nodeCallbackBaseUrl.TrimEnd('/')}/internal/detection-model/face/{spec.Name}";
            _logger.LogInformation("Face model {Model} isn't on this node yet — fetching it from the server via {Url}.", spec.Name, url);
            var http = _httpClientFactory.CreateClient(nameof(CameraDetectionPipeline));
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"The node's model proxy returned {(int)response.StatusCode} for face model {spec.Name}. " +
                    "The server needs one-time outbound access to Hugging Face, or the file seeded into its detection-models folder.");
            var tmp = path + ".tmp";
            try
            {
                await using (var src = await response.Content.ReadAsStreamAsync())
                await using (var dst = File.Create(tmp))
                    await src.CopyToAsync(dst);
                if (new FileInfo(tmp).Length == 0) throw new InvalidOperationException("downloaded an empty file");
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) { try { File.Delete(tmp); } catch { /* best effort */ } }
            }
            _logger.LogInformation("Fetched face model {Model} to {Path} ({Bytes} bytes).", spec.Name, path, new FileInfo(path).Length);
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    public void Dispose()
    {
        foreach (var lazy in _detectors.Values)
            if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully) lazy.Value.Result.Dispose();
        foreach (var lazy in _embedders.Values)
            if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully) lazy.Value.Result.Dispose();
    }
}
