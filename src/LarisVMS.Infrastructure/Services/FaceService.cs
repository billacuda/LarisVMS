using Microsoft.EntityFrameworkCore;
using LarisVMS.Core;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Interfaces;
using LarisVMS.Infrastructure.Data;

namespace LarisVMS.Infrastructure.Services;

/// <summary>See <see cref="IFaceService"/>.</summary>
public class FaceService(ApplicationDbContext db, ISettingsResolver settings, IAuditService audit) : IFaceService
{
    /// <summary>Faces looked at when rebuilding a person's reference faces: their best ones.</summary>
    private const int ReferenceCandidateFaces = 200;

    // ── Reading ─────────────────────────────────────────────────────────────

    public async Task<List<PersonSummaryDto>> ListPeopleAsync(bool includeHidden, bool includeUnnamed,
        IReadOnlyCollection<Guid>? cameraIds, CancellationToken ct = default)
    {
        var people = await db.People.AsNoTracking()
            .Where(p => (includeHidden || !p.IsHidden) && (includeUnnamed || p.Name != null))
            .Select(p => new { p.Id, p.Name, p.IsHidden, p.CoverFaceId, References = p.ReferenceFaces.Count })
            .ToListAsync(ct);
        var faces = db.Faces.AsNoTracking().Where(f => f.PersonId != null);
        if (cameraIds is not null) faces = faces.Where(f => cameraIds.Contains(f.CameraId));
        var stats = await faces.GroupBy(f => f.PersonId!.Value)
            .Select(g => new { PersonId = g.Key, Count = g.Count(), First = g.Min(f => f.AtUtc), Last = g.Max(f => f.AtUtc) })
            .ToDictionaryAsync(s => s.PersonId, ct);

        return people
            // A viewer limited to some cameras sees only people seen on them (or enrolled named people).
            .Where(p => stats.ContainsKey(p.Id) || ((cameraIds is null || p.Name is not null) && p.References > 0))
            .Select(p => stats.TryGetValue(p.Id, out var s)
                ? new PersonSummaryDto(p.Id, p.Name, p.IsHidden, s.Count, p.CoverFaceId, Utc(s.First), Utc(s.Last), p.References)
                : new PersonSummaryDto(p.Id, p.Name, p.IsHidden, 0, p.CoverFaceId, null, null, p.References))
            .OrderBy(p => p.Name is null)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(p => p.FaceCount)
            .ToList();
    }

    public async Task<PersonSummaryDto?> GetPersonAsync(Guid personId, CancellationToken ct = default)
    {
        personId = await ResolveAsync(personId, ct);
        var p = await db.People.AsNoTracking().Where(x => x.Id == personId)
            .Select(x => new { x.Id, x.Name, x.IsHidden, x.CoverFaceId, References = x.ReferenceFaces.Count })
            .FirstOrDefaultAsync(ct);
        if (p is null) return null;
        var faces = db.Faces.AsNoTracking().Where(f => f.PersonId == personId);
        var count = await faces.CountAsync(ct);
        DateTime? first = count == 0 ? null : Utc(await faces.MinAsync(f => f.AtUtc, ct));
        DateTime? last = count == 0 ? null : Utc(await faces.MaxAsync(f => f.AtUtc, ct));
        return new PersonSummaryDto(p.Id, p.Name, p.IsHidden, count, p.CoverFaceId, first, last, p.References);
    }

    public async Task<Guid> ResolveAsync(Guid personId, CancellationToken ct = default)
    {
        // Redirects are re-pointed on every merge, so one hop is enough.
        var redirect = await db.PersonMergeRedirects.AsNoTracking().Where(r => r.OldPersonId == personId)
            .Select(r => (Guid?)r.NewPersonId).FirstOrDefaultAsync(ct);
        return redirect ?? personId;
    }

    public async Task<FacePage> GetFacesAsync(FaceQuery query, CancellationToken ct = default)
    {
        var faces = db.Faces.AsNoTracking().AsQueryable();
        if (query.PersonId is { } pid)
        {
            pid = await ResolveAsync(pid, ct);
            faces = faces.Where(f => f.PersonId == pid);
        }
        else if (query.UnassignedOnly)
        {
            // "Not this person" faces too: they're nobody's until someone moves them.
            faces = faces.Where(f => f.PersonId == null);
        }
        if (query.CameraIds is { } cams) faces = faces.Where(f => cams.Contains(f.CameraId));
        if (query.FromUtc is { } from) faces = faces.Where(f => f.AtUtc >= from);
        if (query.ToUtc is { } to) faces = faces.Where(f => f.AtUtc < to);

        var total = await faces.CountAsync(ct);
        var rows = await faces.OrderByDescending(f => f.AtUtc)
            .Skip(Math.Max(0, query.Skip)).Take(Math.Clamp(query.Take, 1, 500))
            .Select(f => new
            {
                f.Id, f.CameraId, f.AtUtc, f.MotionSpanId, f.PersonId, PersonName = f.Person != null ? f.Person.Name : null,
                f.MatchScore, f.Quality, Manual = f.AssignedBy == FaceAssignment.Manual, HasEmbedding = f.Embedding != null,
            })
            .ToListAsync(ct);
        var cameraNames = await CameraNamesAsync(rows.Select(r => r.CameraId), ct);
        return new FacePage([.. rows.Select(r => new FaceDto(r.Id, r.CameraId, cameraNames.GetValueOrDefault(r.CameraId, ""),
            Utc(r.AtUtc), r.MotionSpanId, r.PersonId, r.PersonName, r.MatchScore, r.Quality, r.Manual, r.HasEmbedding))], total);
    }

    public async Task<PersonStatsDto> GetStatsAsync(Guid personId, IReadOnlyCollection<Guid>? cameraIds,
        DateTime? fromUtc, DateTime? toUtc, CancellationToken ct = default)
    {
        personId = await ResolveAsync(personId, ct);
        var faces = db.Faces.AsNoTracking().Where(f => f.PersonId == personId);
        if (cameraIds is not null) faces = faces.Where(f => cameraIds.Contains(f.CameraId));
        if (fromUtc is { } from) faces = faces.Where(f => f.AtUtc >= from);
        if (toUtc is { } to) faces = faces.Where(f => f.AtUtc < to);

        var total = await faces.CountAsync(ct);
        if (total == 0) return new PersonStatsDto(0, null, null, [], []);
        var first = await faces.MinAsync(f => f.AtUtc, ct);
        var last = await faces.MaxAsync(f => f.AtUtc, ct);
        var perCamera = await faces.GroupBy(f => f.CameraId).Select(g => new { CameraId = g.Key, Count = g.Count() }).ToListAsync(ct);
        var times = await faces.OrderByDescending(f => f.AtUtc).Take(20000).Select(f => f.AtUtc).ToListAsync(ct);

        var names = await CameraNamesAsync(perCamera.Select(c => c.CameraId), ct);
        var cameras = perCamera
            .Select(c => new PersonCameraCount(c.CameraId, names.GetValueOrDefault(c.CameraId, ""), c.Count))
            .OrderByDescending(c => c.Count).ToList();
        return new PersonStatsDto(total, Utc(first), Utc(last), cameras, [.. times.Select(Utc)]);
    }

    public async Task<(byte[] Image, Guid CameraId)?> GetFaceThumbnailAsync(long faceId, CancellationToken ct = default)
    {
        var f = await db.Faces.AsNoTracking().Where(x => x.Id == faceId)
            .Select(x => new { x.Thumbnail, x.CameraId }).FirstOrDefaultAsync(ct);
        return f?.Thumbnail is { Length: > 0 } t ? (t, f.CameraId) : null;
    }

    public async Task<byte[]?> GetPersonCoverAsync(Guid personId, IReadOnlyCollection<Guid>? cameraIds, CancellationToken ct = default)
    {
        personId = await ResolveAsync(personId, ct);
        var coverId = await db.People.AsNoTracking().Where(p => p.Id == personId).Select(p => p.CoverFaceId).FirstOrDefaultAsync(ct);
        var faces = db.Faces.AsNoTracking().Where(f => f.PersonId == personId && f.Thumbnail != null);
        if (cameraIds is not null) faces = faces.Where(f => cameraIds.Contains(f.CameraId));
        if (coverId is { } cid && await faces.Where(f => f.Id == cid).Select(f => f.Thumbnail).FirstOrDefaultAsync(ct) is { } chosen)
            return chosen;
        var best = await faces.OrderByDescending(f => f.Quality).Select(f => f.Thumbnail).FirstOrDefaultAsync(ct);
        if (best is not null) return best;
        // Only reference faces left (an enrolled person, or all footage gone). Those carry no camera,
        // so a viewer limited to some cameras doesn't get them.
        if (cameraIds is not null) return null;
        return await db.PersonReferenceFaces.AsNoTracking().Where(r => r.PersonId == personId && r.Thumbnail != null)
            .OrderByDescending(r => r.Quality).Select(r => r.Thumbnail).FirstOrDefaultAsync(ct);
    }

    public async Task<List<PersonSnapshotDto>> GetPersonSnapshotsAsync(Guid personId, IReadOnlyCollection<Guid>? cameraIds, int max, CancellationToken ct = default)
    {
        personId = await ResolveAsync(personId, ct);
        var faces = db.Faces.AsNoTracking().Where(f => f.PersonId == personId && f.MotionSpanId != null && f.Thumbnail != null);
        if (cameraIds is not null) faces = faces.Where(f => cameraIds.Contains(f.CameraId));
        // Narrow rows for the newest faces, grouped here: a per-group "best row" doesn't translate the
        // same on SQL Server and MariaDB, and a span holds only a handful of faces.
        var rows = await faces.OrderByDescending(f => f.AtUtc).Take(Math.Max(max, 1) * 20)
            .Select(f => new { f.Id, SpanId = f.MotionSpanId!.Value, f.CameraId, f.AtUtc, f.Quality })
            .ToListAsync(ct);
        return [.. rows.GroupBy(r => r.SpanId)
            .Select(g => g.OrderByDescending(r => r.Quality).First())
            .OrderByDescending(r => r.AtUtc)
            .Take(Math.Max(max, 1))
            .Select(r => new PersonSnapshotDto(r.SpanId, r.CameraId, Utc(r.AtUtc), r.Id))];
    }

    public async Task<List<(Guid Id, string Name)>> ListNamedAsync(CancellationToken ct = default)
    {
        var rows = await db.People.AsNoTracking().Where(p => p.Name != null)
            .Select(p => new { p.Id, p.Name }).ToListAsync(ct);
        return [.. rows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).Select(r => (r.Id, r.Name!))];
    }

    public async Task<Dictionary<long, List<(Guid PersonId, string Name)?>>> NamesForSpansAsync(IReadOnlyCollection<long> spanIds, CancellationToken ct = default)
    {
        var result = new Dictionary<long, List<(Guid PersonId, string Name)?>>();
        if (spanIds.Count == 0) return result;
        var rows = await db.Faces.AsNoTracking()
            .Where(f => f.MotionSpanId != null && spanIds.Contains(f.MotionSpanId.Value) && f.Embedding != null)
            .Select(f => new { SpanId = f.MotionSpanId!.Value, f.PersonId, Name = f.Person != null ? f.Person.Name : null, f.UnknownConfirmed })
            .ToListAsync(ct);
        foreach (var r in rows)
        {
            if (!result.TryGetValue(r.SpanId, out var list)) result[r.SpanId] = list = [];
            if (r.PersonId is { } pid && r.Name is { } name)
            {
                if (!list.Any(x => x?.PersonId == pid)) list.Add((pid, name));
            }
            else if (r.UnknownConfirmed && !list.Contains(null))
            {
                list.Add(null);
            }
        }
        return result;
    }

    // ── Changing ────────────────────────────────────────────────────────────

    public async Task RenameAsync(Guid personId, string? name, string user, CancellationToken ct = default)
    {
        personId = await ResolveAsync(personId, ct);
        var person = await db.People.FirstOrDefaultAsync(p => p.Id == personId, ct) ?? throw new KeyNotFoundException();
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (name is { Length: > 100 }) name = name[..100];
        if (person.Name == name) return;

        var wasNamed = person.Name is not null;
        var old = person.Name;
        person.Name = name;
        person.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        if (name is null)
        {
            // No longer a named person: their per-person activity goes.
            await db.PersonActivityHourly.Where(r => r.PersonId == personId).ExecuteDeleteAsync(ct);
        }
        else if (!wasNamed)
        {
            // Newly named: build their activity history from the faces still on record.
            await MarkHeatDirtyAsync(db.Faces.Where(f => f.PersonId == personId), ct);
        }
        await BumpGalleryVersionAsync(ct);
        await audit.LogAsync("PersonRenamed", null, user, null, $"Person {personId}: \"{old}\" → \"{name}\"", ct);
    }

    public async Task SetHiddenAsync(Guid personId, bool hidden, string user, CancellationToken ct = default)
    {
        personId = await ResolveAsync(personId, ct);
        var updated = await db.People.Where(p => p.Id == personId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsHidden, hidden).SetProperty(p => p.UpdatedAt, DateTime.UtcNow), ct);
        if (updated == 0) throw new KeyNotFoundException();
        await audit.LogAsync(hidden ? "PersonHidden" : "PersonShown", null, user, null, $"Person {personId}", ct);
    }

    public async Task SetCoverAsync(Guid personId, long faceId, string user, CancellationToken ct = default)
    {
        personId = await ResolveAsync(personId, ct);
        if (!await db.Faces.AnyAsync(f => f.Id == faceId && f.PersonId == personId, ct)) throw new KeyNotFoundException();
        await db.People.Where(p => p.Id == personId).ExecuteUpdateAsync(s => s.SetProperty(p => p.CoverFaceId, faceId), ct);
        await audit.LogAsync("PersonCoverChanged", null, user, null, $"Person {personId}: cover photo set to face {faceId}", ct);
    }

    public async Task MergeAsync(Guid keepId, IReadOnlyCollection<Guid> mergeIds, string user, CancellationToken ct = default)
    {
        keepId = await ResolveAsync(keepId, ct);
        var resolved = new HashSet<Guid>();
        foreach (var id in mergeIds) resolved.Add(await ResolveAsync(id, ct));
        resolved.Remove(keepId);
        if (resolved.Count == 0) return;

        var keep = await db.People.FirstOrDefaultAsync(p => p.Id == keepId, ct) ?? throw new KeyNotFoundException();
        var merged = await db.People.Where(p => resolved.Contains(p.Id)).ToListAsync(ct);
        if (merged.Count == 0) return;
        var ids = merged.Select(p => p.Id).ToList();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Every face and reference face moves over. Placed by hand now, so grouping keeps them together.
        await db.Faces.Where(f => f.PersonId != null && ids.Contains(f.PersonId.Value))
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.PersonId, keepId).SetProperty(f => f.AssignedBy, FaceAssignment.Manual), ct);
        await db.PersonReferenceFaces.Where(r => ids.Contains(r.PersonId))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PersonId, keepId), ct);

        // Alert rules that named a merged person now name the kept one.
        var rulePeople = await db.AlertRulePeople.Where(r => ids.Contains(r.PersonId) || r.PersonId == keepId).ToListAsync(ct);
        var rulesWithKeep = rulePeople.Where(r => r.PersonId == keepId).Select(r => r.AlertRuleId).ToHashSet();
        foreach (var row in rulePeople.Where(r => r.PersonId != keepId))
        {
            db.AlertRulePeople.Remove(row);
            if (rulesWithKeep.Add(row.AlertRuleId)) db.AlertRulePeople.Add(new AlertRulePerson { AlertRuleId = row.AlertRuleId, PersonId = keepId });
        }

        // Activity history: added together hour by hour, so history older than the footage carries over.
        var heat = await db.PersonActivityHourly.Where(r => ids.Contains(r.PersonId) || r.PersonId == keepId).ToListAsync(ct);
        foreach (var group in heat.GroupBy(r => (r.CameraId, r.HourUtc)))
        {
            var rows = group.ToList();
            var target = rows.FirstOrDefault(r => r.PersonId == keepId) ?? rows[0];
            var cols = target.Cols;
            var gridRows = target.Rows;
            var cells = new long[Math.Max(1, cols * gridRows)];
            var count = 0;
            foreach (var r in rows)
            {
                SceneHeat.AddCellsResampled(r.Cells, r.Cols, r.Rows, cells, cols, gridRows);
                count += r.Count;
                if (r != target) db.PersonActivityHourly.Remove(r);
            }
            target.PersonId = keepId;
            target.Count = count;
            target.Cells = SceneHeat.EncodeCells([.. cells.Select(c => (int)Math.Min(int.MaxValue, c))]);
        }

        // Anything still holding a merged id finds the kept person.
        await db.PersonMergeRedirects.Where(r => ids.Contains(r.NewPersonId))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NewPersonId, keepId), ct);
        foreach (var id in ids)
            db.PersonMergeRedirects.Add(new PersonMergeRedirect { OldPersonId = id, NewPersonId = keepId });

        keep.Name ??= merged.Select(p => p.Name).FirstOrDefault(n => n is not null);
        keep.IsMerged = true;
        keep.UpdatedAt = DateTime.UtcNow;
        db.People.RemoveRange(merged);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await RebuildReferencesAsync(keepId, ct);
        if (keep.Name is not null) await MarkHeatDirtyAsync(db.Faces.Where(f => f.PersonId == keepId), ct);
        await BumpGalleryVersionAsync(ct);
        await audit.LogAsync("PeopleMerged", null, user, null,
            $"Merged {string.Join(", ", merged.Select(p => $"{p.Name ?? "unnamed"} ({p.Id})"))} into {keep.Name ?? "unnamed"} ({keepId})", ct);
    }

    public async Task<Guid> MoveFacesAsync(IReadOnlyCollection<long> faceIds, Guid? targetPersonId, string user, CancellationToken ct = default)
    {
        Guid target;
        if (targetPersonId is { } t)
        {
            target = await ResolveAsync(t, ct);
            if (!await db.People.AnyAsync(p => p.Id == target, ct)) throw new KeyNotFoundException();
        }
        else
        {
            var person = new Person { Id = Guid.NewGuid(), CreatedBy = user };
            db.People.Add(person);
            await db.SaveChangesAsync(ct);
            target = person.Id;
        }

        var faces = await db.Faces.Where(f => faceIds.Contains(f.Id)).ToListAsync(ct);
        var affected = faces.Where(f => f.PersonId is not null).Select(f => f.PersonId!.Value).Append(target).ToHashSet();
        foreach (var f in faces)
        {
            f.PersonId = target;
            f.AssignedBy = FaceAssignment.Manual;
            f.Clustered = true;
        }
        await db.SaveChangesAsync(ct);

        foreach (var pid in affected) await RebuildReferencesAsync(pid, ct);
        await MarkHeatDirtyAsync(db.Faces.Where(f => faceIds.Contains(f.Id)), ct);
        await BumpGalleryVersionAsync(ct);
        await audit.LogAsync("FacesMoved", null, user, null, $"{faces.Count} face(s) moved to person {target}", ct);
        return target;
    }

    public async Task RejectFacesAsync(IReadOnlyCollection<long> faceIds, string user, CancellationToken ct = default)
    {
        var faces = await db.Faces.Where(f => faceIds.Contains(f.Id)).ToListAsync(ct);
        var affected = faces.Where(f => f.PersonId is not null).Select(f => f.PersonId!.Value).ToHashSet();
        foreach (var f in faces)
        {
            f.PersonId = null;
            f.AssignedBy = FaceAssignment.Rejected;
            f.Clustered = true;
        }
        await db.SaveChangesAsync(ct);
        foreach (var pid in affected) await RebuildReferencesAsync(pid, ct);
        await MarkHeatDirtyAsync(db.Faces.Where(f => faceIds.Contains(f.Id)), ct);
        await BumpGalleryVersionAsync(ct);
        await audit.LogAsync("FacesRejected", null, user, null, $"{faces.Count} face(s) marked not this person", ct);
    }

    public async Task DeleteAsync(Guid personId, string user, CancellationToken ct = default)
    {
        personId = await ResolveAsync(personId, ct);
        var person = await db.People.AsNoTracking().FirstOrDefaultAsync(p => p.Id == personId, ct) ?? throw new KeyNotFoundException();
        await db.Faces.Where(f => f.PersonId == personId).ExecuteDeleteAsync(ct);
        await db.PersonActivityHourly.Where(r => r.PersonId == personId).ExecuteDeleteAsync(ct);
        await db.PersonMergeRedirects.Where(r => r.NewPersonId == personId).ExecuteDeleteAsync(ct);
        // Reference faces and alert-rule links cascade.
        await db.People.Where(p => p.Id == personId).ExecuteDeleteAsync(ct);
        await BumpGalleryVersionAsync(ct);
        await audit.LogAsync("PersonDeleted", null, user, null, $"Person {person.Name ?? "unnamed"} ({personId}) and all their faces", ct);
    }

    // ── Unclear faces ───────────────────────────────────────────────────────

    /// <summary>What <see cref="RemoveUnclearFacesAsync"/> deletes: saved faces the detector barely
    /// saw (under the global Faces.Confidence: the back or top of a head, even one placed by hand),
    /// and faces below Faces.MinClarity except ones placed by hand and any person's chosen picture.</summary>
    private IQueryable<Face> UnclearFaces(ReferenceBars bars) =>
        db.Faces.Where(f => f.DetectorScore < bars.MinDetectorScore - 1e-9
            || (f.Quality < bars.MinQuality - 1e-9
                && f.AssignedBy != FaceAssignment.Manual
                && !db.People.Any(p => p.CoverFaceId == f.Id)));

    public async Task<int> CountUnclearFacesAsync(CancellationToken ct = default) =>
        await UnclearFaces(await ReferenceBarsAsync(settings, ct)).CountAsync(ct);

    public async Task<int> RemoveUnclearFacesAsync(string user, CancellationToken ct = default)
    {
        var bars = await ReferenceBarsAsync(settings, ct);
        var min = bars.MinQuality;
        var unclear = UnclearFaces(bars);
        // Reference faces copied from a face below the bar go too (rebuilding would otherwise keep
        // them as "aged out"); ones from uploaded photos (no source face) always stay.
        var unclearReferences = db.PersonReferenceFaces.Where(r => r.SourceFaceId != null
            && (r.Quality < min - 1e-9 || unclear.Any(f => f.Id == r.SourceFaceId)));

        var affected = (await unclear.Where(f => f.PersonId != null).Select(f => f.PersonId!.Value).Distinct().ToListAsync(ct))
            .Concat(await unclearReferences.Select(r => r.PersonId).Distinct().ToListAsync(ct))
            .ToHashSet();

        await MarkHeatDirtyAsync(db, unclear.Where(f => f.PersonId != null), ct);
        await unclearReferences.ExecuteDeleteAsync(ct);
        // A chosen picture that's going (only one under the detection bar can be): the person falls
        // back to their best face.
        var minDetector = bars.MinDetectorScore - 1e-9;
        await db.People.Where(p => p.CoverFaceId != null
                && db.Faces.Any(f => f.Id == p.CoverFaceId && f.DetectorScore < minDetector))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CoverFaceId, (long?)null), ct);
        var removed = await unclear.ExecuteDeleteAsync(ct);

        // Also deletes an unnamed person left with nothing.
        foreach (var pid in affected) await RebuildReferencesAsync(pid, ct);
        await BumpGalleryVersionAsync(ct);
        await audit.LogAsync("UnclearFacesRemoved", null, user, null,
            $"{removed} face(s) below {min:P0} clarity or {bars.MinDetectorScore:0.##} detection confidence removed", ct);
        return removed;
    }

    public async Task<Guid> EnrollAsync(Guid? personId, string? name, IReadOnlyList<EnrollFaceItem> faces, string user, CancellationToken ct = default)
    {
        if (faces.Count == 0) throw new ArgumentException("No face to enroll.", nameof(faces));
        Person person;
        if (personId is { } pid)
        {
            pid = await ResolveAsync(pid, ct);
            person = await db.People.FirstOrDefaultAsync(p => p.Id == pid, ct) ?? throw new KeyNotFoundException();
        }
        else
        {
            person = new Person { Id = Guid.NewGuid(), CreatedBy = user };
            db.People.Add(person);
        }
        if (!string.IsNullOrWhiteSpace(name)) person.Name = name.Trim().Length > 100 ? name.Trim()[..100] : name.Trim();
        person.UpdatedAt = DateTime.UtcNow;

        foreach (var f in faces)
        {
            var e = f.Embedding.ToArray();
            FaceSettings.Normalize(e);
            db.PersonReferenceFaces.Add(new PersonReferenceFace
            {
                PersonId = person.Id,
                Embedding = FaceSettings.ToBytes(e),
                EmbeddingModel = f.EmbeddingModel,
                Thumbnail = f.Thumbnail,
                // An uploaded photo is a deliberate, good look.
                Quality = Math.Max(0.5, f.Score),
            });
        }
        await db.SaveChangesAsync(ct);
        await RebuildReferencesAsync(person.Id, ct);
        await BumpGalleryVersionAsync(ct);
        await audit.LogAsync("PersonEnrolled", null, user, null, $"{faces.Count} photo face(s) added to {person.Name ?? "unnamed"} ({person.Id})", ct);
        return person.Id;
    }

    public async Task<List<PersonMergeSuggestion>> GetMergeSuggestionsAsync(int max, CancellationToken ct = default)
    {
        var distance = await settings.GetAsync(FaceSettings.ClusterDistanceKey, FaceSettings.DefaultClusterDistance, ct: ct);
        var minSimilarity = 1 - (distance + 0.1);
        var people = await db.People.AsNoTracking().Where(p => p.CentroidEmbedding != null && !p.IsHidden)
            .Select(p => new { p.Id, p.Name, p.CoverFaceId, p.CentroidEmbedding, p.EmbeddingModel }).ToListAsync(ct);
        var centroids = people.Select(p => FaceSettings.FromBytes(p.CentroidEmbedding)).ToList();

        // Rank pairs by centroid first (cheap), then check the closest pairs reference by reference.
        var pairs = new List<(int A, int B, float S)>();
        for (var i = 0; i < people.Count; i++)
        {
            for (var j = i + 1; j < people.Count; j++)
            {
                if (people[i].Name is not null && people[j].Name is not null) continue; // two names: different people
                if (people[i].EmbeddingModel != people[j].EmbeddingModel) continue;
                pairs.Add((i, j, FaceSettings.Similarity(centroids[i], centroids[j])));
            }
        }
        var top = pairs.OrderByDescending(p => p.S).Take(Math.Max(max * 4, 20)).ToList();
        if (top.Count == 0) return [];

        var ids = top.SelectMany(p => new[] { people[p.A].Id, people[p.B].Id }).Distinct().ToList();
        var references = (await db.PersonReferenceFaces.AsNoTracking().Where(r => ids.Contains(r.PersonId))
                .Select(r => new { r.PersonId, r.Embedding }).ToListAsync(ct))
            .GroupBy(r => r.PersonId)
            .ToDictionary(g => g.Key, g => g.Select(r => FaceSettings.FromBytes(r.Embedding)).ToList());

        var suggestions = new List<PersonMergeSuggestion>();
        foreach (var (a, b, _) in top)
        {
            if (!references.TryGetValue(people[a].Id, out var ra) || !references.TryGetValue(people[b].Id, out var rb)) continue;
            var best = ra.SelectMany(x => rb.Select(y => FaceSettings.Similarity(x, y))).DefaultIfEmpty(0).Max();
            if (best < minSimilarity) continue;
            suggestions.Add(new PersonMergeSuggestion(people[a].Id, people[a].Name, people[a].CoverFaceId,
                people[b].Id, people[b].Name, people[b].CoverFaceId, best));
        }
        return [.. suggestions.OrderByDescending(s => s.Similarity).Take(max)];
    }

    // ── Gallery ─────────────────────────────────────────────────────────────

    public async Task<VisionFaceGallery> GetGalleryAsync(CancellationToken ct = default)
    {
        var version = await settings.GetRawAsync(FaceSettings.GalleryVersionKey, ct: ct) ?? "";
        var model = await ActiveEmbeddingModelAsync(db, ct);
        var rows = await db.PersonReferenceFaces.AsNoTracking()
            .Where(r => r.Person.Name != null && r.EmbeddingModel == model)
            .Select(r => new { r.PersonId, r.Person.Name, r.Embedding })
            .ToListAsync(ct);
        var people = rows.GroupBy(r => (r.PersonId, r.Name))
            .Select(g => new VisionFaceGalleryPerson(g.Key.PersonId, g.Key.Name!, [.. g.Select(r => Convert.ToBase64String(r.Embedding))]))
            .ToList();
        return new VisionFaceGallery(version, model, people);
    }

    public async Task BumpGalleryVersionAsync(CancellationToken ct = default) =>
        await settings.SetGlobalAsync(FaceSettings.GalleryVersionKey, Guid.NewGuid().ToString("N"), ct: ct);

    /// <summary>The recognizer the nodes are using now: the one the newest recognized face came from.
    /// Faces and references from another recognizer are never compared with these.</summary>
    public static async Task<string> ActiveEmbeddingModelAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var newest = await db.Faces.AsNoTracking().Where(f => f.EmbeddingModel != null)
            .OrderByDescending(f => f.Id).Select(f => f.EmbeddingModel).FirstOrDefaultAsync(ct);
        if (newest is not null) return newest;
        return await db.PersonReferenceFaces.AsNoTracking().OrderByDescending(r => r.Id)
            .Select(r => r.EmbeddingModel).FirstOrDefaultAsync(ct) ?? FaceSettings.DefaultEmbeddingModelName;
    }

    // ── Shared with FaceClusterer ───────────────────────────────────────────

    /// <summary>Rebuilds a person's reference faces from the ones they have plus their best faces,
    /// keeping variety (FaceReferenceSelector), and their centroid. An unnamed person left with no
    /// faces and no references is deleted.</summary>
    public async Task RebuildReferencesAsync(Guid personId, CancellationToken ct = default) =>
        await RebuildReferencesAsync(db, personId, await ReferenceBarsAsync(settings, ct), ct);

    /// <summary>What a camera face needs to be a reference face: a detector score of at least the
    /// global Faces.Confidence (the back or top of a head scores under it) and Faces.MinClarity.</summary>
    public readonly record struct ReferenceBars(double MinDetectorScore, double MinQuality)
    {
        public bool Allows(double detectorScore, double quality) =>
            detectorScore >= MinDetectorScore - 1e-9 && quality >= MinQuality - 1e-9;
    }

    public static async Task<ReferenceBars> ReferenceBarsAsync(ISettingsResolver settings, CancellationToken ct) => new(
        FaceSettings.ClampConfidence(await settings.GetAsync(FaceSettings.ConfidenceKey, FaceSettings.DefaultConfidence, ct: ct)),
        FaceSettings.ClampMinClarity(await settings.GetAsync(FaceSettings.MinClarityKey, FaceSettings.DefaultMinClarity, ct: ct)) / 100.0);

    public static async Task RebuildReferencesAsync(ApplicationDbContext db, Guid personId, ReferenceBars bars, CancellationToken ct)
    {
        var person = await db.People.FirstOrDefaultAsync(p => p.Id == personId, ct);
        if (person is null) return;
        var model = await ActiveEmbeddingModelAsync(db, ct);
        var cap = person.IsMerged ? FaceSettings.MaxReferenceFacesMerged : FaceSettings.MaxReferenceFaces;

        var existing = await db.PersonReferenceFaces.Where(r => r.PersonId == personId).ToListAsync(ct);
        // A reference copied from a face that's no longer this person's (moved or rejected), or that
        // falls under the bars now (the back of a head kept before there were any), goes.
        var sourceIds = existing.Where(r => r.SourceFaceId != null).Select(r => r.SourceFaceId!.Value).ToList();
        var sources = await db.Faces.AsNoTracking().Where(f => sourceIds.Contains(f.Id))
            .Select(f => new { f.Id, f.PersonId, f.DetectorScore, f.Quality }).ToDictionaryAsync(f => f.Id, ct);
        // Its face may simply have aged out with the footage (not in `sources`): those stay.
        foreach (var r in existing.Where(r => r.SourceFaceId is { } sid && sources.TryGetValue(sid, out var source)
                     && (source.PersonId != personId || !bars.Allows(source.DetectorScore, source.Quality))).ToList())
        {
            db.PersonReferenceFaces.Remove(r);
            existing.Remove(r);
        }

        var referenced = existing.Where(r => r.SourceFaceId != null).Select(r => r.SourceFaceId!.Value).ToHashSet();
        var faces = await db.Faces.AsNoTracking()
            .Where(f => f.PersonId == personId && f.Embedding != null && f.EmbeddingModel == model && !referenced.Contains(f.Id)
                && f.DetectorScore >= bars.MinDetectorScore - 1e-9 && f.Quality >= bars.MinQuality - 1e-9)
            .OrderByDescending(f => f.Quality).Take(ReferenceCandidateFaces)
            .Select(f => new { f.Id, f.Embedding, f.Quality, f.Thumbnail }).ToListAsync(ct);

        var candidates = new List<FaceReferenceSelector.Candidate>();
        candidates.AddRange(existing.Where(r => r.EmbeddingModel == model)
            .Select(r => new FaceReferenceSelector.Candidate(-r.Id, FaceSettings.FromBytes(r.Embedding), r.Quality,
                Enrolled: r.SourceFaceId == null)));
        candidates.AddRange(faces.Select(f => new FaceReferenceSelector.Candidate(f.Id, FaceSettings.FromBytes(f.Embedding), f.Quality)));
        var keep = FaceReferenceSelector.Select(candidates, cap);

        foreach (var r in existing.Where(r => r.EmbeddingModel == model && !keep.Contains(-r.Id)))
            db.PersonReferenceFaces.Remove(r);
        foreach (var f in faces.Where(f => keep.Contains(f.Id)))
        {
            db.PersonReferenceFaces.Add(new PersonReferenceFace
            {
                PersonId = personId, Embedding = f.Embedding!, EmbeddingModel = model,
                Thumbnail = f.Thumbnail, Quality = f.Quality, SourceFaceId = f.Id,
            });
        }

        var kept = candidates.Where(c => keep.Contains(c.Key)).Select(c => c.Embedding).ToList();
        var centroid = FaceReferenceSelector.Centroid(kept);
        person.CentroidEmbedding = centroid is null ? null : FaceSettings.ToBytes(centroid);
        person.EmbeddingModel = centroid is null ? null : model;
        person.UpdatedAt = DateTime.UtcNow;

        var hasFaces = await db.Faces.AnyAsync(f => f.PersonId == personId, ct);
        if (person.Name is null && !hasFaces && kept.Count == 0)
        {
            await db.SaveChangesAsync(ct);
            await db.People.Where(p => p.Id == personId).ExecuteDeleteAsync(ct);
            return;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Queues the hours of these faces for the per-person activity rollup to redo.</summary>
    public static async Task MarkHeatDirtyAsync(ApplicationDbContext db, IQueryable<Face> faces, CancellationToken ct)
    {
        var points = await faces.Select(f => new { f.CameraId, f.AtUtc }).ToListAsync(ct);
        var hours = points.Select(p => (p.CameraId, Hour: new DateTime(p.AtUtc.Year, p.AtUtc.Month, p.AtUtc.Day, p.AtUtc.Hour, 0, 0, DateTimeKind.Utc)))
            .Distinct().ToList();
        if (hours.Count == 0) return;
        var cameraIds = hours.Select(h => h.CameraId).Distinct().ToList();
        var min = hours.Min(h => h.Hour);
        var already = (await db.FaceHeatDirtyHours.AsNoTracking()
                .Where(d => cameraIds.Contains(d.CameraId) && d.HourUtc >= min).Select(d => new { d.CameraId, d.HourUtc }).ToListAsync(ct))
            .Select(d => (d.CameraId, DateTime.SpecifyKind(d.HourUtc, DateTimeKind.Utc))).ToHashSet();
        foreach (var h in hours.Where(h => !already.Contains(h)))
            db.FaceHeatDirtyHours.Add(new FaceHeatDirtyHour { CameraId = h.CameraId, HourUtc = h.Hour });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (DatabaseProviderOps.IsConstraintViolation(ex.InnerException))
        {
            // Another writer queued the same hour; that's all this wanted.
            foreach (var entry in db.ChangeTracker.Entries<FaceHeatDirtyHour>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;
        }
    }

    private Task MarkHeatDirtyAsync(IQueryable<Face> faces, CancellationToken ct) => MarkHeatDirtyAsync(db, faces, ct);

    private async Task<Dictionary<Guid, string>> CameraNamesAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        return await db.Cameras.AsNoTracking().Where(c => list.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
