namespace LarisVMS.Core.Interfaces;

/// <summary>One object inside a <see cref="DetectionEvent"/>, as last recorded. Box is the object's
/// best frame, normalized 0-1.</summary>
public record DetectionEventObject(int TrackId, string Label,
    double? X, double? Y, double? W, double? H,
    string? PrimaryColor, string? UpperColor, string? LowerColor,
    double? SpeedKph, Guid? SpeedTrapId);

/// <summary>An AI-detection span as it stands right after NodeService recorded a report for it —
/// sent on every report (open, checkpoint, close), not just the first, because a color or speed
/// can arrive on a later one. Consumers keep track of what they've already acted on.</summary>
public record DetectionEvent(long SpanId, Guid CameraId, string Category, string Label,
    DateTime StartUtc, DateTime EndUtc,
    double? BoxX, double? BoxY, double? BoxW, double? BoxH, double? Confidence,
    IReadOnlyList<DetectionEventObject> Objects);

/// <summary>A plain motion span (server motion or camera-pushed motion) as it stands right after
/// NodeService recorded a report for it — sent on every report, like DetectionEvent. ZoneId is the
/// server motion zone that saw it; null for camera-pushed motion.</summary>
public record MotionEvent(long SpanId, Guid CameraId, Guid? ZoneId, DateTime StartUtc, DateTime EndUtc);

/// <summary>A face as NodeService just recorded or updated it, for grouping and face alerts. Sent
/// on every report that changes it. NodePersonId / NodeMatchScore are the node's live match;
/// UnknownConfirmed means the node recognized it three times (or the person left) and matched nobody.
/// ObjectX..H is the person's own box, for zone filters. Replay is an old face sent again to be
/// regrouped (re-embedded for a new recognizer): grouped, but never alerted on.</summary>
public record FaceObservation(long FaceId, Guid CameraId, long? SpanId, int TrackId, DateTime AtUtc,
    Guid? NodePersonId, double? NodeMatchScore, bool UnknownConfirmed, bool HasEmbedding,
    double? ObjectX, double? ObjectY, double? ObjectW, double? ObjectH,
    bool Replay = false);

/// <summary>Where NodeService hands each recorded face (FaceClusteringService). Must not block.</summary>
public interface IFaceEventSink
{
    void Publish(FaceObservation face);
}

/// <summary>Where NodeService hands each recorded AI detection and motion span for real-time
/// processing (detection and motion alerts). Must not block: implementations queue and return.</summary>
public interface IDetectionEventSink
{
    void Publish(DetectionEvent detection);

    void PublishMotion(MotionEvent motion);
}
