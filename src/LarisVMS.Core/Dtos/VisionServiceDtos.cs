namespace LarisVMS.Core.Dtos;

// Wire DTOs for the localhost-only control channel between LarisVMS.Node and its sibling
// LarisVMS.Vision.Service process (object detection plan decisions 2/3). Shared via Core, the same
// way NodeDtos.cs shares the Node<->Web protocol, so neither side needs to reference the other:
// LarisVMS.Node references LarisVMS.Core directly, and LarisVMS.Vision.Service gets it transitively
// through LarisVMS.Vision — LarisVMS.Node never references LarisVMS.Vision itself (see decision 3's
// "never the reverse" reasoning; the whole point of the sibling-process split is keeping Node's own
// publish footprint free of the GPU/ONNX Runtime native dependencies Vision carries).
//
// Both processes are on the same machine and the channel is bound to localhost only — this is not
// a public API surface, and carries no bearer-secret auth of its own (the OS's own loopback
// isolation is the trust boundary, same reasoning ffmpeg's own stdio pipes already rely on
// throughout this codebase).

/// <summary>Node -&gt; Vision Service: start (or replace, if this camera is already running with a
/// different configuration) watching one camera. Carries everything Vision Service needs for this
/// camera — RTSP URI, decode settings, detection thresholds, and where to report back — rather than
/// Vision Service reading any of it from its own local config, since all of it (unlike the model
/// path and accelerator, which really are facts about this specific machine) is either per-camera
/// or resolved centrally by the server.</summary>
public record VisionStartCameraRequest(
    Guid CameraId,
    /// <summary>The camera's Sub stream RTSP URI, already credential-injected — the same shape
    /// ReconcileMotion/ReconcileLiveSub already build for MotionSession/SubLiveSession.</summary>
    string RtspUri,
    /// <summary>Detection/hardware-acceleration overhaul, pass 1: this camera's own real Sub-stream
    /// resolution (from CameraStream.Width/Height, the ffmpeg-probed ground truth — see
    /// RecordingSession.TryParseVideoStreamLine's own doc comment for why that beats ONVIF's
    /// advertised value), falling back to 1280x720 if not yet probed. Before this pass these were a
    /// single fixed *decode target* shared by every camera regardless of its own aspect ratio
    /// (NodeConfigResponse.AiDetectionWidth/Height, now retired) — squashing a portrait or panoramic
    /// camera into whatever that global resolution's own aspect happened to be, before D-FINE's own
    /// 640x640 stretch squashed it a second time. Now purely an input to
    /// LarisVMS.Vision.Inference.InferenceProfile, which derives the actual ffmpeg decode target
    /// (always exactly its own NetworkWidth/NetworkHeight) from these plus AspectMode below.
    /// The watch stream is never ffmpeg-probed node-side, so this can start out wrong (a stale ONVIF
    /// value, or the Main-stream aspect as a stand-in, or the 1280x720 fallback) — a camera that
    /// misreports its shape outright is corrected by the operator-set AiDetection.Orientation the
    /// node applies before building this request (see LarisVMS.Node.DetectionOrientation), and
    /// VisionSession warns when what ffmpeg actually decodes still disagrees.</summary>
    int Width,
    int Height,
    /// <summary>ffmpeg -hwaccel value for VisionSession's own GPU-hybrid decode, e.g. "cuda" — see
    /// VisionSession.StartFfmpeg. Independent of which ONNX Runtime execution provider Vision Service
    /// resolved for inference (VisionBackendResolver) — decode acceleration and inference
    /// acceleration are two separate GPU usages.</summary>
    string? HardwareAcceleration,
    double Confidence,
    double Iou,
    /// <summary>Object detection plan decision 7's ReportIdleDetections — whether an Idle track
    /// ever reaches Node's /detections endpoint at all. Never affects the live snapshot
    /// (GET /cameras/{id}/detections), which always includes every currently-tracked object
    /// regardless of this setting — see decision 6's Moving/Idle live-overlay toggles.</summary>
    bool ReportIdleDetections,
    /// <summary>How long (MotionHysteresis's endAfter) a label's span stays open after motion stops
    /// before actually closing — see NodeConfigResponse.AiIdleTimeoutSeconds's own doc comment for
    /// why this needs to be non-zero.</summary>
    int IdleTimeoutSeconds,
    /// <summary>The DetectionModelFamily enum name (e.g. "DFine") this camera's pipeline should
    /// load — always already resolved to a concrete family by the time it reaches here (Node's own
    /// DetectionModelSelection.Choose runs Auto/accelerator resolution before this request is
    /// built; Vision Service never sees "Auto").</summary>
    string ModelFamily,
    /// <summary>The DFineWeights enum name (e.g. "Obj2Coco") — only meaningful when ModelFamily is
    /// "DFine", carried unconditionally the same way HardwareAcceleration is always present even
    /// though only some accelerators use every one of its fields.</summary>
    string DFineWeights,
    /// <summary>Where this Vision Service instance should POST closed/checkpointed detection spans
    /// back to, e.g. "http://127.0.0.1:{nodePort}" — Node's own localhost-only control port. Told
    /// to Vision Service rather than assumed/hardcoded so neither side has a second place to keep a
    /// port number in sync.</summary>
    string NodeCallbackBaseUrl,
    /// <summary>Detection/hardware-acceleration overhaul, pass 1: the AspectMode enum name (e.g.
    /// "Letterbox") — node-scoped like ModelFamily/DFineWeights (Setting + SettingOverride(Scope.Node),
    /// resolved on NodeConfigResponse.AspectMode before this request is built), not per-camera: one
    /// choice governs how every camera on a node fits its own aspect into D-FINE's square input.
    /// Defaults to "Letterbox" so an older, not-yet-updated node build's deserialization (were this
    /// ever read node-side, which it isn't — Vision Service parses it directly) lands on the safer of
    /// the two implemented values rather than today's stretch-and-distort behavior.</summary>
    string AspectMode = "Letterbox",
    /// <summary>Detection.GpuPreprocessing (pass 4a) — node-scoped. When true, ffmpeg emits packed
    /// nv12 and DFineEngine merges an nv12→normalized-tensor head into the model so colour conversion
    /// + normalize run on the accelerator instead of a CPU pixel loop. Vendor-neutral. Off by default.
    /// Ignored for a YOLOX pipeline (no YOLOX preprocess head yet — CameraDetectionPipeline forces
    /// BGRA frames + CPU pack).</summary>
    bool GpuPreprocessing = false,
    /// <summary>The YoloXSize enum name (Nano/Tiny/S/M/L/X) — only meaningful when ModelFamily is
    /// "YoloX"; selects which ONNX the Vision Service fetches (via the node's model proxy) and its
    /// square network input size (416 for Nano/Tiny, 640 otherwise). Appended so NodeWorker's
    /// positional construction stays stable; defaults "S".</summary>
    string YoloXSize = "S",
    /// <summary>Already-resolved <c>fps=</c> value for VisionSession's ffmpeg filter chain — Node
    /// computes it from Detection.MaxFps and the Sub stream's own probed rate, sending 0 whenever the
    /// stream is already at or below the cap (so a slow camera is never frame-*duplicated* up to the
    /// target). 0 = no fps filter.</summary>
    int DecodeFpsCap = 0,
    /// <summary>This camera's operator-facing name, carried purely so the Vision Service's own log
    /// can say "Vision[Driveway]" instead of "Vision[2d970617-cb4f-4866-9ffc-7f3d773def04]". Nothing
    /// keys off it — <see cref="CameraId"/> remains the only identity — so a stale name after a
    /// rename is a cosmetic staleness that corrects itself on the next pipeline restart, and it is
    /// deliberately NOT part of NodeWorker's restart signature (renaming a camera should not tear
    /// down and rebuild its detection engine).
    ///
    /// Blank when an older node build talks to a newer Vision Service; every consumer falls back to
    /// the short camera id, so the log degrades to something still readable rather than to "[]".</summary>
    string CameraName = "",
    /// <summary>Detection.DFineTensorRtMode resolved for this node ("Off" / "FP32" / "FP16") — only
    /// acted on for a D-FINE pipeline. Blank means "an older node that doesn't send it": CameraPipeline
    /// Manager then falls back to the machine-local Vision:DFineTensorRtMode. FP32 forces the TensorRT
    /// precision to FP32 on the plain model; Off (or unrecognised) keeps D-FINE on plain CUDA. FP16
    /// would use a mixed-precision <c>*.fp16.onnx</c> model — none is producible yet, so the manager
    /// transparently downgrades FP16 to FP32 (with a warning) unless such a file is bundled. Appended
    /// so NodeWorker's positional construction stays stable.</summary>
    string DFineTensorRtMode = "",
    /// <summary>Detection.SnapshotMotionAccuracy (global) — when true (the default) a label's span
    /// is finalized promptly once its object leaves frame (no instance classified Moving for
    /// <see cref="DepartureGraceSeconds"/>) rather than being held open the full
    /// <see cref="IdleTimeoutSeconds"/>, so a later unrelated object of the same type doesn't merge
    /// into it. False restores the older behaviour. Appended so NodeWorker's positional construction
    /// stays stable; defaults true so an older node build's request still gets the improved
    /// behaviour. (The raw-detection-box jitter rejection this once also governed is now its own
    /// per-camera <see cref="RejectMotionJitter"/>.)</summary>
    bool SnapshotMotionAccuracy = true,
    /// <summary>Detection.RejectMotionJitter (Camera → Node → Global) — when true the movement
    /// classifier uses smoothed-endpoint net displacement plus an absolute pixel floor
    /// (<see cref="MotionJitterPixels"/>) so a stationary vehicle whose detection box wobbles
    /// frame-to-frame stops flickering to Moving. Off by default: on a noisier model it has also
    /// suppressed genuinely slow movers, so it is opt-in per camera. Appended so NodeWorker's
    /// positional construction stays stable; defaults false = today's classifier.</summary>
    bool RejectMotionJitter = false,
    /// <summary>Detection.MotionJitterPixels (Camera → Node → Global, 1-15) — the absolute
    /// centroid-travel floor, in pixels, the jitter-rejection path requires before a track counts
    /// as Moving. Only acted on when <see cref="RejectMotionJitter"/> is true. Appended for stable
    /// positional construction; defaults 3 (the previous hard-coded value).</summary>
    int MotionJitterPixels = 3,
    /// <summary>Detection.DepartureGraceSeconds (global, 1-10) — how long a span with no instance
    /// classified Moving is held before <see cref="SnapshotMotionAccuracy"/>'s early-finalize
    /// flushes it as "the object left". Appended for stable positional construction; defaults 5
    /// (the previous hard-coded value).</summary>
    int DepartureGraceSeconds = 5,
    /// <summary>Detection.Backend (node-scoped) — "BuiltIn" (default) runs a bundled ONNX model on
    /// the local accelerator; "ExternalHttp" runs no local model at all and POSTs each frame to the
    /// service at <see cref="ExternalInferenceUrl"/> instead (<see cref="LarisVMS.Vision"/>'s
    /// HttpDetectionEngine). Blank/unrecognized = "BuiltIn". Part of NodeWorker's restart signature.
    /// Appended so NodeWorker's positional construction stays stable.</summary>
    string DetectionBackend = "BuiltIn",
    /// <summary>The external inference service's base URL including port, e.g.
    /// <c>http://192.168.1.50:8080</c> — only meaningful when <see cref="DetectionBackend"/> is
    /// "ExternalHttp". HttpDetectionEngine appends <c>/v1/detect?model={ExternalInferenceModel}</c>.
    /// Blank when the built-in backend is in use.</summary>
    string ExternalInferenceUrl = "",
    /// <summary>The model selector passed as <c>?model=</c> to the external service (its own
    /// <c>GET /v1/models</c> names them) — only meaningful when <see cref="DetectionBackend"/> is
    /// "ExternalHttp".</summary>
    string ExternalInferenceModel = "",
    /// <summary>The external model's square input size (from its <c>/v1/models</c>), which sizes the
    /// ffmpeg capture buffer and the InferenceProfile/SliceLayout geometry — the external analogue of
    /// D-FINE's fixed 640 / YOLOX's per-size value. A positive multiple of 32; defaults 640.</summary>
    int ExternalInferenceInputSize = 640,
    /// <summary>Sent as <c>Authorization: Bearer {key}</c> on every request to the external service —
    /// SideGlance (and anything else bound to non-loopback) rejects an unauthenticated request with
    /// 401. Blank when the service needs no auth (a loopback-bound instance) or the built-in backend
    /// is in use. Appended last so NodeWorker's positional construction stays stable.</summary>
    string ExternalInferenceApiKey = "",
    /// <summary>Detection.SnapshotMarginPercent (global, 0-100) — see
    /// <c>NodeConfigResponse.SnapshotMarginPercent</c>'s own doc comment for the full rationale.
    /// Read fresh by <c>CameraDetectionPipeline.TrySubFrameSnapshot</c> on every eager crop; carried
    /// here (rather than resolved once and baked into <c>InferenceProfile</c>) purely so a change
    /// restarts the pipeline the same consistent way every other Detection.* setting in this record
    /// does. Appended last so NodeWorker's positional construction stays stable; defaults 12 = the
    /// previous hard-coded value.</summary>
    int SnapshotMarginPercent = 12,
    /// <summary>Detection.ExternalInferenceTransport — see
    /// <c>NodeConfigResponse.ExternalInferenceTransport</c>'s own doc comment. Only meaningful when
    /// <see cref="DetectionBackend"/> is "ExternalHttp"; parsed by <c>CameraDetectionPipeline</c>
    /// right alongside <see cref="DetectionBackend"/> itself, not here — kept a raw string through
    /// the whole node → Vision Service pipe the same way <see cref="DetectionBackend"/> is. Appended
    /// last so NodeWorker's positional construction stays stable; defaults "Auto" so an older node
    /// build keeps today's JPEG transport.</summary>
    string ExternalInferenceTransport = "Auto",
    /// <summary>The model name a model-agnostic ("Custom") pipeline should load — see
    /// <c>NodeConfigResponse.LocalModelName</c>'s own doc comment. Only meaningful when
    /// <see cref="ModelFamily"/> is "Custom". Appended last so NodeWorker's positional construction
    /// stays stable; blank default means an older node never sends this and Vision Service simply
    /// never sees a "Custom" ModelFamily from it.</summary>
    string LocalModelName = "",
    /// <summary>This camera's enabled speed traps. Null or empty = no speed measurement. Part of
    /// NodeWorker's restart signature (redrawing a trap restarts the pipeline, which only resets
    /// tracking). Appended last so NodeWorker's positional construction stays stable.</summary>
    List<VisionSpeedTrapDto>? SpeedTraps = null,
    /// <summary>Detection.ColorClassification (global, default on) — whether each tracked object's
    /// colors are classified from its best frame. Appended last; defaults true.</summary>
    bool ClassifyColors = true,
    /// <summary>Detection.MovementMode for this camera: "Standard" (default) or "Legacy" (the
    /// pre-0.218 rule, tuned by <see cref="RejectMotionJitter"/>). Part of NodeWorker's restart
    /// signature. Appended last.</summary>
    string MovementMode = "Standard",
    /// <summary>Detection.MovementSensitivity for this camera: "Low", "Normal" (default), or "High".
    /// Only Standard mode uses it. Part of NodeWorker's restart signature. Appended last.</summary>
    string MovementSensitivity = "Normal",
    /// <summary>Detection.MovingObjects: which kinds of object can count as moving (see
    /// CocoCategoryMap.ParseMovingObjects). Anything else is only ever reported idle. Part of
    /// NodeWorker's restart signature. Appended last.</summary>
    string MovingObjects = CocoCategoryMap.DefaultMovingObjects,
    /// <summary>Detection.IgnoredObjects for this camera: kinds of object dropped right after
    /// inference, so they never get tracked, boxed, snapshotted, or stored (see
    /// CocoCategoryMap.ParseIgnoredObjects). Empty = ignore nothing. Part of NodeWorker's restart
    /// signature. Appended last.</summary>
    string IgnoredObjects = "",
    /// <summary>Faces.Enabled for this camera: look for faces on tracked people and recognize them.
    /// Off by default. The rest of the Face* fields only matter when it's on. Part of NodeWorker's
    /// restart signature. Appended last.</summary>
    bool FaceDetection = false,
    /// <summary>Faces.Confidence (0-1): the face detector's own minimum score. Default 0.75.</summary>
    double FaceConfidence = 0.75,
    /// <summary>Faces.MinRecognitionPx: the smallest face height, in pixels of the face capture, that
    /// is kept at all. Smaller faces are ignored.</summary>
    int FaceMinRecognitionPx = 40,
    /// <summary>Faces.DetectorModel: "yunet" (built in) or the name of a drop-in in models/faces.</summary>
    string FaceDetectorModel = "yunet",
    /// <summary>Faces.EmbedderModel: "auraface" (built in) or the name of a drop-in in models/faces.</summary>
    string FaceEmbedderModel = "auraface",
    /// <summary>Faces.MatchThreshold: the cosine similarity at which a face counts as a named person.</summary>
    double FaceMatchThreshold = 0.45,
    /// <summary>The most the long edge, in pixels, of the separate frames faces are cut from may be
    /// (the detection frames are only about 640 px across, too small for faces past a few metres).
    /// The stream is never scaled up, so this default means the camera's own resolution: a 4K
    /// camera's faces get twice the pixels they would at 1920.</summary>
    int FaceCaptureLongEdge = 8192,
    /// <summary>Faces.MinClarity (percent): the least FaceQuality.Score a face needs to be kept;
    /// blurry, side-on, and barely detected faces are ignored. Appended last.</summary>
    int FaceMinClarity = 35)
{
    /// <summary>What this camera should be called in a log line. The operator's own name when there
    /// is one, otherwise the first block of the camera id — short enough to scan a column of, and
    /// still greppable against the full id, which every pipeline logs once at startup and on every
    /// failure. Never the bare full GUID: 36 characters of it prefixed onto every cadence line was
    /// the readability complaint this exists to answer.</summary>
    public string DisplayName =>
        string.IsNullOrWhiteSpace(CameraName) ? CameraId.ToString()[..8] : CameraName.Trim();
}

/// <summary>One speed trap as Vision needs it: gate A and gate B as line segments in normalized
/// 0-1 frame coordinates (the camera's own source frame, same space as every box), plus the
/// real-world distance between them. Built by NodeService from SpeedTrap.GatesJson.</summary>
public record VisionSpeedTrapDto(Guid Id,
    double AX1, double AY1, double AX2, double AY2,
    double BX1, double BY1, double BX2, double BY2,
    double DistanceMeters,
    /// <summary>SpeedTrapGates.AToB / BToA to time only one way; AnyDirection (the default, and what
    /// an older server sends) times both.</summary>
    string Direction = SpeedTrapGates.AnyDirection);

/// <summary>One tracked object inside a <see cref="VisionDetectionReportItem"/> span — see
/// LarisVMS.Core.Entities.DetectedObject, which this maps onto one-to-one. Box is the object's own
/// best frame, normalized 0-1. Colors are <see cref="LarisVMS.Core.ObjectColors"/> names, null when
/// unknown (IR/monochrome, too small, or classification off); Upper/Lower only for people.</summary>
public record VisionDetectedObjectItem(
    int TrackId,
    string Label,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    DateTime? BestFrameAtUtc,
    double? X, double? Y, double? W, double? H,
    double? Confidence,
    string? PrimaryColor = null,
    string? UpperColor = null,
    string? LowerColor = null,
    double? SpeedKph = null,
    Guid? SpeedTrapId = null,
    /// <summary>When the object crossed the trap's second gate. Null from an older Vision build.</summary>
    DateTime? SpeedMeasuredAtUtc = null,
    /// <summary>Where the object went while moving: box centres as SceneHeat.FormatPath text. Feeds
    /// the scene heatmap. Null when it never moved, or from an older Vision build.</summary>
    string? Path = null,
    /// <summary>The person's best face while it was tracked, when face detection is on for the
    /// camera. Null for other objects, when no face was seen, and from an older Vision build.</summary>
    VisionFaceItem? Face = null);

/// <summary>The single best face of one tracked person (see LarisVMS.Core.Entities.Face). Box is
/// normalized 0-1 in the camera's frame. Embedding is null when the face was too small to recognize.
/// PersonId is the node's live match against the gallery it was last sent; the server checks it again.
/// UnknownConfirmed: the face was recognized at least three times (or the person left) and matched
/// nobody, which is what an "unknown person" alert waits for.</summary>
public record VisionFaceItem(
    DateTime AtUtc,
    double X, double Y, double W, double H,
    double DetectorScore,
    double Quality,
    float[]? Embedding,
    string? EmbeddingModel,
    /// <summary>WebP, about 160 px on the long edge.</summary>
    byte[]? Thumbnail,
    Guid? PersonId,
    double? MatchScore,
    int Looks,
    bool UnknownConfirmed,
    /// <summary>The embedding's length before it was normalized: short for something the
    /// recognizer can't see a face in. Null from a Vision Service that predates it.</summary>
    float? EmbeddingNorm = null);

/// <summary>Node -&gt; Vision Service (POST /faces/gallery): every named person the server recognizes,
/// with their reference embeddings (base64 of little-endian float32). Replaces the previous gallery.</summary>
public record VisionFaceGallery(string Version, string EmbeddingModel, List<VisionFaceGalleryPerson> People);

public record VisionFaceGalleryPerson(Guid PersonId, string Name, List<string> Embeddings);

/// <summary>Node -&gt; Vision Service: stop watching a camera (disabled, reassigned, or the node is
/// shutting down this camera's session).</summary>
public record VisionStopCameraRequest(Guid CameraId);

/// <summary>Node -&gt; Vision Service (POST /log-level): the deployment-wide minimum log level, pushed
/// whenever the Logging.Level setting changes so the sibling process follows it without a restart.</summary>
public record LogLevelRequest(string Level);

/// <summary>Vision Service -&gt; Node (POST /detections): one closed or checkpointed AI-detection
/// span. Deliberately shaped to map directly onto MotionSpanReportItem's own AI-detection fields —
/// NodeWorker just folds this straight into its existing _pendingMotionSpans/
/// FlushMotionSpansAsync pipeline, unchanged, the same way it already does for every other
/// detection source (ServerMotion, CameraEvent, Integration).</summary>
public record VisionDetectionReportItem(
    Guid CameraId,
    DateTime StartUtc,
    DateTime EndUtc,
    double Score,
    /// <summary>The resolved category name (CocoCategoryMap.Resolve's output, e.g. "Vehicle") —
    /// Vision Service never assigns a color or database Id; NodeService.RecordMotionSpansAsync's
    /// find-or-create is still the sole place a DetectedObjectCategory row is ever created.</summary>
    string DetectedObjectCategory,
    /// <summary>The specific raw class name (e.g. "car"), exactly as YoloDotNet reported it.</summary>
    string DetectedObjectLabel,
    DateTime? BestFrameAtUtc,
    double? BestBoxX,
    double? BestBoxY,
    double? BestBoxW,
    double? BestBoxH,
    double? BestBoxConfidence,
    /// <summary>Peak number of distinct tracks of this label seen moving in a single frame over the
    /// span's life — surfaced as the "x2" / "x3" count on the snapshot badge. Because spans are
    /// grouped per label (two trucks passing together are one "truck" span), this is where the
    /// multiplicity that grouping collapses is preserved. Defaults to 1 so an older Vision Service
    /// build that doesn't send it still deserializes to a sensible single-object count.</summary>
    int MovingCount = 1,
    /// <summary>Each tracked object behind this span (capped at 20), with colors and speed. Null
    /// from an older Vision Service build.</summary>
    List<VisionDetectedObjectItem>? Objects = null);

/// <summary>Vision Service -&gt; Node (POST /detections/crop): pass G's eager snapshot, cropped from
/// the exact Sub-stream frame the model ran on the instant a track started Moving — lines up with
/// the detected object far better than a later whole-second seek into the recorded segment can.
/// Node stages it by <see cref="AtUtc"/> ticks under <c>cam-{id}/snapshots/hires/</c>; the
/// /snapshot-image route promotes it into the span-keyed snapshot cache on first view (so
/// retention governs it like any other snapshot). Best-effort — a lost crop just means that span
/// falls back to the segment-seek crop.</summary>
public record VisionDetectionCropItem(Guid CameraId, DateTime AtUtc, byte[] Image);

/// <summary>Node -&gt; Vision Service (GET /cameras/{cameraId}/detections) response: the live,
/// current-instant snapshot for the live-view box overlay (decision 6) — every object Vision
/// Service is currently tracking for this camera, Moving or Idle alike, regardless of
/// ReportIdleDetections (which only ever gates the /detections *report*, never this live read).
/// Deliberately carries no color: Vision Service has no database access at all, the same way Node
/// itself never touches SQL Server directly — LarisVMS.Web's own live-view proxy is what attaches
/// each category's color when it relays this feed on to a browser.
///
/// <see cref="AgeMs"/> is a duration ("how old is this snapshot right now"), not an absolute
/// timestamp — computed entirely on Vision Service's own clock (its capture instant vs. its own
/// current time when this response is built), specifically so the browser never has to compare its
/// own clock against a different machine's. Null only until this camera's pipeline has processed
/// its first frame (see CameraDetectionPipeline.GetLiveSnapshotAtUtc's own doc comment) — the
/// browser's live-view.js falls back to drawing immediately rather than waiting on a delay budget
/// that can never be computed.</summary>
public record VisionLiveDetectionsResponse(Guid CameraId, double? AgeMs, List<VisionLiveDetectionBox> Boxes);

public record VisionLiveDetectionBox(
    int TrackId,
    string Category,
    string Label,
    /// <summary>"Moving" or "Idle" — MovementClassifier.MovementState.ToString().</summary>
    string MovementState,
    /// <summary>Normalized 0-1 against the resolution Vision Service is decoding this camera at
    /// (VisionStartCameraRequest.Width/Height) — the same coordinate space decision 6's live
    /// overlay already expects.</summary>
    double X, double Y, double W, double H,
    double Confidence,
    /// <summary>The track's measured speed in km/h once it has crossed both gates of a speed trap;
    /// null otherwise.</summary>
    double? SpeedKph = null,
    /// <summary>The track's primary color name (ObjectColors), null while unknown.</summary>
    string? Color = null,
    /// <summary>The named person this track was recognized as, when face recognition is on. The web
    /// tier removes these for viewers without the Faces.View permission.</summary>
    Guid? PersonId = null,
    string? PersonName = null,
    /// <summary>The face's own box, normalized 0-1, when a face was seen on this track.</summary>
    double? FaceX = null, double? FaceY = null, double? FaceW = null, double? FaceH = null);
