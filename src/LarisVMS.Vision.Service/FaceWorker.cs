using System.Runtime.InteropServices;
using System.Threading.Channels;
using LarisVMS.Core;
using LarisVMS.Core.Dtos;
using LarisVMS.Vision.Capture;
using LarisVMS.Vision.Detection;
using LarisVMS.Vision.Faces;
using LarisVMS.Vision.Inference;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace LarisVMS.Vision.Service;

/// <summary>
/// One camera's face detection and recognition, off the detection loop. The detection frames are
/// about 640 px across — fine for finding a person, far too small for a face past a few metres — so
/// faces are read from frames of the same stream at the camera's full resolution (up to
/// <see cref="VisionStartCameraRequest.FaceCaptureLongEdge"/>, about 4 frames a second). Those are
/// normally split off the detection session's own decode (VisionSessionOptions.Side), so the stream
/// is decoded once; where that can't run, this worker opens its own stream
/// (<see cref="StartOwnCapture"/>). For each person the pipeline asks about, it looks for a face only
/// in the head area of that person's box.
///
/// Each look: the best face in the area and its quality (<see cref="FaceQuality"/>). A face below
/// Faces.MinRecognitionPx or Faces.MinClarity is ignored. At Debug, every look logs what became of
/// it: why it was dropped, or the face it kept and how close it came to a named person. A kept face
/// gets, when worth it (<see cref="TrackObjectBook.WorthEmbedding"/>), its embedding and the
/// closest named person in the gallery. The result goes onto the track in <see cref="TrackObjectBook"/>,
/// which keeps one best face per track, across a track hidden and back.
/// </summary>
public sealed class FaceWorker : IAsyncDisposable
{
    private readonly record struct LookRequest(int TrackId, double X, double Y, double W, double H, NormalizedBox? Area, double Confidence);

    /// <summary>A snapshot taken from the full-resolution frame a face was seen in: everything that
    /// was moving (<see cref="LookRequest.Area"/>), so the person's snapshot shows their face.
    /// <see cref="Confidence"/> is the person detection's own.</summary>
    public sealed record FaceSnapshot(int TrackId, DateTime AtUtc, byte[] Image, NormalizedBox PersonBox, double Confidence, FaceSnapshotScore Score);

    private const int SnapshotWebpQuality = 80;

    /// <summary>The smallest face height (capture pixels) the detector's results are looked at for.
    /// Camera faces must also reach Faces.MinRecognitionPx (40+) and Faces.MinClarity to be kept;
    /// this floor alone applies to uploaded photos.</summary>
    public const int MinFacePixels = 20;
    private const int ThumbnailMaxEdge = 160;
    private const int ThumbnailQuality = 80;
    private const int CaptureFps = 4;

    private readonly VisionStartCameraRequest _request;
    private readonly FaceEngineHost _host;
    private readonly TrackObjectBook _objects;
    private readonly Action _identityChanged;
    private readonly Action<FaceSnapshot>? _faceSnapshot;
    // Loop thread only: each track's best face snapshot so far, so only an improvement is encoded.
    private readonly Dictionary<int, FaceSnapshotScore> _bestSnapshotByTrack = new();
    private readonly ILogger _logger;
    // Owned by the pipeline: the detection session writes face frames into it when the decode is
    // shared, or this worker's own session does (StartOwnCapture).
    private readonly LatestFrameSlot _slot;
    private readonly string _ffmpegPath;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Lock _captureLock = new();
    private VisionSession? _session;
    private Task _sessionTask = Task.CompletedTask;
    private readonly int _width;
    private readonly int _height;
    private readonly Channel<LookRequest> _requests = Channel.CreateBounded<LookRequest>(
        new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;
    private volatile bool _ready;
    private bool _loggedFailure;

    /// <param name="slot">Where face frames arrive: BGRA at <see cref="CaptureSizeFor"/>, owned by the
    /// caller, which disposes it after this worker.</param>
    /// <param name="sharedCapture">True when the detection session splits face frames off its own
    /// decode into <paramref name="slot"/>; false to open this worker's own stream, as before.</param>
    public FaceWorker(VisionStartCameraRequest request, string ffmpegPath, FaceEngineHost host, TrackObjectBook objects,
        Action identityChanged, ILoggerFactory loggerFactory, LatestFrameSlot slot, bool sharedCapture,
        Action<FaceSnapshot>? faceSnapshot = null)
    {
        _request = request;
        _host = host;
        _objects = objects;
        _identityChanged = identityChanged;
        _faceSnapshot = faceSnapshot;
        _ffmpegPath = ffmpegPath;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger($"Faces[{request.DisplayName}]");
        (_width, _height) = CaptureSizeFor(request);
        if (slot.FrameBytes != _width * _height * 4)
            throw new ArgumentException($"The face frame slot holds {slot.FrameBytes} bytes, not {_width}x{_height} BGRA.", nameof(slot));
        _slot = slot;
        _loopTask = LoopAsync(_cts.Token);
        if (sharedCapture)
            _logger.LogInformation("Face detection on, capturing faces at {W}x{H} (shared with detection's decode).", _width, _height);
        else
            StartOwnCapture();
    }

    /// <summary>The size face frames are captured at for this camera.</summary>
    internal static (int Width, int Height) CaptureSizeFor(VisionStartCameraRequest request) =>
        CaptureSize(request.Width, request.Height, request.FaceCaptureLongEdge);

    /// <summary>How many face frames a second are captured: 4, or the camera's own decode cap when
    /// that's lower.</summary>
    internal static int CaptureFpsFor(VisionStartCameraRequest request) =>
        request.DecodeFpsCap is > 0 and < CaptureFps ? request.DecodeFpsCap : CaptureFps;

    /// <summary>Opens this worker's own stream for face frames: from the start when the decode
    /// isn't shared, or later when the shared one gives up its face output. Does nothing when
    /// already running or stopping.</summary>
    public void StartOwnCapture()
    {
        lock (_captureLock)
        {
            if (_session is not null || _cts.IsCancellationRequested) return;
            _session = new VisionSession(
                new VisionSessionOptions(_ffmpegPath, _request.RtspUri, _width, _height, _request.HardwareAcceleration,
                    Letterbox: null, Nv12Output: false, FpsCap: CaptureFpsFor(_request)),
                _slot, _loggerFactory.CreateLogger<VisionSession>());
            _sessionTask = _session.RunAsync(_cts.Token);
        }
        _logger.LogInformation("Face detection on, capturing faces at {W}x{H} (own stream).", _width, _height);
    }

    /// <summary>The stream's own size, scaled down (never up) so the long edge is at most
    /// <paramref name="longEdge"/>, even-aligned for ffmpeg.</summary>
    internal static (int Width, int Height) CaptureSize(int sourceWidth, int sourceHeight, int longEdge)
    {
        sourceWidth = Math.Max(2, sourceWidth);
        sourceHeight = Math.Max(2, sourceHeight);
        var scale = Math.Min(1.0, Math.Max(320, longEdge) / (double)Math.Max(sourceWidth, sourceHeight));
        static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);
        return (Even(sourceWidth * scale), Even(sourceHeight * scale));
    }

    /// <summary>Asks for a look at one person's face; box normalized 0-1. <paramref name="area"/> is
    /// what a face snapshot should frame (everything moving); null frames just this person. Never
    /// blocks: when the worker is behind, the oldest request is dropped.</summary>
    public void RequestLook(int trackId, double x, double y, double w, double h, NormalizedBox? area = null, double confidence = 0)
    {
        if (_ready) _requests.Writer.TryWrite(new LookRequest(trackId, x, y, w, h, area, confidence));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        FaceDetectorEngine detector;
        FaceEmbedderEngine embedder;
        try
        {
            detector = await _host.GetDetectorAsync(_request.FaceDetectorModel, _request.NodeCallbackBaseUrl);
            embedder = await _host.GetEmbedderAsync(_request.FaceEmbedderModel, _request.NodeCallbackBaseUrl);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Face detection can't start for camera {Camera}: a face model didn't load. Objects are still detected; " +
                "faces will be tried again when the camera's detection restarts.", _request.DisplayName);
            _host.ForgetFailed();
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _ready = true;
        try
        {
            await foreach (var request in _requests.Reader.ReadAllAsync(ct))
            {
                try
                {
                    Look(request, detector, embedder);
                }
                catch (Exception ex)
                {
                    if (!_loggedFailure)
                    {
                        _loggedFailure = true;
                        _logger.LogWarning(ex, "A face look failed on camera {Camera}; later failures aren't logged.", _request.DisplayName);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Look(LookRequest request, FaceDetectorEngine detector, FaceEmbedderEngine embedder)
    {
        // The head area of the person's box: a little wider than the box, from just above it down to
        // 60% of its height. A face lower than that is a reflection or another person.
        var px = (request.X - request.W * 0.15) * _width;
        var py = (request.Y - request.H * 0.08) * _height;
        var pw = request.W * 1.3 * _width;
        var ph = request.H * 0.68 * _height;
        var x0 = (int)Math.Clamp(Math.Floor(px), 0, _width - 1);
        var y0 = (int)Math.Clamp(Math.Floor(py), 0, _height - 1);
        var x1 = (int)Math.Clamp(Math.Ceiling(px + pw), x0 + 1, _width);
        var y1 = (int)Math.Clamp(Math.Ceiling(py + ph), y0 + 1, _height);
        if (x1 - x0 < MinFacePixels || y1 - y0 < MinFacePixels) return;

        BgraImage? crop = null;
        var capturedAt = _slot.TryRead(frame =>
        {
            if (frame.Length >= _width * _height * 4) crop = BgraImage.Crop(frame, _width, _height, x0, y0, x1 - x0, y1 - y0);
        });
        if (capturedAt is not { } atUtc || crop is null) return;

        // At Debug, the detector also reports faces under the bar, so a log line can say how close
        // a missed face came; only faces at the bar are used either way.
        var debug = _logger.IsEnabled(LogLevel.Debug);
        var confidence = (float)Math.Clamp(_request.FaceConfidence, 0.05, 0.99);
        var faces = detector.Detect(crop, debug ? Math.Min(confidence, DebugDetectFloor) : confidence);
        var candidates = faces
            .Where(f => f.Height >= MinFacePixels && f.CenterX >= 0 && f.CenterX <= crop.Width && f.CenterY >= 0 && f.CenterY <= crop.Height)
            .ToList();
        var face = candidates.Where(f => f.Score >= confidence)
            .OrderByDescending(f => f.Score * f.Width * f.Height)
            .FirstOrDefault();
        if (face is null)
        {
            if (debug)
            {
                var near = candidates.OrderByDescending(f => f.Score).FirstOrDefault();
                if (near is not null)
                    Dropped(request, $"detector score {near.Score:0.00} under the face confidence {confidence:0.00} ({near.Height:0} px tall)");
                else
                    Dropped(request, $"no face in the {x1 - x0}x{y1 - y0} px head area");
            }
            return;
        }
        // The back or top of a head the detector took for a face: landmarks that aren't laid out
        // like one.
        if (!FaceQuality.IsPlausible(face))
        {
            if (debug) Dropped(request, $"landmarks not laid out like a face (score {face.Score:0.00}, {face.Height:0} px tall; {Landmarks(face)})");
            return;
        }

        // Faces.MinRecognitionPx / Faces.MinClarity: a face too small, blurry, or side-on to recognize
        // anyone by is ignored entirely: no thumbnail, no snapshot, no name on live video.
        if (face.Height < _request.FaceMinRecognitionPx)
        {
            if (debug) Dropped(request, $"{face.Height:0} px tall, under the smallest face to keep ({_request.FaceMinRecognitionPx} px; score {face.Score:0.00})");
            return;
        }
        var (_, gray) = FaceAlignment.Align(crop, face.Landmarks, FaceInputFormat.ArcFace);
        var quality = FaceQuality.Score(face, gray);
        if (!FaceSettings.IsClear(quality, _request.FaceMinClarity))
        {
            if (debug) Dropped(request, $"clarity {quality:P0} under the minimum {_request.FaceMinClarity}% ({Clarity(face, gray)})");
            return;
        }
        var threshold = _request.FaceMatchThreshold;
        var need = _objects.FaceNeed(request.TrackId, threshold);

        float[]? embedding = null;
        float? norm = null;
        FaceMatch? match = null;
        if (TrackObjectBook.WorthEmbedding(need, quality))
        {
            (embedding, _, var length) = embedder.Embed(crop, face.Landmarks);
            norm = length;
            match = _host.Gallery.Match(embedding, embedder.EmbeddingModel, (float)threshold);
        }

        var embedded = embedding is not null;
        var beats = need.BestQuality == 0
            || (embedded && !need.BestHasEmbedding)
            || (embedded == need.BestHasEmbedding && quality > need.BestQuality);
        var thumbnail = beats ? EncodeThumbnail(crop, face) : null;

        var look = new TrackObjectBook.FaceLook(atUtc,
            (x0 + face.X) / _width, (y0 + face.Y) / _height, face.Width / _width, face.Height / _height,
            face.Score, quality, embedding, embedded ? embedder.EmbeddingModel : null, thumbnail, norm);
        // Before the identity callback: the pipeline reports the person span right after it, and that
        // report should already carry the face frame.
        if (_faceSnapshot is not null)
            TrySnapshot(request, atUtc, new FaceSnapshotScore(match is not null, quality));

        if (debug)
        {
            string recognized;
            if (!embedded) recognized = "not recognized again (no better than the track's last look)";
            else if (match is { } m) recognized = $"matched {m.Name} at {m.Similarity:0.00}";
            else if (_host.Gallery.Match(embedding!, embedder.EmbeddingModel, float.MinValue) is { } closest)
                recognized = $"no match: closest {closest.Name} at {closest.Similarity:0.00}, under {threshold:0.00}";
            else recognized = "no match: no named people to compare with";
            _logger.LogDebug("Track {Track}: face kept: score {Score:0.00}, {Height:0} px tall, clarity {Quality:P0} ({Clarity}), embedding length {Norm}; {Recognized}.",
                request.TrackId, face.Score, face.Height, quality, Clarity(face, gray), norm?.ToString("0.0") ?? "-", recognized);
        }

        if (_objects.RecordFace(request.TrackId, look, match?.PersonId, match?.Name, match?.Similarity))
            _identityChanged();
    }

    /// <summary>At Debug, the lowest detector score looked at, to report near misses.</summary>
    private const float DebugDetectFloor = 0.3f;

    private void Dropped(LookRequest request, string reason) =>
        _logger.LogDebug("Track {Track}: face look dropped: {Reason}.", request.TrackId, reason);

    /// <summary>The parts of <see cref="FaceQuality.Score"/>, for a log line.</summary>
    private static string Clarity(FaceBox face, float[] gray) =>
        $"size {Math.Clamp(face.Height / FaceQuality.FullSizePixels, 0.1, 1.0):0.00}, frontal {FaceQuality.Frontalness(face.Landmarks):0.00}, sharp {FaceQuality.Sharpness(gray):0.00}";

    /// <summary>The five landmarks relative to the face box (0-1), for a log line.</summary>
    private static string Landmarks(FaceBox face) => string.Join(" ", face.Landmarks.Select(p =>
        $"({(p.X - face.X) / Math.Max(1, face.Width):0.00},{(p.Y - face.Y) / Math.Max(1, face.Height):0.00})"));

    /// <summary>When this face beats the track's best so far, crops the moving area (plus the
    /// snapshot margin) from the same full-resolution frame and hands it to the pipeline. The frame is
    /// read again rather than copied whole on every look; if a newer frame has arrived meanwhile the
    /// face may not be in it, so the snapshot is skipped until the next look.</summary>
    private void TrySnapshot(LookRequest request, DateTime atUtc, FaceSnapshotScore score)
    {
        if (_bestSnapshotByTrack.TryGetValue(request.TrackId, out var best) && !score.Beats(best)) return;

        var person = new NormalizedBox(request.X, request.Y, request.W, request.H);
        var area = request.Area is { } a ? a.Union(person) : person;
        var margin = Math.Clamp(_request.SnapshotMarginPercent, 0, 100) / 100.0;
        var (x, y, w, h) = LarisVMS.Media.SnapshotImageCapture.ComputeCropRect(area.X, area.Y, area.W, area.H, _width, _height, margin);

        BgraImage? region = null;
        var readAt = _slot.TryRead(frame =>
        {
            if (frame.Length >= _width * _height * 4) region = BgraImage.Crop(frame, _width, _height, x, y, w, h);
        });
        if (readAt != atUtc || region is null) return;

        var image = BgraOps.CropRectToWebp(region.Pixels, region.Width, region.Height,
            new SKRectI(0, 0, region.Width, region.Height), SnapshotWebpQuality);
        if (image is null) return;

        // Track ids only grow; a long-running camera would otherwise keep every one.
        if (_bestSnapshotByTrack.Count > 512) _bestSnapshotByTrack.Clear();
        _bestSnapshotByTrack[request.TrackId] = score;
        _faceSnapshot!(new FaceSnapshot(request.TrackId, atUtc, image, person, request.Confidence, score));
    }

    /// <summary>The face with some margin (35% each side), at most 160 px on the long edge, as WebP.</summary>
    internal static byte[]? EncodeThumbnail(BgraImage crop, FaceBox face)
    {
        var margin = 0.35f;
        var x = (int)Math.Clamp(face.X - face.Width * margin, 0, crop.Width - 1);
        var y = (int)Math.Clamp(face.Y - face.Height * margin, 0, crop.Height - 1);
        var w = (int)Math.Clamp(face.Width * (1 + 2 * margin), 2, crop.Width - x);
        var h = (int)Math.Clamp(face.Height * (1 + 2 * margin), 2, crop.Height - y);
        if (w < 2 || h < 2) return null;
        try
        {
            var info = new SKImageInfo(crop.Width, crop.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            var handle = GCHandle.Alloc(crop.Pixels, GCHandleType.Pinned);
            try
            {
                using var full = new SKBitmap();
                if (!full.InstallPixels(info, handle.AddrOfPinnedObject(), info.RowBytes)) return null;
                using var region = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
                using (var canvas = new SKCanvas(region))
                    canvas.DrawBitmap(full, new SKRect(x, y, x + w, y + h), new SKRect(0, 0, w, h));

                var scale = Math.Min(1.0, ThumbnailMaxEdge / (double)Math.Max(w, h));
                SKBitmap toEncode = region;
                SKBitmap? scaled = null;
                if (scale < 1.0)
                {
                    scaled = region.Resize(new SKImageInfo(Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale))),
                        SKSamplingOptions.Default);
                    if (scaled is not null) toEncode = scaled;
                }
                using (scaled)
                using (var image = SKImage.FromBitmap(toEncode))
                using (var data = image.Encode(SKEncodedImageFormat.Webp, ThumbnailQuality))
                    return data?.ToArray();
            }
            finally
            {
                handle.Free();
            }
        }
        catch
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _requests.Writer.TryComplete();
        Task sessionTask;
        lock (_captureLock)
        {
            _cts.Cancel();
            sessionTask = _sessionTask;
        }
        try { await Task.WhenAll(sessionTask, _loopTask); }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Face worker shutdown ended with an error (harmless — already stopping).");
        }
        // The slot is the caller's (see the constructor).
        _cts.Dispose();
    }
}
