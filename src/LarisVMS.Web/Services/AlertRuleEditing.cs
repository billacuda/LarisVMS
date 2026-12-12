using LarisVMS.Core.Localization;
using Microsoft.EntityFrameworkCore;
using LarisVMS.Core;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Enums;
using LarisVMS.Core.Interfaces;
using LarisVMS.Infrastructure.Data;

namespace LarisVMS.Web.Services;

/// <summary>What either rule editor submits — the admin's (Admin/Alerts/Edit) and a user's own
/// (My notifications). SpeedThreshold is in the display unit; ScheduleDays empty = every day.</summary>
public sealed record AlertRuleInput(
    string Name, bool IsEnabled, AlertConditionType ConditionType, Guid? CameraId, Guid? NodeId,
    int ThresholdPercent, int CooldownMinutes,
    string? CategoryFilter, string? LabelFilter, string? ColorFilter, Guid? ZoneId, double SpeedThreshold,
    IReadOnlyCollection<DayOfWeek> ScheduleDays, TimeOnly? ScheduleStart, TimeOnly? ScheduleEnd, string? TimeZoneId,
    /// <summary>FaceRecognized only: the people it fires for; empty = anyone named.</summary>
    IReadOnlyCollection<Guid>? PersonIds = null);

/// <summary>Validation and field mapping shared by both rule editors, so a personal notification
/// and an admin's alert rule follow exactly the same rules.</summary>
public static class AlertRuleEditing
{
    public static bool IsDetection(AlertConditionType t) => t is AlertConditionType.ObjectDetected or AlertConditionType.SpeedOver;

    /// <summary>Face alerts: an unknown person, or a named one.</summary>
    public static bool IsFace(AlertConditionType t) => t is AlertConditionType.FaceUnknown or AlertConditionType.FaceRecognized;

    /// <summary>Evaluated as events arrive (detections, motion, faces): these take a zone and a schedule.</summary>
    public static bool IsEventDriven(AlertConditionType t) => IsDetection(t) || IsFace(t) || t == AlertConditionType.MotionDetected;

    public static bool IsEvidenceLock(AlertConditionType t) => t is AlertConditionType.EvidenceLockExpiringSoon or AlertConditionType.EvidenceLockRemoved;

    public static bool IsNodeCondition(AlertConditionType t)
        => t is AlertConditionType.NodeOffline or AlertConditionType.NodeStorageLow or AlertConditionType.NodeFailoverActivated;

    /// <summary>Types whose scope is "a camera, a node's cameras, or every camera".</summary>
    public static bool HasCameraScope(AlertConditionType t) => IsEventDriven(t) || IsEvidenceLock(t);

    /// <summary>Null when the input is valid, otherwise a message for the form.</summary>
    public static async Task<string?> ValidateAsync(ApplicationDbContext db, AlertRuleInput i, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(i.Name)) return Loc.T("server.alertRuleEditing.enterAName");
        if (i.CooldownMinutes < 1) return Loc.T("server.alertRuleEditing.cooldownMustBeAtLeast");

        var error = i.ConditionType switch
        {
            AlertConditionType.CameraNotReporting when i.CameraId is null => Loc.T("server.alertRuleEditing.chooseCamera"),
            _ when IsNodeCondition(i.ConditionType) && i.NodeId is null => Loc.T("server.alertRuleEditing.chooseNode"),
            AlertConditionType.NodeStorageLow when i.ThresholdPercent is < 1 or > 99 => Loc.T("server.alertRuleEditing.thresholdRange"),
            AlertConditionType.SpeedOver when i.SpeedThreshold is <= 0 or > 400 => Loc.T("server.alertRuleEditing.speedAboveZero"),
            _ when IsEventDriven(i.ConditionType) && i.ZoneId is not null && i.CameraId is null => Loc.T("server.alertRuleEditing.zoneNeedsCamera"),
            _ when IsEventDriven(i.ConditionType) && (i.ScheduleStart is null) != (i.ScheduleEnd is null) => Loc.T("server.alertRuleEditing.startAndEnd"),
            _ when IsDetection(i.ConditionType) && !string.IsNullOrWhiteSpace(i.ColorFilter) && !ObjectColors.IsKnown(i.ColorFilter) => Loc.T("server.alertRuleEditing.chooseColor"),
            _ => null,
        };
        if (error is null && IsEventDriven(i.ConditionType) && i.ZoneId is { } zoneId
            && !await db.Zones.AnyAsync(z => z.Id == zoneId && z.CameraId == i.CameraId, ct))
            error = Loc.T("server.alertRuleEditing.zoneNotOnCamera");
        // Motion carries the zone that saw it, and only server motion zones see motion.
        if (error is null && i.ConditionType == AlertConditionType.MotionDetected && i.ZoneId is { } motionZoneId
            && !await db.Zones.AnyAsync(z => z.Id == motionZoneId && z.Kind == ZoneKind.ServerMotion, ct))
            error = Loc.T("server.alertRuleEditing.chooseMotionZone");
        return error;
    }

    public static async Task ApplyAsync(AlertRule rule, AlertRuleInput i, ISettingsResolver settings, string? modifiedBy, CancellationToken ct)
    {
        var detection = IsDetection(i.ConditionType);
        var eventDriven = IsEventDriven(i.ConditionType);
        var cameraScoped = HasCameraScope(i.ConditionType);

        rule.Name = i.Name.Trim();
        rule.IsEnabled = i.IsEnabled;
        rule.ConditionType = i.ConditionType;
        rule.CameraId = i.ConditionType == AlertConditionType.CameraNotReporting || cameraScoped ? i.CameraId : null;
        // Node conditions need a node; camera-scoped types may limit to a node when no camera is chosen.
        rule.NodeId = IsNodeCondition(i.ConditionType) || (cameraScoped && i.CameraId is null) ? i.NodeId : null;
        rule.ThresholdPercent = i.ConditionType == AlertConditionType.NodeStorageLow ? i.ThresholdPercent : null;
        rule.CooldownMinutes = i.CooldownMinutes;
        rule.CategoryFilter = detection ? NullIfBlank(i.CategoryFilter) : null;
        rule.LabelFilter = detection ? NullIfBlank(i.LabelFilter)?.ToLowerInvariant() : null;
        rule.ColorFilter = detection ? ObjectColors.Find(i.ColorFilter)?.Name : null;
        rule.ZoneId = eventDriven && i.CameraId is not null ? i.ZoneId : null;
        rule.SpeedThresholdKph = i.ConditionType == AlertConditionType.SpeedOver
            ? Math.Round(SpeedUnits.ToKph(i.SpeedThreshold, await settings.GetAsync(SpeedUnits.SettingKey, SpeedUnits.Default, ct: ct)), 2)
            : null;
        var dayFlags = i.ScheduleDays.Distinct().Aggregate(DayOfWeekFlags.None, (acc, d) => acc | DayFlag(d));
        rule.ScheduleDays = eventDriven && dayFlags is not (DayOfWeekFlags.None or DayOfWeekFlags.All) ? dayFlags : null;
        rule.ScheduleStart = eventDriven && i.ScheduleStart != i.ScheduleEnd ? i.ScheduleStart : null;
        rule.ScheduleEnd = eventDriven && i.ScheduleStart != i.ScheduleEnd ? i.ScheduleEnd : null;
        // Only a zone the server knows is stored; anything else falls back to the server's own time.
        rule.TimeZoneId = eventDriven && DetectionAlertMatcher.ResolveTimeZone(i.TimeZoneId) is not null ? i.TimeZoneId : null;
        rule.LastModifiedAt = DateTime.UtcNow;
        rule.LastModifiedBy = modifiedBy;
    }

    /// <summary>A "known person" rule's people: replaced with the ones chosen (that still exist, after
    /// any merge). Every other type keeps none. Call after <see cref="ApplyAsync"/>, before saving.</summary>
    public static async Task ApplyPeopleAsync(ApplicationDbContext db, AlertRule rule, AlertRuleInput i, CancellationToken ct)
    {
        if (db.Entry(rule).State != EntityState.Added) await db.Entry(rule).Collection(r => r.People).LoadAsync(ct);
        var wanted = new HashSet<Guid>();
        if (i.ConditionType == AlertConditionType.FaceRecognized && i.PersonIds is { Count: > 0 } ids)
        {
            var redirects = await db.PersonMergeRedirects.AsNoTracking().Where(r => ids.Contains(r.OldPersonId))
                .ToDictionaryAsync(r => r.OldPersonId, r => r.NewPersonId, ct);
            var resolved = ids.Select(id => redirects.GetValueOrDefault(id, id)).Distinct().ToList();
            wanted = (await db.People.AsNoTracking().Where(p => resolved.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct)).ToHashSet();
        }
        rule.People.RemoveAll(p => !wanted.Contains(p.PersonId));
        foreach (var id in wanted.Where(id => rule.People.All(p => p.PersonId != id)))
            rule.People.Add(new AlertRulePerson { AlertRuleId = rule.Id, PersonId = id });
    }

    public static List<DayOfWeek> DaysOf(DayOfWeekFlags? days)
        => days is { } d and not DayOfWeekFlags.None ? Enum.GetValues<DayOfWeek>().Where(x => d.HasFlag(DayFlag(x))).ToList() : [];

    /// <summary>A one-line summary for lists: "Animal · Back yard · 22:00–06:00 · Mon, Tue".</summary>
    public static string Describe(AlertRule r, IReadOnlyDictionary<Guid, string> cameraNames, IReadOnlyDictionary<Guid, string> nodeNames)
    {
        var parts = new List<string> { NotificationSettings.LabelOf(r.ConditionType) };
        if (!string.IsNullOrEmpty(r.LabelFilter)) parts.Add(r.LabelFilter);
        else if (!string.IsNullOrEmpty(r.CategoryFilter)) parts.Add(r.CategoryFilter);
        if (!string.IsNullOrEmpty(r.ColorFilter)) parts.Add(ObjectColors.Display(r.ColorFilter));
        if (r.CameraId is { } c) parts.Add(cameraNames.GetValueOrDefault(c) ?? Loc.T("common.deletedCamera"));
        else if (r.NodeId is { } n)
        {
            var nodeName = nodeNames.GetValueOrDefault(n) ?? Loc.T("common.deletedNode");
            parts.Add(IsNodeCondition(r.ConditionType) ? nodeName : Loc.T("common.camerasOnNode", new { node = nodeName }));
        }
        else if (HasCameraScope(r.ConditionType)) parts.Add(Loc.T("common.allCameras"));
        if (r.ScheduleStart is { } s && r.ScheduleEnd is { } e) parts.Add($"{s:HH\\:mm}–{e:HH\\:mm}");
        if (r.ScheduleDays is { } days and not DayOfWeekFlags.None)
            parts.Add(string.Join(", ", DaysOf(days).Select(d => System.Globalization.CultureInfo.CurrentUICulture.DateTimeFormat.GetAbbreviatedDayName(d))));
        return string.Join(" · ", parts);
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DayOfWeekFlags DayFlag(DayOfWeek d) => (DayOfWeekFlags)(1 << (int)d);
}
