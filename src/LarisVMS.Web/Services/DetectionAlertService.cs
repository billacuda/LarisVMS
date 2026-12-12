using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using LarisVMS.Core;
using LarisVMS.Core.Enums;
using LarisVMS.Core.Localization;
using LarisVMS.Core.Interfaces;
using LarisVMS.Infrastructure.Alerts;
using LarisVMS.Infrastructure.Data;

namespace LarisVMS.Web.Services;

/// <summary>
/// Real-time detection and motion alerts (ObjectDetected / SpeedOver / MotionDetected). NodeService
/// publishes every recorded AI-detection and plain motion span here (<see cref="IDetectionEventSink"/>)
/// — on open, each checkpoint and close — and this evaluates them on its own task, so recording never
/// waits on alert delivery.
///
/// A span is reported several times and a color or speed can arrive on a later report, so each rule
/// remembers what it has already handled: (rule, span) for ObjectDetected, (rule, span, track) for
/// SpeedOver, (rule, span) for MotionDetected. Something matched during the cooldown is marked handled too, so it doesn't fire late
/// when the cooldown ends. The memory is in-process; after a restart a still-running span could alert
/// once more, which the persisted cooldown normally holds back.
///
/// Rules are cached and reloaded every 30 s, or straight away after the alert editor saves
/// (<see cref="InvalidateRules"/>).
/// </summary>
public sealed class DetectionAlertService(IServiceScopeFactory scopeFactory, ILogger<DetectionAlertService> logger)
    : BackgroundService, IDetectionEventSink
{
    private static readonly TimeSpan RulesMaxAge = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HandledRetention = TimeSpan.FromHours(3);

    // DetectionEvent or MotionEvent.
    private readonly Channel<object> _queue = Channel.CreateBounded<object>(
        new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private List<DetectionRule> _rules = [];
    private DateTime _rulesLoadedUtc = DateTime.MinValue;
    private volatile bool _rulesStale = true;
    private readonly Dictionary<string, DateTime> _handled = [];
    private DateTime _handledPrunedUtc = DateTime.UtcNow;

    public void Publish(DetectionEvent detection) => _queue.Writer.TryWrite(detection);

    public void PublishMotion(MotionEvent motion) => _queue.Writer.TryWrite(motion);

    /// <summary>A face FaceClusteringService has settled (FaceUnknown / FaceRecognized).</summary>
    public void PublishFace(FaceAlertEvent face) => _queue.Writer.TryWrite(face);

    /// <summary>Reload rules before the next event — called after a rule is saved or deleted.</summary>
    public void InvalidateRules() => _rulesStale = true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    if (item is DetectionEvent detection) await HandleAsync(detection, stoppingToken);
                    else if (item is MotionEvent motion) await HandleMotionAsync(motion, stoppingToken);
                    else if (item is FaceAlertEvent face) await HandleFaceAsync(face, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Alert evaluation failed for span {SpanId}.", item switch
                    {
                        DetectionEvent d => d.SpanId,
                        MotionEvent m => m.SpanId,
                        FaceAlertEvent f => f.SpanId ?? 0,
                        _ => 0,
                    });
                }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task HandleAsync(DetectionEvent e, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_rulesStale || now - _rulesLoadedUtc > RulesMaxAge) await LoadRulesAsync(ct);
        if (_rules.Count == 0) return;
        PruneHandled(now);

        foreach (var rule in _rules)
        {
            if (!DetectionAlertMatcher.MatchesEvent(rule, e)) continue;
            if (!DetectionAlertMatcher.InSchedule(rule, now)) continue;

            if (rule.Condition == AlertConditionType.ObjectDetected)
            {
                var key = $"{rule.Id}:{e.SpanId}";
                if (_handled.ContainsKey(key)) continue;
                var matched = DetectionAlertMatcher.MatchingObjects(rule, e);
                if (matched.Count == 0) continue;
                _handled[key] = now;
                var first = matched[0];
                var count = matched.Count;
                await FireAsync(rule, e.CameraId, null, Details(rule, e, first.Label, null), (camera, _, _) =>
                {
                    var what = DetectionAlertMatcher.Describe(e.Category, e.Label, first);
                    return count > 1
                        ? Loc.T("alerts.detectedSeveral", new { what, camera, count })
                        : Loc.T("alerts.detected", new { what, camera });
                }, now, ct);
            }
            else if (rule.Condition == AlertConditionType.SpeedOver && rule.SpeedThresholdKph is { } threshold)
            {
                var fast = e.Objects
                    .Where(o => o.SpeedKph >= threshold && DetectionAlertMatcher.ObjectPasses(rule, e, o)
                        && !_handled.ContainsKey($"{rule.Id}:{e.SpanId}:{o.TrackId}"))
                    .OrderByDescending(o => o.SpeedKph)
                    .ToList();
                if (fast.Count == 0) continue;
                foreach (var o in fast) _handled[$"{rule.Id}:{e.SpanId}:{o.TrackId}"] = now;
                var top = fast[0];
                await FireAsync(rule, e.CameraId, top.SpeedTrapId, Details(rule, e, top.Label, top.SpeedKph), (camera, units, trap) => Loc.T(trap is null ? "alerts.speeding" : "alerts.speedingAtTrap", new
                {
                    what = DetectionAlertMatcher.Describe(e.Category, e.Label, top),
                    speed = SpeedUnits.Format(top.SpeedKph!.Value, units),
                    camera,
                    trap,
                    limit = SpeedUnits.Format(threshold, units)
                }), now, ct);
            }
        }
    }

    private async Task HandleMotionAsync(MotionEvent m, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_rulesStale || now - _rulesLoadedUtc > RulesMaxAge) await LoadRulesAsync(ct);
        if (_rules.Count == 0) return;
        PruneHandled(now);

        foreach (var rule in _rules)
        {
            if (!DetectionAlertMatcher.MatchesMotion(rule, m)) continue;
            if (!DetectionAlertMatcher.InSchedule(rule, now)) continue;
            var key = $"{rule.Id}:{m.SpanId}";
            if (_handled.ContainsKey(key)) continue;
            _handled[key] = now;
            var zone = rule.MotionZoneName;
            await FireAsync(rule, m.CameraId, null, new AlertEventDetails(rule.Condition, m.CameraId, SpanId: m.SpanId, StartedUtc: m.StartUtc),
                (camera, _, _) => zone is null
                ? Loc.T("alerts.motion", new { camera })
                : Loc.T("alerts.motionInZone", new { camera, zone }), now, ct);
        }
    }

    /// <summary>Face alerts: once per tracked person per rule. "Known person" rules cool down per
    /// person (and camera), so two people arriving together both alert; "unknown person" rules cool
    /// down like any other detection rule.</summary>
    private async Task HandleFaceAsync(FaceAlertEvent f, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_rulesStale || now - _rulesLoadedUtc > RulesMaxAge) await LoadRulesAsync(ct);
        if (_rules.Count == 0) return;
        PruneHandled(now);

        foreach (var rule in _rules)
        {
            if (rule.Condition is not (AlertConditionType.FaceUnknown or AlertConditionType.FaceRecognized)) continue;
            if (!DetectionAlertMatcher.MatchesFace(rule, f)) continue;
            if (!DetectionAlertMatcher.InSchedule(rule, now)) continue;
            var key = $"{rule.Id}:face:{f.SpanId}:{f.TrackId}";
            if (_handled.ContainsKey(key)) continue;
            _handled[key] = now;

            var known = rule.Condition == AlertConditionType.FaceRecognized;
            var details = new AlertEventDetails(rule.Condition, f.CameraId, Category: CocoCategoryMap.Resolve("person"), Label: "person",
                SpanId: f.SpanId, StartedUtc: f.AtUtc, PersonId: known ? f.PersonId : null, PersonName: known ? f.PersonName : null);
            var name = f.PersonName;
            await FireAsync(rule, f.CameraId, null, details,
                (camera, _, _) => known ? Loc.T("alerts.personArrived", new { name, camera }) : Loc.T("alerts.unknownPerson", new { camera }),
                now, ct, cooldownKey: known ? $"{rule.Id}:{f.PersonId}:{f.CameraId}" : null);
        }
    }

    /// <summary>Re-reads the rule (cooldown, deliveries) and fires it if the cooldown allows.
    /// <paramref name="message"/> gets the camera name, the speed units setting and the speed trap's
    /// name (null when there's no trap), and builds the text in the current UI language.</summary>
    private async Task FireAsync(DetectionRule rule, Guid cameraId, Guid? speedTrapId, AlertEventDetails details,
        Func<string, string, string?, string> message, DateTime now, CancellationToken ct, string? cooldownKey = null)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var entity = await db.AlertRules.Include(r => r.Deliveries).FirstOrDefaultAsync(r => r.Id == rule.Id && r.IsEnabled, ct);
        if (entity is null) return;

        // A rule watching one camera keeps its single, persisted cooldown. A rule watching several
        // (a node's cameras, or all of them) cools down per camera, so a detection on one camera
        // doesn't silence the others for the cooldown. A caller's own key (a known person) cools
        // down on its own the same in-process way.
        if (cooldownKey is not null)
        {
            if (!AlertEvaluationPolicy.ShouldFire(_cameraFiredAt.GetValueOrDefault(cooldownKey), now, entity.CooldownMinutes)) return;
            _cameraFiredAt[cooldownKey] = now;
        }
        else if (entity.CameraId is not null)
        {
            if (!AlertEvaluationPolicy.ShouldFire(entity.LastFiredAt, now, entity.CooldownMinutes)) return;
        }
        else
        {
            var cameraKey = $"{rule.Id}:{cameraId}";
            if (!AlertEvaluationPolicy.ShouldFire(_cameraFiredAt.GetValueOrDefault(cameraKey), now, entity.CooldownMinutes)) return;
            _cameraFiredAt[cameraKey] = now;
        }

        // Stamped before dispatching, the same as AlertEvaluatorService: a delivery that throws
        // must not leave the rule able to fire again on the very next detection.
        entity.LastFiredAt = now;
        await db.SaveChangesAsync(ct);

        var cameraRow = await db.Cameras.Where(c => c.Id == cameraId).Select(c => new { c.Name, c.NodeId, NodeName = c.Node != null ? c.Node.Name : null }).FirstOrDefaultAsync(ct);
        var cameraName = cameraRow?.Name ?? Loc.T("common.deletedCamera");
        details = details with { CameraName = cameraRow?.Name, NodeId = cameraRow?.NodeId, NodeName = cameraRow?.NodeName };
        var units = await scope.ServiceProvider.GetRequiredService<ISettingsResolver>()
            .GetAsync(SpeedUnits.SettingKey, SpeedUnits.Default, ct: ct);
        var trapName = speedTrapId is { } trapId
            ? await db.SpeedTraps.Where(t => t.Id == trapId).Select(t => t.Name).FirstOrDefaultAsync(ct)
            : null;
        await AlertEvaluatorService.DispatchAsync(entity, () => message(cameraName, units, trapName),
            scope.ServiceProvider.GetRequiredService<AlertChannelSenderFactory>(),
            scope.ServiceProvider.GetRequiredService<IAuditService>(), logger, ct,
            scope.ServiceProvider.GetRequiredService<INotificationService>(), cameraId,
            $"/Playback?cameraId={cameraId}&atUtc={now:o}", details);
    }

    /// <summary>What a detection alert is about, for the webhook. The label is the matched object's
    /// (or the span's when the object has none).</summary>
    private static AlertEventDetails Details(DetectionRule rule, DetectionEvent e, string? objectLabel, double? speedKph) =>
        new(rule.Condition, e.CameraId, Category: e.Category,
            Label: string.IsNullOrEmpty(objectLabel) ? e.Label : objectLabel,
            SpanId: e.SpanId, StartedUtc: e.StartUtc, SpeedKph: speedKph);

    // Per-camera cooldowns for multi-camera rules: "{ruleId}:{cameraId}" → last fired. In-process,
    // like _handled; after a restart a multi-camera rule may fire once more per camera.
    private readonly Dictionary<string, DateTime?> _cameraFiredAt = [];

    private async Task LoadRulesAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        _rulesStale = false;
        var rules = await db.AlertRules.AsNoTracking()
            .Where(r => r.IsEnabled && (r.ConditionType == AlertConditionType.ObjectDetected || r.ConditionType == AlertConditionType.SpeedOver
                || r.ConditionType == AlertConditionType.MotionDetected
                || r.ConditionType == AlertConditionType.FaceUnknown || r.ConditionType == AlertConditionType.FaceRecognized))
            .ToListAsync(ct);

        var faceRuleIds = rules.Where(r => r.ConditionType == AlertConditionType.FaceRecognized).Select(r => r.Id).ToList();
        var peopleByRule = faceRuleIds.Count == 0
            ? new Dictionary<Guid, HashSet<Guid>>()
            : (await db.AlertRulePeople.AsNoTracking().Where(p => faceRuleIds.Contains(p.AlertRuleId)).ToListAsync(ct))
                .GroupBy(p => p.AlertRuleId).ToDictionary(g => g.Key, g => g.Select(p => p.PersonId).ToHashSet());

        var zoneIds = rules.Where(r => r.ZoneId is not null).Select(r => r.ZoneId!.Value).Distinct().ToList();
        var zoneRows = zoneIds.Count == 0
            ? []
            : await db.Zones.AsNoTracking().Where(z => zoneIds.Contains(z.Id)).Select(z => new { z.Id, z.Name, z.PolygonJson }).ToListAsync(ct);
        var zones = zoneRows.ToDictionary(z => z.Id, z => z.PolygonJson);
        var zoneNames = zoneRows.ToDictionary(z => z.Id, z => z.Name);

        // Node-scoped rules: the node's cameras right now (refreshed with the rules every 30 s).
        var scopeNodeIds = rules.Where(r => r.CameraId is null && r.NodeId is not null).Select(r => r.NodeId!.Value).Distinct().ToList();
        var camerasByNode = scopeNodeIds.Count == 0
            ? new Dictionary<Guid, HashSet<Guid>>()
            : (await db.Cameras.AsNoTracking().Where(c => c.NodeId != null && scopeNodeIds.Contains(c.NodeId.Value))
                    .Select(c => new { c.Id, NodeId = c.NodeId!.Value }).ToListAsync(ct))
                .GroupBy(c => c.NodeId).ToDictionary(g => g.Key, g => g.Select(c => c.Id).ToHashSet());

        _rules = rules.Select(r =>
        {
            // A motion rule's zone is matched by id (the zone that saw the motion), not by polygon.
            var motion = r.ConditionType == AlertConditionType.MotionDetected;
            return new DetectionRule(r.Id, r.Name, r.ConditionType, r.CameraId,
                r.CategoryFilter, r.LabelFilter, r.ColorFilter,
                HasZoneFilter: !motion && r.ZoneId is not null,
                ZonePolygon: !motion && r.ZoneId is { } zid ? DetectionAlertMatcher.ParsePolygon(zones.GetValueOrDefault(zid)) : null,
                r.SpeedThresholdKph, r.ScheduleDays, r.ScheduleStart, r.ScheduleEnd,
                ScopeCameraIds: r.CameraId is null && r.NodeId is { } nodeId ? camerasByNode.GetValueOrDefault(nodeId) ?? [] : null,
                TimeZone: DetectionAlertMatcher.ResolveTimeZone(r.TimeZoneId),
                MotionZoneId: motion ? r.ZoneId : null,
                MotionZoneName: motion && r.ZoneId is { } mzid ? zoneNames.GetValueOrDefault(mzid) ?? Loc.T("common.deletedZone") : null,
                People: peopleByRule.GetValueOrDefault(r.Id));
        }).ToList();
        _rulesLoadedUtc = DateTime.UtcNow;
    }

    private void PruneHandled(DateTime now)
    {
        if (now - _handledPrunedUtc < TimeSpan.FromMinutes(10)) return;
        _handledPrunedUtc = now;
        foreach (var (key, at) in _handled)
        {
            if (now - at > HandledRetention) _handled.Remove(key);
        }
        // Longer than any cooldown an admin would set; an entry past it can't hold anything back.
        foreach (var (key, at) in _cameraFiredAt)
        {
            if (at is null || now - at > TimeSpan.FromDays(2)) _cameraFiredAt.Remove(key);
        }
    }
}
