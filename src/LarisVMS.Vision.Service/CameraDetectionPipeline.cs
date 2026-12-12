using System.Collections.Concurrent;
using System.Net.Http.Json;
using SkiaSharp;
using LarisVMS.Core;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Enums;
using LarisVMS.Media;
using LarisVMS.Vision.Capture;
using LarisVMS.Vision.Detection;
using LarisVMS.Vision.Inference;
using LarisVMS.Vision.Models;
using LarisVMS.Vision.Tracking;
using Microsoft.Extensions.Logging;

namespace LarisVMS.Vision.Service;

/// <summary>
/// Owns one camera's whole detection pipeline: capture (VisionSession, decision 1) → inference
/// (IDetectionEngine — DFineEngine today, see DetectionEngineFactory) → tracking (ByteTracker) →
/// movement classification + best-frame tracking (MovementClassifier, decisions 7/10) → per-label
/// debouncing (MotionHysteresis, the same class DahuaCgiEventSession already uses, decision 7's own
/// "same shape" call-out) → reporting back to Node (decision 3).
///
/// One IDetectionEngine per camera, not shared across cameras watched by the same process — same
/// "not thread-safe, one instance per camera pipeline" ownership model the deleted YoloEngine
/// already established (DFineEngine's own InferenceSession isn't safe for concurrent Run calls
/// either), even though every camera loads the same underlying .onnx file independently.
///
/// Per-label rather than per-track hysteresis/reporting: multiple simultaneous instances of the
/// same class (two cars in frame at once) collapse into one reported span for that label, the same
/// accepted simplification DahuaCgiEventSession's own Dictionary&lt;DetectionKind, MotionHysteresis&gt;
/// already makes. Best-frame tracking follows the same per-label grain — MovementClassifier itself
/// tracks best-frame per *track*, so this class additionally tracks the best-scoring frame across
/// every track sharing a label, using the identical scoring formula (MovementClassifier.Score), so
/// a label's reported span always cites whichever specific sighting was clearest across every
/// instance of it, not just whichever track happened to be observed last.
///
/// Detection/hardware-acceleration overhaul, pass 4 (<see cref="AspectMode.Slice"/>): the capture
/// side is mandatorily nv12 (<c>gpuPreprocessing</c> forced true below for any non-external Slice
/// camera) — ffmpeg always hands the engine one whole nv12 frame, never pre-cut. What each engine
/// does with that frame differs: the built-in <see cref="DFineEngine"/>/<see cref="YoloXEngine"/>
/// cut and batch all N slices *inside* the ONNX graph on the accelerator (a Slice+Concat pair merged
/// in via <see cref="OnnxPreprocessHead.MergeSliced"/>) with deliberately no CPU fallback, since that
/// rewrite is only verified safe for those two specific exports. A descriptor-driven
/// <see cref="GenericOnnxEngine"/> (Custom family — an arbitrary user-supplied model whose graph's
/// own batch-dynamism can't be assumed) instead crops each tile out of the same nv12 frame on the
/// CPU and runs N separate forward passes — see <see cref="ISlicedDetectionEngine"/>'s own doc
/// comment.
/// </summary>
public sealed class CameraDetectionPipeline : IAsyncDisposable
{
    // Same cadence NodeWorker.EnqueueMotionCheckpoints already uses for the equivalent purpose.
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CheckpointRecency = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReportFlushInterval = TimeSpan.FromSeconds(2);

    private readonly VisionStartCameraRequest _request;
    // Non-Slice modes: the camera's own real InferenceProfile (SourceWidth/Height == this camera's
    // real dims, NetworkWidth/Height == the square decode target). Slice mode: the shared per-slice
    // *identity* profile every slice's raw model output decodes through (Stretch, network-size
    // square) — never this camera's own real dims, which is exactly why _sourceWidth/_sourceHeight
    // below exist as their own fields instead of every caller reading _profile.SourceWidth/Height.
    private readonly InferenceProfile _profile;
    // Detection/hardware-acceleration overhaul, pass 4: non-null only for AspectMode.Slice — see
    // this class's own doc comment. Owns the whole per-camera capture/slice geometry that a Slice
    // camera has no single InferenceProfile for.
    private readonly SliceLayout? _sliceLayout;
    // This camera's own real aspect-ratio pixel dimensions — the coordinate space every reported
    // box, live-overlay box and snapshot crop is normalized against, regardless of AspectMode. Equal
    // to _profile.SourceWidth/SourceHeight for Letterbox/Stretch (kept as separate fields anyway so
    // Slice mode — whose _profile carries a completely different, non-camera-specific meaning — needs
    // no special-casing at any of this class's many read sites).
    private readonly int _sourceWidth;
    private readonly int _sourceHeight;
    private readonly VisionSession _session;
    private readonly LatestFrameSlot _slot;

    // Built by InferenceLoopAsync rather than in the constructor, so /start never blocks on it: with
    // TensorRT the first build for a given model compiles an engine, which takes minutes and
    // saturates every core. Doing that inside the request handler held a Kestrel thread for the whole
    // build, once per camera concurrently, which starved the node's own recording ffmpeg drain loops
    // badly enough that the tee muxer blocked and recording *and* live view stopped together (see
    // EngineBuildGate for the other half of that fix). Null until the build completes.
    private volatile IDetectionEngine? _engine;

    // A rebuilt engine waiting for the inference loop to take it.
    private IDetectionEngine? _replacementEngine;
    private bool _disposed;
    // Not readonly: a D-FINE FP16-overflow rebuild (see TriggerDFineFp32RebuildIfNeeded) replaces this
    // with an FP32 copy once, so the cache key / precision fields it carries reflect whichever engine
    // _engine currently points at. Only ever written from the inference loop's own async flow (the
    // constructor, then at most once more from the rebuild task it kicks off), never concurrently.
    private EngineOptions _engineOptions;
    // Interlocked-guarded one-way latch: at most one FP32 rebuild per pipeline lifetime, even if
    // WarnIfNonFinite's overflow latch is (harmlessly) observed more than once before the rebuild
    // finishes swapping _engine out.
    private int _dfineFp32RebuildStarted;
    private readonly DetectionModelFamily _modelFamily;
    private readonly DFineWeights _dfineWeights;
    private readonly YoloXSize _yoloXSize;
    private readonly DiscoveredModel? _customModel;
    // Non-null when detection runs on an AI accelerator module — see the constructor parameter.
    private readonly LarisVMS.Vision.Inference.Accelerators.AcceleratorModel? _acceleratorModel;
    // Non-null only for Detection.Backend = "ExternalHttp" — bypasses the whole local-model path in
    // DetectionEngineFactory.Create and builds an HttpDetectionEngine instead.
    private readonly ExternalDetectionConfig? _externalConfig;
    private readonly ILoggerFactory _loggerFactory;

    private readonly ByteTracker _tracker;
    // Reported in the cadence line so the score a real object actually reaches can be read directly
    // against the bar it has to clear, instead of inferred.
    private readonly float _trackerNewTrackThreshold;
    private readonly MovementClassifier _movement;
    // Detection.MovingObjects: the kinds of object that can count as moving. Anything else (a potted
    // plant whose box keeps changing shape, say) is only ever idle.
    private readonly HashSet<string> _movingObjects;
    // Detection.IgnoredObjects: kinds of object switched off on this camera, dropped straight out of
    // inference (a deck the model keeps calling an airplane, say).
    private readonly HashSet<string> _ignoredObjects;
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _runTask;

    // 0 until the first (and only) InputResolutionDetected has been acted on — the event fires again
    // on every reconnect, and an aspect mismatch only needs warning about once per pipeline lifetime.
    private int _streamInfoReported;

    // Frame-cadence accounting (see LogCadenceIfDue). What the inference loop actually achieves per
    // second is the number that decides whether a moving object can be tracked at all — ByteTrack
    // associates by IoU between consecutive processed frames, so a car in transit needs them close
    // enough together to still overlap itself, where a static object does not. Nothing surfaced this
    // before: LatestFrameSlot has always counted published/consumed frames and no one read them, and
    // LastInferenceMilliseconds was only ever logged on the first inference.
    private static readonly TimeSpan CadenceLogInterval = TimeSpan.FromSeconds(30);
    private DateTime _lastCadenceLogUtc = DateTime.UtcNow;
    private long _lastCadencePublished;
    private long _lastCadenceConsumed;

    // Process-wide GC counters, sampled per pipeline over its own window. Every pipeline sees the
    // same numbers — that is the point: a blocking Gen2 collection stalls all six camera loops at
    // once, which is exactly the lockstep 5-8x swing in inference time observed on the recorder
    // (~15 ms across every camera in one 30s window, ~40-75 ms across every camera in the next).
    // GPU contention from the recorder's own NVENC sessions would look identical from inside this
    // process, so these two counters are what tell the two apart rather than guessing.
    private int _lastCadenceGen2;
    private long _lastCadenceAllocatedBytes;
    // Gen2 count alone can't say whether those collections hurt: a recorder logging ~130 a window
    // with almost nothing allocated pointed at memory load (the machine's, not this heap's) rather
    // than allocation. Total pause time is the cost, memory load against the GC's high threshold is
    // the likely trigger.
    private TimeSpan _lastCadenceGcPause;

    // What the model found versus what survived tracking, over the cadence window. This is the pair
    // of numbers that localises "an object is visible on screen but never produces a box or a span":
    // a healthy raw count with a tracked count of zero means the detections are real and the tracker
    // is refusing to promote them into tracks (its new-track threshold is the only thing that can do
    // that), whereas a raw count of zero means the model genuinely is not seeing the object and the
    // tracker is blameless. Peaks rather than averages, because an empty frame is the common case and
    // would drown the one frame that matters in an average.
    private int _cadencePeakDetections;
    private int _cadencePeakTracked;
    private double _cadenceBestDetectionScore;

    // Slice-mode accounting, same window and the same reasoning one level further in: once slicing is
    // on, "the model found nothing" has two very different causes that the counters above cannot
    // separate. Raw detections per slice say whether each slice is contributing at all (a slice stuck
    // at zero is a geometry or preprocessing fault, not a model one); the two absorption counts say
    // whether SliceMerge is reuniting anything, and specifically whether its *seam* rule — the whole
    // reason that class exists — has ever fired. "Detected inside one slice but never across the
    // seam" is exactly the report these exist to make diagnosable instead of arguable.
    // Totals over the window, not peaks: what matters here is whether a thing ever happens at all.
    private int[]? _cadenceSliceDetections;
    private int _cadenceIouAbsorbed;
    private int _cadenceSeamAbsorbed;
    private int _cadenceOneSidedSeamAbsorbed;
    private int _cadenceSpanningMerges;

    // Inference failures are counted rather than logged per frame. A persistent fault (a wrong
    // TensorRT engine, say) fails every frame, and at the capture rate that is ten identical stack
    // traces per second per camera — which is how the 0.186.0 engine cache collision buried every
    // other line in the vision log. The first one still logs in full; the rest become a count here.
    private int _cadenceInferenceFailures;
    private bool _loggedInferenceFailure;

    // When inference last succeeded, and how many frames capture had published by then — read by
    // InferenceWatchdog on another thread via GetInferenceHealth, hence Interlocked. Seeded when the
    // engine is assigned so a freshly built engine starts out Healthy. Confirmed need: a GPU driver
    // reset (TDR) on nvr1 2026-09-24 05:52 left every camera's TensorRT session failing every frame
    // for ~12 hours with the process still alive, until a manual node restart.
    private long _lastInferenceOkTicksUtc;
    private long _publishedAtLastInferenceOk;

    // Per-label state — see this class's own doc comment for why the grain is the label, not the
    // track. Only ever touched from the single inference loop below, so plain (not concurrent)
    // collections are safe.
    private readonly Dictionary<string, MotionHysteresis> _hysteresisByLabel = new(StringComparer.OrdinalIgnoreCase);

    // Detection.SnapshotMotionAccuracy: the last instant any instance of this label was classified
    // Moving. When a label's span has been open with no Moving instance for _departureGrace — the
    // moving object drove off / left frame, as opposed to settling into Idle where it might resume —
    // the span is finalized early rather than held open the full IdleTimeoutSeconds, so a later,
    // unrelated object of the same type on the same camera starts its own span and its own snapshot
    // instead of being merged into this one. Distinct from MotionHysteresis's own endAfter, which
    // still governs the Idle-object and ReportIdleDetections cases.
    private readonly Dictionary<string, DateTime> _lastMovingAtByLabel = new(StringComparer.OrdinalIgnoreCase);
    // Detection.DepartureGraceSeconds (global, 1-10) — was a hard-coded 5s. Set from the request.
    private readonly TimeSpan _departureGrace;

    // Peak number of distinct tracks of one label classified Moving in a single frame over the life
    // of that label's currently-open span — surfaced as the "x2" / "x3" count on the snapshot badge.
    // Reset alongside _bestFrames.Reset(label) when the span genuinely closes.
    private readonly Dictionary<string, int> _peakMovingCountByLabel = new(StringComparer.OrdinalIgnoreCase);

    // Pulled out as its own pure/testable class — see LabelBestFrameTracker's own doc comment for
    // why "best frame" needs two tiers per label rather than one.
    private readonly LabelBestFrameTracker _bestFrames = new();

    // A1 of the snapshot-alignment work: a pass G eager crop's own box (Sub-stream-pixel-normalized,
    // from a frame we decoded at an exact known instant and shipped a matching eager crop for) is
    // authoritative for the span's snapshot — it beats the continuous pass's own best-frame
    // candidate, which is otherwise pinned only to a whole-second seek into the recorded segment.
    // EnqueueReport prefers this over _bestFrames.GetBest(label); cleared alongside
    // _bestFrames.Reset(label) on a real close.
    private readonly Dictionary<string, BestFrame> _authoritativeBestByLabel = new(StringComparer.OrdinalIgnoreCase);

    // Object detection plan pass 2a: turns D-FINE's flickering per-frame label into one stable label
    // per track before it reaches hysteresis/best-frame/reporting — see TrackLabelArbiter's own doc
    // comment for why a single physical object shouldn't fragment into several spans/snapshots just
    // because the classifier's per-frame guess changes.
    private readonly TrackLabelArbiter _labelArbiter = new();

    // Read by the control API's GET /cameras/{id}/detections handler on a request thread, written
    // by the inference loop — a plain volatile reference swap (never mutated in place) is enough:
    // a reader either sees the previous frame's snapshot or the new one, never a half-built list.
    private volatile IReadOnlyList<VisionLiveDetectionBox> _liveSnapshot = [];

    // The capture instant of the frame _liveSnapshot's boxes came from (pass D: the live-overlay
    // relay stamps its payload with this so the browser can delay the boxes to match the video,
    // which runs ~1 GOP + buffer behind). A long, not a DateTime, only because DateTime can't be
    // volatile — written/read atomically as ticks.
    private long _liveSnapshotTicksUtc;

    // Enqueued by the inference loop the instant a span closes, drained by its own loop below —
    // decoupled from the inference loop the same way NodeWorker's own SegmentReportLoopAsync is
    // decoupled from RecordingSession's frame-reading, so a slow/unreachable Node callback can
    // never back-pressure detection itself.
    private readonly ConcurrentQueue<VisionDetectionReportItem> _pendingReports = new();

    // Pass G: a snapshot is cropped from the exact frame the model ran on (this camera's continuous
    // Sub-stream buffer) the first frame a *new* track starts Moving — covering every object moving
    // in that same frame. Once per track at minimum (see _stagedSnapshotScore for the progressive
    // upgrade on top), plus a per-camera minimum gap so a burst of arrivals produces one crop, not
    // one per track. _frameIsNv12 picks the crop helper (BGRA is the default; nv12 only when
    // GpuPreprocessing is on — never for YOLOX).
    private readonly HashSet<int> _snapshottedTrackIds = new();

    // Live overlay only: the last instant each track was classified Moving. A track keeps being
    // reported Moving to the viewer until it has been still for the whole IdleTimeoutSeconds, so an
    // object that moves, pauses, moves (a car at a junction, a person stopping to look around) keeps
    // its box and badge instead of blinking them off at every pause. Spans don't use this; they
    // already ride out pauses through MotionHysteresis's own endAfter of the same timeout.
    private readonly Dictionary<int, DateTime> _lastMovingAtByTrack = new();
    private readonly bool _frameIsNv12;
    private DateTime _lastSubSnapshotUtc = DateTime.MinValue;
    private static readonly TimeSpan SubSnapshotMinGap = TimeSpan.FromSeconds(1);

    // Progressive best snapshot, per camera (not per label): the CompositeFrameScore of whichever
    // frame is currently staged as the eager crop for this camera's in-progress detections — the
    // count of moving objects it captured plus their cumulative confidence*area. A later frame only
    // replaces the staged crop (and only triggers a fresh crop+upload at all) when it captures more
    // moving objects, or the same number more clearly (SnapshotImprovementMargin) — so the snapshot
    // keeps upgrading toward the frame that best shows *every* moving object at once, instead of
    // drifting to whichever frame the one dominant object peaked in. Reset in EnqueueReport on the
    // span close that empties _authoritativeBestByLabel (every co-detected label finished), so a
    // later, separate burst of activity starts its own fresh contest — but kept across a brief
    // mid-span track loss so a good staged crop isn't discarded.
    private CompositeFrameScore _stagedSnapshotScore;

    // Relative, not absolute: MovementClassifier.Score has no fixed scale (it's confidence * area,
    // both already 0-1), and a bare "any improvement, however tiny" comparison would re-crop and
    // re-upload almost every frame while an object cruises steadily through the scene, since the
    // score jitters slightly frame to frame even when nothing meaningful changed.
    private const double SnapshotImprovementMargin = 0.15;

    // libwebp quality (0-100). WebP at 80 is visually on par with the JPEG q88 this replaced, at a
    // fraction of the bytes — the eager crop always goes out as WebP (SkiaSharp needs no probe).
    private const int EagerCropWebpQuality = 80;

    // Object intelligence: each contributing track's own best frame, colors and speed, reported
    // with its label's span; this camera's speed traps; and a once-a-second check for a monochrome
    // (IR night mode) frame, during which colors aren't classified — gray pixels there say nothing
    // about an object's real color.
    private readonly TrackObjectBook _objects = new();
    private readonly SpeedTrapMeter _speedMeter;

    // Faces (VisionStartCameraRequest.FaceDetection): null when off. Each moving person is looked at
    // for a face about three times a second (FaceLookGap); the worker sets _faceIdentityChanged when a
    // track is first recognized or confirmed unknown, and the person span is then reported at once so
    // a face alert doesn't wait for the 15-second checkpoint.
    private readonly FaceEngineHost? _faceHost;
    private readonly FaceWorker? _faces;
    // Face frames (BGRA, full resolution): split off _session's decode, or from the face worker's own
    // stream when that can't run. Null with faces off.
    private readonly LatestFrameSlot? _faceSlot;
    private int _faceIdentityChanged;
    private static readonly TimeSpan FaceLookGap = TimeSpan.FromMilliseconds(330);
    // Face-first person snapshots: the face worker crops a snapshot from the full-resolution frame a
    // clear face was seen in and queues it here (worker thread); the inference loop drains it, so the
    // best-frame state below keeps its single-thread ownership. Once the open person span has a face
    // snapshot (_personFaceSnapshot set), it is face-locked: PromoteAuthoritativeBest no longer moves
    // the person label to a faceless composite frame, and only a better face (FaceSnapshotScore)
    // replaces it. Cleared when the person span closes.
    private readonly ConcurrentQueue<FaceWorker.FaceSnapshot> _faceSnapshots = new();
    private FaceSnapshotScore? _personFaceSnapshot;
    // The union of the previous frame's moving boxes (normalized), what a face snapshot frames.
    private NormalizedBox? _lastMovingArea;
    private const string PersonLabel = "person";
    // A speed reading counts only for a track the movement rule called moving within this long. (A
    // reading used to make a track moving on its own; the movement rule now catches a vehicle coming
    // straight at the camera by its growing box, and a reading alone can come from a jumping box.)
    private static readonly TimeSpan SpeedNeedsMovementWithin = TimeSpan.FromSeconds(3);
    // A hidden track rejoins only if it was moving this recently (it has been out of sight meanwhile).
    private static readonly TimeSpan RejoinNeedsMovementWithin = TimeSpan.FromSeconds(10);
    private bool _frameMonochrome;
    private DateTime _monochromeCheckedUtc = DateTime.MinValue;
    private static readonly TimeSpan MonochromeCheckInterval = TimeSpan.FromSeconds(1);

    public CameraDetectionPipeline(VisionStartCameraRequest request, VisionServiceOptions serviceOptions,
        string resolvedFfmpegPath, string resolvedModelPath, DetectionModelFamily modelFamily, DFineWeights dfineWeights,
        YoloXSize yoloXSize, AspectMode aspectMode, string dfineTensorRtMode, HttpClient http, ILoggerFactory loggerFactory,
        // Only non-null for Detection.Backend = "ExternalHttp" — see
        // CameraPipelineManager.ExternalInferenceHttpClientName's own doc comment for why detect
        // traffic uses its own HttpClient rather than sharing `http` (the Node-callback one) the way
        // it used to. Read once below, at _externalConfig's construction; not worth keeping as a
        // field since nothing else in this class needs it.
        HttpClient? externalHttp = null,
        // Only non-null when modelFamily is DetectionModelFamily.Custom — the model
        // request.LocalModelName resolved to, via CameraPipelineManager.ResolveCustomModel
        // (ModelDiscovery.Scan). Threaded straight through to DetectionEngineFactory.Create in
        // InferenceLoopAsync.
        DiscoveredModel? customModel = null,
        // Process-wide face models and gallery; only used when the request turns faces on.
        FaceEngineHost? faceHost = null,
        // Non-null when object detection runs on an AI accelerator module (Vision__DetectorDevice:
        // Coral, Hailo, RKNN) — the model CameraPipelineManager resolved for it. Its fixed input size
        // replaces the family's network size; slicing, GPU preprocessing and TensorRT don't apply.
        LarisVMS.Vision.Inference.Accelerators.AcceleratorModel? acceleratorModel = null)
    {
        _request = request;
        _faceHost = faceHost;
        _speedMeter = new SpeedTrapMeter(request.SpeedTraps ?? []);
        _http = http;

        // Detection.MovementMode (per camera): Standard decides from the shape of each track's recent
        // path, scaled to its box size (see MovementMode.Standard); Legacy keeps the pre-0.218 rule,
        // where Detection.RejectMotionJitter picks between its two variants. MotionJitterPixels is
        // the smallest travel that ever counts, in both.
        _movement = new MovementClassifier(new MovementClassifierOptions
        {
            Mode = request.MovementMode == "Legacy" ? MovementMode.Legacy : MovementMode.Standard,
            Sensitivity = request.MovementSensitivity switch
            {
                "Low" => MovementSensitivity.Low,
                "High" => MovementSensitivity.High,
                _ => MovementSensitivity.Normal,
            },
            JitterRejectionEnabled = request.RejectMotionJitter,
            MinNetDisplacementPixels = request.MotionJitterPixels,
        });
        _movingObjects = CocoCategoryMap.ParseMovingObjects(request.MovingObjects);
        _ignoredObjects = CocoCategoryMap.ParseIgnoredObjects(request.IgnoredObjects);
        _departureGrace = TimeSpan.FromSeconds(Math.Clamp(request.DepartureGraceSeconds, 1, 10));
        // The camera's own name rather than its GUID — see VisionStartCameraRequest.DisplayName. The
        // full id still reaches the log on the pipeline-start line below and on every failure, so a
        // line here can always be tied back to a camera row; it just isn't repeated 36 characters at
        // a time on every routine line.
        _logger = loggerFactory.CreateLogger($"Vision[{request.DisplayName}]");
        _logger.LogInformation("Detection pipeline starting for camera {Camera} (id {CameraId}).",
            request.DisplayName, request.CameraId);

        // Detection/hardware-acceleration overhaul, pass 1: request.Width/Height are now this
        // camera's own source aspect ratio, not a decode target — InferenceProfile derives the
        // actual network decode size (and, for Letterbox, the pre-pad scale+pad geometry) from them.
        // Built once here and shared by both VisionSession (ffmpeg's own filter target) and the
        // detection engine (box decode) so the two can never disagree about the transform.
        // Detection.Backend = "ExternalHttp": no local model runs at all — every frame is JPEG-
        // encoded and POSTed to the operator-run service (HttpDetectionEngine), which also does the
        // slice tiling + cross-seam merge when Slice mode is on. No accelerator, no nv12, no
        // TensorRT — always a plain BGRA capture buffer, sized to the external model's own input
        // size (request.ExternalInferenceInputSize, already validated to a positive multiple of 32).
        var external = string.Equals(request.DetectionBackend, "ExternalHttp", StringComparison.OrdinalIgnoreCase);
        // Only meaningful when external — parsed here (not stored raw) for the same reason
        // DetectionBackend itself is parsed at this one call site rather than compared as a string
        // everywhere it matters. See ExternalInferenceTransport's own doc comment for what each value
        // does; "Auto" and anything unrecognized both resolve to Jpeg (today's only behaviour).
        var externalTransport = external
            ? ExternalInferenceTransportExtensions.Parse(request.ExternalInferenceTransport)
            : ExternalInferenceTransport.Jpeg;

        // YOLOX sizes decode at their own fixed input size (416 for nano/tiny, 640 otherwise) — must
        // match the pinned ONNX export; D-FINE keeps InferenceProfile's 640 default. The external
        // backend uses whatever square its chosen model reports.
        var networkSize = external
            ? request.ExternalInferenceInputSize
            : modelFamily == DetectionModelFamily.YoloX
                ? DetectionModelCatalog.GetYoloXNetworkSize(yoloXSize)
                : InferenceProfile.DefaultNetworkSize;

        // An AI accelerator module's model was compiled for one input size; it runs whole frames
        // (no slicing: these devices take one fixed-size image per call, and one Coral shared by
        // several cameras has no time to spare for several tiles per frame).
        var accelerator = external ? null : acceleratorModel;
        _acceleratorModel = accelerator;
        if (accelerator is not null)
        {
            networkSize = accelerator.InputSize;
            if (aspectMode == AspectMode.Slice)
            {
                _logger.LogInformation("Camera {Camera}: Slice mode doesn't apply on the {Device} — detecting on the whole frame, letterboxed.",
                    request.DisplayName, LarisVMS.Vision.Inference.DetectorDevices.DisplayName(accelerator.Device));
                aspectMode = AspectMode.Letterbox;
            }
        }

        _sourceWidth = request.Width;
        _sourceHeight = request.Height;

        int captureWidth, captureHeight;
        bool gpuPreprocessing;
        LetterboxGeometry? letterboxGeometry;

        if (aspectMode == AspectMode.Slice)
        {
            // See this class's own doc comment for why Slice mode has no single square
            // InferenceProfile and (for the built-in engine) always forces GPU preprocessing
            // regardless of the Detection.GpuPreprocessing setting — there is no CPU fallback for
            // cutting slices on the accelerator. The external backend is the exception: it doesn't
            // cut slices here at all (it sends the whole capture buffer + a tile plan and the
            // service tiles + merges), so it takes a plain BGRA capture buffer like every other
            // external request UNLESS ExternalInferenceTransport.PixelsYuv420 is configured, in which
            // case it takes nv12 instead — SideGlance's own raw-pixel /v1/detect branch accepts a
            // slice= tile plan on the raw-pixel form exactly the same as the JPEG one, so nothing
            // about the tiling/merge story changes, only the wire bytes. _profile is still the
            // degenerate per-slice identity profile (unused by HttpDetectionEngine, which maps
            // through _sliceLayout directly).
            _sliceLayout = SliceLayout.Create(request.Width, request.Height, networkSize);
            _profile = InferenceProfile.Create(networkSize, networkSize, AspectMode.Stretch, networkSize);
            captureWidth = _sliceLayout.CaptureWidth;
            captureHeight = _sliceLayout.CaptureHeight;
            gpuPreprocessing = external ? externalTransport == ExternalInferenceTransport.PixelsYuv420 : true;
            letterboxGeometry = null; // a plain scale to CaptureWidth x CaptureHeight, no pad at all

            // Nothing logged the resolved geometry before, which made every question about slicing
            // ("is anything actually landing in slice 1?", "how wide can an object be before it's
            // clipped in both?") unanswerable from a deployment log. Information rather than Debug
            // for the same reason the cadence line is: the node's own log level is Information.
            _logger.LogInformation(
                "Slice layout for camera {Camera}: source {SourceW}x{SourceH} -> capture {CapW}x{CapH}, " +
                "{Count} slice(s) of {Net} px squares at origin(s) {Origins} along the {Axis} axis, " +
                "overlap {Overlap} px ({OverlapPct:P0} of a slice). An object wider than the overlap is " +
                "clipped in every slice containing it and depends on the seam merge to be reported whole.",
                request.DisplayName, request.Width, request.Height,
                _sliceLayout.CaptureWidth, _sliceLayout.CaptureHeight,
                _sliceLayout.Slices.Count, networkSize,
                string.Join(", ", _sliceLayout.Origins), _sliceLayout.IsLandscape ? "X" : "Y",
                _sliceLayout.MinOverlap, _sliceLayout.MinOverlap / (double)networkSize);
        }
        else
        {
            _profile = InferenceProfile.Create(request.Width, request.Height, aspectMode, networkSize, fixedModelInput: accelerator is not null);
            captureWidth = _profile.NetworkWidth;
            captureHeight = _profile.NetworkHeight;

            // Pass 4a: with GPU preprocessing, ffmpeg emits packed nv12 (W*H*3/2 bytes) and the
            // engine's merged head does the colour convert + normalize on the accelerator;
            // otherwise BGRA (W*H*4) and the engine packs it on the CPU. Forced off for YOLOX —
            // OnnxPreprocessHead's non-sliced head is D-FINE-shaped (/255 RGB); a plain (non-Slice)
            // YOLOX variant was never needed once slicing shipped its own. The external backend
            // reuses the same nv12-vs-BGRA fork for an entirely different reason — there is no ONNX
            // preprocessing head involved at all, "nv12" here means only "send SideGlance
            // pixels_yuv420sp instead of a JPEG" (ExternalInferenceTransport.PixelsYuv420).
            gpuPreprocessing = external
                ? externalTransport == ExternalInferenceTransport.PixelsYuv420
                : request.GpuPreprocessing && modelFamily == DetectionModelFamily.DFine && accelerator is null;
            letterboxGeometry = aspectMode == AspectMode.Letterbox
                ? new LetterboxGeometry(_profile.ScaledWidth, _profile.ScaledHeight, _profile.PadLeft, _profile.PadTop)
                : null;
        }

        _frameIsNv12 = gpuPreprocessing;
        var frameBytes = gpuPreprocessing
            ? captureWidth * captureHeight * 3 / 2
            : captureWidth * captureHeight * 4;

        _slot = new LatestFrameSlot(frameBytes);

        // Faces read the same stream at full resolution. Rather than a second ffmpeg decoding it all
        // again, this one splits face frames off its decode into _faceSlot (FaceWorker reads them);
        // if that output can't run here, the face worker opens its own stream (OnSideOutputUnavailable).
        SideOutputOptions? faceOutput = null;
        if (request.FaceDetection && faceHost is not null)
        {
            var (faceWidth, faceHeight) = FaceWorker.CaptureSizeFor(request);
            _faceSlot = new LatestFrameSlot(faceWidth * faceHeight * 4);
            faceOutput = new SideOutputOptions(faceWidth, faceHeight, FaceWorker.CaptureFpsFor(request), _faceSlot);
        }

        _session = new VisionSession(
            new VisionSessionOptions(resolvedFfmpegPath, request.RtspUri, captureWidth, captureHeight,
                request.HardwareAcceleration,
                Letterbox: letterboxGeometry,
                Nv12Output: gpuPreprocessing,
                FpsCap: request.DecodeFpsCap,
                Side: faceOutput),
            _slot, loggerFactory.CreateLogger<VisionSession>());
        _session.InputResolutionDetected += OnInputResolutionDetected;

        // Only the options are built here — the engine itself is constructed by InferenceLoopAsync
        // (see the _engine field's own comment for why it must not happen on the /start thread).
        _modelFamily = modelFamily;
        _dfineWeights = dfineWeights;
        _yoloXSize = yoloXSize;
        _customModel = customModel;
        _loggerFactory = loggerFactory;

        // D-FINE (a DETR/transformer) is fragile under the TensorRT builder in a way YOLOX (the CNN
        // TensorRT was validated against) is not — FP16 activation overflow yields NaN/Inf logits
        // that DFineDecoder silently drops as zero detections. Detection.DFineTensorRtMode (resolved
        // in CameraPipelineManager: the server-pushed value, else this machine's own local setting)
        // gates it for this family only; every other family follows EnableTensorRt/TensorRtPrecision
        // as-is. FP16 runs the plain (single-precision) model under trt_fp16_enable and turns on
        // trt_layer_norm_fp32_fallback as a mitigation (D-FINE's own LayerNorm subgraphs stay FP32
        // even under FP16). If that mitigation isn't enough for a given camera, the inference loop
        // detects the resulting non-finite output at runtime and rebuilds that camera's engine at
        // FP32 automatically — see DFineEngine.HasNonFiniteOverflow and
        // TriggerDFineFp32RebuildIfNeeded below.
        var (enableTensorRt, tensorRtPrecision, layerNormFp32Fallback) = external || accelerator is not null
            ? (false, serviceOptions.TensorRtPrecision, false) // no local ONNX session at all
            : (serviceOptions.EnableTensorRt, serviceOptions.TensorRtPrecision, false);
        if (!external && accelerator is null && modelFamily == DetectionModelFamily.DFine)
        {
            (enableTensorRt, tensorRtPrecision, layerNormFp32Fallback) = dfineTensorRtMode.Trim().ToLowerInvariant() switch
            {
                "fp16" => (serviceOptions.EnableTensorRt, "FP16", true),
                "fp32" => (serviceOptions.EnableTensorRt, "FP32", false),
                _ => (false, serviceOptions.TensorRtPrecision, false), // "off" and anything unrecognized
            };
            _logger.LogInformation(
                "D-FINE TensorRT mode: {Mode} -> TensorRT {State}{Precision}{Fallback} for this camera's detection engine.",
                dfineTensorRtMode,
                enableTensorRt ? "enabled" : "disabled (plain CUDA)",
                enableTensorRt ? $" at {tensorRtPrecision}" : string.Empty,
                enableTensorRt && layerNormFp32Fallback ? " (LayerNorm kept in FP32)" : string.Empty);
        }

        _engineOptions = new EngineOptions
        {
            ModelPath = resolvedModelPath,
            GpuId = serviceOptions.GpuId,
            CudnnPath = serviceOptions.CudnnPath,
            EnableTensorRt = enableTensorRt,
            TensorRtPrecision = tensorRtPrecision,
            TensorRtLayerNormFp32Fallback = layerNormFp32Fallback,
            TensorRtEngineCachePath = serviceOptions.TensorRtEngineCachePath,
            TensorRtLibPath = serviceOptions.TensorRtLibPath,
            TensorRtMaxWorkspaceBytes = serviceOptions.TensorRtMaxWorkspaceBytes,
            TensorRtBuilderOptimizationLevel = serviceOptions.TensorRtBuilderOptimizationLevel,
            OpenVinoDeviceType = serviceOptions.OpenVinoDeviceType,
            OpenVinoCachePath = serviceOptions.OpenVinoCachePath,
            GpuPreprocessing = gpuPreprocessing,
            MaxCamerasPerSession = serviceOptions.MaxCamerasPerSession,
        };

        // Set here as well as inside the engine (which recomputes the identical string from the
        // identical inputs via the same helper) purely so EngineBuildGate can probe the cache for
        // *this* variant before any engine exists. If the two ever disagreed the only casualty is a
        // wrong warm/cold log line, never a wrong engine. Applied as a second step so BatchSize comes
        // from the options actually built above rather than a copy of its default. Skipped for the
        // external backend — there is no .onnx path to key a TensorRT cache off, and EngineBuildGate
        // never logs a cache state for it (EnableTensorRt is false).
        if (!external)
        {
            _engineOptions = _engineOptions with
            {
                TensorRtCacheKey = OrtSessionFactory.TensorRtCacheKeyFor(
                    resolvedModelPath, _profile, _sliceLayout, _engineOptions.BatchSize, gpuPreprocessing),
            };
        }

        // Everything HttpDetectionEngine needs beyond what DetectionEngineFactory.Create already
        // takes — resolved here so InferenceLoopAsync's engine build is a single call either way.
        _externalConfig = external
            ? new ExternalDetectionConfig(request.ExternalInferenceUrl, request.ExternalInferenceModel,
                _sourceWidth, _sourceHeight, externalHttp ?? http, request.ExternalInferenceApiKey, externalTransport)
            : null;

        // Per-family tracker tuning, anchored to this camera's own detection confidence — see
        // ByteTrackOptions.ForFamily for why the tracker's gates must follow the configured
        // confidence rather than sit at fixed values above it.
        // Detection boxes are in the camera's own pixel space, so that's the frame the tracker checks
        // a box against to tell whether it's cut off at the edge.
        var trackerOptions = ByteTrackOptions.ForFamily(modelFamily, request.Confidence, _sourceWidth, _sourceHeight);
        _trackerNewTrackThreshold = trackerOptions.HighThreshold;
        _tracker = new ByteTracker(trackerOptions);

        if (_faceSlot is not null && faceHost is not null)
        {
            _faces = new FaceWorker(request, resolvedFfmpegPath, faceHost, _objects,
                () => Interlocked.Exchange(ref _faceIdentityChanged, 1), loggerFactory,
                _faceSlot, sharedCapture: _session.SideOutputActive,
                snapshot => _faceSnapshots.Enqueue(snapshot));
            _session.SideOutputUnavailable += OnSideOutputUnavailable;
            faceHost.GalleryChanged += OnGalleryChanged;
        }

        _runTask = RunAsync(_cts.Token);
    }

    /// <summary>Set when the deferred engine build failed, which leaves this pipeline capturing but
    /// never inferring. Because the build now happens after /start has already returned 200, this is
    /// how the failure reaches Node at all — CameraPipelineManager omits a failed pipeline from the
    /// watched-camera list, and NodeWorker's reconcile re-issues a start on a later tick.
    ///
    /// Volatile because it is latched on the inference loop's own thread and read from a Kestrel
    /// request thread serving GET /cameras.</summary>
    public bool EngineBuildFailed => _engineBuildFailed;
    private volatile bool _engineBuildFailed;

    /// <summary>True from construction until <see cref="InferenceLoopAsync"/> either assigns
    /// <see cref="_engine"/> or sets <see cref="_engineBuildFailed"/> — the "capturing but not yet
    /// inferring" window a cold TensorRT engine build (minutes) creates. Derived, not a separate
    /// latch: both fields it reads are already volatile/thread-safe to read from any thread.</summary>
    public bool IsEngineBuilding => _engine is null && !_engineBuildFailed;

    /// <summary>Frames capture must have delivered since the last successful inference before this
    /// camera counts as <see cref="InferenceHealth.Stalled"/> rather than just starved of input — a
    /// camera that has gone offline has no frames to fail on, and restarting would not help it.</summary>
    internal const long MinFramesForStall = 10;

    /// <summary>Whether this camera's local engine is still producing results, for
    /// <see cref="InferenceWatchdog"/>. Covers both an engine that throws on every frame and one whose
    /// native call never returns — either way no success is recorded while capture keeps publishing.</summary>
    public InferenceHealth GetInferenceHealth(DateTime nowUtc, TimeSpan stallAfter) =>
        ClassifyInferenceHealth(
            hasLocalEngine: _engine is not (null or HttpDetectionEngine),
            sinceLastOk: TimeSpan.FromTicks(nowUtc.Ticks - Interlocked.Read(ref _lastInferenceOkTicksUtc)),
            framesSinceLastOk: _slot.PublishedCount - Interlocked.Read(ref _publishedAtLastInferenceOk),
            stallAfter);

    /// <summary>The rule behind <see cref="GetInferenceHealth"/>, kept pure for tests. The external
    /// HTTP backend is never judged here: its failures are the remote service's, which restarting
    /// this process cannot fix.</summary>
    internal static InferenceHealth ClassifyInferenceHealth(bool hasLocalEngine, TimeSpan sinceLastOk,
        long framesSinceLastOk, TimeSpan stallAfter)
    {
        if (!hasLocalEngine) return InferenceHealth.NotApplicable;
        if (sinceLastOk < stallAfter) return InferenceHealth.Healthy;
        return framesSinceLastOk >= MinFramesForStall ? InferenceHealth.Stalled : InferenceHealth.NotApplicable;
    }

    private void MarkInferenceOk()
    {
        Interlocked.Exchange(ref _publishedAtLastInferenceOk, _slot.PublishedCount);
        Interlocked.Exchange(ref _lastInferenceOkTicksUtc, DateTime.UtcNow.Ticks);
    }

    /// <summary>What to call this camera in a log line — see VisionStartCameraRequest.DisplayName.
    /// Exposed so CameraPipelineManager can name a camera it is disposing, where only the id is in
    /// hand (VisionStopCameraRequest carries nothing else).</summary>
    public string DisplayName => _request.DisplayName;

    public IReadOnlyList<VisionLiveDetectionBox> GetLiveSnapshot() => _liveSnapshot;

    /// <summary>The capture instant of the frame <see cref="GetLiveSnapshot"/>'s boxes were detected
    /// on — the anchor the live-overlay relay needs to hold boxes back to the video's presentation
    /// time. <c>default</c> until the first frame has been processed.</summary>
    public DateTime GetLiveSnapshotAtUtc()
    {
        var ticks = Interlocked.Read(ref _liveSnapshotTicksUtc);
        return ticks == 0 ? default : new DateTime(ticks, DateTimeKind.Utc);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var sessionTask = _session.RunAsync(ct);
        var inferenceTask = InferenceOrFailAsync(ct);
        var reportFlushTask = ReportFlushLoopAsync(ct);

        try
        {
            await Task.WhenAll(sessionTask, inferenceTask, reportFlushTask);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Camera detection pipeline for {Camera} (id {CameraId}) failed.", _request.DisplayName, _request.CameraId);
        }
    }

    /// <summary>When the inference loop ends by itself, the rest of the pipeline ends with it and is
    /// marked failed, so the node starts this camera again. Capture would otherwise carry on with
    /// nothing looking at its frames.</summary>
    private async Task InferenceOrFailAsync(CancellationToken ct)
    {
        try
        {
            await InferenceLoopAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "AI detection for camera {Camera} (id {CameraId}) stopped — the node will start it again. {Detail}",
                _request.DisplayName, _request.CameraId, Flatten(ex));
            _engineBuildFailed = true;
            await _cts.CancelAsync();
        }
    }

    private async Task InferenceLoopAsync(CancellationToken ct)
    {
        // Build the engine before the first frame rather than in the constructor. Task.Run because
        // construction is a long synchronous native call (a TensorRT engine build is minutes on a
        // cold cache) and this method is first entered on whichever thread RunAsync was started
        // from — which, before this moved, was the /start request's own Kestrel thread.
        IDetectionEngine engine;
        try
        {
            engine = await Task.Run(() => EngineBuildGate.Build(
                _request.DisplayName, _engineOptions,
                () => DetectionEngineFactory.Create(_modelFamily, _dfineWeights, _yoloXSize,
                    _engineOptions, _profile, _loggerFactory, _sliceLayout, _externalConfig, _customModel, _acceleratorModel),
                _logger, ct), ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            // /start already returned 200 by this point, so there is no response left to fail — this
            // log and the pipeline going quiet are the whole signal. Node notices via the watched-
            // camera reconcile (GET /cameras) and re-issues a start on a later tick.
            _logger.LogError(ex,
                "Failed to build the detection engine for camera {Camera} (id {CameraId}) — this camera will not be watched. {Detail}",
                _request.DisplayName, _request.CameraId, Flatten(ex));
            _engineBuildFailed = true;
            await _cts.CancelAsync();
            return;
        }

        _engine = engine;
        MarkInferenceOk();

        // The first cadence window starts now, not at construction: every frame published while the
        // engine was building (or queued behind another camera's build) was otherwise counted as
        // dropped, inflating that window's drop % into the tens.
        _lastCadenceLogUtc = DateTime.UtcNow;
        _lastCadencePublished = _slot.PublishedCount;
        _lastCadenceConsumed = _slot.ConsumedCount;
        _lastCadenceGen2 = GC.CollectionCount(2);
        _lastCadenceAllocatedBytes = GC.GetTotalAllocatedBytes();
        _lastCadenceGcPause = GC.GetTotalPauseDuration();
        _session.TakeDecodeDelayStats();
        _session.TakeSideFrameCount();

        // One buffer for the whole loop rather than a fresh array per frame. At the detection frame
        // size this is a Large Object Heap allocation every time (640x640 BGRA is 1.56 MB), and on a
        // six-camera node that was the single largest source of allocation in the process. Safe to
        // reuse because everything that touches the frame does so synchronously inside one iteration:
        // _engine.Detect reads it, TrySubFrameSnapshot encodes its JPEG before returning, and nothing
        // retains it past that (PostEagerCropAsync is handed the finished JPEG, not the frame).
        var frameBuffer = new byte[_slot.FrameBytes];
        var failuresInARow = 0;

        while (!ct.IsCancellationRequested)
        {
            var captured = await _slot.TakeAsync(frameBuffer, ct);
            if (captured is null) break; // cancelled or disposed
            var frame = captured.Value.Frame;

            // An engine rebuilt in the background (TriggerDFineFp32RebuildIfNeeded) is put in place here,
            // between frames, and the old one disposed here too: anywhere else it could still be in use.
            if (Interlocked.Exchange(ref _replacementEngine, null) is { } replacement)
            {
                _engine = replacement;
                engine.Dispose();
                engine = replacement;
            }

            try
            {
                ProcessFrame(engine, frame, captured.Value.CapturedUtc, ct);
                failuresInARow = 0;
            }
            catch (Exception ex)
            {
                // One bad frame is skipped. When none works, the pipeline gives up (RunAsync), and the
                // node starts this camera again: the watchdog only acts when every camera is stuck.
                if (++failuresInARow == 1)
                    _logger.LogError(ex, "Processing a frame failed for camera {Camera} — skipping it.", _request.DisplayName);
                if (failuresInARow >= MaxFrameFailuresInARow) throw;
            }
            CheckpointIfDue();
        }
    }

    private const int MaxFrameFailuresInARow = 100;

    private void ProcessFrame(IDetectionEngine engine, byte[] frame, DateTime capturedUtc, CancellationToken ct)
    {
        List<YoloDotNet.Models.ObjectDetection> detections;
        try
        {
            // The external backend does its own tiling + cross-seam merge service-side and
            // returns one already-merged list (HttpDetectionEngine implements IDetectionEngine
            // only, never ISlicedDetectionEngine), so it always goes through the plain
            // engine.Detect path even in Slice mode.
            detections = _sliceLayout is { } layout && engine is ISlicedDetectionEngine sliced
                ? MergeSliceDetections(layout, sliced.DetectSliced(frame, _request.Confidence))
                : engine.Detect(frame, _request.Confidence, _request.Iou);

            // D-FINE FP16 TensorRT overflow: kicked off in the background (never awaited here) so
            // a minutes-long cold FP32 engine build never freezes this camera's own capture/detect
            // loop — see TriggerDFineFp32RebuildIfNeeded's own doc comment.
            if (engine is DFineEngine { HasNonFiniteOverflow: true })
                TriggerDFineFp32RebuildIfNeeded(ct);
        }
        catch (Exception ex)
        {
            // See _cadenceInferenceFailures' own comment: the first failure logs in full, the
            // rest are counted onto the cadence line so a permanently broken engine doesn't
            // drown the log it would be diagnosed from.
            _cadenceInferenceFailures++;
            if (!_loggedInferenceFailure)
            {
                _loggedInferenceFailure = true;
                _logger.LogWarning(ex,
                    "Inference failed on one frame — skipping it. Further failures on this camera are counted " +
                    "on the detection cadence line rather than logged individually.");
            }
            // Logged from here too, not only after a successful frame below — otherwise an engine
            // failing every frame never reaches it, and the count this promises never appears.
            LogCadenceIfDue();
            return;
        }

        MarkInferenceOk();

        // Ignored kinds go before the tracker, so they never get a track ID. Removed in place:
        // CanRejoin below indexes into this same list.
        if (_ignoredObjects.Count > 0)
            detections.RemoveAll(d => CocoCategoryMap.IsIgnored(_ignoredObjects, d.Label?.Name));

        var tracked = _tracker.Update(detections, (hiddenId, index) => CanRejoin(hiddenId, detections[index], frame, capturedUtc));
        foreach (var (fromId, intoId, framesHidden) in _tracker.Rejoins)
        {
            if (fromId != 0)
            {
                _objects.Merge(fromId, intoId);
                if (_snapshottedTrackIds.Remove(fromId)) _snapshottedTrackIds.Add(intoId);
            }
            _logger.LogInformation("Track {TrackId} ({Label}) back in view after {Frames} frame(s){Joined}.",
                intoId, _labelArbiter.LabelOf(intoId) ?? "object", framesHidden,
                fromId != 0 ? $"; joined new track {fromId}" : "");
        }

        if (detections.Count > _cadencePeakDetections) _cadencePeakDetections = detections.Count;
        if (tracked.Count > _cadencePeakTracked) _cadencePeakTracked = tracked.Count;
        foreach (var d in detections)
        {
            if (d.Confidence > _cadenceBestDetectionScore) _cadenceBestDetectionScore = d.Confidence;
        }

        LogCadenceIfDue();
        // The instant the reader captured this frame — NOT DateTime.UtcNow read here, which is
        // after TakeAsync waited for a slot and _engine.Detect ran, both of which push it later
        // than the moment the boxes actually describe (a systematic "the object already moved"
        // error on every snapshot). See CapturedFrame's own doc comment.
        var now = capturedUtc;
        // Prune per-track state against every track ByteTrack still considers alive (emitted this
        // frame OR briefly lost and being coasted for re-acquisition), not just this frame's
        // matched detections. _tracker.Update only returns tracks matched to a detection this
        // frame, so a moving object that drops a single detection frame (motion blur, a partial
        // occlusion — exactly what fast movers do) would otherwise have its whole centroid
        // history wiped here and be re-reported Idle, with no live overlay box, until it rebuilds
        // a MovementWindow's worth of samples. See ByteTracker.LiveTrackIds.
        var liveTrackIds = _tracker.LiveTrackIds;
        _movement.Prune(liveTrackIds);
        foreach (var missed in _movement.TakeMissedTracks())
            _logger.LogInformation("Movement not detected for {Summary}.", missed);
        _labelArbiter.Prune(liveTrackIds);
        _snapshottedTrackIds.RemoveWhere(id => !liveTrackIds.Contains(id));
        _objects.Prune(liveTrackIds, now);
        _speedMeter.Prune(liveTrackIds);
        if (_request.ClassifyColors && now - _monochromeCheckedUtc >= MonochromeCheckInterval)
        {
            _monochromeCheckedUtc = now;
            _frameMonochrome = IsFrameMonochrome(frame);
        }
        foreach (var id in _lastMovingAtByTrack.Keys)
        {
            if (!liveTrackIds.Contains(id)) _lastMovingAtByTrack.Remove(id);
        }
        var liveMovingHold = TimeSpan.FromSeconds(Math.Max(0, _request.IdleTimeoutSeconds));

        var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var liveBoxes = new List<VisionLiveDetectionBox>(tracked.Count);
        // Pass G: every detection that's Moving in THIS frame (label + box), plus whether one of
        // them is a track we haven't snapshotted yet — decided after the loop so the crop covers
        // all of them at once.
        var movingThisFrame = new List<(string Label, YoloDotNet.Models.ObjectDetection Detection)>();
        var newMovingTrack = false;

        // Every box in this frame, so the classifier can tell an object's edge from one hidden
        // behind something else being tracked.
        _movement.BeginFrame(tracked.Where(d => d.Id is not null).Select(d => (d.Id!.Value, d.BoundingBox)));

        foreach (var detection in tracked)
        {
            if (detection.Id is not { } trackId) continue;

            // rawLabel/rawCategory are what the live overlay shows — the viewer should keep
            // seeing what the model actually said this instant. Everything that feeds a span
            // (hysteresis, best-frame tracking, reporting) uses the arbiter's stable label
            // instead, so a track's flickering per-frame guess can't fragment into several
            // independent snapshots — see TrackLabelArbiter's own doc comment.
            var rawLabel = detection.Label?.Name ?? "object";
            var rawCategory = CocoCategoryMap.Resolve(rawLabel);
            var label = _labelArbiter.Resolve(trackId, rawLabel, detection.Confidence);
            var category = CocoCategoryMap.Resolve(label);
            seenLabels.Add(label);

            // _sourceWidth/_sourceHeight (this camera's own real dims), not frame.Width/Height —
            // as of pass 1, detection.BoundingBox is reported in that same source-pixel space
            // (see DFineDecoder.Decode's own doc comment) for Letterbox/Stretch, and pass 4's
            // MergeSliceDetections below already remaps every slice's own local box into it
            // before the tracker (and therefore this loop) ever sees it. Normalizing against the
            // wrong dimensions would silently misplace every box on a non-Stretch camera.
            var observation = _movement.Observe(trackId, detection.BoundingBox, detection.Confidence,
                _sourceWidth, _sourceHeight, now, label);

            // Speed traps time the box's bottom centre — where the object meets the ground the
            // gates are drawn on. A reading only counts for a track the movement rule has called
            // moving in the last few seconds: a parked car's box that jumps (cut at a slice seam, or
            // its track hopping to the car next to it) can cross both lines too, and a speed must
            // never make something moving on its own.
            var box = detection.BoundingBox;
            var classifiedMoving = observation.State == MovementState.Moving;
            SpeedMeasurement? speed = null;
            if (_speedMeter.HasTraps
                && _speedMeter.Observe(trackId, (box.Left + box.Width / 2.0) / _sourceWidth, box.Bottom / (double)_sourceHeight, now) is { } measured)
            {
                var recentlyMoving = classifiedMoving
                    || (_lastMovingAtByTrack.TryGetValue(trackId, out var movedAt) && now - movedAt < SpeedNeedsMovementWithin);
                if (recentlyMoving) speed = measured;
                else
                    _logger.LogInformation("Speed reading ignored for track {TrackId} ({Label}): it wasn't moving.", trackId, label);
            }
            var moving = classifiedMoving && CocoCategoryMap.CountsAsMoving(_movingObjects, category, label);
            if (observation.Reason is { } why)
            {
                // Once per track, when it first counts as moving: which rule decided it and where,
                // so a parked object reported as moving can be traced to its cause.
                _logger.LogInformation("Track {TrackId} ({Label}) moving: {Rule}, box {W}x{H} at ({X},{Y}).",
                    trackId, label, why, box.Width, box.Height, box.Left, box.Top);
            }

            // Idle tracks never open/extend a span unless ReportIdleDetections is on — decision
            // 7's "not interested in static objects" default. A Moving track always does.
            var motionPresent = moving || _request.ReportIdleDetections;

            // Only a detection that's actually contributing to this span gets to compete for
            // "best frame" — otherwise a parked/idle object sharing this label (a driveway's
            // own stationary truck, say) can win over the thing that's actually driving the
            // reported span (a car passing through), since it's bigger, better-lit, and more
            // stable every single frame. Computed after motionPresent so a non-contributing
            // detection is skipped entirely, not just deprioritized.
            if (motionPresent)
            {
                UpdateBestFrameForLabel(label, detection, _sourceWidth, _sourceHeight, now);
                if (_objects.Observe(trackId, label, now,
                        box.Left / (double)_sourceWidth, box.Top / (double)_sourceHeight,
                        box.Width / (double)_sourceWidth, box.Height / (double)_sourceHeight,
                        detection.Confidence, moving)
                    && _request.ClassifyColors)
                {
                    _objects.SetColors(trackId, now, ClassifyColors(frame, box, category));
                }
                if (moving) _lastMovingAtByLabel[label] = now;

                if (_faces is not null && string.Equals(label, PersonLabel, StringComparison.OrdinalIgnoreCase)
                    && _objects.TryBeginFaceLook(trackId, now, FaceLookGap, _request.FaceMatchThreshold))
                {
                    _faces.RequestLook(trackId,
                        box.Left / (double)_sourceWidth, box.Top / (double)_sourceHeight,
                        box.Width / (double)_sourceWidth, box.Height / (double)_sourceHeight,
                        _lastMovingArea, detection.Confidence);
                }

                movingThisFrame.Add((label, detection));
                // Pass G: a track we've never snapshotted starting to move is what triggers this
                // frame's first Sub-frame snapshot after this loop. The progressive upgrade on
                // top of that first crop is decided after the loop from the whole frame's
                // CompositeFrameScore, not per track — see the trigger block below.
                if (_snapshottedTrackIds.Add(trackId)) newMovingTrack = true;
            }

            // After Observe above, so the entry normally exists (SetSpeed keeps it for later if not).
            if (speed is not null) _objects.SetSpeed(trackId, speed);

            var hysteresis = GetOrCreateHysteresis(label);
            var wasActive = hysteresis.IsActive;
            if (hysteresis.Observe(now, motionPresent, detection.Confidence) is { } closed)
            {
                EnqueueReport(closed, label, category);
            }
            // Report a span the moment it opens rather than at the first 15 s checkpoint, so a
            // detection alert (and the Snapshots page) hears about it within seconds.
            else if (!wasActive && hysteresis.IsActive
                && hysteresis.CurrentInProgressSpan(now, CheckpointRecency) is { } opened)
            {
                EnqueueReport(opened, label, category, spanClosed: false);
            }

            // See _lastMovingAtByTrack: a paused track stays Moving for the viewer until it has
            // been still for the idle timeout.
            if (moving) _lastMovingAtByTrack[trackId] = now;
            var liveState = moving
                || (_lastMovingAtByTrack.TryGetValue(trackId, out var lastMovingAt) && now - lastMovingAt < liveMovingHold)
                ? MovementState.Moving
                : MovementState.Idle;

            var (personId, personName, liveFace) = _faces is null
                ? ((Guid?)null, (string?)null, (TrackObjectBook.FaceLook?)null)
                : _objects.LiveFaceOf(trackId);
            // A face box only while it's fresh: the person has moved on from an old look.
            if (liveFace is not null && now - liveFace.AtUtc > TimeSpan.FromSeconds(1)) liveFace = null;
            liveBoxes.Add(new VisionLiveDetectionBox(
                trackId, rawCategory, rawLabel, liveState.ToString(),
                detection.BoundingBox.Left / (double)_sourceWidth,
                detection.BoundingBox.Top / (double)_sourceHeight,
                detection.BoundingBox.Width / (double)_sourceWidth,
                detection.BoundingBox.Height / (double)_sourceHeight,
                detection.Confidence,
                _objects.SpeedOf(trackId), _objects.ColorOf(trackId),
                personId, personName, liveFace?.X, liveFace?.Y, liveFace?.W, liveFace?.H));
        }

        // A label with no instance in this frame still needs to observe absence, so its
        // hysteresis can wind down and eventually close — mirroring MotionSession's own
        // per-zone loop, which evaluates every zone every frame regardless of current activity.
        foreach (var (label, hysteresis) in _hysteresisByLabel)
        {
            if (seenLabels.Contains(label)) continue;
            if (hysteresis.Observe(now, motionPresent: false, score: 0) is { } closed)
            {
                EnqueueReport(closed, label, CocoCategoryMap.Resolve(label));
            }
        }

        // "x2" / "x3" badge: peak moving tracks per label this frame, kept as a running max over
        // the life of that label's open span (reset in EnqueueReport on close). Each entry in
        // movingThisFrame is one distinct track (the tracker returns a track at most once per
        // frame and the arbiter gives it one label), so a per-label tally is the distinct count.
        if (movingThisFrame.Count > 0)
        {
            var perLabel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (lbl, _) in movingThisFrame)
            {
                perLabel[lbl] = perLabel.GetValueOrDefault(lbl) + 1;
            }
            foreach (var (lbl, count) in perLabel)
            {
                _peakMovingCountByLabel[lbl] = Math.Max(_peakMovingCountByLabel.GetValueOrDefault(lbl), count);
            }
        }

        // Detection.SnapshotMotionAccuracy: finalize a span early once its object has genuinely
        // left — no instance of the label classified Moving for DepartureGrace — rather than
        // holding it open the full IdleTimeoutSeconds. Without this, a later unrelated object of
        // the same type on this camera (a second truck 30s after the first drove off) merges
        // into the first one's span and its snapshot. Skipped when ReportIdleDetections is on:
        // there, a still-present idle instance is deliberately kept reported, not "departed".
        if (_request.SnapshotMotionAccuracy && !_request.ReportIdleDetections)
        {
            List<(MotionSpanResult Closed, string Label)>? departed = null;
            foreach (var (label, hysteresis) in _hysteresisByLabel)
            {
                if (!hysteresis.IsActive) continue;
                var lastMoving = _lastMovingAtByLabel.GetValueOrDefault(label, DateTime.MinValue);
                if (now - lastMoving < _departureGrace) continue;
                if (hysteresis.Flush(now) is { } closed) (departed ??= []).Add((closed, label));
            }
            if (departed is not null)
            {
                foreach (var (closed, label) in departed)
                {
                    EnqueueReport(closed, label, CocoCategoryMap.Resolve(label));
                }
            }
        }

        _liveSnapshot = liveBoxes;
        Interlocked.Exchange(ref _liveSnapshotTicksUtc, now.Ticks);

        // What a face snapshot taken from a later look should frame: everything moving now.
        NormalizedBox? movingArea = null;
        foreach (var (_, det) in movingThisFrame)
        {
            var mb = det.BoundingBox;
            var b = new NormalizedBox(mb.Left / (double)_sourceWidth, mb.Top / (double)_sourceHeight,
                mb.Width / (double)_sourceWidth, mb.Height / (double)_sourceHeight);
            movingArea = movingArea is { } area ? area.Union(b) : b;
        }
        _lastMovingArea = movingArea;

        // Face snapshots from the face worker: the person's snapshot becomes the frame their face was
        // seen in, and the span is reported at once so the Snapshots page (and alerts) get it.
        var faceSnapshotTaken = DrainFaceSnapshots();

        // A person was just recognized, or confirmed unknown: report their span now (face alerts).
        if ((Interlocked.Exchange(ref _faceIdentityChanged, 0) == 1 | faceSnapshotTaken)
            && _hysteresisByLabel.TryGetValue(PersonLabel, out var personHysteresis)
            && personHysteresis.CurrentInProgressSpan(now, CheckpointRecency) is { } personSpan)
        {
            EnqueueReport(personSpan, PersonLabel, CocoCategoryMap.Resolve(PersonLabel), spanClosed: false);
        }

        // Pass G / progressive best snapshot: how well this frame captures *every* moving object
        // at once — the count plus their cumulative confidence*area. Boxes are in this camera's
        // source-pixel space here (same as everywhere else in this loop). Built with a plain loop
        // rather than CompositeFrameScore.ForFrame (which the tests use) to keep this hot path
        // allocation-free.
        var cumulativeSnapshotScore = 0.0;
        foreach (var (_, det) in movingThisFrame)
        {
            var mb = det.BoundingBox;
            var mArea = Math.Clamp(
                (mb.Width / (double)_sourceWidth) * (mb.Height / (double)_sourceHeight), 0.0, 1.0);
            cumulativeSnapshotScore += MovementClassifier.Score(det.Confidence, mArea);
        }
        var frameScore = new CompositeFrameScore(movingThisFrame.Count, cumulativeSnapshotScore);

        // Snapshot everything moving straight from this exact frame when a new track started
        // moving (its first crop), or this frame frames the moving set better than whatever is
        // staged — more objects, or the same number more clearly. Per-camera cadence gate still
        // caps a burst at one crop per second.
        if ((newMovingTrack || frameScore.BeatsRetained(_stagedSnapshotScore, SnapshotImprovementMargin))
            && now - _lastSubSnapshotUtc >= SubSnapshotMinGap && movingThisFrame.Count > 0)
        {
            _lastSubSnapshotUtc = now;
            TrySubFrameSnapshot(frame, now, movingThisFrame, frameScore);
        }
    }

    /// <summary>Fires (at most once per pipeline lifetime) the background FP32 rebuild once
    /// the engine has latched <see cref="DFineEngine.HasNonFiniteOverflow"/> — the
    /// TensorRT FP16 builder overflowing D-FINE's transformer activations, the automatic counterpart
    /// to <see cref="DFineEngine.WarnIfNonFinite"/>'s log line. Never awaited by the caller: a cold
    /// TensorRT engine build is minutes, and blocking the per-frame inference loop on it would freeze
    /// this camera's own capture/detect cycle for that whole window (other cameras are unaffected —
    /// each has its own loop — but this one would otherwise sit idle rather than continuing to run,
    /// zero-detection, against the still-overflowing engine until the swap is ready).</summary>
    private void TriggerDFineFp32RebuildIfNeeded(CancellationToken ct)
    {
        if (!string.Equals(_engineOptions.TensorRtPrecision, "FP16", StringComparison.OrdinalIgnoreCase)) return;
        if (Interlocked.CompareExchange(ref _dfineFp32RebuildStarted, 1, 0) != 0) return;

        _logger.LogWarning(
            "D-FINE FP16 TensorRT overflow detected for camera {Camera} — rebuilding the detection engine at " +
            "FP32 in the background. Detections stay empty on this camera until the rebuild completes.",
            _request.DisplayName);

        _ = RebuildDFineAtFp32Async(ct);
    }

    private async Task RebuildDFineAtFp32Async(CancellationToken ct)
    {
        var fp32Options = _engineOptions with { TensorRtPrecision = "FP32", TensorRtLayerNormFp32Fallback = false };
        try
        {
            var newEngine = await Task.Run(() => EngineBuildGate.Build(
                _request.DisplayName, fp32Options,
                () => DetectionEngineFactory.Create(_modelFamily, _dfineWeights, _yoloXSize,
                    fp32Options, _profile, _loggerFactory, _sliceLayout, _externalConfig, _customModel),
                _logger, ct), ct);

            _engineOptions = fp32Options;
            Interlocked.Exchange(ref _replacementEngine, newEngine)?.Dispose();
            // The pipeline ended during the build, so nothing will put it in place.
            if (Volatile.Read(ref _disposed)) Interlocked.Exchange(ref _replacementEngine, null)?.Dispose();
            _logger.LogInformation(
                "D-FINE engine for camera {Camera} rebuilt at FP32 after an FP16 overflow — detections should " +
                "resume on the next frame.", _request.DisplayName);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to rebuild the D-FINE engine at FP32 for camera {Camera} after an FP16 overflow — " +
                "continuing on the original (overflowing) engine, which will keep reporting zero detections.",
                _request.DisplayName);
        }
    }

    // Local-pixel coordinates within this margin of a slice's own edge, along the axis
    // SliceLayout.Slices overlap on, count as "the model's own view of this object was itself cut
    // off by the tile boundary" — see SliceMerge.Candidate.TouchesSliceEdge's own doc comment. A
    // couple of pixels of tolerance for rounding, not zero: DFineDecoder/YoloXDecoder both round to
    // the nearest integer pixel when clamping a box to the network size.
    private const int SliceEdgeMarginPx = 2;

    /// <summary>Whether slice <paramref name="sliceIndex"/>'s own edge nearest <paramref name="box"/>
    /// is a genuine seam (bordering another slice) rather than the camera's true outer frame border.
    /// Confirmed root cause of a production regression: the first slice's leading edge and the last
    /// slice's trailing edge border nothing, so an object standing at the camera's real image edge was
    /// previously flagged as "seam-clipped" just like a real fragment — and <see cref="SliceMerge"/>'s
    /// seam rule (which no longer requires a matching label) could then absorb an unrelated
    /// neighboring object into it. Only the edge that actually has a neighbor on that side counts.</summary>
    internal static bool TouchesSliceEdge(SliceLayout layout, int sliceIndex, SKRectI box)
    {
        var lastIndex = layout.Slices.Count - 1;
        var touchesLeading = sliceIndex > 0
            && (layout.IsLandscape ? box.Left : box.Top) <= SliceEdgeMarginPx;
        var touchesTrailing = sliceIndex < lastIndex
            && (layout.IsLandscape ? box.Right : box.Bottom) >= layout.NetworkSize - SliceEdgeMarginPx;
        return touchesLeading || touchesTrailing;
    }

    /// <summary>Detection/hardware-acceleration overhaul, pass 4: maps every slice's own local-pixel
    /// detections into this camera's global source-pixel space (<see cref="SliceLayout.MapSliceBoxToSource"/>,
    /// then <see cref="_sourceWidth"/>/<see cref="_sourceHeight"/>) and merges the pooled result with
    /// <see cref="SliceMerge"/>, so the tracker below sees exactly the same shape it always has —
    /// one flat <c>List&lt;ObjectDetection&gt;</c> in this camera's own real pixel space — regardless
    /// of how many slices actually produced it.</summary>
    private List<YoloDotNet.Models.ObjectDetection> MergeSliceDetections(SliceLayout layout, List<List<YoloDotNet.Models.ObjectDetection>> perSlice)
    {
        _cadenceSliceDetections ??= new int[perSlice.Count];

        var candidates = new List<SliceMerge.Candidate>();
        for (var i = 0; i < perSlice.Count; i++)
        {
            if (i < _cadenceSliceDetections.Length) _cadenceSliceDetections[i] += perSlice[i].Count;

            foreach (var d in perSlice[i])
            {
                var box = d.BoundingBox; // local pixel space, 0..NetworkSize (this slice's own square)
                var touchesEdge = TouchesSliceEdge(layout, i, box);

                var (nx0, ny0, nx1, ny1) = layout.MapSliceBoxToSource(i,
                    box.Left / (double)layout.NetworkSize, box.Top / (double)layout.NetworkSize,
                    box.Right / (double)layout.NetworkSize, box.Bottom / (double)layout.NetworkSize);

                var left = (int)Math.Round(Math.Clamp(nx0 * _sourceWidth, 0, _sourceWidth));
                var top = (int)Math.Round(Math.Clamp(ny0 * _sourceHeight, 0, _sourceHeight));
                var right = (int)Math.Round(Math.Clamp(nx1 * _sourceWidth, 0, _sourceWidth));
                var bottom = (int)Math.Round(Math.Clamp(ny1 * _sourceHeight, 0, _sourceHeight));
                if (right <= left || bottom <= top) continue; // degenerate — nothing to report

                candidates.Add(new SliceMerge.Candidate(new SKRectI(left, top, right, bottom),
                    d.Confidence, d.Label?.Name ?? "object", touchesEdge));
            }
        }

        var merged = SliceMerge.Merge(candidates, out var mergeStats);
        _cadenceIouAbsorbed += mergeStats.IouAbsorbed;
        _cadenceSeamAbsorbed += mergeStats.SeamAbsorbed;
        _cadenceOneSidedSeamAbsorbed += mergeStats.OneSidedSeamAbsorbed;

        var results = new List<YoloDotNet.Models.ObjectDetection>(merged.Count);
        foreach (var m in merged)
        {
            if (SpansMoreThanOneSlice(layout, m.Box)) _cadenceSpanningMerges++;

            results.Add(new YoloDotNet.Models.ObjectDetection
            {
                Label = new YoloDotNet.Models.LabelModel { Index = 0, Name = m.Label },
                Confidence = m.Confidence,
                BoundingBox = m.Box,
                Tail = [],
            });
        }
        return results;
    }

    /// <summary>True when <paramref name="box"/> (this camera's own source-pixel space, post-merge)
    /// is too wide along the slicing axis to fit inside any single slice — so reporting it whole
    /// required at least two slices' detections to be reunited. Counting these is the direct answer
    /// to "does anything crossing a seam ever get reported?", which no existing counter could give:
    /// a spanning object that never merges simply doesn't appear anywhere, and absence is not
    /// distinguishable from the model not seeing it.</summary>
    private bool SpansMoreThanOneSlice(SliceLayout layout, SKRectI box)
    {
        // Source pixels -> capture pixels along the slicing axis only; the short axis is a whole
        // slice edge by construction and can never be the reason something spans.
        var (lo, hi) = layout.IsLandscape
            ? (box.Left / (double)_sourceWidth * layout.CaptureWidth, box.Right / (double)_sourceWidth * layout.CaptureWidth)
            : (box.Top / (double)_sourceHeight * layout.CaptureHeight, box.Bottom / (double)_sourceHeight * layout.CaptureHeight);

        foreach (var origin in layout.Origins)
        {
            if (lo >= origin && hi <= origin + layout.NetworkSize) return false;
        }
        return true;
    }

    /// <summary>Once every <see cref="CadenceLogInterval"/>, logs what this camera's pipeline is
    /// actually achieving: frames ffmpeg delivered, frames inference consumed (the difference is
    /// frames dropped in the slot because inference couldn't keep up), and the last inference's own
    /// duration. Called from the inference loop, so it is single-threaded like everything else there.
    ///
    /// Information rather than Debug on purpose — ffmpeg emits nothing on stderr in steady state, so
    /// raising the deployment log level to Debug reveals nothing about throughput, and this is the
    /// only way to tell a starved loop apart from a tracking fault after the fact.</summary>
    private void LogCadenceIfDue()
    {
        var now = DateTime.UtcNow;
        var elapsed = now - _lastCadenceLogUtc;
        if (elapsed < CadenceLogInterval) return;

        var published = _slot.PublishedCount;
        var consumed = _slot.ConsumedCount;
        var gen2 = GC.CollectionCount(2);
        var allocated = GC.GetTotalAllocatedBytes();
        var gcPause = GC.GetTotalPauseDuration();

        var deltaPublished = published - _lastCadencePublished;
        var deltaConsumed = consumed - _lastCadenceConsumed;
        var deltaGen2 = gen2 - _lastCadenceGen2;
        var deltaAllocated = allocated - _lastCadenceAllocatedBytes;
        var deltaGcPause = gcPause - _lastCadenceGcPause;

        _lastCadenceLogUtc = now;
        _lastCadencePublished = published;
        _lastCadenceConsumed = consumed;
        _lastCadenceGen2 = gen2;
        _lastCadenceAllocatedBytes = allocated;
        _lastCadenceGcPause = gcPause;

        var gcInfo = GC.GetGCMemoryInfo();
        var memoryLoadPercent = gcInfo.TotalAvailableMemoryBytes == 0 ? 0 : gcInfo.MemoryLoadBytes * 100.0 / gcInfo.TotalAvailableMemoryBytes;
        var highLoadPercent = gcInfo.TotalAvailableMemoryBytes == 0 ? 0 : gcInfo.HighMemoryLoadThresholdBytes * 100.0 / gcInfo.TotalAvailableMemoryBytes;

        var seconds = elapsed.TotalSeconds;
        if (seconds <= 0) return;

        var peakDetections = _cadencePeakDetections;
        var peakTracked = _cadencePeakTracked;
        var bestScore = _cadenceBestDetectionScore;
        _cadencePeakDetections = 0;
        _cadencePeakTracked = 0;
        _cadenceBestDetectionScore = 0;

        // The live snapshot as the viewer's overlay would draw it, so a "there is clearly a car on
        // screen and no box on it" report can be checked against what the pipeline actually held at
        // that moment rather than reasoned about.
        var live = _liveSnapshot;
        var liveSummary = live.Count == 0
            ? "none"
            : string.Join(", ", live.Take(10).Select(b => $"{b.Label}/{b.MovementState}/{b.Confidence:F2}"));

        // Slice mode only — see _cadenceSliceDetections' own comment. Appended to the existing line
        // rather than logged separately so one window's numbers stay together in the log.
        var sliceSummary = string.Empty;
        if (_sliceLayout is not null && _cadenceSliceDetections is { } perSlice)
        {
            sliceSummary =
                $" Slices: raw detection(s) per slice [{string.Join(", ", perSlice)}], merged {_cadenceIouAbsorbed} by " +
                $"overlap, {_cadenceSeamAbsorbed} across a seam, and {_cadenceOneSidedSeamAbsorbed} one-sided across a " +
                $"seam, {_cadenceSpanningMerges} reported box(es) too wide for any one slice.";
            Array.Clear(perSlice);
            _cadenceIouAbsorbed = 0;
            _cadenceSeamAbsorbed = 0;
            _cadenceOneSidedSeamAbsorbed = 0;
            _cadenceSpanningMerges = 0;
        }

        var failures = _cadenceInferenceFailures;
        _cadenceInferenceFailures = 0;
        var failureSummary = failures == 0
            ? string.Empty
            : $" {failures} frame(s) failed inference in this window (first one logged in full above).";

        // Only the external-HTTP backend has an encode/transport split to report — a local ONNX
        // engine's LastInferenceMilliseconds is already the whole cost, nothing to break down
        // further. Added to attribute the gap between SideGlance's own last_run_ms (GET /v1/models)
        // and the much larger round trip this line already logged.
        var transportSummary = _engine is HttpDetectionEngine http
            ? $" Encode {http.LastEncodeMilliseconds ?? 0:F1} ms, transport {http.LastTransportMilliseconds ?? 0:F1} ms."
            : string.Empty;

        // Arrival-to-pipe time of the vision decode path — what frames would have been stamped late
        // by (and live-view boxes trailed by) without arrival stamps. See FrameArrivalStamps.
        var (decodeAvgMs, decodeMaxMs, decodeStamped) = _session.TakeDecodeDelayStats();
        var decodeSummary = decodeStamped == 0
            ? "decode delay n/a (no arrival stamps)"
            : $"decode delay avg {decodeAvgMs:F0} ms, max {decodeMaxMs:F0} ms";
        var faceFrames = _session.TakeSideFrameCount();
        if (_session.SideOutputActive) decodeSummary += $", face frames {faceFrames / seconds:F1} fps from the same decode";

        // New tracks in the window, and how many never got a second frame: many dropped means objects
        // are lost before any box shows (detection running too few frames a second for how fast they move).
        var tracker = _tracker;
        var trackSummary = $" Tracks: {tracker.TracksStarted - _cadenceTracksStarted} started, " +
            $"{tracker.TracksConfirmed - _cadenceTracksConfirmed} confirmed, " +
            $"{tracker.TracksDroppedUnconfirmed - _cadenceTracksDropped} dropped after one frame, " +
            $"{tracker.TracksRejoined - _cadenceTracksRejoined} back in view after being hidden.";
        _cadenceTracksStarted = tracker.TracksStarted;
        _cadenceTracksConfirmed = tracker.TracksConfirmed;
        _cadenceTracksDropped = tracker.TracksDroppedUnconfirmed;
        _cadenceTracksRejoined = tracker.TracksRejoined;

        _logger.LogInformation(
            "Camera {Camera} detection cadence over {Seconds:F0}s: capture {CaptureFps:F1} fps, " +
            "inference {InferenceFps:F1} fps, {Dropped} frame(s) dropped ({DropPercent:F0}%), " +
            "{DecodeSummary}, last inference {InferenceMs:F1} ms. Peak {PeakDetections} detection(s)/frame -> " +
            "{PeakTracked} tracked, best raw score {BestScore:F2} (tracker needs {NewTrackThreshold:F2} " +
            "to start a track). Live boxes now: {LiveBoxes}. Process-wide over the same window: " +
            "{Gen2} gen2 collection(s), {AllocatedMbPerSec:F0} MB/s allocated, {GcPauseMs:F0} ms paused in GC, " +
            "memory load {MemoryLoad:F0}% (GC goes aggressive at {HighLoad:F0}%), heap {HeapMb:F0} MB." +
            "{TrackSummary}{SliceSummary}{FailureSummary}{TransportSummary}",
            _request.DisplayName, seconds, deltaPublished / seconds, deltaConsumed / seconds,
            deltaPublished - deltaConsumed,
            deltaPublished == 0 ? 0 : (deltaPublished - deltaConsumed) * 100.0 / deltaPublished,
            decodeSummary, _engine?.LastInferenceMilliseconds ?? 0,
            peakDetections, peakTracked, bestScore, _trackerNewTrackThreshold, liveSummary,
            deltaGen2, deltaAllocated / seconds / (1024.0 * 1024.0), deltaGcPause.TotalMilliseconds,
            memoryLoadPercent, highLoadPercent, gcInfo.HeapSizeBytes / (1024.0 * 1024.0),
            trackSummary, sliceSummary, failureSummary, transportSummary);
    }

    private int _cadenceTracksStarted, _cadenceTracksConfirmed, _cadenceTracksDropped, _cadenceTracksRejoined;

    /// <summary>Pass G: crops one JPEG from the frame the model just ran on, covering the union of
    /// every currently-Moving box, and becomes the authoritative snapshot for every one of those
    /// labels' spans (progressive best snapshot — see _stagedSnapshotScore's own doc comment). The
    /// boxes came out of these exact pixels, so — unlike a later timestamp lookup into recorded
    /// footage — the objects cannot have moved off the crop. ~150-300 px at the network buffer size.
    /// <paramref name="frameScore"/> is this frame's CompositeFrameScore, already computed by the
    /// caller for the trigger decision and stored as the new staged score once the crop is posted.</summary>
    private void TrySubFrameSnapshot(byte[] frame, DateTime nowUtc,
        List<(string Label, YoloDotNet.Models.ObjectDetection Detection)> moving, CompositeFrameScore frameScore)
    {
        try
        {
            // Slice mode's frame is _sliceLayout's own non-square CaptureWidth x CaptureHeight
            // buffer, not this method's assumed square NetworkWidth x NetworkHeight one, and its
            // boxes (post-merge) are already in _sourceWidth x _sourceHeight space rather than the
            // network-buffer-pixel space _profile.NormalizedSourceToNetworkPixels below undoes into
            // — genuinely different geometry, not just a parameter swap, hence its own method.
            if (_sliceLayout is { } layout)
            {
                TrySliceSnapshot(layout, frame, nowUtc, moving, frameScore);
                return;
            }

            var content = _profile.ContentRect;

            SKRectI BoxOf(SKRectI b) // source-pixel box -> network-buffer pixels
            {
                var (x0, y0, x1, y1) = _profile.NormalizedSourceToNetworkPixels(
                    b.Left / (double)_profile.SourceWidth, b.Top / (double)_profile.SourceHeight,
                    b.Right / (double)_profile.SourceWidth, b.Bottom / (double)_profile.SourceHeight);
                return new SKRectI(x0, y0, x1, y1);
            }

            SKRectI? union = null;
            foreach (var (_, det) in moving)
            {
                var px = BoxOf(det.BoundingBox);
                union = union is { } u
                    ? new SKRectI(Math.Min(u.Left, px.Left), Math.Min(u.Top, px.Top),
                        Math.Max(u.Right, px.Right), Math.Max(u.Bottom, px.Bottom))
                    : px;
            }
            if (union is not { } unionRect || unionRect.Width < 2 || unionRect.Height < 2) return;

            // Margin (a same-frame crop has no cross-stream drift to hide — see
            // SnapshotImageCapture.DefaultMarginFraction's doc comment for the segment-seek crop's
            // different, larger default), then never outside the real image (a wide margin would
            // otherwise reach into the letterbox bars). Operator-configurable — see
            // Detection.SnapshotMarginPercent's own doc comment (NodeConfigResponse) for why this is
            // deliberately the same value the nv12 branch below is given, rather than each pixel
            // format defaulting independently the way they used to.
            var marginFraction = Math.Clamp(_request.SnapshotMarginPercent, 0, 100) / 100.0;
            var (mcx, mcy, mcw, mch) = SnapshotImageCapture.ComputeCropRect(
                unionRect.Left / (double)_profile.NetworkWidth, unionRect.Top / (double)_profile.NetworkHeight,
                unionRect.Width / (double)_profile.NetworkWidth, unionRect.Height / (double)_profile.NetworkHeight,
                _profile.NetworkWidth, _profile.NetworkHeight, marginFraction);
            var crop = ClampTo(new SKRectI(mcx, mcy, mcx + mcw, mcy + mch), content);
            if (crop.Width < 2 || crop.Height < 2) return;

            // BGRA path takes the final (margined, content-clamped) rect; the nv12 path reuses
            // Nv12Ops.CropToWebp, which computes its own margin internally (it needs the raw,
            // unmargined union so it can clamp against its own frame dimensions), so it gets the raw
            // union instead — but the same marginFraction, so the two agree. nv12 only happens with
            // GpuPreprocessing on (D-FINE only, off by default).
            // No whole-frame guard: covering every moving object is the point even when they're at
            // opposite edges — the union of the real detection boxes plus a margin, clamped to
            // the content rect, is never worse than a full-frame grab.
            var image = _frameIsNv12
                ? Nv12Ops.CropToWebp(frame, _profile.NetworkWidth, _profile.NetworkHeight, ClampTo(unionRect, content), EagerCropWebpQuality, marginFraction)
                : BgraOps.CropRectToWebp(frame, _profile.NetworkWidth, _profile.NetworkHeight, crop, EagerCropWebpQuality);
            if (image is null) return;

            _ = PostEagerCropAsync(nowUtc, image);
            PromoteAuthoritativeBest(moving, nowUtc, frameScore);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Sub-frame snapshot failed for camera {Camera} — that span falls back to the segment-seek crop.", _request.DisplayName);
        }
    }

    /// <summary>Detection/hardware-acceleration overhaul, pass 4: <see cref="TrySubFrameSnapshot"/>'s
    /// own logic, adapted for Slice mode's different geometry — <paramref name="frame"/> is
    /// <paramref name="layout"/>'s own non-square CaptureWidth×CaptureHeight nv12 buffer (always
    /// nv12 — Slice mode has no BGRA path at all, see this class's own doc comment), and
    /// <paramref name="moving"/>'s boxes are already in this camera's <see cref="_sourceWidth"/>×
    /// <see cref="_sourceHeight"/> space (post-<see cref="MergeSliceDetections"/>), not a
    /// letterbox/stretch network buffer's — so the crop rescales uniformly from source-pixel space
    /// into capture-pixel space (<see cref="SliceLayout"/>'s own uniform, unpadded scale) instead of
    /// undoing a letterbox pad.</summary>
    private void TrySliceSnapshot(SliceLayout layout, byte[] frame, DateTime nowUtc,
        List<(string Label, YoloDotNet.Models.ObjectDetection Detection)> moving, CompositeFrameScore frameScore)
    {
        var content = new SKRectI(0, 0, layout.CaptureWidth, layout.CaptureHeight);
        var scaleX = layout.CaptureWidth / (double)_sourceWidth;
        var scaleY = layout.CaptureHeight / (double)_sourceHeight;

        SKRectI ToCapturePixels(SKRectI b) => new(
            (int)Math.Round(b.Left * scaleX), (int)Math.Round(b.Top * scaleY),
            (int)Math.Round(b.Right * scaleX), (int)Math.Round(b.Bottom * scaleY));

        SKRectI? union = null;
        foreach (var (_, det) in moving)
        {
            var px = ToCapturePixels(det.BoundingBox);
            union = union is { } u
                ? new SKRectI(Math.Min(u.Left, px.Left), Math.Min(u.Top, px.Top),
                    Math.Max(u.Right, px.Right), Math.Max(u.Bottom, px.Bottom))
                : px;
        }
        if (union is not { } unionRect || unionRect.Width < 2 || unionRect.Height < 2) return;

        // nv12 for the built-in GPU-preprocessed path, BGRA for the external backend (which has no
        // nv12 path). Both get the same operator-configured margin (Detection.SnapshotMarginPercent):
        // Nv12Ops.CropToWebp computes its own margined rect internally from the raw union, so it
        // takes marginFraction directly; the BGRA branch has no such internal step (CropRectToWebp
        // just clamps whatever rect it's given), so it must be margined here first — this used to be
        // skipped entirely in slice mode, which is why an external/SideGlance snapshot in Slice mode
        // came out cropped to the bare detection-box union with no context at all, tighter than the
        // non-sliced path's already-tighter-than-nv12 12% margin. No whole-frame guard — see
        // TrySubFrameSnapshot for why covering every moving object wins over a tighter single-object
        // crop.
        var marginFraction = Math.Clamp(_request.SnapshotMarginPercent, 0, 100) / 100.0;
        var clamped = ClampTo(unionRect, content);
        var (mcx, mcy, mcw, mch) = SnapshotImageCapture.ComputeCropRect(
            clamped.Left / (double)layout.CaptureWidth, clamped.Top / (double)layout.CaptureHeight,
            clamped.Width / (double)layout.CaptureWidth, clamped.Height / (double)layout.CaptureHeight,
            layout.CaptureWidth, layout.CaptureHeight, marginFraction);
        var bgraCrop = ClampTo(new SKRectI(mcx, mcy, mcx + mcw, mcy + mch), content);
        var image = _frameIsNv12
            ? Nv12Ops.CropToWebp(frame, layout.CaptureWidth, layout.CaptureHeight, clamped, EagerCropWebpQuality, marginFraction)
            : BgraOps.CropRectToWebp(frame, layout.CaptureWidth, layout.CaptureHeight, bgraCrop, EagerCropWebpQuality);
        if (image is null) return;

        _ = PostEagerCropAsync(nowUtc, image);
        PromoteAuthoritativeBest(moving, nowUtc, frameScore);
    }

    /// <summary>After an eager crop is posted for <paramref name="nowUtc"/>, makes that frame the
    /// authoritative snapshot for every label with a moving detection in it — all their spans point
    /// at the one composite image, and each carries a box from this same frame so an overlay lines
    /// up. Unconditional (not "only if this label's own view improved"): the whole trigger already
    /// decided this frame frames the moving set better than what was staged. When a label has
    /// several moving instances this frame, its largest confidence*area box represents it. Boxes
    /// stored normalized 0-1 in _sourceWidth/_sourceHeight space, matching every other BestFrame.</summary>
    private void PromoteAuthoritativeBest(
        List<(string Label, YoloDotNet.Models.ObjectDetection Detection)> moving, DateTime nowUtc, CompositeFrameScore frameScore)
    {
        double NormArea(SKRectI b) => Math.Clamp(
            (b.Width / (double)_sourceWidth) * (b.Height / (double)_sourceHeight), 0.0, 1.0);

        foreach (var group in moving.GroupBy(m => m.Label, StringComparer.OrdinalIgnoreCase))
        {
            // Face-locked: the person keeps the frame their face was seen in (DrainFaceSnapshots).
            if (_personFaceSnapshot is not null && string.Equals(group.Key, PersonLabel, StringComparison.OrdinalIgnoreCase))
                continue;
            var det = group
                .OrderByDescending(m => MovementClassifier.Score(m.Detection.Confidence, NormArea(m.Detection.BoundingBox)))
                .First().Detection;
            var b = det.BoundingBox;
            _authoritativeBestByLabel[group.Key] = new BestFrame(nowUtc,
                b.Left / (double)_sourceWidth, b.Top / (double)_sourceHeight,
                b.Width / (double)_sourceWidth, b.Height / (double)_sourceHeight,
                det.Confidence);
        }

        _stagedSnapshotScore = frameScore;
    }

    /// <summary>Takes the face worker's queued face snapshots: each one that beats the open person
    /// span's current face (recognized over unknown, then quality) is shipped as an eager crop and
    /// becomes the person label's authoritative best frame, face-locking it. A snapshot arriving after
    /// the person span closed is dropped. True when the person's snapshot changed.</summary>
    private bool DrainFaceSnapshots()
    {
        var changed = false;
        while (_faceSnapshots.TryDequeue(out var snapshot))
        {
            if (!_hysteresisByLabel.TryGetValue(PersonLabel, out var hysteresis) || !hysteresis.IsActive) continue;
            if (!snapshot.Score.Beats(_personFaceSnapshot)) continue;

            _personFaceSnapshot = snapshot.Score;
            _ = PostEagerCropAsync(snapshot.AtUtc, snapshot.Image);
            var box = snapshot.PersonBox;
            _authoritativeBestByLabel[PersonLabel] = new BestFrame(snapshot.AtUtc, box.X, box.Y, box.W, box.H, snapshot.Confidence);
            changed = true;
        }
        return changed;
    }

    /// <summary>Whether a detection coming into view may be hidden track <paramref name="hiddenId"/>
    /// (ByteTracker step 4c, which has already checked it lies ahead on its line): the track was
    /// really moving, by the movement rules, not just a box that drifted; the same kind of object;
    /// and, when both can be told, a matching color.</summary>
    private bool CanRejoin(int hiddenId, YoloDotNet.Models.ObjectDetection detection, byte[] frame, DateTime nowUtc)
    {
        if (!_lastMovingAtByTrack.TryGetValue(hiddenId, out var movedAt) || nowUtc - movedAt > RejoinNeedsMovementWithin)
            return false;
        var hiddenLabel = _labelArbiter.LabelOf(hiddenId);
        var category = CocoCategoryMap.Resolve(detection.Label?.Name ?? "object");
        if (hiddenLabel is not null && !string.Equals(CocoCategoryMap.Resolve(hiddenLabel), category, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!_request.ClassifyColors || _frameMonochrome || _objects.ColorOf(hiddenId) is not { } hiddenColor) return true;
        return ObjectColorClassifier.CouldBeSameColor(hiddenColor, ClassifyColors(frame, detection.BoundingBox, category).Primary);
    }

    /// <summary>Colors of one detection, read from the frame buffer the model just ran on. The box is
    /// in source-pixel space; it's mapped into the buffer the same way the eager snapshot crop maps
    /// it (slice capture scale, or the letterbox/stretch network geometry). Never throws — a failure
    /// just means no colors for this frame.</summary>
    private ObjectColorResult ClassifyColors(byte[] frame, SKRectI sourceBox, string category)
    {
        if (_frameMonochrome) return new ObjectColorResult(null, null, null);
        try
        {
            var (pixels, rect) = MapToFrameBuffer(frame, sourceBox);
            return ObjectColorClassifier.Classify(pixels, rect, category);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Color classification failed for camera {Camera}.", _request.DisplayName);
            return new ObjectColorResult(null, null, null);
        }
    }

    private bool IsFrameMonochrome(byte[] frame)
    {
        try
        {
            if (_sliceLayout is { } layout)
            {
                var pixels = new FramePixels(frame, layout.CaptureWidth, layout.CaptureHeight, _frameIsNv12);
                return ObjectColorClassifier.IsMonochrome(pixels, new PixelRect(0, 0, layout.CaptureWidth, layout.CaptureHeight));
            }
            var c = _profile.ContentRect;
            return ObjectColorClassifier.IsMonochrome(
                new FramePixels(frame, _profile.NetworkWidth, _profile.NetworkHeight, _frameIsNv12),
                new PixelRect(c.Left, c.Top, c.Right, c.Bottom));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Monochrome check failed for camera {Camera}.", _request.DisplayName);
            return false;
        }
    }

    private (FramePixels Pixels, PixelRect Rect) MapToFrameBuffer(byte[] frame, SKRectI b)
    {
        if (_sliceLayout is { } layout)
        {
            var sx = layout.CaptureWidth / (double)_sourceWidth;
            var sy = layout.CaptureHeight / (double)_sourceHeight;
            return (new FramePixels(frame, layout.CaptureWidth, layout.CaptureHeight, _frameIsNv12),
                new PixelRect((int)Math.Round(b.Left * sx), (int)Math.Round(b.Top * sy),
                    (int)Math.Round(b.Right * sx), (int)Math.Round(b.Bottom * sy)));
        }
        var (x0, y0, x1, y1) = _profile.NormalizedSourceToNetworkPixels(
            b.Left / (double)_profile.SourceWidth, b.Top / (double)_profile.SourceHeight,
            b.Right / (double)_profile.SourceWidth, b.Bottom / (double)_profile.SourceHeight);
        return (new FramePixels(frame, _profile.NetworkWidth, _profile.NetworkHeight, _frameIsNv12),
            new PixelRect(x0, y0, x1, y1));
    }

    /// <summary>Intersects a rect with <paramref name="bounds"/> — the codebase hand-rolls rect math
    /// rather than depend on a particular SkiaSharp helper surface.</summary>
    private static SKRectI ClampTo(SKRectI r, SKRectI bounds) => new(
        Math.Max(r.Left, bounds.Left), Math.Max(r.Top, bounds.Top),
        Math.Min(r.Right, bounds.Right), Math.Min(r.Bottom, bounds.Bottom));

    private void UpdateBestFrameForLabel(string label, YoloDotNet.Models.ObjectDetection detection, int frameWidth, int frameHeight, DateTime nowUtc)
    {
        if (frameWidth <= 0 || frameHeight <= 0) return;

        var box = detection.BoundingBox;
        var x = box.Left / (double)frameWidth;
        var y = box.Top / (double)frameHeight;
        var w = box.Width / (double)frameWidth;
        var h = box.Height / (double)frameHeight;
        var normalizedArea = Math.Clamp(w * h, 0.0, 1.0);
        var frame = new BestFrame(nowUtc, x, y, w, h, detection.Confidence);
        _bestFrames.Observe(label, frame, normalizedArea, detection.Confidence);
    }

    private MotionHysteresis GetOrCreateHysteresis(string label)
    {
        if (!_hysteresisByLabel.TryGetValue(label, out var hysteresis))
        {
            // Zero startAfter: ByteTrack's own two-stage association plus its "confirmed only after
            // a second corroborating frame" activation rule already provide the "is this real"
            // gating a startAfter debounce exists for elsewhere. endAfter is NOT zero, unlike that —
            // a zero grace period closed a label's span on the very first quiet frame, so a single
            // missed/occluded detection (or a track dipping into Idle for a moment before resuming
            // Moving) reopened a brand-new span/snapshot instead of continuing the one already in
            // progress. IdleTimeoutSeconds gives real slack to absorb that flicker while still
            // finalizing the snapshot once the object is genuinely gone or has settled into Idle.
            hysteresis = new MotionHysteresis(startAfter: TimeSpan.Zero, endAfter: TimeSpan.FromSeconds(_request.IdleTimeoutSeconds));
            _hysteresisByLabel[label] = hysteresis;
        }
        return hysteresis;
    }

    /// <summary>Reports one span. <paramref name="spanClosed"/> is true when the span has genuinely
    /// ended (hysteresis just closed it, or a shutdown Flush forced it) versus a mid-span checkpoint
    /// of one still in progress — only a real close resets this label's best-frame candidates, so a
    /// checkpoint doesn't throw away bookkeeping the span itself is still going to need.</summary>
    private void EnqueueReport(MotionSpanResult span, string label, string category, bool spanClosed = true)
    {
        // A1: a pass G eager crop's own box, if this span got one, is authoritative for the
        // snapshot — it has a matching eager crop already staged on the node. Otherwise fall back to
        // the continuous pass's own best frame: prefer the normal-sized candidate; an oversized one
        // (see LabelBestFrameTracker's own doc comment) only stands in when nothing normal-sized was
        // ever seen for this span.
        BestFrame? best = _authoritativeBestByLabel.TryGetValue(label, out var authoritative)
            ? authoritative
            : _bestFrames.GetBest(label);
        // "x2" / "x3" badge: peak distinct moving instances of this label over the span, floored at
        // 1 so a checkpoint fired before the first count is recorded still reports a sane value.
        var movingCount = Math.Max(1, _peakMovingCountByLabel.GetValueOrDefault(label));
        _pendingReports.Enqueue(new VisionDetectionReportItem(
            _request.CameraId, span.StartUtc, span.EndUtc, span.PeakScore,
            category, label,
            best?.AtUtc, best?.X, best?.Y, best?.W, best?.H, best?.Confidence, movingCount,
            _objects.ForLabel(label, span.StartUtc)));

        // A closed span is done contributing best-frame candidates — reset so a later, separate
        // span for this same label runs its own fresh contest instead of being handed a stale
        // sighting (a truck that won weeks ago) that could otherwise never lose to a real detection.
        if (spanClosed)
        {
            _bestFrames.Reset(label);
            _authoritativeBestByLabel.Remove(label);
            if (string.Equals(label, PersonLabel, StringComparison.OrdinalIgnoreCase)) _personFaceSnapshot = null;
            _peakMovingCountByLabel.Remove(label);
            _objects.ReleaseFinished(label);
            // Once every co-detected label's span has closed, nothing on screen is described by the
            // staged composite score any more — drop it so a later, separate burst of activity runs
            // its own fresh contest instead of being held to a bar (e.g. a two-object frame) it may
            // never clear. Kept until then, so a track briefly lost mid-span and re-acquired doesn't
            // discard the good crop already staged for it.
            if (_authoritativeBestByLabel.Count == 0) _stagedSnapshotScore = default;
        }
    }

    private DateTime _nextCheckpointUtc = DateTime.UtcNow + CheckpointInterval;

    /// <summary>Reports every span still open, every 15 seconds. Called by the inference loop: the
    /// per-label state is only ever touched from there.</summary>
    private void CheckpointIfDue()
    {
        var now = DateTime.UtcNow;
        if (now < _nextCheckpointUtc) return;
        _nextCheckpointUtc = now + CheckpointInterval;

        foreach (var (label, hysteresis) in _hysteresisByLabel)
        {
            if (hysteresis.CurrentInProgressSpan(now, CheckpointRecency) is { } span)
                EnqueueReport(span, label, CocoCategoryMap.Resolve(label), spanClosed: false);
        }
    }

    private async Task ReportFlushLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(ReportFlushInterval, ct); }
            catch (OperationCanceledException) { break; }

            await FlushPendingReportsAsync(CancellationToken.None);
        }
    }

    private async Task FlushPendingReportsAsync(CancellationToken ct)
    {
        var batch = new List<VisionDetectionReportItem>();
        while (_pendingReports.TryDequeue(out var item)) batch.Add(item);
        if (batch.Count == 0) return;

        var callbackUrl = $"{_request.NodeCallbackBaseUrl.TrimEnd('/')}/detections";
        foreach (var item in batch)
        {
            try
            {
                var response = await _http.PostAsJsonAsync(callbackUrl, item, ct);
                response.EnsureSuccessStatusCode();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to report a detection span for camera {Camera} to Node — will retry.", _request.DisplayName);
                _pendingReports.Enqueue(item);
            }
        }
    }

    // The watch stream is never ffmpeg-probed on the node side, so _request.Width/Height (what
    // InferenceProfile, the ffmpeg scale/pad filter, and every snapshot crop's geometry were built
    // from) can be a stale ONVIF value, the Main-stream aspect as a stand-in, or the 1280x720
    // fallback. VisionSession reports what ffmpeg actually decoded; if its aspect ratio disagrees with
    // what we were started with, this pipeline is feeding the model a squashed frame and every crop
    // comes off that same distorted buffer (a portrait camera set up as landscape is the severe case).
    //
    // Diagnostic only — deliberately. 0.172.0 posted these dimensions back so the node could persist
    // them and restart the watch, and that could not hold: CameraService.ReplaceStreamsAsync
    // overwrites CameraStream.Width/Height from ONVIF on every re-probe (and a re-probe runs on every
    // web app restart), so the correction was reverted and the watch restarted in a loop, discarding
    // this camera's ByteTrack state each cycle. The fix is the camera's own AiDetection.Orientation
    // setting, which lives where a re-probe can't reach it — so all this does now is name it.
    private void OnInputResolutionDetected(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        if (Interlocked.Exchange(ref _streamInfoReported, 1) != 0) return;

        var assumedAspect = (double)_request.Width / _request.Height;
        var actualAspect = (double)width / height;
        var drift = Math.Abs(assumedAspect - actualAspect) / actualAspect;
        if (drift <= 0.02) return; // within 2% — the geometry is close enough, nothing to correct

        _logger.LogWarning(
            "Camera {Camera} (id {CameraId}): AI detection was set up for a {AssumedWidth}x{AssumedHeight} stream but " +
            "ffmpeg is actually decoding {ActualWidth}x{ActualHeight}. The model is running on a distorted " +
            "frame and snapshot crops will look stretched — set this camera's AI detection orientation to " +
            "{Orientation} (Cameras > Edit, or the deployment default on Admin > Settings > Detection).",
            _request.DisplayName, _request.CameraId, _request.Width, _request.Height, width, height,
            height > width ? "Portrait" : "Landscape");
    }

    /// <summary>A person renamed on the server shows the new name on live tracks straight away.</summary>
    private void OnGalleryChanged()
    {
        if (_faceHost is { } host) _objects.RenamePeople(host.Gallery.NameOf);
    }

    /// <summary>The shared decode gave up its face output (see VisionSession.SideOutputUnavailable):
    /// faces get their own stream, as they had before the decode was shared.</summary>
    private void OnSideOutputUnavailable() => _faces?.StartOwnCapture();

    private async Task PostEagerCropAsync(DateTime atUtc, byte[] image)
    {
        try
        {
            var url = $"{_request.NodeCallbackBaseUrl.TrimEnd('/')}/detections/crop";
            var response = await _http.PostAsJsonAsync(url, new VisionDetectionCropItem(_request.CameraId, atUtc, image), _cts.Token);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not ship an eager snapshot crop for camera {Camera} — that span will fall back to the segment-seek crop.", _request.DisplayName);
        }
    }

    /// <summary>Flattens an exception chain to its messages only — same reasoning as Program's own
    /// Describe: what makes an engine-load failure diagnosable is almost always the innermost message
    /// (ONNX Runtime's "which depends on X.dll which is missing" text), and a build failure now lands
    /// only in this log rather than in a /start response body.</summary>
    private static string Flatten(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (!messages.Contains(current.Message)) messages.Add(current.Message);
        }
        return string.Join(" -> ", messages);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try { await _runTask; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Pipeline shutdown task ended with an error (harmless — already stopping).");
        }

        // Close out whatever was still in progress rather than silently dropping it — same
        // shutdown philosophy MotionSession.RunAsync's own FlushAll uses.
        var now = DateTime.UtcNow;
        foreach (var (label, hysteresis) in _hysteresisByLabel)
        {
            if (hysteresis.Flush(now) is { } closed) EnqueueReport(closed, label, CocoCategoryMap.Resolve(label));
        }
        await FlushPendingReportsAsync(CancellationToken.None);

        if (_faceHost is not null) _faceHost.GalleryChanged -= OnGalleryChanged;
        _session.SideOutputUnavailable -= OnSideOutputUnavailable;
        if (_faces is not null) await _faces.DisposeAsync();
        _session.InputResolutionDetected -= OnInputResolutionDetected;
        _cts.Dispose();
        _slot.Dispose();
        // After the face worker and the session, the two things that use it.
        _faceSlot?.Dispose();
        _engine?.Dispose();
        Volatile.Write(ref _disposed, true);
        Interlocked.Exchange(ref _replacementEngine, null)?.Dispose();
    }
}

/// <summary>See <see cref="CameraDetectionPipeline.GetInferenceHealth"/>.</summary>
public enum InferenceHealth
{
    /// <summary>No local engine yet (still building, build failed, or the external HTTP backend), or
    /// no frames arriving to judge by.</summary>
    NotApplicable,
    Healthy,
    /// <summary>Frames are arriving but none has made it through inference for the stall window.</summary>
    Stalled
}
