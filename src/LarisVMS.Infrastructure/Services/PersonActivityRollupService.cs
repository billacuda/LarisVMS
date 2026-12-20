using System.Globalization;
using Microsoft.EntityFrameworkCore;
using LarisVMS.Core;
using LarisVMS.Core.Entities;
using LarisVMS.Infrastructure.Data;

namespace LarisVMS.Infrastructure.Services;

/// <summary>
/// Builds each named person's activity history (PersonActivityHourly): how often they were seen on
/// each camera every hour, and the scene heat of the paths they walked. Faces carry the person; their
/// DetectedObject carries the path. Rolled up hourly like SceneHeatRollupService (watermark plus a
/// 48-hour re-roll), and an hour is redone on its own when faces in it were named, moved, or merged
/// later (FaceHeatDirtyHour) — as long as faces for that hour are still on record; an hour whose
/// faces have all aged out keeps the history it had. Also copies each named face's path into
/// PersonPath, kept in step the same way, so the paths outlast the footage too. Kept as long as
/// Activity.HistoryDays.
/// </summary>
public class PersonActivityRollupService(ApplicationDbContext db)
{
    public const string WatermarkKey = "Faces.PersonActivity.RolledThroughUtc";
    /// <summary>Separate from <see cref="WatermarkKey"/> so an install that already has the history
    /// still copies the paths of every face it has, once.</summary>
    public const string PathsWatermarkKey = "Faces.PersonPaths.SyncedThroughUtc";
    private static readonly TimeSpan Chunk = TimeSpan.FromDays(1);
    private const int DirtyBatch = 500;

    public Task<DateTime?> GetWatermarkAsync(CancellationToken ct = default) => GetTimeAsync(WatermarkKey, ct);

    public Task<DateTime?> GetPathsWatermarkAsync(CancellationToken ct = default) => GetTimeAsync(PathsWatermarkKey, ct);

    private async Task<DateTime?> GetTimeAsync(string key, CancellationToken ct)
    {
        var raw = await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var w)
            ? DateTime.SpecifyKind(w, DateTimeKind.Utc) : null;
    }

    public async Task RollupAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        var through = ActivityRollupService.FloorHour(nowUtc);
        var watermark = await GetWatermarkAsync(ct);
        var pathsWatermark = await GetPathsWatermarkAsync(ct);
        DateTime? oldestFace = null;
        if (watermark is null || pathsWatermark is null)
        {
            var oldest = await db.Faces.AsNoTracking().Where(f => f.PersonId != null)
                .OrderBy(f => f.AtUtc).Select(f => (DateTime?)f.AtUtc).FirstOrDefaultAsync(ct);
            oldestFace = oldest is { } o ? ActivityRollupService.FloorHour(DateTime.SpecifyKind(o, DateTimeKind.Utc)) : through;
        }
        var from = watermark is { } w ? w - ActivityRollupService.ReRollWindow : oldestFace!.Value;
        var pathsFrom = pathsWatermark is { } pw ? pw - ActivityRollupService.ReRollWindow : oldestFace!.Value;

        // Paths older than the heat's re-roll window, the first time (an install that had the history
        // before paths were kept).
        for (var start = pathsFrom; start < from && start < through; start += Chunk)
        {
            var end = Min(start + Chunk, Min(from, through));
            await SyncPathsAsync(start, end, null, ct);
        }
        for (var start = from; start < through; start += Chunk)
        {
            var end = Min(start + Chunk, through);
            await RollChunkAsync(start, end, ct);
            await SyncPathsAsync(start, end, null, ct);
        }
        await RedoDirtyHoursAsync(through, ct);
        await PruneAsync(nowUtc, ct);
        await SetTimeAsync(WatermarkKey, through, ct);
        await SetTimeAsync(PathsWatermarkKey, through, ct);
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    /// <summary>Copies the paths of the faces in a range into PersonPath: added for a face on a named
    /// person, updated when the face moved to someone else, removed when it no longer belongs to a named
    /// person. Rows whose face is gone (aged out with the footage) are left as they are.</summary>
    internal async Task SyncPathsAsync(DateTime fromUtc, DateTime toUtc, Guid? cameraId, CancellationToken ct)
    {
        var faces = db.Faces.AsNoTracking().Where(f => f.AtUtc >= fromUtc && f.AtUtc < toUtc);
        if (cameraId is { } c) faces = faces.Where(f => f.CameraId == c);
        var current = await faces
            .Select(f => new
            {
                f.Id, f.CameraId, f.AtUtc, f.PersonId,
                Named = f.Person != null && f.Person.Name != null,
                Path = f.DetectedObject != null ? f.DetectedObject.Path : null,
            })
            .ToListAsync(ct);
        if (current.Count == 0) return;

        var kept = db.PersonPaths.Where(p => p.AtUtc >= fromUtc && p.AtUtc < toUtc);
        if (cameraId is { } k) kept = kept.Where(p => p.CameraId == k);
        var byFace = (await kept.ToListAsync(ct)).ToDictionary(p => p.FaceId);
        foreach (var f in current)
        {
            var wanted = f is { PersonId: not null, Named: true, Path: not null } && SceneHeat.ParsePath(f.Path).Count >= 2;
            byFace.TryGetValue(f.Id, out var row);
            if (!wanted)
            {
                if (row is not null) db.PersonPaths.Remove(row);
                continue;
            }
            if (row is null)
            {
                db.PersonPaths.Add(new PersonPath
                {
                    FaceId = f.Id, CameraId = f.CameraId, PersonId = f.PersonId!.Value,
                    AtUtc = DateTime.SpecifyKind(f.AtUtc, DateTimeKind.Utc), Path = f.Path!,
                });
            }
            else
            {
                row.PersonId = f.PersonId!.Value;
                row.Path = f.Path!;
            }
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Replaces a chunk's rows with what the faces say now, but never with less for an
    /// hour/camera/person (faces only age out; a smaller count means footage was deleted).</summary>
    private async Task RollChunkAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var computed = await AggregateAsync(db, null, null, fromUtc, toUtc, ct);
        if (computed.Count == 0) return;
        var existing = await db.PersonActivityHourly.Where(r => r.HourUtc >= fromUtc && r.HourUtc < toUtc).ToListAsync(ct);
        var byKey = existing.ToDictionary(r => (r.CameraId, r.HourUtc, r.PersonId));
        foreach (var row in computed)
        {
            if (byKey.TryGetValue((row.CameraId, row.HourUtc, row.PersonId), out var current))
            {
                if (row.Count <= current.Count) continue;
                (current.Count, current.Cols, current.Rows, current.Cells) = (row.Count, row.Cols, row.Rows, row.Cells);
            }
            else
            {
                db.PersonActivityHourly.Add(row);
            }
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Hours whose faces changed person after they were rolled up: redone from scratch.</summary>
    private async Task RedoDirtyHoursAsync(DateTime through, CancellationToken ct)
    {
        var dirty = await db.FaceHeatDirtyHours.Where(d => d.HourUtc < through).OrderBy(d => d.Id).Take(DirtyBatch).ToListAsync(ct);
        foreach (var hour in dirty)
        {
            var start = DateTime.SpecifyKind(hour.HourUtc, DateTimeKind.Utc);
            var end = start.AddHours(1);
            var anyFaces = await db.Faces.AnyAsync(f => f.CameraId == hour.CameraId && f.AtUtc >= start && f.AtUtc < end, ct);
            if (anyFaces)
            {
                var computed = await AggregateAsync(db, [hour.CameraId], null, start, end, ct);
                await db.PersonActivityHourly.Where(r => r.CameraId == hour.CameraId && r.HourUtc == start).ExecuteDeleteAsync(ct);
                db.PersonActivityHourly.AddRange(computed);
                await db.SaveChangesAsync(ct);
                await SyncPathsAsync(start, end, hour.CameraId, ct);
            }
            db.FaceHeatDirtyHours.Remove(hour);
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Per camera, UTC hour, and named person: how many tracked people were recognized as
    /// them, and the heat of their paths. Also the live tail of the person heatmaps (the hours since
    /// the watermark).</summary>
    public static async Task<List<PersonActivityHourly>> AggregateAsync(ApplicationDbContext db, IReadOnlyCollection<Guid>? cameraIds,
        IReadOnlyCollection<Guid>? personIds, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var faces = db.Faces.AsNoTracking()
            .Where(f => f.PersonId != null && f.Person!.Name != null && f.AtUtc >= fromUtc && f.AtUtc < toUtc);
        if (cameraIds is not null) faces = faces.Where(f => cameraIds.Contains(f.CameraId));
        if (personIds is not null) faces = faces.Where(f => personIds.Contains(f.PersonId!.Value));

        var groups = new Dictionary<(Guid Camera, DateTime Hour, Guid Person), (int Count, long[] Cells)>();
        var shapes = new Dictionary<Guid, (int Cols, int Rows)>();
        await foreach (var f in faces.Select(f => new { f.CameraId, f.AtUtc, PersonId = f.PersonId!.Value, Path = f.DetectedObject != null ? f.DetectedObject.Path : null })
                           .AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!shapes.TryGetValue(f.CameraId, out var shape))
            {
                shape = await SceneHeatRollupService.GridShapeAsync(db, f.CameraId, ct);
                shapes[f.CameraId] = shape;
            }
            var key = (f.CameraId, ActivityRollupService.FloorHour(DateTime.SpecifyKind(f.AtUtc, DateTimeKind.Utc)), f.PersonId);
            if (!groups.TryGetValue(key, out var g)) g = (0, new long[shape.Cols * shape.Rows]);
            g.Count++;
            var path = SceneHeat.ParsePath(f.Path);
            if (path.Count >= 2)
                foreach (var cell in SceneHeat.PathCells(path, shape.Cols, shape.Rows)) g.Cells[cell]++;
            groups[key] = g;
        }

        return [.. groups.Select(g =>
        {
            var (cols, rows) = shapes[g.Key.Camera];
            return new PersonActivityHourly
            {
                CameraId = g.Key.Camera, HourUtc = g.Key.Hour, PersonId = g.Key.Person, Count = g.Value.Count,
                Cols = cols, Rows = rows,
                Cells = SceneHeat.EncodeCells([.. g.Value.Cells.Select(c => (int)Math.Min(c, int.MaxValue))]),
            };
        })];
    }

    private async Task PruneAsync(DateTime nowUtc, CancellationToken ct)
    {
        var raw = await db.Settings.AsNoTracking().Where(s => s.Key == ActivityRollupService.HistoryDaysKey).Select(s => s.Value).FirstOrDefaultAsync(ct);
        var days = int.TryParse(raw, out var d) && d > 0 ? d : ActivityRollupService.DefaultHistoryDays;
        var cutoff = nowUtc.AddDays(-days);
        await db.PersonActivityHourly.Where(r => r.HourUtc < cutoff).ExecuteDeleteAsync(ct);
        await db.PersonPaths.Where(p => p.AtUtc < cutoff).ExecuteDeleteAsync(ct);
    }

    private async Task SetTimeAsync(string key, DateTime through, CancellationToken ct)
    {
        var value = through.ToString("o", CultureInfo.InvariantCulture);
        var setting = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (setting is null)
            db.Settings.Add(new Setting { Id = Guid.NewGuid(), Key = key, Value = value, CreatedAt = DateTime.UtcNow, LastModifiedAt = DateTime.UtcNow, LastModifiedBy = "system" });
        else
        {
            setting.Value = value;
            setting.LastModifiedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }
}
