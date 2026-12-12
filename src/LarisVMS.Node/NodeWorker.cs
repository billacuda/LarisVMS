using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using LarisVMS.Core;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Security;
using LarisVMS.Core.Enums;
using LarisVMS.Core.Logging;
using LarisVMS.Media;
using LarisVMS.Node.Update;
using LarisVMS.Onvif.Clients;
using LarisVMS.Onvif.Soap;
using LarisVMS.Relay;

namespace LarisVMS.Node;

public class NodeWorker(NodeApiClient api, string ffmpegPath, string fallbackStorageRoot, int livePort,
    NodeConfig registration, ILoggerFactory loggerFactory, OnvifEventsClient onvifEventsClient,
    UpdateService updateService, FileLoggerProvider fileLogger,
    ClientEndpointConfig clientEndpoint, CertHolder? certHolder,
    PartnerHealthTracker partnerHealthTracker, FootageStore footage) : BackgroundService
{
    private readonly ILogger<NodeWorker> _logger = loggerFactory.CreateLogger<NodeWorker>();
    private string _appliedLogLevel = "Information";

    // Concurrent, not a plain Dictionary: written only from the reconcile loop, but read from
    // Program.cs's /live WebSocket endpoint (M5) on ASP.NET Core's own request threads — a live
    // viewer looking up a camera's active RecordingSession is a genuine concurrent reader.
    private readonly ConcurrentDictionary<Guid, CameraRecorder> _active = new();

    private readonly ConcurrentQueue<SegmentReportItem> _pendingSegments = new();
    private readonly ConcurrentQueue<StreamInfoReportItem> _pendingStreamInfo = new();
    private readonly UpdateBackoff _updateBackoff = new();
    private readonly long _startedTicks = Environment.TickCount64;

    // Each camera's most recent recording task, so the session replacing it can wait for it to end.
    private readonly ConcurrentDictionary<Guid, Task> _lastRecordingRun = new();

    // M8: only ever written from the reconcile loop, same as _active, though nothing on a request
    // thread reads it in pass 1 (no live motion-state endpoint yet) — kept concurrent anyway so
    // ExecuteAsync's shutdown path (ends both dictionaries the same way) doesn't need special-casing.
    private readonly ConcurrentDictionary<Guid, CameraMotionRecorder> _activeMotion = new();
    private readonly ConcurrentQueue<MotionSpanReportItem> _pendingMotionSpans = new();

    // M18: adaptive streaming's Sub live sessions — same concurrency reasoning as _active above (read
    // from Program.cs's /live WebSocket endpoint on request threads, written only from the reconcile
    // loop).
    private readonly ConcurrentDictionary<Guid, CameraLiveSubRecorder> _activeLiveSub = new();

    // M8 pass 6: same shape as _activeMotion/_pendingMotionSpans above, for ONVIF PullPoint camera
    // events instead of server-side substream frame-diffing — a camera can have either signal
    // source, both, or neither, independently (see ReconcileEvents and DecideMotionSegment's use of
    // both dictionaries together).
    private readonly ConcurrentDictionary<Guid, CameraEventRecorder> _activeEvents = new();
    private readonly ConcurrentDictionary<Guid, CameraIntegrationRecorder> _activeIntegrations = new();
    private readonly ConcurrentQueue<CameraEventReportItem> _pendingCameraEvents = new();

    // Object detection plan decisions 2/3/7: NodeWorker holds no session object of its own for AI
    // detection (the whole pipeline lives in the sibling LarisVMS.Vision.Service process) — just
    // enough bookkeeping to avoid redundant start calls and to fold Vision Service's own reports
    // into the existing _pendingMotionSpans pipeline. Concurrent for the same reason _active is:
    // read from Program.cs's own new localhost-only POST /detections handler (a request thread),
    // written from the reconcile loop.
    private readonly ConcurrentDictionary<Guid, CameraVisionRecorder> _activeVision = new();
    private readonly ConcurrentDictionary<Guid, byte> _warnedVisionNoAccelerator = new();
    private readonly ConcurrentDictionary<Guid, byte> _warnedVisionMissingSubStream = new();
    private readonly VisionServiceSupervisor _visionSupervisor =
        new(AppContext.BaseDirectory, ffmpegPath, loggerFactory.CreateLogger<VisionServiceSupervisor>());
    // Fetches the ~320 MB onnxruntime_providers_cuda.dll from the server on demand — it isn't in the
    // node package (see CudaProviderProvisioner). Only does anything on an NVIDIA node with the CUDA
    // Toolkit installed.
    private readonly CudaProviderProvisioner _cudaProvider =
        new(AppContext.BaseDirectory, api, loggerFactory.CreateLogger<CudaProviderProvisioner>());
    // Explicit timeout rather than HttpClient's 100s default. Nothing on this loopback control channel
    // is long-running any more: /start used to block for the whole detection-engine build (minutes,
    // with TensorRT), and a 100s timeout there meant every slow start failed client-side, dropped its
    // _activeVision entry, and got re-sent on the next 30s reconcile — which tore down the in-progress
    // build and started another. The Vision Service now builds its engines off the request path, so a
    // call that takes even 15s here means something is genuinely wrong and should say so quickly.
    private readonly HttpClient _visionHttp = NewVisionHttpClient();

    private static HttpClient NewVisionHttpClient()
    {
        var client = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{VisionServiceSupervisor.Port}/"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        // The Vision Service refuses any request without it (LocalControlSecret).
        client.DefaultRequestHeaders.Add(LarisVMS.Core.Security.LocalControlSecret.HeaderName, VisionServiceSupervisor.ControlSecret);
        return client;
    }

    // Cameras with a /start POST in flight right now. Without this, a start that outlives a reconcile
    // tick gets issued again by the next one (the _activeVision entry is removed on failure, and a
    // timeout is a failure), stacking concurrent starts for the same camera — each of which replaces
    // the pipeline the previous one was still setting up.
    private readonly ConcurrentDictionary<Guid, byte> _visionStartsInFlight = new();

    // Section H: per-camera engine-build state, refreshed every reconcile by
    // RefreshVisionCameraStatusesAsync and read by EnqueueHealthReports — the Dashboard's "still
    // starting AI detection" spinner data source.
    private readonly ConcurrentDictionary<Guid, VisionCameraStatusDto> _visionCameraStatus = new();

    /// <summary>Same client this worker's own reconcile loop uses to start/stop watching a camera —
    /// exposed so DetectionOverlayHandler (decision 6's live-view box overlay) can poll
    /// GET /cameras/{id}/detections without opening a second HttpClient against the same base
    /// address.</summary>
    public HttpClient VisionHttpClient => _visionHttp;
    private IReadOnlyList<AiAccelerator> _detectedAccelerators = [];
    private AiAccelerator? _resolvedAccelerator;
    private DetectionModelFamily _resolvedDetectionModelFamily = DetectionModelFamily.DFine;
    // Node-wide (not per-camera) — set once the first time DetectionModelSelection.Choose actually
    // substitutes D-FINE for an unimplemented family, so the log isn't repeated every reconcile.
    private bool _warnedDetectionModelFallback;

    // Lets an admin save on Web (Detection settings or a per-node override) hit /reconcile-now on
    // this node instead of waiting up to 30s for ReconcileLoopAsync's own timer — the hot-swap logic
    // itself (ReconcileVision's signature comparison -> StartOrReplaceAsync) is unchanged, only how
    // soon the loop gets around to re-running it. A 1-count semaphore: multiple requests to reconcile
    // "now" before the loop actually wakes just collapse into one wake, which is exactly what's wanted
    // (Release() below no-ops via the try/catch once the loop is already about to run).
    private readonly SemaphoreSlim _reconcileNowSignal = new(0, 1);

    /// <summary>Wakes <see cref="ReconcileLoopAsync"/> immediately instead of waiting out its current
    /// 30s delay — called from the node's own <c>POST /reconcile-now</c> endpoint.</summary>
    public void RequestImmediateReconcile()
    {
        try { _reconcileNowSignal.Release(); }
        catch (SemaphoreFullException) { /* a wake is already pending — nothing more to do */ }
    }

    // M8 pass 2: each camera's SegmentCompleted handler (see HandleSegmentCompleted) fires from
    // that camera's own RecordingSession.RunAsync task, so multiple cameras can call in
    // concurrently — a plain HashSet would race. TryAdd used purely as a "have we warned about
    // this camera already" gate, value itself is unused.
    private readonly ConcurrentDictionary<Guid, byte> _warnedMotionModeMissingSession = new();

    // Schedule/Event pass: same TryAdd-gate shape as _warnedMotionModeMissingSession above, one per
    // new mode's own "nothing configured to gate on" case.
    private readonly ConcurrentDictionary<Guid, byte> _warnedEventModeMissingRule = new();
    private readonly ConcurrentDictionary<Guid, byte> _warnedScheduleModeMissingWindows = new();

    // M8 pass 3, generalized in the Schedule/Event pass: a Motion- or Event-mode segment's
    // keep/discard decision is deferred (not made the instant it completes) so an event starting
    // shortly *after* a segment ends can still claim it as pre-roll — see
    // PendingGatedSegmentDecision and GatedDecisionLoopAsync. Concurrent for the same reason as the
    // other queues here: enqueued from whichever camera's RecordingSession task happens to complete
    // a segment, dequeued from the single decision loop. Schedule and Manual segments only come here
    // to be discarded, after the grace period — see HandleSegmentCompleted's doc comment.
    private readonly ConcurrentQueue<PendingGatedSegmentDecision> _pendingGatedDecisions = new();

    // M8 pass 6: a real, confirmed bug — RecordingSession.SegmentCompleted used to close over the
    // NodeConfigCameraDto from whichever reconcile cycle first started that camera's recording, and
    // was only ever wired up once (inside "if a camera isn't already active"). Editing Recording
    // Mode (or the pre/post-roll seconds) on a camera that was already recording under Continuous
    // therefore had no effect at all — not delayed, not partial, silently *nothing* — until the
    // session happened to restart for an unrelated reason (camera reassignment, node restart).
    // Confirmed live: three cameras set to Motion mode had every single segment retained with zero
    // gaps for 35+ hours, which is only possible if the gating code was never actually being
    // reached. Updated every reconcile for every camera (new or already active), read fresh by
    // HandleSegmentCompleted on every completed segment instead of trusting a value from whenever
    // the session happened to start.
    private readonly ConcurrentDictionary<Guid, NodeConfigCameraDto> _latestCameraConfig = new();

    // Only ever touched from ReconcileLoopAsync's single loop — never concurrently, unlike
    // MediaSigningKey below, so this doesn't need to be volatile. Seeded from whatever this node
    // had cached from its last successful reconcile before this process started; see
    // TryStartFromCacheIfIdle.
    private NodeConfigResponse? _cachedConfig = registration.CachedConfig;

    // The live, on-disk view of this node's own credentials/registration. Distinct from the `registration`
    // primary-ctor param (a snapshot at process start) because the failover plan's phase 5 lets central
    // roll two of its fields at runtime: CheckInNonce every heartbeat (5a) and, when rotation is armed,
    // Secret (5b). Every persisted node.config write goes through this so neither is ever clobbered by
    // a stale copy. Touched only from the single reconcile loop.
    private NodeConfig _registration = registration;

    // M17: probed once at startup (see ExecuteAsync) and reported on every heartbeat thereafter —
    // hardware and the installed ffmpeg build don't change while this process is running, so there's
    // no reason to re-run FfmpegCapabilityProber on a schedule. Null until that first probe
    // completes (heartbeat reports whatever it has; a null DetectedEncoders leaves the server's
    // previously-stored value alone rather than clearing it — see NodeService.RecordHeartbeatAsync).
    private IReadOnlyList<string>? _detectedEncoders;

    // Sampled once per heartbeat; CPU and network are deltas since the previous heartbeat.
    private readonly HostStatsSampler _hostStats = new();

    // Probed once at startup alongside the encoders (same "the installed ffmpeg build doesn't
    // change while this process runs" reasoning) — gates whether this node writes hover thumbnails
    // and segment-seek snapshot crops as WebP or falls back to JPEG. The Vision Service's eager
    // crops are always WebP (SkiaSharp, no ffmpeg). Defaults false so a node that hasn't finished
    // probing keeps producing JPEG until it has.
    private bool _webpSupported;

    // This node's ffmpeg loses a camera's AAC audio when it's copied, so it's re-encoded instead.
    private bool _copyDropsAac;

    /// <summary>Whether this node's ffmpeg can encode WebP (libwebp) — read by the thumbnail and
    /// snapshot-image routes to pick the cache file's format. See <see cref="_webpSupported"/>.</summary>
    public bool WebpSupported => _webpSupported;

    /// <summary>The active RecordingSession for a camera this node is currently recording, or null
    /// if it isn't assigned here (or isn't recording yet). Used by the live-view WebSocket endpoint
    /// to attach a viewer to the right session's tee'd live fanout.</summary>
    public RecordingSession? TryGetSession(Guid cameraId) => _active.TryGetValue(cameraId, out var r) ? r.Session : null;

    /// <summary>How many cameras this node currently has a recorder for — reported by the <c>/health</c>
    /// endpoint (failover plan phase 3) so a partner node / central / proxy probe sees "the service is
    /// up AND doing its job", not just a socket that accepts. A count of 0 on a node that should be
    /// recording is still "up" — the caller decides what to make of it.</summary>
    public int ActiveRecordingCount => _active.Count;

    /// <summary>The camera's config from the most recent reconcile (credentials included), or null when
    /// this node hasn't been handed that camera — two-way audio uses it to reach the camera directly.</summary>
    /// <summary>The ffmpeg encoders this node's capability probe found (empty until it has run).</summary>
    public IReadOnlyList<string> DetectedEncoders => _detectedEncoders ?? [];

    public NodeConfigCameraDto? TryGetCameraConfig(Guid cameraId)
        => _latestCameraConfig.TryGetValue(cameraId, out var c) ? c : null;

    /// <summary>Every camera config from the most recent reconcile (FootageEncryptionWorker's sweep).</summary>
    public IReadOnlyCollection<NodeConfigCameraDto> CameraConfigs => _latestCameraConfig.Values.ToList();

    /// <summary>Whether this camera's cached images (thumbnails, snapshots) are encrypted at rest.</summary>
    public bool EncryptsImages(Guid cameraId) => TryGetCameraConfig(cameraId)?.EncryptFootage == "VideoAndImages";

    /// <summary>The footage store every read and write of footage on this node goes through.</summary>
    public FootageStore Footage => footage;

    /// <summary>The camera's configured name from the most recent reconcile, for log lines — or the
    /// short GUID form when this node hasn't been handed that camera's config yet.</summary>
    public string CameraDisplayName(Guid cameraId)
        => _latestCameraConfig.TryGetValue(cameraId, out var c) && !string.IsNullOrWhiteSpace(c.Name)
            ? c.Name
            : cameraId.ToString("N")[..8];

    // M18 follow-up: the /playback-segment route's partial-fetch fragment index (see
    // Program.cs) — keyed on full file path since a completed segment file never changes, so its
    // index never goes stale. Crude bulk-clear-on-overflow bound rather than a real LRU, same
    // simplicity trade-off SettingsResolver's own cache already makes: this node's own segments
    // rarely have more than a few hundred actively scrubbed-through at once, and a cleared cache
    // just costs one extra rebuild on its next miss, not a correctness problem.
    private readonly ConcurrentDictionary<string, IReadOnlyList<Mp4Fragment>> _fragmentIndexCache = new();
    private const int MaxFragmentIndexCacheEntries = 500;

    /// <summary>Builds (or reuses a cached) byte-offset/media-time index for one segment file — see
    /// Mp4FragmentIndexer's own doc comment for how. Retries a few times (StorageRetry) on a
    /// transient storage I/O error — confirmed live as a real need on this fleet's SMB-backed storage
    /// — before giving up; a final failure returns an empty list and is deliberately NOT cached, so
    /// the next request tries again rather than being stuck treating a transient failure as "this
    /// file has no fragments" forever.</summary>
    public async Task<IReadOnlyList<Mp4Fragment>> GetOrBuildFragmentIndexAsync(string fullPath, CancellationToken ct)
    {
        if (_fragmentIndexCache.TryGetValue(fullPath, out var cached)) return cached;
        if (_fragmentIndexCache.Count > MaxFragmentIndexCacheEntries) _fragmentIndexCache.Clear();

        IReadOnlyList<Mp4Fragment> fragments;
        try
        {
            fragments = await StorageRetry.ExecuteAsync(_logger, $"Fragment index build for {fullPath}", async () =>
            {
                // Byte offsets are into the plaintext — the same view the playback endpoint serves.
                await using var fs = await footage.OpenReadAsync(fullPath, ct);
                return (IReadOnlyList<Mp4Fragment>)Mp4FragmentIndexer.Build(fs);
            }, ct);
        }
        catch (Exception ex) when (ex is IOException or System.Security.Cryptography.CryptographicException)
        {
            return [];
        }

        _fragmentIndexCache[fullPath] = fragments;
        return fragments;
    }

    /// <summary>The active Sub live session for a camera, if adaptive streaming is enabled and one is
    /// running — null covers every reason it might not be (toggle off, camera has no enabled Sub
    /// stream, not assigned here, session hasn't started yet) identically, since the /live endpoint's
    /// only reaction to any of them is the same: fall back to Main.</summary>
    public ILiveSource? TryGetLiveSubSession(Guid cameraId) => _activeLiveSub.TryGetValue(cameraId, out var r) ? r.Session : null;

    /// <summary>Object detection plan pass 3c-1: the currently-running MotionSession for a camera, if
    /// ServerMotion is active on it — null covers "not this node," "not currently recording," and
    /// "this camera's motion source isn't ServerMotion" identically, since MotionZoneOverlayHandler's
    /// only reaction to any of them is the same: report no scores for this tick.</summary>
    public MotionSession? TryGetMotionSession(Guid cameraId) => _activeMotion.TryGetValue(cameraId, out var r) ? r.Session : null;

    /// <summary>Opens a short-lived RTSP session against the camera's Main stream and grabs one
    /// frame — null if the camera isn't assigned to this node (nothing to grab from) or the grab
    /// itself fails (camera unreachable, auth failure, timeout — see SnapshotCapture).</summary>
    /// <summary>One frame from the live camera, with its privacy areas blacked out as in its
    /// recordings — unless <paramref name="raw"/> (the zone editor, which needs the whole picture
    /// to draw them). Null, never unmasked, when the camera's zones aren't known yet.</summary>
    public Task<byte[]?> CaptureSnapshotAsync(Guid cameraId, bool raw, CancellationToken ct)
    {
        if (!_active.TryGetValue(cameraId, out var recorder)) return Task.FromResult<byte[]?>(null);
        if (raw) return SnapshotCapture.CaptureAsync(ffmpegPath, recorder.RtspUri, ct);
        if (!_latestCameraConfig.TryGetValue(cameraId, out var camera)) return Task.FromResult<byte[]?>(null);
        return SnapshotCapture.CaptureAsync(ffmpegPath, recorder.RtspUri, ct, privacyMaskFilters: BuildPrivacyMaskFilters(camera.Zones));
    }

    // Concurrency caps for M7 pass 2 hover-thumbnail extraction — a real, confirmed risk without
    // this: each cache-miss spawns its own ffmpeg process, and a fast sweep across an uncached
    // stretch of timeline could otherwise fire off dozens of them at once, competing with this
    // node's own live recording ffmpeg processes for CPU/disk. On-demand (hover) and background
    // (catch-up) requests get separate, small gates rather than sharing one pool — background
    // generation must never be able to starve a user actively waiting on a hover preview, and the
    // reverse (a hover burst) shouldn't be able to fully starve backfill either.
    private static readonly SemaphoreSlim OnDemandThumbnailGate = new(2, 2);
    private static readonly SemaphoreSlim BackgroundThumbnailGate = new(1, 1);

    /// <summary>M7 pass 2: extracts one JPEG frame from an already-recorded segment file — unlike
    /// CaptureSnapshotAsync (live RTSP), there's no "is this camera currently assigned here" check:
    /// the /playback-thumbnail route's own directory-prefix validation already confirms filePath
    /// belongs to this node's own storage before this is ever called. Bounded by
    /// OnDemandThumbnailGate — a hover request that can't get a slot within 3s gives up (the caller
    /// renders "No preview available") rather than piling up behind an unbounded queue for a preview
    /// that may already be stale by the time it'd be served.</summary>
    public async Task<byte[]?> CaptureThumbnailAsync(string filePath, int offsetSeconds, CancellationToken ct, int maxDimension = ThumbnailCapture.DefaultMaxDimension, int quality = ThumbnailCapture.DefaultQuality, bool webp = false)
    {
        using var gateCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        gateCts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await OnDemandThumbnailGate.WaitAsync(gateCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Logged as its own distinct case: a bare "capture returned null" at the call site is
            // indistinguishable from a genuine ffmpeg failure otherwise, which is exactly what made a
            // gate-contention burst (see OnDemandSnapshotGate's own doc comment for a confirmed live
            // case of this on the sibling gate) look like a data/geometry bug instead of a busy gate.
            _logger.LogWarning("On-demand thumbnail capture for {FilePath} at offset {OffsetSeconds}s gave up after {Timeout}s waiting for a free OnDemandThumbnailGate slot.", filePath, offsetSeconds, 3);
            return null; // gate stayed full for 3s straight — treat like any other capture failure
        }
        try
        {
            return await ThumbnailCapture.CaptureAsync(ffmpegPath, await footage.FfmpegInputAsync(filePath, ct), offsetSeconds, ct, maxDimension: maxDimension, quality: quality, webp: webp);
        }
        finally
        {
            OnDemandThumbnailGate.Release();
        }
    }

    /// <summary>Same extraction, for ThumbnailBackfillService's low-priority background catch-up
    /// loop instead of a live hover request — its own smaller gate (one at a time) plus BelowNormal
    /// OS process priority (see ThumbnailCapture.CaptureAsync's lowPriority parameter) so it never
    /// meaningfully competes with live recording or an on-demand hover. Waits for a slot rather than
    /// giving up on a timeout, since nothing is blocked synchronously waiting on this.</summary>
    public async Task<byte[]?> CaptureThumbnailInBackgroundAsync(string filePath, int offsetSeconds, CancellationToken ct, bool webp = false)
    {
        await BackgroundThumbnailGate.WaitAsync(ct);
        try
        {
            return await ThumbnailCapture.CaptureAsync(ffmpegPath, await footage.FfmpegInputAsync(filePath, ct), offsetSeconds, ct, lowPriority: true, webp: webp);
        }
        finally
        {
            BackgroundThumbnailGate.Release();
        }
    }

    // Object detection plan decision 10: its own gate, mirroring OnDemandThumbnailGate above —
    // separate from it (not shared) for the same reason the thumbnail on-demand/background gates are
    // kept apart: a burst of snapshot-image requests shouldn't be able to starve an ordinary hover
    // preview, or vice versa.
    //
    // Sized (and timed out) very differently from OnDemandThumbnailGate despite the "mirrors it"
    // framing above, because the two have genuinely different traffic shapes: a hover hits this gate
    // one request at a time as the viewer's mouse moves, where an old request really is stale by the
    // time a slot frees up (the 3s give-up is right there). The Snapshots page instead requests up to
    // a full page's worth of AI-detection cards (24) in one burst on load — every one of them still
    // wants its image, none are stale — and a single capture measured live at 3.5-4.4s. At the
    // original size(2)/3s, only the first couple of a 24-card burst could ever get a slot in time;
    // every other card 502'd — confirmed live, and it looked like a data/geometry bug (a fixed set of
    // spans always failing) purely because the same handful kept losing the race on every reload.
    private static readonly SemaphoreSlim OnDemandSnapshotGate = new(6, 6);
    private static readonly TimeSpan OnDemandSnapshotGateTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Object detection plan decision 10: extracts one cropped JPEG frame from an
    /// already-recorded segment file for an AI-detection MotionSpan's best-frame image — same
    /// "no camera-assignment check" reasoning as CaptureThumbnailAsync (the /snapshot-image route's
    /// own directory-prefix validation already confirms filePath belongs to this node before this is
    /// ever called).</summary>
    public async Task<byte[]?> CaptureSnapshotImageAsync(string filePath, double offsetSeconds,
        double boxX, double boxY, double boxW, double boxH, int frameWidth, int frameHeight, CancellationToken ct,
        bool webp = false)
    {
        using var gateCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        gateCts.CancelAfter(OnDemandSnapshotGateTimeout);
        try
        {
            await OnDemandSnapshotGate.WaitAsync(gateCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // See CaptureThumbnailAsync's identical log for why this is worth distinguishing from a
            // genuine ffmpeg failure — this exact gate at its old size(2)/3s is the confirmed live
            // cause of what looked like a handful of AI-detection spans always failing to crop.
            _logger.LogWarning("On-demand snapshot-image capture for {FilePath} at offset {OffsetSeconds:0.###}s gave up after {Timeout}s waiting for a free OnDemandSnapshotGate slot.", filePath, offsetSeconds, OnDemandSnapshotGateTimeout.TotalSeconds);
            return null; // gate stayed full for the whole timeout — treat like any other capture failure
        }
        try
        {
            return await SnapshotImageCapture.CaptureAsync(ffmpegPath, await footage.FfmpegInputAsync(filePath, ct), offsetSeconds, boxX, boxY, boxW, boxH, frameWidth, frameHeight, ct, logger: _logger, webp: webp);
        }
        finally
        {
            OnDemandSnapshotGate.Release();
        }
    }

    /// <summary>The key currently used to validate incoming live-view tokens. Seeded from the locally
    /// persisted registration (set for any node that registered after M5 shipped), then kept current
    /// by every reconcile cycle's GetConfigAsync response — the server hands this out through the
    /// same config the node already polls every 30s, specifically so a node that registered *before*
    /// M5 (and so has none stored locally) self-heals within one cycle without needing to
    /// re-register, which would mean a brand new NodeId. Volatile: read from the live endpoint's
    /// request threads, written from the reconcile loop.</summary>
    public volatile string? MediaSigningKey = registration.MediaSigningKey;

    /// <summary>The storage root the most recent reconcile resolved (config's StorageRootPath, or
    /// fallbackStorageRoot when unset) — M7's /playback-segment endpoint needs this to build the
    /// same cam-{cameraId}/main path RecordingSession writes to, without a second source of truth
    /// for where recordings live. Null until the first reconcile (live or cached-fallback)
    /// completes. Volatile for the same reason as MediaSigningKey: read from request threads,
    /// written from the reconcile loop.</summary>
    public volatile string? StorageRoot;

    /// <summary>The archive storage root the most recent reconcile resolved (config's
    /// ArchiveRootPath), or null when no archive volume is configured. The media endpoints accept a
    /// segment path under either this or <see cref="StorageRoot"/>; StorageManager moves aged-out
    /// footage here. Volatile for the same read-from-request-threads reason as StorageRoot.</summary>
    public volatile string? ArchiveRoot;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // M17: best-effort, same reasoning as every other probe on this path — a failed/empty result
        // (FfmpegCapabilityProber never throws) just means this node reports no detected encoders
        // this run rather than blocking startup on it.
        // Object detection plan decision 2: probed once, same reasoning as encoders below — this
        // node's hardware doesn't change while the process is running. AccelSelection combines this
        // with the admin's own AiAccelerator choice (from config, resolved fresh every reconcile)
        // to decide which accelerator to actually use.
        _detectedAccelerators = await AccelCapabilityProber.ProbeAsync();
        _logger.LogInformation("Detected AI accelerator(s): {Accelerators}",
            _detectedAccelerators.Count > 0 ? string.Join(", ", _detectedAccelerators) : "(none detected)");

        // ffmpeg lists hardware encoders it was built with even when the GPU isn't there; only the ones
        // this machine's GPUs can run are kept (FfmpegCapabilityProber.WithoutMissingHardware).
        _detectedEncoders = FfmpegCapabilityProber.WithoutMissingHardware(
            await FfmpegCapabilityProber.ProbeAsync(ffmpegPath, stoppingToken),
            nvidia: _detectedAccelerators.Contains(AiAccelerator.Nvidia),
            intel: _detectedAccelerators.Contains(AiAccelerator.Intel),
            amd: _detectedAccelerators.Contains(AiAccelerator.Amd));
        _logger.LogInformation("Detected encoder(s): {Encoders}",
            _detectedEncoders.Count > 0 ? string.Join(", ", _detectedEncoders) : "(none — ffmpeg -encoders probe found nothing recognized, or failed)");

        _webpSupported = await FfmpegCapabilityProber.HasLibWebpAsync(ffmpegPath, stoppingToken);
        _logger.LogInformation("Cached thumbnail/snapshot image format: {Format}",
            _webpSupported ? "WebP (ffmpeg has libwebp)" : "JPEG (ffmpeg has no libwebp encoder)");

        _copyDropsAac = await FfmpegCapabilityProber.CopyDropsAacAsync(ffmpegPath, stoppingToken);
        if (_copyDropsAac)
            _logger.LogInformation("This is ffmpeg 7.1, which loses AAC audio when copying it from a camera: audio is re-encoded instead. ffmpeg 8 or newer copies it.");

        var reconcileLoop = ReconcileLoopAsync(stoppingToken);
        var segmentReportLoop = SegmentReportLoopAsync(stoppingToken);
        var gatedDecisionLoop = GatedDecisionLoopAsync(stoppingToken);
        var processHealthLoop = ProcessHealthLoopAsync(stoppingToken);

        try
        {
            await Task.WhenAll(reconcileLoop, segmentReportLoop, gatedDecisionLoop, processHealthLoop);
        }
        catch (OperationCanceledException) { }
        finally
        {
            // FIRST, before any of the winding-down below. This kills a child process that holds
            // open file handles (its own exe, onnxruntime and the CUDA/cuDNN natives beside it) and
            // a GPU context, and everything after it is best-effort network I/O that is allowed to
            // be slow: the flushes below run with CancellationToken.None and carry the API client's
            // own per-call timeout, so a server that's unreachable at shutdown can push this block
            // past the host's ShutdownTimeout. When that fires, whatever is left in this finally
            // never runs — and this used to be the very last line, so the one step that must not be
            // skipped was the first to be lost. Confirmed on a real node: `Stop-Service` returned
            // with LarisVMS.Vision.Service.exe still running, which then failed a same-path DLL copy
            // with "being used by another process". The job object in VisionServiceSupervisor is the
            // backstop for the paths no finally block can cover at all (crash, taskkill).
            _visionSupervisor.Stop();

            foreach (var recorder in _active.Values) recorder.Cts.Cancel();
            foreach (var motion in _activeMotion.Values) motion.Cts.Cancel();
            foreach (var events in _activeEvents.Values) events.Cts.Cancel();
            foreach (var integration in _activeIntegrations.Values) integration.Cts.Cancel();
            foreach (var liveSub in _activeLiveSub.Values) liveSub.Cts.Cancel();
            await Task.WhenAll(_active.Values.Select(r => r.RunTask)
                .Concat(_activeMotion.Values.Select(m => m.RunTask))
                .Concat(_activeEvents.Values.Select(e => e.RunTask))
                .Concat(_activeIntegrations.Values.Select(i => i.RunTask))
                .Concat(_activeLiveSub.Values.Select(l => l.RunTask)));

            // Decide every still-pending segment now, with whatever motion state is left, rather
            // than lose track of it — the motion sessions above were just cancelled, but their
            // MotionSession objects (and the LastMotionAtUtc they hold per zone) aren't cleared by
            // that, so this still reflects the freshest information actually available.
            while (_pendingGatedDecisions.TryDequeue(out var pending)) DecideGatedSegment(pending, shuttingDown: true);

            await FlushSegmentsAsync(CancellationToken.None);
            await FlushStreamInfoAsync(CancellationToken.None);
            await FlushMotionSpansAsync(CancellationToken.None);
            await FlushCameraEventsAsync(CancellationToken.None);

            // No RunTask to await for AI detection — the whole pipeline lives in the sibling
            // process, not an in-process session object — so stopping it is just tearing down the
            // process itself. Vision Service's own shutdown (CameraDetectionPipeline.DisposeAsync)
            // flushes any in-progress spans and reports them back before it exits, the same
            // philosophy every other session type here already follows.
            _visionSupervisor.Stop();
        }
    }

    private async Task GatedDecisionLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { break; }

            ProcessDueGatedDecisions();
        }
    }

    private void ProcessDueGatedDecisions()
    {
        var now = DateTime.UtcNow;
        List<PendingGatedSegmentDecision>? stillPending = null;

        while (_pendingGatedDecisions.TryDequeue(out var pending))
        {
            if (pending.DecideAtUtc > now)
            {
                (stillPending ??= []).Add(pending);
                continue;
            }
            // One segment's failure must not end this loop: no Motion or Event segment would be kept or
            // discarded again until the node restarted.
            try { DecideGatedSegment(pending); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not decide whether to keep segment {FilePath} — will try again.", pending.Segment.FilePath);
                (stillPending ??= []).Add(pending);
            }
        }

        if (stillPending is not null)
            foreach (var p in stillPending) _pendingGatedDecisions.Enqueue(p);
    }

    private async Task ReconcileLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var config = await api.GetConfigAsync(ct);
                MediaSigningKey = config.MediaSigningKey;
                ApplyCameraCertificatePins(config);
                // Failover plan phase 3: hand PartnerProbeService the current list of nodes this one
                // backs up (it probes their /health on its own cadence; the results ride the next
                // heartbeat below).
                partnerHealthTracker.SetPartners(config.PartnersToProbe);
                ApplyFootageRanges(config);
                var storageRoot = Reconcile(config, ct);
                PersistConfigCache(config);
                var usage = DiskSpace.TryGetUsage(storageRoot);
                // Archive volume (SMB / USB) usage — only measured when an archive root is configured.
                var archiveUsage = ArchiveRoot is { } archiveRoot ? DiskSpace.TryGetUsage(archiveRoot) : null;
                // Primary volume over the watermark → footage is being archived/deleted early; surfaced
                // as a warning next to the node on Admin/Nodes.
                var storagePressure = usage is { TotalBytes: > 0 } u
                    && 100.0 * (u.TotalBytes - u.FreeBytes) / u.TotalBytes > config.WatermarkPercent;
                var visionBackend = await _visionSupervisor.TryGetBackendAsync(ct);
                var refusals = CameraCertificateRefusals.Drain();
                NodeHeartbeatResponse heartbeat;
                try
                {
                heartbeat = await api.HeartbeatAsync(new NodeHeartbeatRequest(NodeVersion.Current, usage?.FreeBytes, usage?.TotalBytes, livePort,
                    DateTime.UtcNow, _detectedEncoders?.ToList(), _detectedAccelerators.Select(a => a.ToString()).ToList(),
                    archiveUsage?.FreeBytes, archiveUsage?.TotalBytes, storagePressure,
                    // Failover plan phase 5a: echo the rolling nonce central issued last time.
                    _registration.CheckInNonce,
                    // Failover plan phase 1: report the state of the client HTTPS endpoint.
                    clientEndpoint.Enabled && certHolder is { Current: not null } ? clientEndpoint.Port : null,
                    certHolder?.Current?.NotAfter.ToUniversalTime(),
                    certHolder is not null ? certHolder.IsSelfSigned : null,
                    certHolder?.LastError,
                    // Failover plan phase 3: this node's /health verdicts on the partners it backs up.
                    partnerHealthTracker.CurrentReports(),
                    // Dashboard: this machine's CPU, memory and network load.
                    HostStats: _hostStats.Sample(),
                    StorageBlockedByEvidenceLocks: EvidenceLockStorageState.BlockedByEvidenceLocks,
                    // What AI detection is actually running on, so a slow fallback shows on the Nodes page.
                    VisionBackend: visionBackend,
                    // What the server pins for encrypted connections to this node.
                    ClientEndpointCertSha256: clientEndpoint.Enabled && certHolder?.Current is { } served
                        ? CameraCertificatePins.Thumbprint(served) : null,
                    // Camera certificates refused under pinning, for the server's audit log.
                    CameraCertificateRefusals: refusals,
                    // A Docker image is updated by pulling a new one, so the server offers it no build.
                    InContainer: LarisVMS.Core.RunningInContainer.Value,
                    // The host set on this machine, for the server to send browsers to.
                    ClientEndpointHost: clientEndpoint.ConfiguredHost,
                    UptimeSeconds: (Environment.TickCount64 - _startedTicks) / 1000), ct);
                }
                catch
                {
                    CameraCertificateRefusals.Requeue(refusals); // sent with the next heartbeat instead
                    throw;
                }

                // Failover plan phase 5a/5b: fold in the next nonce, and a rotated secret if central
                // sent one, persisting node.config before switching so a mid-rotation restart can't
                // strand us on a secret that was never written.
                ApplyCheckInSecurity(heartbeat);
                // Received over a connection that passed the current check, so it can't be a downgrade
                // slipped in by someone in between.
                if (heartbeat.ServerCertificateCheck is { } certificateCheck)
                    NodeConfigStore.Trust?.ApplyMode(ServerCertificateTrust.Parse(certificateCheck));

                // Auto-update: server only ever hands this back when a genuinely newer build exists
                // for this node's platform and NodeAutoUpdate.Enabled is on (see Program.cs's
                // heartbeat handler) — nothing left to decide here except not double-triggering while
                // one is already in flight (UpdateService.IsApplying). A successful apply calls
                // IHostApplicationLifetime.StopApplication() itself, which unwinds this loop via ct.
                if (heartbeat.UpdateAvailable is { } update && !updateService.IsApplying && TrustUpdate(update)
                    && _updateBackoff.ShouldTry(update.Version, DateTime.UtcNow))
                {
                    _logger.LogInformation("Recorder node update available: {Version} — downloading and applying.", update.Version);
                    await updateService.TryApplyAsync(TrustBackends(update) ? update : WithoutBackends(update), ct);
                }
            }
            catch (Exception ex) when (IsRetryable(ex, ct))
            {
                _logger.LogError(ex, "Heartbeat/config cycle failed — will retry.");
                TryStartFromCacheIfIdle(ct);
            }

            // One wait with a timeout. A wait raced against a delay is left behind each time the delay
            // wins, and those take the later signals before this loop does.
            try { await _reconcileNowSignal.WaitAsync(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Only an update signed with the server's key (kept since registration, or since the
    /// first signed offer for a node registered before signing) is installed. The signature covers the
    /// SHA-256 that UpdateService checks the download against.</summary>
    private bool TrustUpdate(NodeUpdateInfoDto update)
    {
        // A signed offer for an older build (a replayed one) would roll the node back to it.
        if (!UpdateDownload.IsNewer(update.Version, NodeVersion.Current))
        {
            _logger.LogError("Not installing update {Version}: this node already runs {Running}.", update.Version, NodeVersion.Current);
            return false;
        }
        var payload = UpdateSignature.UpdatePayload(LarisVMS.Core.PlatformId.Current, update.Version, update.Sha256, update.VisionSha256);
        if (!UpdateSignature.Check(_registration.UpdateSigningKeyPem, update.SigningKeyPem, update.Signature, payload,
                out var keyToPin, out var error))
        {
            _logger.LogError("Not installing update {Version}: {Reason}.", update.Version, error);
            return false;
        }
        // Built with the publisher's key: the publisher has to have signed it too.
        if (!PublisherKey.Check(payload, update.PublisherSignature, out var publisherError))
        {
            _logger.LogError("Not installing update {Version}: {Reason}.", update.Version, publisherError);
            return false;
        }
        if (keyToPin is not null)
        {
            _registration = _registration with { UpdateSigningKeyPem = keyToPin };
            try { NodeConfigStore.Save(_registration); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not save the server's signing key to node.config."); }
        }
        return true;
    }

    /// <summary>The native backend libraries offered with an update (BackendsBundle) carry their own
    /// signatures over the unpacked tree's stamp, from the same server key TrustUpdate just accepted
    /// and, for a node built with the publisher key, the publisher. A bundle that fails is dropped and
    /// the rest of the update still installs: the Vision Service keeps its current libraries.</summary>
    private bool TrustBackends(NodeUpdateInfoDto update)
    {
        if (update.BackendsDownloadUrl is null) return true;
        if (update.BackendsStamp is null || update.BackendsSha256 is null)
        {
            _logger.LogWarning("Update {Version} offers native backend libraries without their stamp or hash; skipping them.", update.Version);
            return false;
        }
        var payload = UpdateSignature.BackendsPayload(LarisVMS.Core.PlatformId.Current, update.Version, update.BackendsStamp);
        // TrustUpdate has already pinned this key (or matched the pinned one).
        var pinned = _registration.UpdateSigningKeyPem ?? update.SigningKeyPem;
        if (pinned is null || string.IsNullOrEmpty(update.BackendsSignature) || !UpdateSignature.Verify(pinned, payload, update.BackendsSignature))
        {
            _logger.LogWarning("Update {Version}'s native backend libraries aren't signed by this server's key; skipping them.", update.Version);
            return false;
        }
        if (!PublisherKey.Check(payload, update.BackendsPublisherSignature, out var publisherError))
        {
            _logger.LogWarning("Update {Version}'s native backend libraries: {Reason}; skipping them.", update.Version, publisherError);
            return false;
        }
        return true;
    }

    internal static NodeUpdateInfoDto WithoutBackends(NodeUpdateInfoDto update) => update with
    {
        BackendsDownloadUrl = null, BackendsSha256 = null, BackendsSizeBytes = null,
        BackendsStamp = null, BackendsSignature = null, BackendsPublisherSignature = null,
    };

    /// <summary>Called only when a GetConfigAsync attempt has just failed. If nothing is recording
    /// yet — the case that matters is a fresh process start (reboot, service restart) while the
    /// central server happens to be unreachable — falls back to the last config this node
    /// successfully fetched (persisted to node.config) rather than sitting idle until the server
    /// answers. A no-op once at least one camera is already active: an already-running node
    /// surviving a *later* outage needs no help here, since a failed cycle already leaves _active
    /// untouched on its own (see Reconcile's callers above).</summary>
    private void TryStartFromCacheIfIdle(CancellationToken ct)
    {
        if (!_active.IsEmpty || _cachedConfig is null) return;

        _logger.LogWarning(
            "Server unreachable and no cameras are recording yet — starting from the last config " +
            "cached locally so this node doesn't sit idle for the rest of the outage.");
        MediaSigningKey = _cachedConfig.MediaSigningKey;
        ApplyCameraCertificatePins(_cachedConfig);
        ApplyFootageRanges(_cachedConfig);
        Reconcile(_cachedConfig, ct);
    }

    /// <summary>Persists the most recent successful config to node.config (DPAPI-protected, same as
    /// the registration secret it travels with — it carries camera credentials) so a future cold
    /// start has something to fall back on if the server is unreachable at that moment. Best
    /// effort: a failure to write it shouldn't take recording down.</summary>
    /// <summary>Camera certificate pinning (Settings → Security): the server's pins, enforced by this
    /// node's camera clients (CameraCertificatePins).</summary>
    private static void ApplyCameraCertificatePins(NodeConfigResponse config)
    {
        CameraCertificatePins.Shared.Replace(config.CameraCertificatePinning,
            config.CameraCertificatePins ?? new Dictionary<string, string>());
        // Encrypted connections from the server: applied with every config, so turning it off opens
        // the plain port again at once. Turning it on needs the HTTPS endpoint, which starts with
        // the service (restart it once).
        ServerConnectionPolicy.EncryptedOnly = config.EncryptServerConnection;
    }

    private void PersistConfigCache(NodeConfigResponse config)
    {
        _cachedConfig = config;
        _registration = _registration with { MediaSigningKey = config.MediaSigningKey, CachedConfig = config };
        try
        {
            NodeConfigStore.Save(_registration);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist cached node config to disk — offline resume after a restart won't have this camera list until the next successful reconcile.");
        }
    }

    /// <summary>Failover plan phase 5a/5b: applies whatever security material central rolled on this
    /// heartbeat. The rolling nonce (5a) changes every cycle; a rotated secret (5b) only when rotation
    /// is armed (Node.SecretRotationDays, off by default) or an admin forced one. node.config is
    /// written <em>before</em> the in-memory switch and the HTTP client credential swap, so a crash
    /// between the two can only ever leave us on the <em>old</em> secret — still valid through
    /// central's grace window (AuthenticateAsync keeps PreviousApiKeyHash until the new one is first
    /// used) — never on a secret that was never persisted.</summary>
    private void ApplyCheckInSecurity(NodeHeartbeatResponse heartbeat)
    {
        var target = _registration;
        if (heartbeat.NextNonce is not null && heartbeat.NextNonce != target.CheckInNonce)
            target = target with { CheckInNonce = heartbeat.NextNonce };

        var secretRotated = heartbeat.NewSecret is not null && heartbeat.NewSecret != target.Secret;
        if (secretRotated)
            target = target with { Secret = heartbeat.NewSecret! };

        if (ReferenceEquals(target, _registration)) return; // nothing rolled this cycle

        try
        {
            NodeConfigStore.Save(target);
        }
        catch (Exception ex)
        {
            if (secretRotated)
                _logger.LogError(ex, "Central rotated this node's bearer secret but node.config could not be written — staying on the current secret (still accepted via central's grace window); the rotation will not be retried until the next one is due.");
            else
                _logger.LogError(ex, "Could not persist the new rolling check-in nonce — it will be re-synced on the next successful heartbeat.");
            return;
        }

        _registration = target;
        if (secretRotated)
        {
            api.SetCredentials(target.NodeId, target.Secret);
            _logger.LogInformation("Central rotated this node's bearer secret — switched to the new one.");
        }
    }

    /// <summary>
    /// Whether an exception caught around a node→web call is a transient failure worth logging and
    /// retrying, versus this node genuinely shutting down.
    ///
    /// The distinction is load-bearing and was a real, confirmed multi-hour outage: these catches used
    /// to filter on <c>ex is not OperationCanceledException</c> alone, but an <see cref="HttpClient"/>
    /// timeout (NodeApiClient sets 15s) throws <see cref="TaskCanceledException"/>, which *derives
    /// from* OperationCanceledException — so a single slow/black-holed request escaped the catch
    /// entirely, faulted <see cref="SegmentReportLoopAsync"/>, and killed all node→web reporting until
    /// the service was restarted. Nothing noticed, because <c>Task.WhenAll</c> in ExecuteAsync only
    /// completes once *every* loop finishes: the other two loops kept running, so the fault sat
    /// unobserved (and was then swallowed by ExecuteAsync's own OperationCanceledException catch at
    /// shutdown, so it never even reached the log). Meanwhile recording carried on writing files
    /// perfectly — the segments simply never got reported, leaving hours of footage on disk that
    /// Playback shows as a gap. Confirmed on nvr1, 2026-08-21 16:36→18:56 (2h20m).
    ///
    /// Checking the token rather than the exception type is what separates the two cases: on a real
    /// shutdown our own <paramref name="ct"/> is cancelled and the exception should propagate (ending
    /// the loop cleanly); on an HTTP timeout it isn't, so this is just another retryable failure.
    /// </summary>
    internal static bool IsRetryable(Exception ex, CancellationToken ct)
        => ex is not OperationCanceledException || !ct.IsCancellationRequested;

    private async Task SegmentReportLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
            catch (OperationCanceledException) { break; }

            // Belt and braces alongside IsRetryable above: every Flush below already handles its own
            // failures, but this loop going down takes *all* node→web reporting with it and can't
            // recover without a service restart (see IsRetryable's own doc comment for the outage that
            // proved it), so nothing unanticipated gets to end it either. A tick that fails wholesale
            // is logged and retried on the next one rather than being the last tick that ever runs.
            try
            {
                await FlushSegmentsAsync(ct);
                EnqueueHealthReports();
                await FlushStreamInfoAsync(ct);
                EnqueueMotionCheckpoints();
                await FlushMotionSpansAsync(ct);
                await FlushCameraEventsAsync(ct);
                await FlushMotionHeatAsync(ct);
            }
            catch (Exception ex) when (IsRetryable(ex, ct))
            {
                _logger.LogError(ex, "Report cycle failed unexpectedly — will retry next cycle.");
            }
        }
    }

    // A little larger than the 15s tick this is called on (see SegmentReportLoopAsync) so activity
    // from just before the previous tick isn't missed on a borderline timing.
    private static readonly TimeSpan MotionCheckpointRecency = TimeSpan.FromSeconds(20);

    /// <summary>M8: without this, activity never appears in MotionSpans until a *confirmed* span
    /// closes — which two real cases both defeat: a span that stays open a long time (a genuinely
    /// active scene, or an oversensitive zone), and, just as commonly, frequent short bursts that
    /// never individually last long enough to confirm at all. The second case matters as much as
    /// the first: segment retention (MotionSession.HasMotionSince) already keys off raw activity,
    /// not confirmation, so a noisy-but-real scene gets correctly retained while the timeline shows
    /// nothing — see MotionHysteresis.CurrentInProgressSpan's doc comment. This enqueues a
    /// checkpoint snapshot of every zone with recent activity on every active camera, same queue and
    /// same report call as a closed span; NodeService.RecordMotionSpansAsync upserts by (CameraId,
    /// ZoneId, StartUtc) so repeated checkpoints extend one row instead of piling up a new one.</summary>
    /// <summary>M11: refreshes every active camera's real-time fps/bitrate/reconnect-count on the
    /// same 15s tick EnqueueMotionCheckpoints already uses for its own periodic snapshot — unlike
    /// StreamResolutionDetected (fires once per connection), this runs every tick regardless of
    /// whether anything changed, so the dashboard's numbers actually move. Width/Height/Codec are
    /// left null here (this loop has no cheap way to know the current values outside the
    /// StreamResolutionDetected closure) — UpdateStreamInfoAsync's coalesce-preserve update keeps
    /// whatever was last reported for those instead of clobbering them with null.</summary>
    private void EnqueueHealthReports()
    {
        foreach (var (cameraId, recorder) in _active)
        {
            var session = recorder.Session;
            _visionCameraStatus.TryGetValue(cameraId, out var visionStatus);
            _pendingStreamInfo.Enqueue(new StreamInfoReportItem(
                cameraId, "Main", Width: null, Height: null, Codec: null,
                Fps: session.CurrentFps, BitrateKbps: session.CurrentBitrateKbps, ReconnectCount: session.TotalReconnectCount,
                IsEngineBuilding: visionStatus?.IsEngineBuilding, EngineBuildFailed: visionStatus?.EngineBuildFailed,
                IsKeepingFootage: IsKeepingFootageNow(cameraId)));
        }
    }

    private void EnqueueMotionCheckpoints()
    {
        var now = DateTime.UtcNow;
        foreach (var (cameraId, recorder) in _activeMotion)
        {
            foreach (var (zoneId, span) in recorder.Session.GetInProgressSpans(now, MotionCheckpointRecency))
            {
                // Grid mode's GridRegionZoneId is an internal sentinel, rewritten to null exactly as
                // the MotionSpanCompleted handler does. Sent as-is it isn't a Zones row, so the
                // server's FK_MotionSpans_Zones_ZoneId rejected every Grid-mode checkpoint and an
                // in-progress span only appeared once it completed.
                var reportedZoneId = zoneId == GridRegionZoneId ? (Guid?)null : zoneId;
                _pendingMotionSpans.Enqueue(new MotionSpanReportItem(cameraId, reportedZoneId, span.StartUtc, span.EndUtc, span.PeakScore));
            }
        }

        // M8 pass 6: same reasoning as the ServerMotion loop above, but without a recency window —
        // see CameraEventSession.CurrentInProgressSpan's doc comment for why a camera-pushed span
        // needs no "has this gone stale" check the way continuous frame-diff ticks do.
        foreach (var (cameraId, recorder) in _activeEvents)
        {
            var span = recorder.Session.CurrentInProgressSpan(now);
            if (span is not null)
                _pendingMotionSpans.Enqueue(new MotionSpanReportItem(cameraId, null, span.StartUtc, span.EndUtc, span.PeakScore));

            // M8 pass 8: same checkpointing, per configured EventTagRule, so a long-running custom
            // tag shows up on the timeline while it's still in progress instead of only once it closes.
            foreach (var (ruleId, ruleSpan) in recorder.Session.CurrentInProgressRuleSpans(now))
                _pendingMotionSpans.Enqueue(new MotionSpanReportItem(cameraId, null, ruleSpan.StartUtc, ruleSpan.EndUtc, ruleSpan.PeakScore, ruleId));

            // Same again per detected object class — a person standing in frame for two minutes
            // should appear on the timeline as it happens, not only once they leave.
            foreach (var (kind, detectionSpan) in recorder.Session.CurrentInProgressDetectionSpans(now))
                _pendingMotionSpans.Enqueue(new MotionSpanReportItem(cameraId, null, detectionSpan.StartUtc,
                    detectionSpan.EndUtc, detectionSpan.PeakScore, EventTagRuleId: null, DetectionKind: kind));
        }

        // Vendor-plugin detections checkpoint identically — on this fleet they're the *only* source
        // of object classes, since these cameras never publish them over ONVIF at all.
        foreach (var (cameraId, recorder) in _activeIntegrations)
        {
            foreach (var (kind, detectionSpan) in recorder.Session.CurrentInProgressDetectionSpans(now))
                _pendingMotionSpans.Enqueue(new MotionSpanReportItem(cameraId, null, detectionSpan.StartUtc,
                    detectionSpan.EndUtc, detectionSpan.PeakScore, EventTagRuleId: null, DetectionKind: kind));
        }
    }

    /// <summary>
    /// Diagnostic heartbeat for a confirmed, chronic fault: this process periodically freezes
    /// wholesale for 20s to nearly 3 minutes (measured 2026-09-21 as 25 stalls in 70 minutes, the
    /// longest 176s). Everything hosted here stops together — every live viewer's WebSocket send
    /// loop, every RecordingSession stdout drain, and the report loops — while the ffmpeg child
    /// processes keep producing, so their output backs up and then floods on recovery. Downstream
    /// that surfaces as live view freezing and then blowing past live-view.js's own
    /// HARD_RESYNC_THRESHOLD_SECONDS, tearing down and reconnecting every tile at once.
    ///
    /// Already ruled out by observation: it is not machine-wide (LarisVMS.Vision.Service, a separate
    /// process on the same box, logs straight through every stall on its own steady cadence), and it
    /// is not StorageRetry's blocking Thread.Sleep backoff (zero "storage I/O error" warnings on the
    /// days measured). That leaves in-process causes, which this exists to tell apart:
    ///
    /// <list type="bullet">
    /// <item>GC pause — <see cref="GC.GetTotalPauseDuration"/> delta accounts for most of the
    /// lateness. Plausible a priori: live fragments are copied per viewer as byte[] up to ~700KB,
    /// which is over the 85KB Large Object Heap threshold, so the live path is a steady LOH
    /// allocation source and LOH is only collected on (blocking) gen2.</item>
    /// <item>Thread-pool starvation — GC pause is small but the queue has backed up and the worker
    /// pool is pinned at its maximum. Fits the long tail especially: once exhausted, the pool injects
    /// only ~1-2 threads/sec, so recovery drags out far longer than any single GC.</item>
    /// </list>
    ///
    /// Deliberately logs only when something is actually off (or once a minute as a baseline), since
    /// a healthy node would otherwise write a line every 5s forever for no reason.
    /// </summary>
    private async Task ProcessHealthLoopAsync(CancellationToken ct)
    {
        const int IntervalMs = 5_000;
        // The tick's own lateness IS the stall measurement: this loop only awaits a timer, so if it
        // comes back far later than it asked for, the process was not running anything of ours.
        const int LateThresholdMs = 1_000;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lastTickMs = sw.ElapsedMilliseconds;
        var lastPause = GC.GetTotalPauseDuration();
        var lastGen2 = GC.CollectionCount(2);
        var sinceBaseline = 0;

        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(IntervalMs, ct); }
            catch (OperationCanceledException) { break; }

            var nowMs = sw.ElapsedMilliseconds;
            var lateMs = nowMs - lastTickMs - IntervalMs;
            lastTickMs = nowMs;

            var pause = GC.GetTotalPauseDuration();
            var pauseMs = (pause - lastPause).TotalMilliseconds;
            lastPause = pause;

            var gen2 = GC.CollectionCount(2);
            var gen2Delta = gen2 - lastGen2;
            lastGen2 = gen2;

            ThreadPool.GetMaxThreads(out var maxWorker, out _);
            ThreadPool.GetAvailableThreads(out var availableWorker, out _);
            var busyWorker = maxWorker - availableWorker;
            var pending = ThreadPool.PendingWorkItemCount;

            var interesting = lateMs > LateThresholdMs || pauseMs > 500 || pending > 20;
            if (!interesting && ++sinceBaseline < 12) continue;
            sinceBaseline = 0;

            // One line, both candidate mechanisms side by side: if gcPauseMs accounts for lateMs it
            // is GC; if gcPauseMs is small while pending/busyWorker are high it is starvation.
            var log = lateMs > LateThresholdMs ? LogLevel.Warning : LogLevel.Information;
            _logger.Log(log,
                "Node process health: tick {LateMs}ms late, gcPauseMs={PauseMs:F0} gen2Collections={Gen2} heapMB={HeapMB} busyWorkerThreads={BusyWorker}/{MaxWorker} pendingWorkItems={Pending}",
                lateMs, pauseMs, gen2Delta, GC.GetTotalMemory(false) / (1024 * 1024), busyWorker, maxWorker, pending);
        }
    }

    private async Task FlushSegmentsAsync(CancellationToken ct)
    {
        var batch = new List<SegmentReportItem>();
        while (_pendingSegments.TryDequeue(out var item)) batch.Add(item);
        if (batch.Count == 0) return;

        // Tamper evidence: hash each finished file before the server first hears of it, so the
        // recorded hash is the file as written. Kept on the item, so a failed report doesn't hash
        // twice. A file that can't be read is reported without a hash (it stays out of the chain)
        // rather than holding the report back.
        for (var i = 0; i < batch.Count; i++)
        {
            if (batch[i].Sha256 is not null) continue;
            try
            {
                // Through the footage store: a file already encrypted (re-reported after a restart)
                // is hashed as its original bytes, like every other.
                batch[i] = batch[i] with { Sha256 = await footage.HashAsync(batch[i].FilePath, ct) };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                _logger.LogWarning(ex, "Couldn't hash segment {Path} for tamper evidence — reporting it without a hash.", batch[i].FilePath);
            }
        }

        // Re-queued on failure (server unreachable) rather than lose the record of what was actually
        // written to disk — the segment file already exists regardless of whether the control plane
        // knows about it yet.
        await SendInChunksAsync(batch, "segment", async (chunk, token) =>
        {
            await api.ReportSegmentsAsync(chunk, token);
            // Encryption at rest comes after the report, so the recorded hash is of the plain file.
            // FootageEncryptionWorker skips cameras that don't encrypt.
            foreach (var item in chunk) footage.EnqueueEncryption(item.CameraId, item.FilePath, item.StartUtc);
        }, _pendingSegments.Enqueue, ct);
    }

    internal const int ReportChunkSize = 100;

    /// <summary>Sends a batch a part at a time, so the backlog of a long outage can't outgrow what the
    /// server answers within the request timeout (it would then be sent again, larger, forever). What
    /// wasn't accepted is handed to <paramref name="requeue"/>. A part the server refuses doesn't hold
    /// up the others; when the server can't be reached at all, the rest waits for the next cycle.</summary>
    private async Task SendInChunksAsync<T>(List<T> batch, string what, Func<List<T>, CancellationToken, Task> send,
        Action<T> requeue, CancellationToken ct)
    {
        var sent = 0;
        for (var start = 0; start < batch.Count; start += ReportChunkSize)
        {
            var chunk = batch.GetRange(start, Math.Min(ReportChunkSize, batch.Count - start));
            try
            {
                await send(chunk, ct);
                sent += chunk.Count;
            }
            catch (Exception ex) when (IsRetryable(ex, ct))
            {
                var refused = ex is HttpRequestException { StatusCode: not null };
                var unsent = refused ? chunk : batch.GetRange(start, batch.Count - start);
                foreach (var item in unsent) requeue(item);
                _logger.LogWarning(ex, "Failed to report {Count} {What}(s) — will retry next cycle.", unsent.Count, what);
                if (!refused) break;
            }
        }
        if (sent > 0) _logger.LogInformation("Reported {Count} {What}(s).", sent, what);
    }

    private async Task FlushStreamInfoAsync(CancellationToken ct)
    {
        var batch = new List<StreamInfoReportItem>();
        while (_pendingStreamInfo.TryDequeue(out var item)) batch.Add(item);
        if (batch.Count == 0) return;
        // Health is measured every cycle, also while the server is away: one report per camera is enough.
        batch = StreamInfoReportItem.Merge(batch);

        try
        {
            await api.ReportStreamInfoAsync(batch, ct);
            _logger.LogInformation("Reported stream info for {Count} stream(s).", batch.Count);
        }
        catch (Exception ex) when (IsRetryable(ex, ct))
        {
            // Same re-queue-on-failure reasoning as segments — ffmpeg only prints this once per
            // (re)start, so losing it here means waiting for the next restart rather than the next
            // report cycle.
            foreach (var item in batch) _pendingStreamInfo.Enqueue(item);
            _logger.LogWarning(ex, "Failed to report stream info for {Count} stream(s) — will retry next cycle.", batch.Count);
        }
    }

    private async Task FlushMotionSpansAsync(CancellationToken ct)
    {
        var batch = new List<MotionSpanReportItem>();
        while (_pendingMotionSpans.TryDequeue(out var item)) batch.Add(item);
        if (batch.Count == 0) return;

        await SendInChunksAsync(DropSupersededCheckpoints(batch), "motion span", api.ReportMotionSpansAsync, _pendingMotionSpans.Enqueue, ct);
    }

    /// <summary>An open span is reported again every 15 seconds, so an outage collects many reports of
    /// the same one. Only the last of those says anything. AI detections are kept as they are: each
    /// report carries its own objects and best frame.</summary>
    internal static List<MotionSpanReportItem> DropSupersededCheckpoints(List<MotionSpanReportItem> batch)
    {
        static bool IsPlain(MotionSpanReportItem i) => i.DetectedObjectLabel is null && i.Objects is null;
        static object Identity(MotionSpanReportItem i) => (i.CameraId, i.ZoneId, i.EventTagRuleId, i.DetectionKind, i.StartUtc);

        var newest = new Dictionary<object, MotionSpanReportItem>();
        foreach (var item in batch.Where(IsPlain))
        {
            var id = Identity(item);
            newest[id] = newest.TryGetValue(id, out var seen)
                ? item with { EndUtc = seen.EndUtc > item.EndUtc ? seen.EndUtc : item.EndUtc, Score = Math.Max(seen.Score, item.Score) }
                : item;
        }
        var result = new List<MotionSpanReportItem>(batch.Count);
        foreach (var item in batch)
        {
            if (!IsPlain(item)) result.Add(item);
            else if (newest.Remove(Identity(item), out var merged)) result.Add(merged);
        }
        return result;
    }

    // Scene heatmap motion counts per camera (grid mode only), and this node run's id: each report is
    // the hour's running total so far, which replaces this run's earlier report on the server.
    private readonly ConcurrentDictionary<Guid, MotionHeat> _motionHeat = new();
    private static readonly Guid MotionHeatRunId = Guid.NewGuid();
    private static readonly TimeSpan MotionHeatInterval = TimeSpan.FromMinutes(10);
    private DateTime _nextMotionHeatUtc = DateTime.UtcNow + MotionHeatInterval;

    /// <summary>Every 10 minutes, and as soon as an hour finishes: each grid-mode camera's motion heat
    /// so far. Light — a few small posts an hour per camera.</summary>
    private async Task FlushMotionHeatAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var hourJustEnded = now.Minute == 0 && now.Second < 30;
        if (now < _nextMotionHeatUtc && !hourJustEnded) return;
        _nextMotionHeatUtc = now + MotionHeatInterval;

        var taken = new List<(MotionHeat Heat, List<(DateTime HourUtc, int[] Counts)> Hours)>();
        var reports = new List<NodeMotionHeatReport>();
        foreach (var (cameraId, heat) in _motionHeat)
        {
            if (!_activeMotion.ContainsKey(cameraId)) { _motionHeat.TryRemove(cameraId, out _); continue; }
            var hours = heat.Take();
            if (hours.Count == 0) continue;
            taken.Add((heat, hours));
            reports.AddRange(hours.Select(h => new NodeMotionHeatReport(cameraId, h.HourUtc, heat.GridSize, MotionHeatRunId,
                Convert.ToBase64String(SceneHeat.EncodeCells(h.Counts)))));
        }
        if (reports.Count == 0) return;
        try
        {
            await api.ReportMotionHeatAsync(reports, ct);
        }
        catch (Exception ex) when (IsRetryable(ex, ct))
        {
            foreach (var (heat, hours) in taken) heat.Return(hours);
            _logger.LogWarning(ex, "Could not report motion heat — will retry.");
        }
    }

    private async Task FlushCameraEventsAsync(CancellationToken ct)
    {
        var batch = new List<CameraEventReportItem>();
        while (_pendingCameraEvents.TryDequeue(out var item)) batch.Add(item);
        if (batch.Count == 0) return;

        await SendInChunksAsync(batch, "camera event", api.ReportCameraEventsAsync, _pendingCameraEvents.Enqueue, ct);
    }

    private string Reconcile(NodeConfigResponse config, CancellationToken stoppingToken)
    {
        var storageRoot = string.IsNullOrWhiteSpace(config.StorageRootPath) ? fallbackStorageRoot : config.StorageRootPath;
        StorageRoot = storageRoot;
        ArchiveRoot = string.IsNullOrWhiteSpace(config.ArchiveRootPath) ? null : config.ArchiveRootPath;
        // The server only stores RTSP addresses, but ffmpeg opens whatever it's given; this also
        // covers a cached config or an edited database.
        foreach (var camera in config.Cameras)
        {
            if (camera.Streams.RemoveAll(s => !StreamUris.IsAllowed(s.RtspUri)) > 0)
                _logger.LogWarning("Camera {CameraId} ({Name}) has a stream address that isn't rtsp:// or rtsps:// - that stream is ignored.",
                    camera.CameraId, camera.Name);
        }
        var desired = config.Cameras.ToDictionary(c => c.CameraId);

        foreach (var cameraId in _active.Keys.Except(desired.Keys).ToList())
        {
            _logger.LogInformation("Camera {CameraId} no longer assigned to this node — stopping.", cameraId);
            if (_active.TryRemove(cameraId, out var recorder)) recorder.Cts.Cancel();
        }

        foreach (var cameraId in _activeMotion.Keys.Except(desired.Keys).ToList())
        {
            _logger.LogInformation("Camera {CameraId} no longer assigned to this node — stopping motion session.", cameraId);
            if (_activeMotion.TryRemove(cameraId, out var motion)) motion.Cts.Cancel();
        }

        foreach (var cameraId in _activeEvents.Keys.Except(desired.Keys).ToList())
        {
            _logger.LogInformation("Camera {CameraId} no longer assigned to this node — stopping event session.", cameraId);
            if (_activeEvents.TryRemove(cameraId, out var events)) events.Cts.Cancel();
        }

        foreach (var cameraId in _activeIntegrations.Keys.Except(desired.Keys).ToList())
        {
            _logger.LogInformation("Camera {CameraId} no longer assigned to this node — stopping its integration.", cameraId);
            if (_activeIntegrations.TryRemove(cameraId, out var integration)) integration.Cts.Cancel();
        }

        foreach (var cameraId in _activeVision.Keys.Except(desired.Keys).ToList())
        {
            _logger.LogInformation("Camera {CameraId} no longer assigned to this node — stopping AI detection.", cameraId);
            if (_activeVision.TryRemove(cameraId, out _)) _ = StopVisionWatchAsync(cameraId);
        }

        // Object detection plan decisions 2/3: resolved once per reconcile (this node's own hardware
        // doesn't change; the admin's AiAccelerator choice can, so this is re-evaluated every cycle
        // the same way every other config-driven decision here is). Auto never falls back to Cpu —
        // see AccelSelection's own doc comment.
        var desiredAccelerator = Enum.TryParse<AiAccelerator>(config.AiAccelerator, ignoreCase: true, out var parsedAccel)
            ? parsedAccel : AiAccelerator.Auto;
        _resolvedAccelerator = AccelSelection.Choose(desiredAccelerator, _detectedAccelerators);

        // Same per-reconcile re-evaluation as the accelerator above. Node-scoped, not per-camera —
        // see NodeConfigResponse.DetectionModelFamily's own doc comment for why.
        var desiredModelFamily = Enum.TryParse<DetectionModelFamily>(config.DetectionModelFamily, ignoreCase: true, out var parsedFamily)
            ? parsedFamily : DetectionModelFamily.Auto;
        var accelForModelSelection = _resolvedAccelerator ?? AiAccelerator.Cpu;
        // Auto → YOLOX on every accelerator now; the only remaining fallback is RF-DETR (no decoder).
        var idealModelFamily = desiredModelFamily == DetectionModelFamily.Auto ? DetectionModelFamily.YoloX : desiredModelFamily;
        _resolvedDetectionModelFamily = DetectionModelSelection.Choose(desiredModelFamily, accelForModelSelection);
        if (idealModelFamily != _resolvedDetectionModelFamily && !_warnedDetectionModelFallback)
        {
            _warnedDetectionModelFallback = true;
            _logger.LogWarning(
                "Detection model family {Ideal} is not yet implemented — falling back to {Fallback} for every " +
                "camera on this node until it ships.", idealModelFamily, _resolvedDetectionModelFamily);
        }

        ApplyLogLevel(config.LogLevel);

        var anyCameraWantsAiDetection = config.Cameras.Any(c => c.AiDetectionEnabled);
        // Detection.Backend = "ExternalHttp" runs no local model — every frame is POSTed to an
        // operator-run service (HttpDetectionEngine) — so it needs the Vision Service *process* but
        // not a resolved accelerator. This is the one detection path that works on a GPU-less node;
        // the built-in engine still requires an accelerator, since there's nothing to load a model
        // onto otherwise.
        var externalBackend = string.Equals(config.DetectionBackend, "ExternalHttp", StringComparison.OrdinalIgnoreCase);
        if (anyCameraWantsAiDetection && (_resolvedAccelerator is not null || externalBackend))
        {
            // Tell the sibling process which ONNX Runtime backend to load for this machine — it
            // restarts itself if this changed since it started (VisionServiceSupervisor). For the
            // external backend on a GPU-less node this resolution is inert (the HTTP engine never
            // touches ONNX Runtime), so pass "Cpu" purely to hand the child a concrete value.
            // TensorRt/OpenVino/IntelNpu are refinements layered on top of the vendor-based backend
            // choice (see AiAccelerator's own doc comment), and the AI accelerator modules
            // (EdgeTpu/Hailo/Rknn) run detection on their own runtime with faces on an ONNX Runtime
            // fallback — AccelSelection.LaunchFor maps all of it to the child's env vars.
            var launch = AccelSelection.LaunchFor(_resolvedAccelerator ?? AiAccelerator.Cpu, _detectedAccelerators);
            _visionSupervisor.SetPreferredAccelerator(launch.OrtAccelerator.ToString());
            _visionSupervisor.SetEnableTensorRt(launch.EnableTensorRt);
            _visionSupervisor.SetBackendOverride(launch.BackendOverride);
            _visionSupervisor.SetOpenVinoDevice(launch.OpenVinoDevice);
            _visionSupervisor.SetDetectorDevice(launch.DetectorDevice);

            if (launch.OrtAccelerator is AiAccelerator.Nvidia or AiAccelerator.TensorRt)
            {
                // Pull the big CUDA provider DLL from the server if this NVIDIA node doesn't have it
                // yet (fire-and-forget; the Vision Service resolves to DirectML until it lands).
                _ = _cudaProvider.EnsureAsync(stoppingToken);
                if (_cudaProvider.ConsumeJustProvisioned())
                {
                    _logger.LogInformation("CUDA provider library now present — restarting the Vision Service to switch it to CUDA.");
                    _visionSupervisor.Stop();
                }
            }

            _visionSupervisor.EnsureRunning();
            PruneStaleVisionWatches();
            RefreshVisionCameraStatuses();
            if (config.Cameras.Any(c => c.FaceDetection) && !string.IsNullOrEmpty(config.FaceGalleryVersion))
                _ = SyncFaceGalleryAsync(config.FaceGalleryVersion, stoppingToken);
        }
        else
        {
            if (_visionSupervisor.IsRunning) _logger.LogInformation("Stopping LarisVMS.Vision.Service — no longer needed.");
            _visionSupervisor.Stop();
            // The sibling process is gone, so every camera it was watching needs a fresh /start
            // call once it (or a usable accelerator) comes back — nothing to explicitly stop
            // per-camera here, the process teardown already did that.
            _activeVision.Clear();
        }

        // M18: also stops every running Sub live session outright when the toggle itself is off, not
        // just ones for cameras no longer assigned — see ReconcileLiveSub's own doc comment for why
        // this can't just be "skip starting new ones."
        var liveSubKeysToStop = config.AdaptiveStreamingEnabled
            ? _activeLiveSub.Keys.Except(desired.Keys).ToList()
            : _activeLiveSub.Keys.ToList();
        foreach (var cameraId in liveSubKeysToStop)
        {
            _logger.LogInformation("Stopping Sub live session for camera {CameraId} ({Reason}).", cameraId,
                config.AdaptiveStreamingEnabled ? "no longer assigned to this node" : "adaptive streaming disabled");
            if (_activeLiveSub.TryRemove(cameraId, out var liveSub)) liveSub.Cts.Cancel();
        }

        foreach (var camera in config.Cameras)
        {
            // Refreshed every reconcile for every camera, new or already recording — the whole
            // point is that HandleSegmentCompleted (below) must never rely on a value captured back
            // when the RecordingSession first started, since that session keeps running unchanged
            // across every later reconcile that actually updates this camera's settings.
            _latestCameraConfig[camera.CameraId] = camera;

            // M18: a Privacy zone added/edited/removed on an already-recording camera needs the
            // session restarted to pick up the new (or now-absent) `-vf drawbox` filters — burning a
            // mask in is baked into the encoded stream at record time, not something a later reconcile
            // can silently change underneath an already-running ffmpeg process the way, say, retention
            // days can. Same signature-and-restart shape as ReconcileMotion's own zone-change handling.
            //
            // Privacy zones burn in on the recording (and live view). This was switched off from 0.113.0
            // while masked cameras never produced footage; the cause was the re-encode writing MP4
            // segments without their H.264 headers — see EncodePipeline.TeeSafeArgs.
            var effectiveZones = camera.Zones;
            var privacyStream = camera.Streams.FirstOrDefault(s => s.Role == "Main");
            var privacyEncoder = ChoosePrivacyEncoder(effectiveZones, privacyStream);
            var privacyBitrate = PrivacyBitrateKbps(effectiveZones, privacyEncoder, privacyStream);
            var privacySignature = BuildPrivacyMaskSignature(effectiveZones, privacyEncoder) + "@" + privacyBitrate;

            // Recording only ever uses the Main stream — Sub/Third exist for the live wall and
            // motion detection (M5/M8), not for what gets written to disk, per the plan's
            // "Main / sub stream" design. Computed up front (not just inside the "start fresh"
            // branch below) so an already-running session's RTSP URI can be compared against the
            // camera's current one every reconcile — mirrors ReconcileLiveSub's own
            // StreamSignature comparison for the Sub stream, which this Main-stream branch was
            // missing: editing a camera's ONVIF Device Service URI re-probes and rewrites
            // CameraStream.RtspUri, but without this check an already-recording camera never
            // noticed and kept running the old ffmpeg process against the stale URL forever.
            var mainStream = camera.Streams.FirstOrDefault(s => s.Role == "Main");
            var rtspUri = mainStream is null ? null : InjectCredentials(mainStream.RtspUri, camera.Username, camera.Password);
            var transcodeAudio = mainStream is { HasAudio: true } && AudioTranscode.NeedsAac(mainStream.AudioCodec, _copyDropsAac);
            var streamFormat = StreamFormatSignature(mainStream);

            if (_active.TryGetValue(camera.CameraId, out var activeRecorder) && activeRecorder.PrivacyMaskSignature != privacySignature)
            {
                _logger.LogInformation("Privacy mask configuration changed for camera {CameraId} ({Name}) — restarting recording session.", camera.CameraId, camera.Name);
                activeRecorder.Cts.Cancel();
                _active.TryRemove(camera.CameraId, out _);
            }
            else if (activeRecorder is not null && activeRecorder.SegmentSeconds != camera.SegmentSeconds)
            {
                _logger.LogInformation("Segment length changed for camera {CameraId} ({Name}) — restarting recording session ({Old}s -> {New}s).",
                    camera.CameraId, camera.Name, activeRecorder.SegmentSeconds, camera.SegmentSeconds);
                activeRecorder.Cts.Cancel();
                _active.TryRemove(camera.CameraId, out _);
            }
            else if (activeRecorder is not null && activeRecorder.TranscodeAudioToAac != transcodeAudio)
            {
                // Usually the first connection to a camera: its audio codec is only known once
                // ffmpeg has opened the stream and the server has stored it.
                _logger.LogInformation("Camera {CameraId} ({Name}) sends {Codec} audio — restarting recording to {Action} it.",
                    camera.CameraId, camera.Name, mainStream?.AudioCodec ?? "no", transcodeAudio ? "convert it to AAC so browsers can play" : "copy");
                activeRecorder.Cts.Cancel();
                _active.TryRemove(camera.CameraId, out _);
            }
            else if (activeRecorder is not null && rtspUri is not null && activeRecorder.RtspUri != rtspUri)
            {
                _logger.LogInformation("Main stream URL changed for camera {CameraId} ({Name}) — restarting recording session.", camera.CameraId, camera.Name);
                activeRecorder.Cts.Cancel();
                _active.TryRemove(camera.CameraId, out _);
            }
            else if (activeRecorder is not null && activeRecorder.StreamFormat != streamFormat)
            {
                // A codec or resolution change made on the camera (Device settings) keeps the same URL.
                _logger.LogInformation("Main stream format changed for camera {CameraId} ({Name}) ({Old} -> {New}) — restarting recording session.",
                    camera.CameraId, camera.Name, activeRecorder.StreamFormat, streamFormat);
                activeRecorder.Cts.Cancel();
                _active.TryRemove(camera.CameraId, out _);
            }

            // A session only ends when it's cancelled; one that ended by itself would otherwise leave the
            // camera unrecorded until the node restarted.
            if (_active.TryGetValue(camera.CameraId, out var running) && running.RunTask.IsCompleted && !stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(running.RunTask.Exception, "Recording of camera {CameraId} ({Name}) ended unexpectedly — starting it again.", camera.CameraId, camera.Name);
                running.Cts.Cancel();
                _active.TryRemove(camera.CameraId, out _);
            }

            if (!_active.ContainsKey(camera.CameraId))
            {
                if (mainStream is null)
                {
                    _logger.LogWarning("Camera {CameraId} ({Name}) has no Main stream — skipping.", camera.CameraId, camera.Name);
                }
                else
                {
                    var outputDir = Path.Combine(storageRoot, $"cam-{camera.CameraId}", "main");

                    var privacyMaskFilters = BuildPrivacyMaskFilters(effectiveZones);
                    // privacyEncoder can be null here (capability probe hasn't completed/found nothing
                    // yet) without meaning "record unmasked" — RecordingSession's own BuildCodecArgs
                    // falls back to libx264 (software, always available) whenever filters are non-empty
                    // but no specific encoder was chosen, so a Privacy zone is never silently skipped
                    // just because the hardware probe hasn't reported in by the time this camera
                    // started recording. Once it does, the mask-signature check above restarts this
                    // session and picks up the real hardware encoder then.
                    if (privacyMaskFilters.Count > 0 && privacyEncoder is null)
                    {
                        _logger.LogInformation("Camera {CameraId} ({Name}) has {Count} enabled Privacy zone(s) — masking with software libx264 until this node's hardware-encoder probe reports in.",
                            camera.CameraId, camera.Name, privacyMaskFilters.Count);
                    }

                    var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    var sessionLogger = loggerFactory.CreateLogger($"Recording[{camera.Name}]");
                    var session = new RecordingSession(new RecordingSessionOptions(ffmpegPath, rtspUri!, outputDir,
                        SegmentSeconds: camera.SegmentSeconds,
                        PrivacyMaskFilters: privacyMaskFilters.Count > 0 ? privacyMaskFilters : null, VideoEncoder: privacyEncoder,
                        TranscodeAudioToAac: transcodeAudio, VideoBitrateKbps: privacyBitrate), sessionLogger);
                    var capturedCameraId = camera.CameraId; // an id never goes stale the way the DTO it came from does
                    session.SegmentCompleted += segment => HandleSegmentCompleted(capturedCameraId, segment);
                    session.StreamResolutionDetected += resolution => _pendingStreamInfo.Enqueue(new StreamInfoReportItem(
                        camera.CameraId, "Main", resolution.Width, resolution.Height, resolution.Codec));
                    // Its own report rather than fields on the resolution one: ffmpeg prints the
                    // video and audio stream lines separately (and a video-only camera never prints
                    // the audio one at all), so there's no single moment where both are known.
                    // UpdateStreamInfoAsync's coalesce-preserve update is what lets two partial
                    // reports build up one complete row.
                    session.StreamAudioDetected += audio => _pendingStreamInfo.Enqueue(new StreamInfoReportItem(
                        camera.CameraId, "Main", Width: null, Height: null, Codec: null,
                        AudioCodec: audio.Codec, AudioSampleRateHz: audio.SampleRateHz));

                    _lastRecordingRun.TryGetValue(camera.CameraId, out var previousRun);
                    var runTask = Task.Run(() => RunRecordingAsync(previousRun, session, sessionLogger, cts.Token), CancellationToken.None);
                    _lastRecordingRun[camera.CameraId] = runTask;
                    _active[camera.CameraId] = new CameraRecorder(cts, runTask, session, rtspUri!, privacySignature, camera.SegmentSeconds, transcodeAudio, streamFormat);
                    _logger.LogInformation("Started recording camera {CameraId} ({Name}) -> {OutputDir}", camera.CameraId, camera.Name, outputDir);
                }
            }

            ReconcileMotion(camera, stoppingToken);
            ReconcileEvents(camera, stoppingToken);
            ReconcileIntegration(camera, stoppingToken);
            ReconcileVision(camera, config);
            if (config.AdaptiveStreamingEnabled) ReconcileLiveSub(camera, stoppingToken);
        }

        return storageRoot;
    }

    /// <summary>Runs one recording session once the one it replaces has ended. The two write to the same
    /// folder: while both run, each takes the newest file for its own, and the old one reports (hashes,
    /// encrypts) a file the new one is still writing.</summary>
    private static async Task RunRecordingAsync(Task? previous, RecordingSession session, ILogger logger, CancellationToken ct)
    {
        if (previous is { IsCompleted: false })
        {
            try { await previous.WaitAsync(PreviousRecordingTimeout, ct); }
            catch (TimeoutException) { logger.LogWarning("The previous recording session is still stopping — starting the new one anyway."); }
            catch (Exception) { /* it ended by failing, or this one was cancelled meanwhile */ }
        }

        if (!ct.IsCancellationRequested) await session.RunAsync(ct);
    }

    private static readonly TimeSpan PreviousRecordingTimeout = TimeSpan.FromSeconds(30);


    /// <summary>M8 pass 6/8: starts this camera's ONVIF event polling session if it advertises an
    /// Events service — independent of ReconcileMotion above (a camera can have a ServerMotion zone
    /// session, an event session, both, or neither). EventsServiceUri/credentials still get no
    /// restart-on-change handling (see the pass 6 reasoning this comment used to carry: those
    /// essentially never change for an existing camera, and a session that starts failing its next
    /// subscribe attempt naturally recovers on its own retry) — but the EventTagRule set does, the
    /// same way ReconcileMotion restarts on a changed zone signature: a rule added/edited/deleted
    /// through the admin UI needs to take effect on this session's very next reconcile, not silently
    /// wait for the camera to be reassigned.</summary>
    private void ReconcileEvents(NodeConfigCameraDto camera, CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(camera.EventsServiceUri) || !Uri.TryCreate(camera.EventsServiceUri, UriKind.Absolute, out var eventsUri))
        {
            if (_activeEvents.TryRemove(camera.CameraId, out var stopped))
            {
                _logger.LogInformation("Camera {CameraId} ({Name}) no longer advertises an Events service — stopping event session.", camera.CameraId, camera.Name);
                stopped.Cts.Cancel();
            }
            return;
        }

        var ruleSignature = BuildRuleConfigSignature(camera.EventTagRules);
        if (_activeEvents.TryGetValue(camera.CameraId, out var existing))
        {
            if (existing.RuleConfigSignature == ruleSignature) return; // already running, rules unchanged
            existing.Cts.Cancel();
            _activeEvents.TryRemove(camera.CameraId, out _);
            _logger.LogInformation("Event tag rule configuration changed for camera {CameraId} ({Name}) — restarting event session.", camera.CameraId, camera.Name);
        }

        var credentials = string.IsNullOrEmpty(camera.Username) ? null : new OnvifCredentials(camera.Username, camera.Password ?? "");
        var eventsCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var eventsLogger = loggerFactory.CreateLogger($"Events[{camera.Name}]");
        var eventSession = new CameraEventSession(eventsUri, credentials, onvifEventsClient, eventsLogger, camera.EventTagRules);

        var capturedCameraId = camera.CameraId; // same staleness reasoning as HandleSegmentCompleted's own capture
        eventSession.EventObserved += observed => _pendingCameraEvents.Enqueue(
            new CameraEventReportItem(capturedCameraId, observed.Topic, observed.UtcTime, observed.PayloadJson, observed.IsMotion));
        // Object detection plan decision 9: MotionSpanCompleted (plain motion) and DetectionSpanCompleted
        // (the camera's own onboard object classifier) are both the CameraEvent source — same PullPoint
        // channel, same session — so both gate together, restricted to whichever of the three generic
        // sources is the camera's chosen primary in Motion mode. RuleSpanCompleted (a named EventTagRule)
        // stays unconditional — it always reports regardless of the chosen primary.
        eventSession.MotionSpanCompleted += result =>
        {
            if (ShouldReportGenericMotion(capturedCameraId, MotionDetectionSource.CameraEvent))
                _pendingMotionSpans.Enqueue(new MotionSpanReportItem(capturedCameraId, null, result.StartUtc, result.EndUtc, result.PeakScore));
        };
        eventSession.RuleSpanCompleted += (ruleId, result) => _pendingMotionSpans.Enqueue(
            new MotionSpanReportItem(capturedCameraId, null, result.StartUtc, result.EndUtc, result.PeakScore, ruleId));
        eventSession.DetectionSpanCompleted += (kind, result) =>
        {
            if (ShouldReportGenericMotion(capturedCameraId, MotionDetectionSource.CameraEvent))
                _pendingMotionSpans.Enqueue(new MotionSpanReportItem(capturedCameraId, null, result.StartUtc, result.EndUtc, result.PeakScore,
                    EventTagRuleId: null, DetectionKind: kind));
        };

        var eventsRunTask = eventSession.RunAsync(eventsCts.Token);
        _activeEvents[camera.CameraId] = new CameraEventRecorder(eventsCts, eventsRunTask, eventSession, ruleSignature);
        _logger.LogInformation("Started ONVIF event polling for camera {CameraId} ({Name}), {RuleCount} tag rule(s).", camera.CameraId, camera.Name, camera.EventTagRules.Count);
    }

    /// <summary>Starts (or stops, or replaces) this camera's vendor-plugin session — the node-side
    /// half of ICameraIntegrationProvider. Independent of ReconcileEvents above in exactly the way
    /// that reconcile is independent of ReconcileMotion: a camera can have an ONVIF event session, a
    /// plugin session, both, or neither, and the two feed the same detection pipeline without
    /// knowing about each other.
    ///
    /// Only Dahua/Amcrest exists today, so the dispatch below is a single case. It's written as a
    /// switch on the key rather than an if, because the whole point of the registry is that the next
    /// provider is a new arm here plus a new descriptor in Core — not a new concept.</summary>
    private void ReconcileIntegration(NodeConfigCameraDto camera, CancellationToken stoppingToken)
    {
        var key = camera.IntegrationKey;
        var hasIntegration = !string.IsNullOrEmpty(key)
            && !string.IsNullOrEmpty(camera.IntegrationBaseUri)
            && Uri.TryCreate(camera.IntegrationBaseUri, UriKind.Absolute, out _);

        if (!hasIntegration)
        {
            if (_activeIntegrations.TryRemove(camera.CameraId, out var stopped))
            {
                _logger.LogInformation("Camera {CameraId} ({Name}) no longer needs a vendor integration — stopping it.",
                    camera.CameraId, camera.Name);
                stopped.Cts.Cancel();
            }
            return;
        }

        if (_activeIntegrations.TryGetValue(camera.CameraId, out var existing))
        {
            // Both the plugin *and* the address it talks to have to match — the base URI follows the
            // camera's DeviceServiceUri, so switching a camera between HTTP and HTTPS (or moving it to
            // a different port) changes it while the key stays "dahua-cgi". Comparing the key alone
            // left the old session running against an address that no longer answers, reconnecting
            // forever; see CameraIntegrationRecorder's own doc comment.
            if (existing.IntegrationKey == key && existing.BaseUri == camera.IntegrationBaseUri) return;
            existing.Cts.Cancel();
            _activeIntegrations.TryRemove(camera.CameraId, out _);
            _logger.LogInformation("Vendor integration changed for camera {CameraId} ({Name}) — restarting it against {BaseUri}.",
                camera.CameraId, camera.Name, camera.IntegrationBaseUri);
        }

        var baseUri = new Uri(camera.IntegrationBaseUri!);
        var integrationCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var integrationLogger = loggerFactory.CreateLogger($"Integration[{camera.Name}]");

        DahuaCgiEventSession session;
        switch (key)
        {
            case DahuaCgiIntegrationProvider.ProviderKey:
                session = new DahuaCgiEventSession(baseUri, camera.Username, camera.Password, integrationLogger);
                break;
            default:
                // A key this node's build doesn't know (config from a newer server). Logged once per
                // reconcile rather than throwing — an unknown plugin must not stop a camera recording.
                _logger.LogWarning("Camera {CameraId} ({Name}) asks for unknown integration '{Key}' — ignoring. " +
                    "This node may be older than the server.", camera.CameraId, camera.Name, key);
                integrationCts.Dispose();
                return;
        }

        var capturedCameraId = camera.CameraId; // same staleness reasoning as ReconcileEvents' own capture
        // Object detection plan decision 9: this is the Integration source, restricted to whichever
        // of the three generic sources is the camera's chosen primary in Motion mode.
        session.DetectionSpanCompleted += (kind, result) =>
        {
            if (ShouldReportGenericMotion(capturedCameraId, MotionDetectionSource.Integration))
                _pendingMotionSpans.Enqueue(new MotionSpanReportItem(capturedCameraId, null, result.StartUtc, result.EndUtc, result.PeakScore,
                    EventTagRuleId: null, DetectionKind: kind));
        };

        var runTask = session.RunAsync(integrationCts.Token);
        _activeIntegrations[camera.CameraId] = new CameraIntegrationRecorder(
            integrationCts, runTask, session, key!, camera.IntegrationBaseUri!);
        _logger.LogInformation("Started '{Key}' integration for camera {CameraId} ({Name}).", key, camera.CameraId, camera.Name);
    }

    // Same content-equality-not-hash reasoning as BuildZoneConfigSignature.
    private static string BuildRuleConfigSignature(List<NodeConfigEventTagRuleDto> rules) =>
        string.Join('|', rules.OrderBy(r => r.Id).Select(r => $"{r.Id}:{r.StartTopic}:{r.StopTopic}:{r.DrivesRecording}"));

    /// <summary>M8: starts/restarts/stops this camera's motion session independently of its Main
    /// recording above — a camera can be recording fine with no motion session at all (no
    /// ServerMotion zone configured, or no Sub stream), and an already-recording camera still needs
    /// its zone config checked every reconcile even though _active already has an entry for it.</summary>
    // Detection/hardware-acceleration overhaul pass 3c-2: the sentinel MotionZoneMask.ZoneId used
    // for Grid mode's single aggregate region (the whole frame minus masked cells) — never a real
    // Zone row's id, and never reported as-is: the MotionSpanCompleted subscriber below always
    // rewrites it to null before enqueueing, matching a camera-pushed span's own "no zone" shape
    // (already a supported upsert key per NodeService.RecordMotionSpansAsync).
    private static readonly Guid GridRegionZoneId = Guid.Empty;

    private void ReconcileMotion(NodeConfigCameraDto camera, CancellationToken stoppingToken)
    {
        var isGridMode = string.Equals(camera.MotionRegionMode, nameof(MotionRegionMode.Grid), StringComparison.OrdinalIgnoreCase);
        var serverMotionZones = camera.Zones.Where(z => z.Kind == nameof(ZoneKind.ServerMotion)).ToList();
        // The first real consumer of Sub in this codebase — Main is recording-only and Live's
        // auto-switch-to-Sub (plan §M5) was never actually implemented, so this path is genuinely
        // new ground, flagged as such in MotionSession's own doc comment.
        var subStream = camera.Streams.FirstOrDefault(s => s.Role == "Sub");

        // Grid mode's own "is there anything to watch" check (at least one unmasked cell) replaces
        // Polygon mode's "at least one enabled ServerMotion zone" — reusing ShouldRunServerMotion's
        // existing int>0 gate rather than giving it a second parameter, since either answer is really
        // just "yes, this region isn't empty."
        var hasAnythingToWatch = isGridMode
            ? MotionGrid.HasAnyUnmaskedCell(camera.MotionGridMask, camera.MotionGridSize)
            : serverMotionZones.Count > 0;

        if (!ShouldRunServerMotion(camera.ServerMotionEnabled, hasAnythingToWatch ? 1 : 0, subStream is not null))
        {
            if (_activeMotion.TryRemove(camera.CameraId, out var stopped))
            {
                if (camera.ServerMotionEnabled)
                    _logger.LogInformation("Camera {CameraId} ({Name}) has nothing to watch in {Mode} mode (with a Sub stream) — stopping motion session.",
                        camera.CameraId, camera.Name, camera.MotionRegionMode);
                else
                    _logger.LogInformation("Camera {CameraId} ({Name}) has ServerMotion disabled — stopping motion session.",
                        camera.CameraId, camera.Name);
                stopped.Cts.Cancel();
            }
            return;
        }

        // Pass 0 of the detection/hardware-acceleration overhaul: MotionSession's own decode is now
        // hwaccel-aware (see MotionSessionOptions.HardwareAcceleration's doc comment for why this was
        // the single largest CPU cost in the whole detection stack). _resolvedAccelerator is
        // re-evaluated every reconcile, same as ReconcileVision's own use of it, so it belongs in the
        // restart signature below — otherwise a node that only just detected/gained a usable
        // accelerator would keep an already-running session on software decode until it happened to
        // restart for an unrelated reason (the exact class of stale-config bug this codebase was
        // already caught by once, in v0.29.0).
        var motionHwaccel = _resolvedAccelerator is { } accel ? AccelToFfmpegHwaccel(accel) : null;

        // Pass 3c-2: only whichever method is actually active belongs in the restart signature —
        // Zone rows changing while Grid mode is active (or vice versa) must not restart a session
        // that isn't using them, but the mode itself, and the grid's own size/mask/sensitivity while
        // active, must (per the plan's own "mode and mask must be in the session restart signature").
        var regionSignature = isGridMode
            ? $"Grid:{camera.MotionGridSize}:{camera.MotionGridMask}:{camera.MotionGridSensitivity}"
            : $"Polygon:{BuildZoneConfigSignature(camera.Zones)}";
        // The Sub stream's URL and format too: a re-probe that changes the URL, or a codec/resolution
        // change made on the camera, must restart a session decoding the old stream.
        var signature = regionSignature + "|" + motionHwaccel + "|" + subStream!.RtspUri + "|" + StreamFormatSignature(subStream);
        if (_activeMotion.TryGetValue(camera.CameraId, out var existing))
        {
            if (existing.ZoneConfigSignature == signature) return; // unchanged — leave it running
            existing.Cts.Cancel();
            _activeMotion.TryRemove(camera.CameraId, out _);
            _logger.LogInformation("Motion region or Sub stream changed for camera {CameraId} ({Name}) — restarting motion session.", camera.CameraId, camera.Name);
        }

        // ShouldRunServerMotion's hasSubStream argument is subStream is not null, and it already
        // returned true above (or this method returned already) — the compiler can't carry that
        // correlation through a pure helper call the way it does a direct `is null` check, so this
        // is a real invariant, not an unchecked assumption.
        var subRtspUri = InjectCredentials(subStream!.RtspUri, camera.Username, camera.Password);
        var motionOptions = new MotionSessionOptions(ffmpegPath, subRtspUri, HardwareAcceleration: motionHwaccel);

        List<MotionZoneMask> zoneMasks;
        int? gridSizeForSession = null;
        if (isGridMode)
        {
            // Grid mode replaces Polygon/Ignore entirely as far as MotionSession is concerned — a
            // single region (the whole frame minus masked cells) flowing through the exact same
            // MotionZoneMask/MotionHysteresis mechanism a lone ServerMotion zone would. Existing Zone
            // rows on this camera are left untouched (per the plan's own "never delete the inactive
            // method's configuration") but simply don't feed MotionSession while Grid mode is active.
            var gridMask = MotionGrid.Rasterize(camera.MotionGridMask, camera.MotionGridSize, motionOptions.Width, motionOptions.Height);
            zoneMasks = [new MotionZoneMask(GridRegionZoneId, gridMask, camera.MotionGridSensitivity)];
            gridSizeForSession = camera.MotionGridSize;
        }
        else
        {
            // Ignore zones are combined once into a single exclusion mask (their union), then
            // subtracted from every ServerMotion zone's own mask — a pixel inside any Ignore zone
            // never counts toward motion for any zone on this camera, not just one it happens to
            // overlap most.
            bool[]? ignoreMask = null;
            foreach (var z in camera.Zones.Where(z => z.Kind == nameof(ZoneKind.Ignore)))
            {
                var rasterized = ZoneRasterizer.Rasterize(ZoneRasterizer.ParsePolygon(z.PolygonJson), motionOptions.Width, motionOptions.Height);
                ignoreMask = ignoreMask is null ? rasterized : ZoneRasterizer.Union(ignoreMask, rasterized);
            }

            zoneMasks = serverMotionZones.Select(z =>
            {
                var raw = ZoneRasterizer.Rasterize(ZoneRasterizer.ParsePolygon(z.PolygonJson), motionOptions.Width, motionOptions.Height);
                var mask = ignoreMask is null ? raw : ZoneRasterizer.Subtract(raw, ignoreMask);
                return new MotionZoneMask(z.ZoneId, mask, z.Sensitivity);
            }).ToList();
        }

        var motionCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var motionLogger = loggerFactory.CreateLogger($"Motion[{camera.Name}]");
        var motionSession = new MotionSession(motionOptions, zoneMasks, motionLogger, gridSizeForSession);
        if (isGridMode)
        {
            // Scene heatmap: where in the grid motion happens, hour by hour, reported every few minutes.
            var ignored = Enumerable.Range(0, camera.MotionGridSize * camera.MotionGridSize)
                .Where(i => MotionGrid.IsCellMasked(camera.MotionGridMask, camera.MotionGridSize, i)).ToHashSet();
            var heat = new MotionHeat(camera.MotionGridSize, camera.MotionGridSensitivity, ignored);
            motionSession.Heat = heat;
            _motionHeat[camera.CameraId] = heat;
        }
        else _motionHeat.TryRemove(camera.CameraId, out _);
        // Object detection plan decision 9: this is ServerMotion, one of the three generic
        // "something moved" sources restricted to whichever one is the camera's chosen primary in
        // Motion mode — see ShouldReportGenericMotion's own doc comment. Grid mode's own span always
        // reports ZoneId = null — GridRegionZoneId is an internal sentinel only, never a real zone.
        motionSession.MotionSpanCompleted += (zoneId, result) =>
        {
            if (ShouldReportGenericMotion(camera.CameraId, MotionDetectionSource.ServerMotion))
                _pendingMotionSpans.Enqueue(new MotionSpanReportItem(camera.CameraId, isGridMode ? null : zoneId, result.StartUtc, result.EndUtc, result.PeakScore));
        };

        var motionRunTask = motionSession.RunAsync(motionCts.Token);
        _activeMotion[camera.CameraId] = new CameraMotionRecorder(motionCts, motionRunTask, motionSession, signature);
        _logger.LogInformation("Started motion detection for camera {CameraId} ({Name}), mode {Mode}.", camera.CameraId, camera.Name, camera.MotionRegionMode);
    }

    /// <summary>Detection/hardware-acceleration overhaul, pass 0 — see Camera.ServerMotionEnabled's
    /// own doc comment for why this toggle exists alongside the pre-existing "is there anything to
    /// watch" check. Pure and unit-tested directly, same reasoning as ShouldDiscardSegment above.</summary>
    internal static bool ShouldRunServerMotion(bool serverMotionEnabled, int serverMotionZoneCount, bool hasSubStream) =>
        serverMotionEnabled && serverMotionZoneCount > 0 && hasSubStream;

    // Content-equality signature, not a hash — the strings involved are small (a handful of zones
    // per camera at most) and readable in a debugger, so there's no reason to hash away that.
    private static string BuildZoneConfigSignature(List<NodeConfigZoneDto> zones) =>
        string.Join('|', zones.OrderBy(z => z.ZoneId).Select(z => $"{z.ZoneId}:{z.Kind}:{z.Sensitivity}:{z.PolygonJson}"));

    /// <summary>Applies the deployment-wide Logging.Level to this node's own file logger and, if the
    /// Vision Service is up, pushes it there too — both take effect without a restart. Called every
    /// reconcile; only acts (and logs) when the resolved level actually changed.</summary>
    private void ApplyLogLevel(string level)
    {
        if (string.Equals(level, _appliedLogLevel, StringComparison.OrdinalIgnoreCase)) return;
        _appliedLogLevel = level;

        var parsed = LogLevels.Parse(level);
        fileLogger.MinLevel = parsed;
        _visionSupervisor.SetLogLevel(level);
        _logger.LogInformation("Log level set to {Level} (from the deployment-wide Logging.Level setting).", parsed);
    }

    /// <summary>Starts/replaces/stops this camera's AI detection watch via LarisVMS.Vision.Service's
    /// own control API (object detection plan decisions 2/3/7) — independent of
    /// ReconcileMotion/ReconcileEvents/ReconcileIntegration above, the same way they're independent
    /// of each other: a camera can have AI detection enabled with or without any of the others
    /// configured. No-op entirely if AI detection isn't enabled for this camera, this node has no
    /// usable accelerator resolved, or the Vision Service process isn't currently running —
    /// Reconcile's own EnsureRunning/Stop call, made once per cycle before this per-camera loop
    /// runs, already logs the "why" for the process-level cases; this only warns for the
    /// per-camera-specific ones (no accelerator, no stream matching the configured role).</summary>
    private void ReconcileVision(NodeConfigCameraDto camera, NodeConfigResponse config)
    {
        // The external HTTP backend runs no local model, so it needs no accelerator — only the
        // built-in engine does (see Reconcile's own start gate). Recomputed here rather than passed
        // down so this per-camera method stays self-contained.
        var externalBackend = string.Equals(config.DetectionBackend, "ExternalHttp", StringComparison.OrdinalIgnoreCase);
        var acceleratorReady = _resolvedAccelerator is not null || externalBackend;
        if (!camera.AiDetectionEnabled || !acceleratorReady || !_visionSupervisor.IsRunning)
        {
            if (_activeVision.TryRemove(camera.CameraId, out _)) _ = StopVisionWatchAsync(camera.CameraId);

            if (camera.AiDetectionEnabled && !acceleratorReady && _warnedVisionNoAccelerator.TryAdd(camera.CameraId, 0))
            {
                _logger.LogWarning(
                    "Camera {CameraId} ({Name}) has AI detection enabled but this node has no usable " +
                    "accelerator resolved — every other detection path already configured for it is unaffected.",
                    camera.CameraId, camera.Name);
            }
            return;
        }

        // Which stream feeds detection is itself configurable now (AiDetection.StreamRole, global +
        // per-camera override) — used to be unconditionally "Sub". Falls back to "Sub" for any
        // unrecognized value, matching the behavior from before this was configurable at all.
        var watchRole = camera.AiDetectionStreamRole == "Main" ? "Main" : "Sub";
        var watchStream = camera.Streams.FirstOrDefault(s => s.Role == watchRole);
        if (watchStream is null)
        {
            if (_warnedVisionMissingSubStream.TryAdd(camera.CameraId, 0))
            {
                _logger.LogWarning("Camera {CameraId} ({Name}) has AI detection enabled but no {Role} stream to watch it on.",
                    camera.CameraId, camera.Name, watchRole);
            }
            return;
        }

        var watchRtspUri = InjectCredentials(watchStream.RtspUri, camera.Username, camera.Password);

        // The Main stream — used as the watch-stream dimension fallback just below. Null until
        // RecordingSession has actually probed it.
        var mainStream = camera.Streams.FirstOrDefault(s => s.Role == "Main");

        // Pass 1 of the detection/hardware-acceleration overhaul: this camera's own real stream
        // dimensions, replacing the old global config.AiDetectionWidth/Height every camera used to
        // share regardless of its own aspect ratio. InferenceProfile only uses these as an aspect
        // ratio. The watch (Sub) stream is never ffmpeg-probed on its own — nothing on the node
        // decodes it unscaled (MotionSession/SubLiveSession force a fixed scale; VisionSession runs
        // in the sibling process). So fall back to the Main stream's real probed dimensions rather
        // than a hard-coded 1280x720 landscape: a portrait/corridor-mounted camera has a portrait
        // Main stream too, so this gets the aspect right for the real-world failure case. Only a
        // brand-new camera, before Main itself has been probed, still lands on 1280x720 — and the
        // signature below carries these values, so the watch restarts with the correct aspect the
        // moment Main is probed.
        //
        // The orientation override then corrects a camera that misreports the pair outright (ONVIF
        // advertising 704x480 for a stream it actually delivers as 480x704). Applied here, before
        // InferenceProfile sees it, so ffmpeg's own scale/pad chain is built for the real shape and
        // the model never receives a squashed frame — see DetectionOrientation for why this is an
        // operator setting rather than a measurement reported back by the Vision Service.
        var (sourceWidth, sourceHeight) = DetectionOrientation.Apply(
            camera.AiDetectionOrientation,
            watchStream.Width ?? mainStream?.Width ?? 1280,
            watchStream.Height ?? mainStream?.Height ?? 720);

        // Detection frame-rate cap: only apply an fps= filter when the probed Sub rate is genuinely
        // above the ceiling — an unknown or already-low rate is left alone so ffmpeg never duplicates
        // frames up to the target (which would *add* inference work). camera.MaxFps is per-camera
        // (Camera -> Node -> Global), so this reads the node-wide default when nothing camera-scoped
        // overrides it — the same value config.MaxDetectionFps carried before it existed.
        var decodeFpsCap = camera.MaxFps > 0 && watchStream.Fps is { } fps && fps > camera.MaxFps
            ? camera.MaxFps
            : 0;

        var signature = string.Join('|', watchRtspUri, sourceWidth, sourceHeight, watchStream.Codec, config.AspectMode,
            camera.AiConfidence, camera.AiIou, config.ReportIdleDetections, config.AiIdleTimeoutSeconds,
            watchRole, _resolvedAccelerator, _resolvedDetectionModelFamily, config.DFineWeights, config.YoloXSize,
            decodeFpsCap, config.GpuPreprocessing, config.DFineTensorRtMode, config.SnapshotMotionAccuracy,
            camera.RejectMotionJitter, camera.MotionJitterPixels, config.DepartureGraceSeconds,
            camera.MovementMode, camera.MovementSensitivity,
            // Detection.Backend + the external service address/model/input-size/API key: each changes
            // which engine the pipeline builds (or how it talks to the service), so a change tears
            // down and rebuilds the pipeline the same way an AspectMode or model-family change does.
            config.DetectionBackend, config.ExternalInferenceUrl, config.ExternalInferenceModel,
            config.ExternalInferenceInputSize, config.ExternalInferenceApiKey,
            // Detection.ExternalInferenceTransport — changes whether ffmpeg emits BGRA or nv12 for
            // the external backend (via gpuPreprocessing) and how HttpDetectionEngine formats its
            // request, so a change restarts the pipeline the same as DetectionBackend itself.
            config.ExternalInferenceTransport,
            // Detection.SnapshotMarginPercent — global. Cosmetic-only (the eager crop's context
            // margin), but included here for the same restart-on-any-Detection.*-change consistency
            // every other field in this signature follows.
            config.SnapshotMarginPercent,
            // Detection.LocalModelName — only meaningful when _resolvedDetectionModelFamily is
            // "Custom", but included unconditionally like DFineWeights/YoloXSize above: a change
            // (picking a different discovered model) means a different .onnx/decoder, so it must
            // restart the pipeline the same way switching DFineWeights does.
            config.LocalModelName,
            // Speed traps (per camera) and Detection.ColorClassification (global): both change what
            // the pipeline measures, so a change restarts it. Redrawing a trap only resets tracking.
            SpeedTrapSignature(camera.SpeedTraps), config.ColorClassification, config.MovingObjects,
            // Detection.IgnoredObjects — per camera; changes what reaches the tracker.
            camera.IgnoredObjects,
            // Faces (per camera, plus the global models and match threshold): turning faces on starts a
            // second, full-resolution capture, so any change restarts the pipeline.
            camera.FaceDetection, camera.FaceConfidence, camera.FaceMinRecognitionPx, camera.FaceMinClarity,
            config.FaceDetectorModel, config.FaceEmbedderModel, config.FaceMatchThreshold);

        if (_activeVision.TryGetValue(camera.CameraId, out var existing) && existing.ConfigSignature == signature) return; // already watching, unchanged

        var request = new VisionStartCameraRequest(
            camera.CameraId, watchRtspUri, sourceWidth, sourceHeight,
            // Null on a GPU-less node running the external backend — VisionSession then decodes in
            // software, which is fine at Sub-stream resolution.
            _resolvedAccelerator is { } decodeAccel ? AccelToFfmpegHwaccel(decodeAccel) : null,
            camera.AiConfidence, camera.AiIou,
            config.ReportIdleDetections, config.AiIdleTimeoutSeconds,
            _resolvedDetectionModelFamily.ToString(), config.DFineWeights, $"http://127.0.0.1:{livePort}",
            config.AspectMode, config.GpuPreprocessing, config.YoloXSize, decodeFpsCap,
            // Log-readability only, and deliberately absent from `signature` above — renaming a
            // camera must not restart its pipeline (that would mean a multi-minute TensorRT engine
            // rebuild for a cosmetic change). The name in the Vision log therefore updates on the
            // next restart for some other reason, which is the right trade.
            camera.Name ?? "",
            // Detection.DFineTensorRtMode — node-scoped, only acted on for a D-FINE pipeline. In
            // `signature` above: switching it changes both the loaded model file and the compiled
            // TensorRT engine, so the pipeline must restart.
            config.DFineTensorRtMode,
            // Detection.SnapshotMotionAccuracy — global. In `signature` above: it changes how the
            // span lifecycle behaves, so a change restarts the pipeline.
            config.SnapshotMotionAccuracy,
            // Detection.RejectMotionJitter / MotionJitterPixels — per-camera; Detection.DepartureGraceSeconds
            // — global. All in `signature` above: each changes the movement classifier or span
            // lifecycle, so a change restarts the pipeline.
            camera.RejectMotionJitter, camera.MotionJitterPixels, config.DepartureGraceSeconds,
            // Detection.Backend + external service address/model/input-size/API key — node-scoped.
            // All in `signature` above. Blank/"BuiltIn" for a node on the bundled engine.
            config.DetectionBackend, config.ExternalInferenceUrl, config.ExternalInferenceModel,
            config.ExternalInferenceInputSize, config.ExternalInferenceApiKey,
            // Detection.SnapshotMarginPercent — global; see the field's own doc comment.
            config.SnapshotMarginPercent,
            // Detection.ExternalInferenceTransport — node-scoped; see the field's own doc comment.
            config.ExternalInferenceTransport,
            // Detection.LocalModelName — only acted on by CameraPipelineManager when ModelFamily is
            // "Custom"; see NodeConfigResponse.LocalModelName's own doc comment.
            config.LocalModelName,
            camera.SpeedTraps ?? [], config.ColorClassification,
            // Detection.MovementMode / MovementSensitivity — per-camera; Detection.MovingObjects —
            // global. All in `signature` above.
            camera.MovementMode, camera.MovementSensitivity, config.MovingObjects,
            // Detection.IgnoredObjects — per camera; in `signature` above.
            camera.IgnoredObjects,
            // Faces — per camera, plus the global models and match threshold; in `signature` above.
            FaceDetection: camera.FaceDetection, FaceConfidence: camera.FaceConfidence,
            FaceMinRecognitionPx: camera.FaceMinRecognitionPx,
            FaceDetectorModel: config.FaceDetectorModel, FaceEmbedderModel: config.FaceEmbedderModel,
            FaceMatchThreshold: config.FaceMatchThreshold, FaceMinClarity: camera.FaceMinClarity);

        // Never stack two starts for the same camera — see _visionStartsInFlight's own comment.
        if (!_visionStartsInFlight.TryAdd(camera.CameraId, 0)) return;

        _activeVision[camera.CameraId] = new CameraVisionRecorder(signature);
        _ = StartVisionWatchAsync(request);
        _logger.LogInformation("Starting AI detection watch for camera {CameraId} ({Name}).", camera.CameraId, camera.Name);
    }

    private static string SpeedTrapSignature(List<VisionSpeedTrapDto>? traps) =>
        traps is null or { Count: 0 } ? "" : string.Join(';', traps.OrderBy(t => t.Id).Select(t =>
            string.Join(',', t.Id, t.AX1, t.AY1, t.AX2, t.AY2, t.BX1, t.BY1, t.BX2, t.BY2, t.DistanceMeters, t.Direction)));

    /// <summary>Maps a resolved AiAccelerator to VisionSession's own -hwaccel value. Only Nvidia
    /// maps to a real value: CUDA's scale_cuda GPU-hybrid decode is the only pairing actually
    /// verified end to end (in aitest, against real cameras) — see VisionSession.StartFfmpeg's own
    /// doc comment. Intel/AMD still get GPU-accelerated *inference* (whichever execution provider
    /// this Vision Service build was compiled for), just CPU decode until an equivalent verified
    /// hwaccel pairing exists for them.</summary>
    private string? AccelToFfmpegHwaccel(AiAccelerator accelerator) =>
        // An AI accelerator module decodes no video: decode follows the GPU its faces run on.
        AccelSelection.LaunchFor(accelerator, _detectedAccelerators).OrtAccelerator switch
        {
            AiAccelerator.Nvidia or AiAccelerator.TensorRt => "cuda",
            _ => null
        };

    private async Task StartVisionWatchAsync(VisionStartCameraRequest request)
    {
        try
        {
            var response = await _visionHttp.PostAsJsonAsync($"/cameras/{request.CameraId}/start", request);
            if (!response.IsSuccessStatusCode)
            {
                // The status code alone says nothing actionable — Vision Service puts the actual
                // reason (a missing CUDA runtime DLL, an absent model file, ...) in the response
                // body precisely so it lands here rather than only in that process's own logging.
                // Truncated because this repeats every reconcile tick for as long as the underlying
                // problem lasts, and best-effort because a body we can't read must never turn a
                // logged warning into a thrown exception.
                var detail = await ReadVisionErrorDetailAsync(response);
                _logger.LogWarning("Failed to start AI detection for camera {CameraId}: Vision Service returned {Status}{Detail}",
                    request.CameraId, response.StatusCode, detail is null ? "." : $" — {detail}");
                _activeVision.TryRemove(request.CameraId, out _); // retry on the next reconcile tick
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to reach LarisVMS.Vision.Service to start watching camera {CameraId} — will retry next reconcile.", request.CameraId);
            _activeVision.TryRemove(request.CameraId, out _);
        }
        finally
        {
            _visionStartsInFlight.TryRemove(request.CameraId, out _);
        }
    }

    /// <summary>
    /// Drops any <see cref="_activeVision"/> entry the Vision Service isn't actually watching, so a
    /// later reconcile re-issues its start. Covers two silent drifts: the sibling process crashed and
    /// <see cref="VisionServiceSupervisor.EnsureRunning"/> brought it back within this same tick (so
    /// the <c>IsRunning</c> check in ReconcileVision never sees it down, and the stale signatures
    /// suppress every restart), and — now that the detection engine is built after /start has already
    /// returned 200 — a pipeline whose engine build failed after the fact.
    ///
    /// Fire-and-forget, like every other Vision Service call from this loop, so its effect lands on a
    /// subsequent tick rather than this one; these are drifts that have already persisted for at least
    /// a reconcile interval, so one more costs nothing. A service that doesn't answer (still starting,
    /// mid-restart) leaves this node's view untouched rather than tearing down watches that are fine.
    /// </summary>
    private int _faceGallerySyncing;

    /// <summary>Faces: the Vision Service matches faces against the named people the server knows.
    /// When the server's gallery version differs from the one the Vision Service holds (a person was
    /// named, merged, or removed; or the Vision Service restarted and has none), fetch the gallery and
    /// push it. Fire-and-forget like the other Vision Service calls here; one at a time.</summary>
    private async Task SyncFaceGalleryAsync(string serverVersion, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _faceGallerySyncing, 1) == 1) return;
        try
        {
            var current = await _visionHttp.GetFromJsonAsync<FaceGalleryVersionDto>("/faces/gallery/version", ct);
            if (current?.Version == serverVersion) return;
            var gallery = await api.GetFaceGalleryAsync(ct);
            if (gallery is null) return;
            var response = await _visionHttp.PostAsJsonAsync("/faces/gallery", gallery, ct);
            response.EnsureSuccessStatusCode();
            _logger.LogInformation("Sent the face gallery ({People} named people) to the Vision Service.", gallery.People.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not sync the face gallery to the Vision Service — will try again next reconcile.");
        }
        finally
        {
            Interlocked.Exchange(ref _faceGallerySyncing, 0);
        }
    }

    private sealed record FaceGalleryVersionDto(string? Version);

    private void PruneStaleVisionWatches()
    {
        if (_activeVision.IsEmpty) return;
        _ = PruneStaleVisionWatchesAsync();
    }

    /// <summary>Per-camera engine-build state (Section H's Dashboard spinner), refreshed every
    /// reconcile alongside <see cref="PruneStaleVisionWatches"/> — same "poll Vision Service's own
    /// state, tolerate it being briefly unreachable" shape as that method. Read by
    /// <see cref="EnqueueHealthReports"/> when building each camera's <see cref="StreamInfoReportItem"/>.</summary>
    private void RefreshVisionCameraStatuses()
    {
        if (_activeVision.IsEmpty) return;
        _ = RefreshVisionCameraStatusesAsync();
    }

    private async Task RefreshVisionCameraStatusesAsync()
    {
        List<VisionCameraStatusDto>? statuses;
        try
        {
            statuses = await _visionHttp.GetFromJsonAsync<List<VisionCameraStatusDto>>("/cameras/status");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the Vision Service's per-camera status — leaving this node's view unchanged.");
            return;
        }
        if (statuses is null) return;

        var seen = new HashSet<Guid>();
        foreach (var status in statuses)
        {
            seen.Add(status.CameraId);
            _visionCameraStatus[status.CameraId] = status;
        }
        // Drop stale entries for cameras Vision Service no longer reports at all (stopped/reassigned) —
        // otherwise EnqueueHealthReports would keep reporting a last-known status for a camera that
        // isn't being watched any more.
        foreach (var cameraId in _visionCameraStatus.Keys.Except(seen).ToList())
            _visionCameraStatus.TryRemove(cameraId, out _);
    }

    private async Task PruneStaleVisionWatchesAsync()
    {
        // Snapshot before the request as well as checking after it: a camera whose /start completes
        // while this call is in flight is absent from the response through no fault of its own, and
        // dropping it here would restart a pipeline that had only just finished being built.
        var inFlightBefore = _visionStartsInFlight.Keys.ToHashSet();

        List<Guid>? watched;
        try
        {
            watched = await _visionHttp.GetFromJsonAsync<List<Guid>>("/cameras");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the Vision Service's watched-camera list — leaving this node's view unchanged.");
            return;
        }
        if (watched is null) return;

        foreach (var cameraId in _activeVision.Keys)
        {
            if (watched.Contains(cameraId)) continue;
            if (inFlightBefore.Contains(cameraId) || _visionStartsInFlight.ContainsKey(cameraId)) continue;

            if (_activeVision.TryRemove(cameraId, out _))
            {
                _logger.LogInformation(
                    "LarisVMS.Vision.Service is not watching camera {CameraId} despite this node believing it is — " +
                    "re-starting the watch on the next reconcile. Check the vision log for an engine build failure.",
                    cameraId);
            }
        }
    }

    /// <summary>The human-readable reason out of a failed Vision Service /start response, or null if
    /// there isn't one to be had. Vision Service replies with ProblemDetails (Results.Problem), whose
    /// "detail" member carries the flattened exception message chain; anything else — a plain-text
    /// body, an unparseable one, an empty one — falls back to the raw text so a response shape this
    /// doesn't anticipate still surfaces *something* rather than being silently dropped. Never
    /// throws: this only exists to enrich a log line that's already being written.</summary>
    private static async Task<string?> ReadVisionErrorDetailAsync(HttpResponseMessage response)
    {
        const int maxLength = 500;
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(body)) return null;

            string text = body;
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("detail", out var detail)
                    && detail.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(detail.GetString()))
                {
                    text = detail.GetString()!;
                }
            }
            catch (JsonException) { /* not JSON — fall through to the raw body below */ }

            text = text.Trim();
            return text.Length > maxLength ? text[..maxLength] + "…" : text;
        }
        catch
        {
            return null;
        }
    }

    private async Task StopVisionWatchAsync(Guid cameraId)
    {
        try
        {
            await _visionHttp.PostAsync($"/cameras/{cameraId}/stop", null);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to tell LarisVMS.Vision.Service to stop watching camera {CameraId} (it may already be stopped, or the process itself may be gone).", cameraId);
        }
    }

    /// <summary>Called from Program.cs's new localhost-only POST /detections handler — folds a
    /// closed/checkpointed AI-detection span from LarisVMS.Vision.Service straight into the
    /// existing _pendingMotionSpans/FlushMotionSpansAsync pipeline, unchanged, the same way every
    /// other detection source already does.</summary>
    public void ReportVisionDetection(VisionDetectionReportItem item)
    {
        // A detection centred inside a privacy area is dropped only when the camera is set to — by
        // default a mask just hides that part of the picture, and events behind it still count.
        if (_latestCameraConfig.TryGetValue(item.CameraId, out var cameraConfig) && cameraConfig.PrivacyBlocksDetections
            && item.BestBoxX is { } bx && item.BestBoxY is { } by && item.BestBoxW is { } bw && item.BestBoxH is { } bh
            && PrivacyGrid(item.CameraId) is { } grid && PrivacyMaskFilterBuilder.IsMasked(grid, bx + bw / 2, by + bh / 2))
            return;

        // A face inside a privacy area is never kept, whatever the camera's setting: the Vision
        // Service sees the picture unmasked, and a face is exactly what a mask is there to hide.
        if (item.Objects is { Count: > 0 } && item.Objects.Any(o => o.Face is not null) && PrivacyGrid(item.CameraId) is { } faceGrid)
        {
            item = item with
            {
                Objects = [.. item.Objects.Select(o => o.Face is { } f
                    && PrivacyMaskFilterBuilder.IsMasked(faceGrid, f.X + f.W / 2, f.Y + f.H / 2) ? o with { Face = null } : o)],
            };
        }

        _pendingMotionSpans.Enqueue(new MotionSpanReportItem(
            item.CameraId, null, item.StartUtc, item.EndUtc, item.Score,
            EventTagRuleId: null, DetectionKind: null,
            DetectedObjectCategory: item.DetectedObjectCategory, DetectedObjectLabel: item.DetectedObjectLabel,
            BestFrameAtUtc: item.BestFrameAtUtc, BestBoxX: item.BestBoxX, BestBoxY: item.BestBoxY,
            BestBoxW: item.BestBoxW, BestBoxH: item.BestBoxH, BestBoxConfidence: item.BestBoxConfidence,
            MovingCount: item.MovingCount, Objects: item.Objects));

        if (_activeVision.TryGetValue(item.CameraId, out var recorder)) recorder.RecordDetection(item.EndUtc);
    }

    /// <summary>M18: starts/restarts/stops this camera's always-on Sub live session — independent of
    /// ReconcileMotion above even though both key off the Sub stream's existence, the same way
    /// ReconcileMotion/ReconcileEvents/ReconcileIntegration are all independent of one another. Only
    /// called at all when config.AdaptiveStreamingEnabled is true (see Reconcile's caller); the
    /// disabled case is handled entirely by Reconcile's own "stop every running Sub live session"
    /// loop above, not here — a per-camera reconcile has no way to notice "the global toggle just
    /// flipped off," only "this specific camera changed," so the blanket teardown has to live at the
    /// call site instead.
    ///
    /// Always-on rather than viewer-count-gated: see SubLiveSession's own doc comment for why. A
    /// camera with no enabled Sub stream simply gets no adaptive switching, same as it already gets
    /// no motion detection without one — nothing new to explain there.</summary>
    private void ReconcileLiveSub(NodeConfigCameraDto camera, CancellationToken stoppingToken)
    {
        var subStream = camera.Streams.FirstOrDefault(s => s.Role == "Sub");
        if (subStream is null)
        {
            if (_activeLiveSub.TryRemove(camera.CameraId, out var stopped))
            {
                _logger.LogInformation("Camera {CameraId} ({Name}) no longer has a Sub stream — stopping its live session.", camera.CameraId, camera.Name);
                stopped.Cts.Cancel();
            }
            return;
        }

        var subRtspUri = InjectCredentials(subStream.RtspUri, camera.Username, camera.Password);
        // Only the Main stream's audio codec gets reported; a camera's profiles share one microphone
        // and almost always one codec, so Main's stands in until Sub has its own.
        var subAudioCodec = subStream.AudioCodec ?? camera.Streams.FirstOrDefault(s => s.Role == "Main")?.AudioCodec;
        var subTranscodeAudio = subStream.HasAudio && AudioTranscode.NeedsAac(subAudioCodec, _copyDropsAac);
        // Privacy masks apply to the Sub stream's live view too, or it would show what the recording hides.
        var subPrivacyFilters = BuildPrivacyMaskFilters(camera.Zones);
        var subPrivacyEncoder = ChoosePrivacyEncoder(camera.Zones, subStream);
        var subPrivacyBitrate = PrivacyBitrateKbps(camera.Zones, subPrivacyEncoder, subStream);
        var subSignature = subRtspUri + (subTranscodeAudio ? "|aac" : "") + "|" + BuildPrivacyMaskSignature(camera.Zones, subPrivacyEncoder) + "@" + subPrivacyBitrate
            + "|" + StreamFormatSignature(subStream);
        if (_activeLiveSub.TryGetValue(camera.CameraId, out var existing))
        {
            if (existing.StreamSignature == subSignature) return; // already running, unchanged
            existing.Cts.Cancel();
            _activeLiveSub.TryRemove(camera.CameraId, out _);
            _logger.LogInformation("Sub stream configuration changed for camera {CameraId} ({Name}) — restarting live session.", camera.CameraId, camera.Name);
        }

        var liveSubCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var liveSubLogger = loggerFactory.CreateLogger($"LiveSub[{camera.Name}]");
        var liveSubSession = new SubLiveSession(new SubLiveSessionOptions(ffmpegPath, subRtspUri, TranscodeAudioToAac: subTranscodeAudio,
            PrivacyMaskFilters: subPrivacyFilters.Count > 0 ? subPrivacyFilters : null, VideoEncoder: subPrivacyEncoder,
            VideoBitrateKbps: subPrivacyBitrate), liveSubLogger);

        var liveSubRunTask = liveSubSession.RunAsync(liveSubCts.Token);
        _activeLiveSub[camera.CameraId] = new CameraLiveSubRecorder(liveSubCts, liveSubRunTask, liveSubSession, subSignature);
        _logger.LogInformation("Started Sub live session for camera {CameraId} ({Name}).", camera.CameraId, camera.Name);
    }

    // ── Privacy masking (M18) ────────────────────────────────────────────────────
    private static IReadOnlyList<string> BuildPrivacyMaskFilters(List<NodeConfigZoneDto> zones) =>
        PrivacyMaskFilterBuilder.BuildMaskFilters(PrivacyPolygons(zones));

    private static IEnumerable<IReadOnlyList<ZoneRasterizer.Point>> PrivacyPolygons(List<NodeConfigZoneDto> zones) =>
        zones.Where(z => z.Kind == nameof(ZoneKind.Privacy)).Select(z => ZoneRasterizer.ParsePolygon(z.PolygonJson));

    // Each camera's burnt-in mask as a grid, rebuilt when its Privacy zones change — used to drop
    // detections of things inside a privacy area, which the Vision Service sees unmasked.
    private readonly ConcurrentDictionary<Guid, (string Signature, bool[]? Grid)> _privacyGrids = new();

    private bool[]? PrivacyGrid(Guid cameraId)
    {
        if (!_latestCameraConfig.TryGetValue(cameraId, out var camera)) return null;
        var signature = BuildPrivacyMaskSignature(camera.Zones, null);
        if (_privacyGrids.TryGetValue(cameraId, out var cached) && cached.Signature == signature) return cached.Grid;
        var grid = PrivacyMaskFilterBuilder.BuildMaskGrid(PrivacyPolygons(camera.Zones));
        _privacyGrids[cameraId] = (signature, grid);
        return grid;
    }

    /// <summary>Whether this camera has any privacy mask — its Vision Service crops (taken from unmasked
    /// frames) are then discarded, so snapshots come from the masked recording instead.</summary>
    public bool HasPrivacyMask(Guid cameraId) => PrivacyGrid(cameraId) is not null;

    /// <summary>Null when the camera has no enabled Privacy zone at all — RecordingSession never even
    /// looks at VideoEncoder in that case (see BuildCodecArgs), so there's nothing to choose. Also
    /// null when it does but this node's own capability probe hasn't reported an encoder yet — see
    /// the "masking with software libx264" fallback where this is called from. The stream is
    /// re-encoded in its own codec (an H.265 camera stays H.265) — see EncoderSelection.ChooseEncoder.</summary>
    private string? ChoosePrivacyEncoder(List<NodeConfigZoneDto> zones, NodeConfigStreamDto? stream) =>
        zones.Any(z => z.Kind == nameof(ZoneKind.Privacy)) ? EncoderSelection.ChooseEncoder(_detectedEncoders ?? [], stream?.Codec) : null;

    /// <summary>The masked re-encode's target bitrate: the camera's own configured bitrate, so a mask
    /// doesn't change picture quality or storage use (EncoderSelection.TargetBitrateKbps). Null when
    /// the camera has no Privacy zone. A null encoder (probe not in yet) means libx264 — see
    /// RecordingSession.BuildCodecArgs.</summary>
    private static int? PrivacyBitrateKbps(List<NodeConfigZoneDto> zones, string? encoder, NodeConfigStreamDto? stream) =>
        zones.Any(z => z.Kind == nameof(ZoneKind.Privacy))
            ? EncoderSelection.TargetBitrateKbps(encoder ?? "libx264", stream?.Codec, stream?.ConfiguredBitrateKbps, stream?.Width, stream?.Height, stream?.Fps)
            : null;

    // Content-equality signature (same shape as BuildZoneConfigSignature) covering exactly what
    // RecordingSession's transcode branch actually reads: each enabled Privacy zone's own polygon,
    // plus the chosen encoder — either changing means the ffmpeg command line this camera's session
    // was started with is now stale and needs restarting to take effect. ServerMotion/Ignore zone
    // changes deliberately don't appear here; those only affect ReconcileMotion's own separate
    // session, not this one.
    private static string BuildPrivacyMaskSignature(List<NodeConfigZoneDto> zones, string? encoder) =>
        string.Join('|', zones.Where(z => z.Kind == nameof(ZoneKind.Privacy)).OrderBy(z => z.ZoneId)
            .Select(z => $"{z.ZoneId}:{z.PolygonJson}")) + "#" + encoder;

    /// <summary>M8: decides whether a segment is worth keeping for a Motion- or Event-mode camera.
    /// Pure and unit-tested directly — the actual rule is exactly two booleans, kept separate from
    /// the file-lookup/deletion side effects in DecideGatedSegment so the rule itself can be tested
    /// without a real MotionSession or filesystem. Callers only ever reach this once the mode is
    /// already known to be Motion or Event (no other mode's pending decision reaches this — see
    /// DecideGatedSegment), so there's no mode parameter here any more.
    ///
    /// hasSignalSession false (no enabled ServerMotion zone/Sub stream for Motion, or no driving
    /// EventTagRule for Event — including a session that existed when the decision was *deferred*
    /// but is gone by the time it's actually made) always keeps everything, deliberately — a
    /// misconfigured or since-changed camera should behave like Continuous, not silently start
    /// deleting every segment it ever records.</summary>
    internal static bool ShouldDiscardSegment(bool hasSignalSession, bool hadSignalInWindow)
        => hasSignalSession && !hadSignalInWindow;

    /// <summary>Object detection plan decision 9: resolves which of ServerMotion/CameraEvent/
    /// Integration is a Motion-mode camera's current "primary" generic motion-detection source — the
    /// admin's own explicit Camera.MotionDetectionSource choice when set, or (a camera created before
    /// this setting existed, or whose admin hasn't visited camera setup since) the richest signal
    /// actually configured for it, in priority order Integration &gt; CameraEvent &gt; ServerMotion —
    /// proposed default per the plan's own open-questions section. Pure and unit-tested directly,
    /// same reasoning as ShouldDiscardSegment above — a dynamic fallback computed fresh every time
    /// from whatever's actually running right now (so removing a camera's last configured
    /// integration, say, falls through to CameraEvent on the very next reconcile), not a one-time
    /// data migration/backfill baked in once at upgrade time.</summary>
    internal static MotionDetectionSource ResolvePrimaryMotionSource(string? explicitChoice, bool hasIntegration, bool hasEventSession)
    {
        if (Enum.TryParse<MotionDetectionSource>(explicitChoice, ignoreCase: true, out var chosen)) return chosen;
        if (hasIntegration) return MotionDetectionSource.Integration;
        if (hasEventSession) return MotionDetectionSource.CameraEvent;
        return MotionDetectionSource.ServerMotion;
    }

    /// <summary>Object detection plan decision 9: true if a generic "something moved" span from
    /// `source` (ServerMotion/CameraEvent/Integration) should actually be reported to the timeline
    /// for `cameraId` right now. Always true outside Motion mode — every configured source already
    /// tags the timeline freely there today, unchanged. In Motion mode, true only for whichever
    /// source ResolvePrimaryMotionSource resolves as this camera's current primary — the other two
    /// generic sources' own plain-motion spans are suppressed so the timeline doesn't collect
    /// redundant overlapping "something moved" entries for the same real event. Looked up fresh from
    /// _latestCameraConfig every time a candidate span closes, not captured at session-creation time
    /// — the exact staleness bug HandleSegmentCompleted's own doc comment already documents for
    /// RecordingMode, which would otherwise apply here too. Never called for EventTagRule
    /// (RuleSpanCompleted) or AI-detection reporting — both always report regardless of the chosen
    /// primary, see MotionDetectionSource's own doc comment.</summary>
    private bool ShouldReportGenericMotion(Guid cameraId, MotionDetectionSource source)
    {
        if (!_latestCameraConfig.TryGetValue(cameraId, out var camera)) return true; // fail open, same as HandleSegmentCompleted's own "no cached config" fallback
        if (!Enum.TryParse<RecordingMode>(camera.RecordingMode, ignoreCase: true, out var mode) || mode != RecordingMode.Motion) return true;
        return ResolvePrimaryMotionSource(camera.MotionDetectionSource, _activeIntegrations.ContainsKey(cameraId), _activeEvents.ContainsKey(cameraId)) == source;
    }

    /// <summary>M8 Schedule mode: true if segmentStartUtc falls inside any enabled window, evaluated
    /// against the *recording node's own local system clock* (TimeZoneInfo.Local via
    /// DateTime.ToLocalTime), not a stored per-camera/global timezone — the node is physically at
    /// the site, matching the intuitive "record 9-5" framing without inventing a timezone-config UI
    /// ahead of a dedicated NTP/timezone pass. No windows configured returns true (fail open — same
    /// "misconfigured means behave like Continuous" philosophy ShouldDiscardSegment's
    /// hasSignalSession=false case uses).
    ///
    /// A window that crosses midnight (EndTime &lt; StartTime, e.g. 22:00-02:00) is attributed to
    /// the day it *starts* on — a segment landing in its early-morning tail has today's calendar day
    /// (e.g. Saturday) but needs to match against *yesterday's* day flag (Friday) to correctly count
    /// as "still inside Friday night's window," not today's. Checking both today's and yesterday's
    /// flag (split across the two branches below) is what makes that work without a lookup table.</summary>
    internal static bool IsWithinSchedule(IReadOnlyList<NodeConfigScheduleWindowDto> windows, DateTime segmentStartUtc)
    {
        if (windows.Count == 0) return true;

        var local = segmentStartUtc.ToLocalTime();
        var today = ToDayFlag(local.DayOfWeek);
        var yesterday = ToDayFlag(local.DayOfWeek == DayOfWeek.Sunday ? DayOfWeek.Saturday : local.DayOfWeek - 1);
        var time = TimeOnly.FromDateTime(local);

        foreach (var w in windows)
        {
            if (!Enum.TryParse<DayOfWeekFlags>(w.Days, out var days)) continue;

            if (w.EndTime > w.StartTime)
            {
                if (days.HasFlag(today) && time >= w.StartTime && time < w.EndTime) return true;
            }
            else
            {
                // Crosses midnight (or StartTime == EndTime, treated as "all day"): the window
                // belongs to the day it starts, so the early tail needs yesterday's flag.
                if (days.HasFlag(today) && time >= w.StartTime) return true;
                if (days.HasFlag(yesterday) && time < w.EndTime) return true;
            }
        }
        return false;
    }

    private static DayOfWeekFlags ToDayFlag(DayOfWeek d) => (DayOfWeekFlags)(1 << (int)d);

    /// <summary>Every camera's RecordingSession.SegmentCompleted handler. Continuous cameras (the
    /// default, and every camera before this feature existed) always report immediately, same as
    /// before this feature existed at all.
    ///
    /// Schedule mode is decided right here — unlike Motion/Event, there's nothing to retroactively
    /// claim: whether segment.StartUtc fell inside a configured window is fully known the instant the
    /// segment completes. Manual mode is the same. A segment either of them would discard still waits
    /// in the pending-decision queue for ManualStartGrace, in case a manual recording covering it
    /// hasn't reached this node yet.
    ///
    /// Motion and Event both take the deferred path, via ProcessDueGatedDecisions/DecideGatedSegment
    /// below — Event mode gates on *only* its driving EventTagRule signal (a ServerMotion zone or
    /// the built-in ONVIF motion classifier contributes nothing to Event mode, unlike Motion mode's
    /// OR-chain of every signal source), so "has a signal source" means something different per mode
    /// and is computed separately for each below.
    ///
    /// Takes only cameraId, not a NodeConfigCameraDto — RecordingSession.SegmentCompleted is wired
    /// up exactly once, the moment a camera's recording first starts, and keeps firing for as long
    /// as that same session runs (hours to days), so a DTO captured at wire-up time would silently
    /// go stale the instant the operator changed Recording Mode or the pre/post-roll seconds on an
    /// already-recording camera — confirmed live as a real bug, not a hypothetical one: three
    /// cameras set to Motion mode had every segment retained with zero gaps for 35+ hours, because
    /// the gating check below was still reading "Continuous" from whenever each session first
    /// started. _latestCameraConfig is refreshed every 30s reconcile for every camera, so this
    /// always reads whatever is actually configured right now.</summary>
    private void HandleSegmentCompleted(Guid cameraId, RecordingSegment segment)
    {
        if (!_latestCameraConfig.TryGetValue(cameraId, out var camera))
        {
            // Shouldn't happen — Reconcile populates this before a session can even start — but if
            // it somehow does, report normally rather than risk discarding real footage with no
            // config to judge it against.
            _logger.LogWarning("No cached config for camera {CameraId} when its segment completed — reporting it rather than risking a discard with no config to judge it against.", cameraId);
            ReportSegment(cameraId, null, segment);
            return;
        }

        var mainStream = camera.Streams.FirstOrDefault(s => s.Role == "Main");
        if (!Enum.TryParse<RecordingMode>(camera.RecordingMode, ignoreCase: true, out var mode))
            mode = RecordingMode.Continuous; // unrecognized string shouldn't happen (dropdown-constrained) — fail open, same philosophy as every other gap here

        if (mode == RecordingMode.Continuous)
        {
            ReportSegment(cameraId, mainStream, segment);
            return;
        }

        if (mode == RecordingMode.Schedule)
        {
            if (camera.ScheduleWindows.Count == 0 && _warnedScheduleModeMissingWindows.TryAdd(cameraId, 0))
            {
                _logger.LogWarning(
                    "Camera {CameraId} ({Name}) is set to Schedule recording mode but has no schedule window " +
                    "configured — recording every segment as if it were Continuous until one is added. Not " +
                    "treated as a discard-everything condition.", cameraId, camera.Name);
            }

            if (IsWithinSchedule(camera.ScheduleWindows, segment.StartUtc)) ReportSegment(cameraId, mainStream, segment);
            else EnqueueDiscard(cameraId, camera.Name, segment, mainStream, mode, "started outside every configured schedule window");
            return;
        }

        // Before the fail-open checks below: having nothing configured is the point of this mode.
        if (mode == RecordingMode.Manual)
        {
            EnqueueDiscard(cameraId, camera.Name, segment, mainStream, mode, "no manual recording was on");
            return;
        }

        // Motion or Event from here down.
        // M8 pass 6: any signal source counts for Motion — a camera relying only on its own onboard
        // detection (no ServerMotion zone drawn at all), only a vendor integration, or only AI
        // detection must still gate correctly, not just one with a server-side zone (object detection
        // plan decision 9 adds hasIntegration/hasVision here, matching DecideGatedSegment's own
        // broader check below, which already counted both). Event mode is narrower: only a *driving*
        // EventTagRule counts, since Event mode's whole point is "record only for this specific
        // tagged trigger," not "any activity" — an event session with no DrivesRecording=true rule
        // contributes nothing, same as having no session at all. See HasKeepSignal for the
        // matching hadSignalInWindow check per mode.
        if (!HasSignalSource(cameraId, camera, mode))
        {
            var warned = mode == RecordingMode.Event ? _warnedEventModeMissingRule : _warnedMotionModeMissingSession;
            if (warned.TryAdd(cameraId, 0))
            {
                var reason = mode == RecordingMode.Event
                    ? "no enabled event tag rule with \"Drives recording\" checked"
                    : "no enabled ServerMotion zone with a Sub stream, and no ONVIF event subscription, to detect motion from";
                _logger.LogWarning(
                    "Camera {CameraId} ({Name}) is set to {Mode} recording mode but has {Reason} — recording " +
                    "every segment as if it were Continuous until one is available. Not treated as a " +
                    "discard-everything condition.", cameraId, camera.Name, mode, reason);
            }

            ReportSegment(cameraId, mainStream, segment);
            return;
        }

        // Deferred, not decided now — see PendingGatedSegmentDecision's doc comment for why: a
        // motion/event that starts shortly after this segment ends can still retroactively claim it
        // as pre-roll, and that can't be known until PreRoll seconds have actually passed.
        _pendingGatedDecisions.Enqueue(new PendingGatedSegmentDecision(
            cameraId, camera.Name, segment, mainStream, mode, camera.MotionPostRollSeconds,
            segment.EndUtc.AddSeconds(camera.MotionPreRollSeconds)));
    }

    /// <summary>Makes the final call on one deferred Motion- or Event-mode segment, once its PreRoll
    /// horizon has passed (or immediately, at shutdown — see ExecuteAsync's finally block).
    /// Re-resolves the camera's motion/event session fresh rather than trusting anything captured at
    /// enqueue time, since real time has passed and the session could have been removed (zone
    /// deleted, camera reassigned) in the meantime — ShouldDiscardSegment's hasSignalSession=false
    /// fallback handles that safely.
    ///
    /// A discarded segment was never reported, so it never got a Segments row — deleting the file
    /// here is the only cleanup needed; there's nothing for StorageManager or the web tier to know
    /// about. Deliberately best-effort: a delete failure is logged, not retried or escalated — the
    /// file just lingers on disk until a real retention sweep eventually claims it, which is a far
    /// safer failure mode than treating a stray file as something worth crashing recording over.</summary>
    private void DecideGatedSegment(PendingGatedSegmentDecision pending, bool shuttingDown = false)
    {
        // A discard reason means the decision was already made and only a manual recording or evidence
        // lock can rescue it now. Re-running the signal check after the grace period would count events
        // well past this segment's real pre-roll.
        var discard = pending.DiscardReason is not null;
        if (!discard)
        {
            // Anchored to the segment's START, not its end — see HasMotionSince's doc comment for why
            // anchoring to EndUtc silently discarded segments with real motion in them once PostRoll
            // (an operator-configurable, potentially small value) was shorter than "how far before the
            // segment's end the motion happened."
            var hadSignalInWindow = HasKeepSignal(pending.CameraId, pending.Mode,
                pending.Segment.StartUtc.AddSeconds(-pending.PostRollSeconds), out var hasSignalSession);
            discard = ShouldDiscardSegment(hasSignalSession, hadSignalInWindow);
        }

        if (!discard || KeepForEvidenceLock(pending.CameraId, pending.Segment) || KeepForManualRecording(pending.CameraId, pending.Segment))
        {
            ReportSegment(pending.CameraId, pending.MainStream, pending.Segment);
            return;
        }

        var reason = pending.DiscardReason ?? "no activity within the pre/post-roll window";
        if (!shuttingDown && ShouldWaitBeforeDiscard(pending.Segment.EndUtc, DateTime.UtcNow))
        {
            _pendingGatedDecisions.Enqueue(pending with { DecideAtUtc = pending.Segment.EndUtc + ManualStartGrace, DiscardReason = reason });
            return;
        }

        DiscardSegment(pending.Segment, pending.CameraId, pending.CameraName, reason);
    }

    /// <summary>How long after a segment ends it must survive before being discarded. Longer than the
    /// 30s config poll, so a recording started just before the segment ended reaches this node in time
    /// even if the immediate reconcile call didn't get through.</summary>
    internal static readonly TimeSpan ManualStartGrace = TimeSpan.FromSeconds(45);

    /// <summary>Pure so the grace period is unit-testable without a real camera.</summary>
    internal static bool ShouldWaitBeforeDiscard(DateTime segmentEndUtc, DateTime nowUtc) => nowUtc < segmentEndUtc + ManualStartGrace;

    private void EnqueueDiscard(Guid cameraId, string cameraName, RecordingSegment segment, NodeConfigStreamDto? mainStream, RecordingMode mode, string reason) =>
        _pendingGatedDecisions.Enqueue(new PendingGatedSegmentDecision(cameraId, cameraName, segment, mainStream, mode, 0,
            segment.EndUtc + ManualStartGrace, reason));

    /// <summary>Whether a Motion- or Event-mode camera has anything able to produce a signal. Without
    /// one the mode fails open and keeps everything.</summary>
    private bool HasSignalSource(Guid cameraId, NodeConfigCameraDto camera, RecordingMode mode)
    {
        var hasEventSession = _activeEvents.ContainsKey(cameraId);
        return mode == RecordingMode.Event
            ? hasEventSession && camera.EventTagRules.Any(r => r.DrivesRecording)
            : _activeMotion.ContainsKey(cameraId) || hasEventSession || _activeIntegrations.ContainsKey(cameraId) || _activeVision.ContainsKey(cameraId);
    }

    /// <summary>Whether this camera's footage is being kept right now, by the same rules that decide
    /// each segment, so the live indicator can't disagree with what's actually saved.</summary>
    private bool IsKeepingFootageNow(Guid cameraId)
    {
        if (!_latestCameraConfig.TryGetValue(cameraId, out var camera)) return true; // same fail-open as HandleSegmentCompleted
        if (!Enum.TryParse<RecordingMode>(camera.RecordingMode, ignoreCase: true, out var mode)) mode = RecordingMode.Continuous;

        var now = DateTime.UtcNow;
        var gatedBySignal = mode is RecordingMode.Motion or RecordingMode.Event;
        var hasSource = gatedBySignal && HasSignalSource(cameraId, camera, mode);
        var hadSignal = hasSource && HasKeepSignal(cameraId, mode, now.AddSeconds(-camera.MotionPostRollSeconds), out _);
        return IsKeeping(mode, _manualFootage.Covers(cameraId, now, now), IsWithinSchedule(camera.ScheduleWindows, now), hasSource, hadSignal);
    }

    /// <summary>Pure so each mode's rule is unit-testable without a real camera.</summary>
    internal static bool IsKeeping(RecordingMode mode, bool manualOn, bool inSchedule, bool hasSignalSource, bool hadSignal) =>
        manualOn || mode switch
        {
            RecordingMode.Continuous => true,
            RecordingMode.Manual => false,
            RecordingMode.Schedule => inSchedule,
            _ => !hasSignalSource || hadSignal
        };

    /// <summary>Whether a Motion- or Event-mode camera had a keep signal since windowStart. Also says
    /// whether it has a session able to signal at all; see ShouldDiscardSegment.</summary>
    private bool HasKeepSignal(Guid cameraId, RecordingMode mode, DateTime windowStart, out bool hasSignalSession)
    {
        var hasMotionSession = _activeMotion.TryGetValue(cameraId, out var motionRecorder);
        var hasEventSession = _activeEvents.TryGetValue(cameraId, out var eventRecorder);
        var hasIntegration = _activeIntegrations.TryGetValue(cameraId, out var integrationRecorder);

        bool hadSignalInWindow;
        if (mode == RecordingMode.Event)
        {
            // Only the driving-rule signal counts — see HandleSegmentCompleted's own comment on why
            // Event mode is narrower than Motion mode's OR-chain.
            hasSignalSession = hasEventSession;
            hadSignalInWindow = hasEventSession &&
                (eventRecorder!.Session.AnyDrivingRuleHasMotionSince(windowStart) || eventRecorder.Session.AnyDrivingRuleActive);
        }
        else // Motion
        {
            var hasVision = _activeVision.TryGetValue(cameraId, out var visionRecorder);

            // Object detection plan decision 9: exactly one of the three generic "something moved"
            // sources (ServerMotion/CameraEvent/Integration) counts toward hadSignalInWindow — whichever
            // ResolvePrimaryMotionSource resolves as this camera's current primary — rather than every
            // configured source counting (the pre-decision-9 OR-of-all-three behavior), so three
            // low-information "something moved" signals firing on the same real event don't each
            // independently keep/tag it. EventTagRule (AnyDrivingRuleHasMotionSince/AnyDrivingRuleActive,
            // M8 pass 8) and AI detection (AnyDetectionSince/AnyDetectionActive on the vision recorder)
            // are deliberately OUTSIDE that restriction and stay always-on OR terms regardless of the
            // chosen primary — a specific named tag, or an AI-confirmed moving object, can each still
            // keep a segment the primary source alone wouldn't have. Being OR terms throughout, none of
            // this can ever *discard* footage that would otherwise have been kept — only the three
            // generic sources' own relative weight changed.
            var explicitChoice = _latestCameraConfig.TryGetValue(cameraId, out var freshCamera) ? freshCamera.MotionDetectionSource : null;
            var primarySource = ResolvePrimaryMotionSource(explicitChoice, hasIntegration, hasEventSession);

            hasSignalSession = hasMotionSession || hasEventSession || hasIntegration || hasVision;
            hadSignalInWindow =
                (primarySource == MotionDetectionSource.ServerMotion && hasMotionSession && motionRecorder!.Session.HasMotionSince(windowStart)) ||
                // CameraEvent's own plain-motion/onboard-classifier signal — see
                // CameraEventSession.IsMotionActive's doc comment for why HasMotionSince alone isn't
                // enough: many ONVIF implementations send exactly one notification per edge (rising,
                // then nothing again until falling), so LastMotionAtUtc goes stale relative to
                // windowStart for a segment decided well into a long, sparsely-reported event even
                // though motion never actually stopped. IsMotionActive has no timeout of its own — it's
                // only false once an actual falling-edge notification closes the span.
                (primarySource == MotionDetectionSource.CameraEvent && hasEventSession && (
                    eventRecorder!.Session.HasMotionSince(windowStart) || eventRecorder.Session.IsMotionActive ||
                    eventRecorder.Session.AnyDetectionSince(windowStart) || eventRecorder.Session.AnyDetectionActive)) ||
                (primarySource == MotionDetectionSource.Integration && hasIntegration && (
                    integrationRecorder!.Session.AnyDetectionSince(windowStart) || integrationRecorder.Session.AnyDetectionActive)) ||
                // EventTagRule — always on, independent of the chosen primary.
                (hasEventSession && (eventRecorder!.Session.AnyDrivingRuleHasMotionSince(windowStart) || eventRecorder.Session.AnyDrivingRuleActive)) ||
                // AI detection — always on, independent of the chosen primary. AnyDetectionSince/
                // AnyDetectionActive reflect every reported track (Moving is the only kind reported by
                // default; an Idle-only report can only appear here when ReportIdleDetections is
                // enabled for testing, a narrow, admin-opted-in edge case not worth a dedicated
                // MovementState wire field just to exclude it from this OR term).
                (hasVision && (visionRecorder!.AnyDetectionSince(windowStart) || visionRecorder.AnyDetectionActive));
        }

        return hadSignalInWindow;
    }

    /// <summary>Shared discard side effect for every gated mode, called from DecideGatedSegment once
    /// the segment's grace period has passed — deletes the
    /// already-recorded file, logs at Debug (routine, not a problem), and best-effort-only on a
    /// delete failure (see DecideGatedSegment's own doc comment for why that's the safe choice).</summary>
    // Evidence locks from the latest config: a gated-mode discard never removes footage under a lock
    // (a user can lock the last few minutes while they are still being recorded).
    private ProtectedFootage _protectedFootage = ProtectedFootage.None;

    // Manual recordings from the latest config. Same lookup as evidence locks, different meaning: these
    // only stop a recording-mode discard, while locks also protect footage from retention.
    private ProtectedFootage _manualFootage = ProtectedFootage.None;

    /// <summary>Called before every Reconcile, including a cold start from cached config during a server
    /// outage, so a restart can't discard footage under a running recording or a lock.</summary>
    private void ApplyFootageRanges(NodeConfigResponse config)
    {
        _protectedFootage = new ProtectedFootage(config.ProtectedRanges);
        _manualFootage = new ProtectedFootage(config.ManualRecordingRanges);
    }

    private bool KeepForManualRecording(Guid cameraId, RecordingSegment segment) =>
        _manualFootage.Covers(cameraId, segment.StartUtc, segment.EndUtc);

    private bool KeepForEvidenceLock(Guid cameraId, RecordingSegment segment)
    {
        if (!_protectedFootage.Covers(cameraId, segment.StartUtc, segment.EndUtc)) return false;
        _logger.LogInformation("Kept segment {FilePath} for camera {CameraId} instead of discarding it — it holds footage under an evidence lock.",
            segment.FilePath, cameraId);
        return true;
    }

    private void DiscardSegment(RecordingSegment segment, Guid cameraId, string cameraName, string reason)
    {
        try
        {
            File.Delete(segment.FilePath);
            _logger.LogDebug("Discarded segment {FilePath} for camera {CameraId} ({Name}) — {Reason}.",
                segment.FilePath, cameraId, cameraName, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete discarded segment {FilePath} for camera {CameraId} — it will linger until a retention sweep claims it.",
                segment.FilePath, cameraId);
        }
    }

    // mainStream is nullable: it's looked up fresh at report time (see HandleSegmentCompleted), not
    // captured once — a camera's Main stream can theoretically be removed/disabled in the time
    // between when its recording session started and when a given segment is decided. Falls back
    // to unknown codec/resolution/audio rather than dropping the segment report entirely; the file
    // and its timing are still real regardless of whether this metadata is available.
    private void ReportSegment(Guid cameraId, NodeConfigStreamDto? mainStream, RecordingSegment segment) =>
        _pendingSegments.Enqueue(new SegmentReportItem(
            cameraId, "Main", segment.StartUtc, segment.EndUtc, segment.FilePath, segment.SizeBytes,
            mainStream?.Codec, mainStream?.Width, mainStream?.Height, mainStream?.HasAudio ?? false));

    /// <summary>Codec and resolution as probed — only CameraService's probe writes these, so they
    /// change only when the camera's own configuration changed (e.g. through Device settings).</summary>
    private static string? StreamFormatSignature(NodeConfigStreamDto? stream) =>
        stream is null ? null : $"{stream.Codec}:{stream.Width}x{stream.Height}";

    private static string InjectCredentials(string rtspUri, string? username, string? password)
    {
        if (string.IsNullOrEmpty(username)) return rtspUri;

        var uri = new Uri(rtspUri);
        var userInfo = string.IsNullOrEmpty(password)
            ? Uri.EscapeDataString(username)
            : $"{Uri.EscapeDataString(username)}:{Uri.EscapeDataString(password)}";

        // Built manually rather than via UriBuilder.UserName/Password, which apply their own
        // escaping on top of values already escaped above (double-encoding).
        return $"{uri.Scheme}://{userInfo}@{uri.Authority}{uri.PathAndQuery}";
    }
}
