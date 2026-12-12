namespace LarisVMS.Core.Enums;

/// <summary>What an AlertRule watches for. Deliberately scoped to signals the app already computes
/// somewhere (DashboardService's camera health-freshness/node-online windows, Node's own storage
/// stats) rather than inventing new instrumentation — a rate-based condition like "reconnects per
/// hour" is dropped from this first pass since ReconnectCount is cumulative-since-connect, not a
/// rate, and turning it into one needs delta-tracking state this pass doesn't add.</summary>
public enum AlertConditionType
{
    /// <summary>The camera's Main stream hasn't reported health within DashboardService's own
    /// freshness window — the same condition that drives the Dashboard's "not reporting" count.</summary>
    CameraNotReporting = 0,

    /// <summary>The node hasn't heartbeated within DashboardService's own online window — the same
    /// condition that drives the Dashboard's and Admin/Nodes' own online/offline badge.</summary>
    NodeOffline = 1,

    /// <summary>The node's last-reported free space fraction has dropped below the rule's
    /// ThresholdPercent.</summary>
    NodeStorageLow = 2,

    /// <summary>Recording failover activated for a node (LarisVMS failover plan, phase 3) — a quorum
    /// of voters agreed its service was down, or an admin put it in maintenance, and its cameras
    /// moved to the backup node. Fires once per failover activation, not per tick.</summary>
    NodeFailoverActivated = 3,

    /// <summary>An AI detection matching the rule's filters (category, label, color, zone,
    /// schedule) on the rule's camera, or on any camera when CameraId is null. Event-driven rather
    /// than ticked — DetectionAlertService evaluates each span as it is recorded, so a detection
    /// alerts within seconds. Fires once per detection event; the cooldown then holds it.</summary>
    ObjectDetected = 4,

    /// <summary>An object measured by a speed trap at or above the rule's SpeedThresholdKph, with
    /// the same optional category/label/color/schedule filters as ObjectDetected. Event-driven the
    /// same way.</summary>
    SpeedOver = 5,

    /// <summary>An evidence lock on the rule's camera (or any camera, or a node's cameras) ends
    /// within the next 24 hours. Once per lock: EvidenceLock.ExpiryWarnedAtUtc records it.</summary>
    EvidenceLockExpiringSoon = 6,

    /// <summary>An evidence lock was removed (its footage stays protected for the 24-hour grace
    /// period). Once per removal: EvidenceLock.RemovalNotifiedAtUtc records it.</summary>
    EvidenceLockRemoved = 7,

    /// <summary>Plain motion (server motion or the camera's own motion events, not AI detections or
    /// custom tags) on the rule's camera, a node's cameras, or any camera. With ZoneId, only motion
    /// from that server motion zone. Event-driven like ObjectDetected; once per motion span.</summary>
    MotionDetected = 8,

    /// <summary>A face that matches nobody named: the Vision Service recognized it three times (or
    /// the person left) without a match. Camera scope, zone, and schedule as for ObjectDetected; once
    /// per tracked person, and the cooldown holds the rule.</summary>
    FaceUnknown = 9,

    /// <summary>A named person recognized: one of the rule's people (AlertRulePerson), or anyone named
    /// when it lists none. The cooldown is per person, so two people arriving both alert.</summary>
    FaceRecognized = 10
}

/// <summary>Where an AlertDelivery sends a firing — the team channels an admin sets up on a rule.
/// Notifications to individual users (browser and email) go through AlertSubscription instead,
/// see INotificationService.</summary>
public enum AlertChannel
{
    Email = 0,
    Webhook = 1,
    Ntfy = 2,
    Pushover = 3,
    Slack = 4,
    Teams = 5
}
