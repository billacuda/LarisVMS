using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using LarisVMS.Core.Localization;
using LarisVMS.Core;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Enums;
using LarisVMS.Core.Interfaces;
using LarisVMS.Infrastructure.Data;

namespace LarisVMS.Infrastructure.Services;

/// <summary>Activity heatmaps for one camera or all of them.
///
/// Counts come from two places: finished hours already rolled up into ActivityHourlyCount (built once
/// by ActivityRollupService and kept long after the footage — and MotionSpan rows — are gone), plus
/// the hours since the rollup watermark, counted live from MotionSpan. The rolled-up part only changes
/// when the watermark moves (hourly), so it's cached until then: a repeat load costs one small live
/// query for the latest hour or two.</summary>
public class ActivityService(ApplicationDbContext db, ActivityRollupService rollup, IMemoryCache cache,
    SpeedRollupService? speedRollup = null) : IActivityService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(2);

    public async Task<ActivityHeatmapDto?> GetHeatmapAsync(Guid? cameraId, IReadOnlySet<Guid>? accessible, string? range, string? view,
        IReadOnlyList<string>? selection, CancellationToken ct = default)
    {
        range = ActivityHeatmapBuilder.NormalizeRange(range);
        var now = DateTime.UtcNow;
        var from = ActivityRollupService.FloorHour(now - ActivityHeatmapBuilder.RangeSpan(range));

        string name;
        TimeZoneInfo zone;
        IReadOnlyCollection<Guid>? cameraIds;
        if (cameraId is { } id)
        {
            if (accessible is not null && !accessible.Contains(id)) return null;
            var camera = await db.Cameras.AsNoTracking().Where(c => c.Id == id).Select(c => new { c.Name, c.TimeZoneId }).FirstOrDefaultAsync(ct);
            if (camera is null) return null;
            name = camera.Name;
            zone = ResolveZone(camera.TimeZoneId);
            cameraIds = [id];
        }
        else
        {
            // All cameras: every camera this viewer can review, in the server's time zone (the
            // cameras may each have their own).
            name = Loc.T("common.allCameras");
            zone = TimeZoneInfo.Local;
            cameraIds = accessible;
        }

        var watermark = await rollup.GetWatermarkAsync(ct);
        var historyEnd = watermark is { } w && w > from ? (w < now ? w : now) : from;

        var counts = new List<ActivityHourCount>();
        if (historyEnd > from) counts.AddRange(await HistoryAsync(cameraIds, from, historyEnd, watermark, ct));
        var tail = await ActivityRollupService.CountSpansAsync(db, cameraIds, historyEnd, now, ct);
        counts.AddRange(tail.GroupBy(t => (t.HourUtc, t.Group, t.Label))
            .Select(g => new ActivityHourCount(g.Key.HourUtc, g.Key.Group, g.Key.Label, g.Sum(x => x.Count))));

        return ActivityHeatmapBuilder.Build(cameraId ?? Guid.Empty, name, zone, range, now, counts, selection,
            CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek, view);
    }

    public async Task<SceneHeatDto?> GetSceneHeatAsync(Guid cameraId, IReadOnlySet<Guid>? accessible, string? range, string? source,
        IReadOnlyList<string>? categories, int? fromHour, int? toHour, CancellationToken ct = default)
    {
        if (accessible is not null && !accessible.Contains(cameraId)) return null;
        var camera = await db.Cameras.AsNoTracking().Where(c => c.Id == cameraId)
            .Select(c => new { c.Name, c.TimeZoneId, c.ServerMotionEnabled, c.MotionRegionMode, c.MotionGridSize }).FirstOrDefaultAsync(ct);
        if (camera is null) return null;

        range = ActivityHeatmapBuilder.NormalizeRange(range);
        var motion = string.Equals(source, "motion", StringComparison.OrdinalIgnoreCase);
        var heatSource = motion ? SceneHeatSource.Motion : SceneHeatSource.Objects;
        var now = DateTime.UtcNow;
        var from = ActivityRollupService.FloorHour(now - ActivityHeatmapBuilder.RangeSpan(range));
        var zone = ResolveZone(camera.TimeZoneId);
        var wanted = categories is { Count: > 0 } ? new HashSet<string>(categories, StringComparer.OrdinalIgnoreCase) : null;

        // After a reset (the camera was moved), only what came after it: stored hours from the next
        // full hour, and the not-yet-rolled-up tail from the moment of the reset.
        var resetUtc = await ResetTimeAsync(cameraId, ct);
        var storedFrom = resetUtc is { } r && CeilHour(r) > from ? CeilHour(r) : from;
        var rows = await db.SceneHeatHourlies.AsNoTracking()
            .Where(s => s.CameraId == cameraId && s.Source == heatSource && s.HourUtc >= storedFrom)
            .ToListAsync(ct);
        if (!motion)
        {
            // The hours since the last rollup, straight from the objects' paths.
            var watermark = await new SceneHeatRollupService(db).GetWatermarkAsync(ct) ?? from;
            var tailFrom = watermark > from ? watermark : from;
            if (resetUtc is { } reset && reset > tailFrom) tailFrom = reset;
            rows.RemoveAll(r => r.HourUtc >= tailFrom);
            rows.AddRange(await SceneHeatRollupService.AggregateAsync(db, [cameraId], tailFrom, now, ct));
        }

        var (cols, gridRows) = motion
            ? (camera.MotionGridSize, camera.MotionGridSize)
            : await SceneHeatRollupService.GridShapeAsync(db, cameraId, ct);
        var sums = new long[cols * gridRows];
        foreach (var row in rows)
        {
            if (wanted is not null && !wanted.Contains(row.Label)) continue;
            if (!InHours(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(row.HourUtc, DateTimeKind.Utc), zone).Hour, fromHour, toHour)) continue;
            SceneHeat.AddCellsResampled(row.Cells, row.Cols, row.Rows, sums, cols, gridRows);
        }

        var max = sums.Length == 0 ? 0 : sums.Max();
        var cells = sums.Select(c => max == 0 ? 0 : (double)c / max).ToArray();
        var motionAvailable = camera.ServerMotionEnabled && camera.MotionRegionMode == MotionRegionMode.Grid;
        return new SceneHeatDto(cameraId, camera.Name, motion ? "motion" : "objects", range, cols, gridRows, cells, max, motionAvailable,
            ResetUtc: resetUtc);
    }

    // ── Faces: activity of named people ─────────────────────────────────────

    public async Task<ActivityHeatmapDto?> GetPersonHeatmapAsync(Guid? cameraId, IReadOnlySet<Guid>? accessible, string? range, string? view,
        IReadOnlyCollection<Guid> personIds, CancellationToken ct = default)
    {
        range = ActivityHeatmapBuilder.NormalizeRange(range);
        var now = DateTime.UtcNow;
        var from = ActivityRollupService.FloorHour(now - ActivityHeatmapBuilder.RangeSpan(range));

        string name;
        TimeZoneInfo zone;
        IReadOnlyCollection<Guid>? cameraIds;
        if (cameraId is { } id)
        {
            if (accessible is not null && !accessible.Contains(id)) return null;
            var camera = await db.Cameras.AsNoTracking().Where(c => c.Id == id).Select(c => new { c.Name, c.TimeZoneId }).FirstOrDefaultAsync(ct);
            if (camera is null) return null;
            (name, zone, cameraIds) = (camera.Name, ResolveZone(camera.TimeZoneId), [id]);
        }
        else
        {
            (name, zone, cameraIds) = (Loc.T("common.allCameras"), TimeZoneInfo.Local, accessible);
        }

        var rows = await PersonRowsAsync(cameraIds, personIds, from, now, ct);
        var names = await db.People.AsNoTracking().Where(p => personIds.Contains(p.Id) && p.Name != null)
            .ToDictionaryAsync(p => p.Id, p => p.Name!, ct);
        // One event type per person, named after them; all of them selected.
        var counts = rows.Where(r => names.ContainsKey(r.PersonId))
            .GroupBy(r => (r.HourUtc, r.PersonId))
            .Select(g => new ActivityHourCount(DateTime.SpecifyKind(g.Key.HourUtc, DateTimeKind.Utc), names[g.Key.PersonId], null, g.Sum(r => r.Count)))
            .ToList();
        return ActivityHeatmapBuilder.Build(cameraId ?? Guid.Empty, name, zone, range, now, counts, [.. names.Values.Distinct()],
            CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek, view);
    }

    public async Task<SceneHeatDto?> GetPersonSceneHeatAsync(Guid cameraId, IReadOnlySet<Guid>? accessible, string? range,
        IReadOnlyCollection<Guid> personIds, int? fromHour, int? toHour, CancellationToken ct = default)
    {
        if (accessible is not null && !accessible.Contains(cameraId)) return null;
        var camera = await db.Cameras.AsNoTracking().Where(c => c.Id == cameraId)
            .Select(c => new { c.Name, c.TimeZoneId, c.ServerMotionEnabled, c.MotionRegionMode }).FirstOrDefaultAsync(ct);
        if (camera is null) return null;
        range = ActivityHeatmapBuilder.NormalizeRange(range);
        var now = DateTime.UtcNow;
        var from = ActivityRollupService.FloorHour(now - ActivityHeatmapBuilder.RangeSpan(range));
        var zone = ResolveZone(camera.TimeZoneId);
        var resetUtc = await ResetTimeAsync(cameraId, ct);
        if (resetUtc is { } r && r > from) from = r;

        var rows = await PersonRowsAsync([cameraId], personIds, from, now, ct);
        var (cols, gridRows) = await SceneHeatRollupService.GridShapeAsync(db, cameraId, ct);
        var sums = new long[cols * gridRows];
        foreach (var row in rows)
        {
            if (!InHours(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(row.HourUtc, DateTimeKind.Utc), zone).Hour, fromHour, toHour)) continue;
            SceneHeat.AddCellsResampled(row.Cells, row.Cols, row.Rows, sums, cols, gridRows);
        }
        var max = sums.Length == 0 ? 0 : sums.Max();
        var cells = sums.Select(c => max == 0 ? 0 : (double)c / max).ToArray();
        var motionAvailable = camera.ServerMotionEnabled && camera.MotionRegionMode == MotionRegionMode.Grid;
        return new SceneHeatDto(cameraId, camera.Name, "objects", range, cols, gridRows, cells, max, motionAvailable, ResetUtc: resetUtc);
    }

    public async Task<PersonPathsDto?> GetPersonPathsAsync(Guid cameraId, IReadOnlySet<Guid>? accessible, string? range,
        IReadOnlyCollection<Guid> personIds, int? fromHour, int? toHour, int max, CancellationToken ct = default)
    {
        if (accessible is not null && !accessible.Contains(cameraId)) return null;
        var camera = await db.Cameras.AsNoTracking().Where(c => c.Id == cameraId).Select(c => new { c.TimeZoneId }).FirstOrDefaultAsync(ct);
        if (camera is null) return null;
        range = ActivityHeatmapBuilder.NormalizeRange(range);
        var now = DateTime.UtcNow;
        var from = now - ActivityHeatmapBuilder.RangeSpan(range);
        var zone = ResolveZone(camera.TimeZoneId);
        max = Math.Clamp(max, 1, 2000);

        // Copied into PersonPath by the hourly rollup, so they outlast the footage; the hours since,
        // straight from the faces' tracked objects.
        var synced = await new PersonActivityRollupService(db).GetPathsWatermarkAsync(ct) ?? from;
        var tailFrom = synced > from ? synced : from;
        var take = max * 2 + 1;
        var rows = await db.Faces.AsNoTracking()
            .Where(f => f.CameraId == cameraId && f.PersonId != null && personIds.Contains(f.PersonId.Value) && f.Person!.Name != null
                && f.AtUtc >= tailFrom && f.DetectedObject != null && f.DetectedObject.Path != null)
            .OrderByDescending(f => f.AtUtc)
            .Take(take)
            .Select(f => new { PersonId = f.PersonId!.Value, Name = f.Person!.Name!, f.AtUtc, Path = f.DetectedObject!.Path! })
            .ToListAsync(ct);
        if (rows.Count < take)
        {
            rows.AddRange(await db.PersonPaths.AsNoTracking()
                .Where(p => p.CameraId == cameraId && personIds.Contains(p.PersonId) && p.AtUtc >= from && p.AtUtc < tailFrom)
                .Join(db.People.Where(x => x.Name != null), p => p.PersonId, x => x.Id, (p, x) => new { p.PersonId, Name = x.Name!, p.AtUtc, p.Path })
                .OrderByDescending(p => p.AtUtc)
                .Take(take - rows.Count)
                .ToListAsync(ct));
        }
        var inHours = rows.Where(r => InHours(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.AtUtc, DateTimeKind.Utc), zone).Hour, fromHour, toHour)).ToList();
        var paths = inHours.Take(max)
            .Select(r => new PersonPathDto(r.PersonId, r.Name, DateTime.SpecifyKind(r.AtUtc, DateTimeKind.Utc),
                [.. SceneHeat.ParsePath(r.Path).Select(p => new[] { p.X, p.Y })]))
            .Where(p => p.Points.Count >= 2)
            .ToList();
        return new PersonPathsDto(cameraId, paths, inHours.Count > max || rows.Count > max * 2);
    }

    /// <summary>Rolled-up person rows from <paramref name="fromUtc"/>, plus the hours since the rollup,
    /// counted live from the faces.</summary>
    private async Task<List<PersonActivityHourly>> PersonRowsAsync(IReadOnlyCollection<Guid>? cameraIds, IReadOnlyCollection<Guid> personIds,
        DateTime fromUtc, DateTime nowUtc, CancellationToken ct)
    {
        var watermark = await new PersonActivityRollupService(db).GetWatermarkAsync(ct) ?? fromUtc;
        var tailFrom = watermark > fromUtc ? watermark : fromUtc;
        var history = db.PersonActivityHourly.AsNoTracking()
            .Where(r => personIds.Contains(r.PersonId) && r.HourUtc >= fromUtc && r.HourUtc < tailFrom);
        if (cameraIds is not null) history = history.Where(r => cameraIds.Contains(r.CameraId));
        var rows = await history.ToListAsync(ct);
        rows.AddRange(await PersonActivityRollupService.AggregateAsync(db, cameraIds, personIds, tailFrom, nowUtc, ct));
        return rows;
    }

    private async Task<DateTime?> ResetTimeAsync(Guid cameraId, CancellationToken ct)
    {
        var raw = await db.SettingOverrides.AsNoTracking()
            .Where(o => o.Scope == SettingScope.Camera && o.ScopeId == cameraId && o.Key == SceneHeat.ResetSettingKey)
            .Select(o => o.Value).FirstOrDefaultAsync(ct);
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
    }

    private static DateTime CeilHour(DateTime utc)
    {
        var floor = ActivityRollupService.FloorHour(utc);
        return floor == utc ? floor : floor.AddHours(1);
    }

    /// <summary>Whether a local hour is in [from, to) — wrapping past midnight when from is after to
    /// (22 to 6 is the night). No bounds means every hour.</summary>
    internal static bool InHours(int hour, int? fromHour, int? toHour)
    {
        if (fromHour is not { } f || toHour is not { } t || f == t) return true;
        return f < t ? hour >= f && hour < t : hour >= f || hour < t;
    }

    public async Task<SpeedHeatmapDto?> GetSpeedHeatmapAsync(Guid? cameraId, IReadOnlySet<Guid>? accessible, string? range, string? view,
        string? metric, IReadOnlyList<string>? trapIds, CancellationToken ct = default)
    {
        range = ActivityHeatmapBuilder.NormalizeRange(range);
        var now = DateTime.UtcNow;
        var from = ActivityRollupService.FloorHour(now - ActivityHeatmapBuilder.RangeSpan(range));

        string name;
        TimeZoneInfo zone;
        IReadOnlyCollection<Guid>? cameraIds;
        if (cameraId is { } id)
        {
            if (accessible is not null && !accessible.Contains(id)) return null;
            var camera = await db.Cameras.AsNoTracking().Where(c => c.Id == id).Select(c => new { c.Name, c.TimeZoneId }).FirstOrDefaultAsync(ct);
            if (camera is null) return null;
            name = camera.Name;
            zone = ResolveZone(camera.TimeZoneId);
            cameraIds = [id];
        }
        else
        {
            name = Loc.T("common.allCameras");
            zone = TimeZoneInfo.Local;
            cameraIds = accessible;
        }

        var watermark = await (speedRollup ?? new SpeedRollupService(db)).GetWatermarkAsync(ct);
        var historyEnd = watermark is { } w && w > from ? (w < now ? w : now) : from;

        var stats = new List<SpeedHourStat>();
        if (historyEnd > from)
        {
            var history = db.SpeedHourlyStats.AsNoTracking().Where(s => s.HourUtc >= from && s.HourUtc < historyEnd);
            if (cameraIds is not null) history = history.Where(s => cameraIds.Contains(s.CameraId));
            var rows = await history
                .GroupBy(s => new { s.HourUtc, s.SpeedTrapId, s.Label })
                .Select(g => new { g.Key.HourUtc, g.Key.SpeedTrapId, g.Key.Label, Count = g.Sum(s => s.Count), Sum = g.Sum(s => s.SumKph), Max = g.Max(s => s.MaxKph), Over = g.Sum(s => s.OverLimitCount) })
                .ToListAsync(ct);
            stats.AddRange(rows.Select(r => new SpeedHourStat(DateTime.SpecifyKind(r.HourUtc, DateTimeKind.Utc), r.SpeedTrapId, r.Label, r.Count, r.Sum, r.Max, r.Over)));
        }
        var tail = await SpeedRollupService.AggregateAsync(db, cameraIds, historyEnd, now, ct);
        stats.AddRange(tail.GroupBy(t => (t.HourUtc, t.SpeedTrapId, t.Label)).Select(g => new SpeedHourStat(
            g.Key.HourUtc, g.Key.SpeedTrapId, g.Key.Label, g.Sum(x => x.Count), g.Sum(x => x.SumKph), g.Max(x => x.MaxKph), g.Sum(x => x.OverLimitCount))));

        // The traps on offer: this camera's, or every accessible camera's (named "Camera · Trap").
        var trapQuery = db.SpeedTraps.AsNoTracking();
        if (cameraIds is not null) trapQuery = trapQuery.Where(t => cameraIds.Contains(t.CameraId));
        var trapRows = await trapQuery.Select(t => new { t.Id, t.Name, t.SpeedLimitKph, CameraName = t.Camera.Name }).ToListAsync(ct);
        var traps = trapRows.ToDictionary(t => t.Id,
            t => (cameraId is null ? $"{t.CameraName} · {t.Name}" : t.Name, t.SpeedLimitKph));

        var unit = await db.Settings.AsNoTracking().Where(s => s.Key == LarisVMS.Core.SpeedUnits.SettingKey).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return SpeedHeatmapBuilder.Build(cameraId ?? Guid.Empty, name, zone, range, now, stats, traps, trapIds, metric, unit,
            CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek, view);
    }

    /// <summary>Rolled-up hours in [fromUtc, toUtc), summed across the cameras in SQL — the
    /// all-cameras heatmap returns hours × types rows no matter how many cameras there are. Cached
    /// until the watermark moves.</summary>
    private async Task<List<ActivityHourCount>> HistoryAsync(IReadOnlyCollection<Guid>? cameraIds, DateTime fromUtc, DateTime toUtc,
        DateTime? watermark, CancellationToken ct)
    {
        var scope = cameraIds is null ? "all" : string.Join(',', cameraIds.OrderBy(g => g));
        var key = $"activity-history:{scope.GetHashCode()}:{scope.Length}:{fromUtc:o}:{toUtc:o}:{watermark:o}";
        if (cache.TryGetValue(key, out List<ActivityHourCount>? hit) && hit is not null) return hit;

        var query = db.ActivityHourlyCounts.AsNoTracking().Where(a => a.HourUtc >= fromUtc && a.HourUtc < toUtc);
        if (cameraIds is not null) query = query.Where(a => cameraIds.Contains(a.CameraId));
        var rows = await query
            .GroupBy(a => new { a.HourUtc, a.Group, a.Label })
            .Select(g => new { g.Key.HourUtc, g.Key.Group, g.Key.Label, Count = g.Sum(a => a.Count) })
            .ToListAsync(ct);

        var result = rows.Select(r => new ActivityHourCount(DateTime.SpecifyKind(r.HourUtc, DateTimeKind.Utc), r.Group, r.Label, r.Count)).ToList();
        cache.Set(key, result, CacheTtl);
        return result;
    }

    /// <summary>The camera's own classes, folded into the same groups AI detection uses.</summary>
    internal static string GroupOf(DetectionKind kind) => kind switch
    {
        DetectionKind.Human or DetectionKind.Face => "Human",
        DetectionKind.Vehicle => "Vehicle",
        DetectionKind.Animal => "Animal",
        _ => "Object",
    };

    /// <summary>The camera's configured zone when it has one, otherwise the server's — the same zone
    /// every other server-rendered time on the site uses.</summary>
    internal static TimeZoneInfo ResolveZone(string? timeZoneId) =>
        !string.IsNullOrWhiteSpace(timeZoneId) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var zone) ? zone : TimeZoneInfo.Local;
}
