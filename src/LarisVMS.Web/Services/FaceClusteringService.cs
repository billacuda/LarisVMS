using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using LarisVMS.Core;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Interfaces;
using LarisVMS.Infrastructure.Data;
using LarisVMS.Infrastructure.Services;

namespace LarisVMS.Web.Services;

/// <summary>
/// Groups faces into people as they arrive, the way Immich does (incremental DBSCAN), then hands
/// each settled face to face alerts. For each new or improved face with an embedding:
/// <list type="number">
///   <item>Another face of the same sighting (the track saved again for a later span) is already on
///     someone: that person.</item>
///   <item>The node already matched it to a named person, and the server agrees (a reference of that
///     person is at least as similar as the match threshold, a little looser to allow for the
///     node's gallery being older): that person.</item>
///   <item>Otherwise the closest person by reference face: a named person at the match threshold,
///     an unnamed group within the cluster distance.</item>
///   <item>Otherwise the unassigned faces within the cluster distance of it: when it and they reach
///     Faces.ClusterMinFaces distinct looks (copies of one look count once, FaceGrouping), they join
///     the person their average look matches, else become a new unnamed person; if not, it waits
///     unassigned.</item>
/// </list>
/// Faces placed by hand or marked "not this person" are never moved. Only a face that reaches the
/// reference bars (FaceService.ReferenceBars) can become a reference face. Reference faces and
/// unassigned faces are kept in memory (loaded on first use, then updated in place), so a face is
/// grouped without reading every face again.
/// </summary>
public sealed class FaceClusteringService(IServiceScopeFactory scopeFactory, DetectionAlertService alerts,
    ILogger<FaceClusteringService> logger) : BackgroundService, IFaceEventSink
{
    private const int MaxUnassignedInMemory = 20000;
    /// <summary>The node's own match counts with a little less similarity than the threshold: its
    /// gallery can be a little older than the server's references.</summary>
    private const double NodeMatchSlack = 0.05;

    private readonly Channel<FaceObservation> _queue = Channel.CreateBounded<FaceObservation>(
        new BoundedChannelOptions(5000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private sealed record Reference(Guid PersonId, float[] Embedding);

    private string? _model;
    private List<Reference> _references = [];
    private readonly Dictionary<Guid, string?> _names = [];
    private readonly Dictionary<long, (float[] Embedding, DateTime AtUtc)> _unassigned = [];
    private string? _indexVersion;
    private bool _indexLoaded;

    public void Publish(FaceObservation face) => _queue.Writer.TryWrite(face);

    /// <summary>People changed by hand (named, merged, moved): reload the index before the next face.</summary>
    public void Invalidate() => _indexLoaded = false;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var face in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await HandleAsync(face, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Grouping face {FaceId} failed.", face.FaceId);
                }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task HandleAsync(FaceObservation observation, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsResolver>();
        var faces = scope.ServiceProvider.GetRequiredService<IFaceService>();

        var face = await db.Faces.FirstOrDefaultAsync(f => f.Id == observation.FaceId, ct);
        if (face is null) return;

        var version = await settings.GetRawAsync(FaceSettings.GalleryVersionKey, ct: ct);
        if (!_indexLoaded || version != _indexVersion) await LoadIndexAsync(db, version, ct);
        if (face.Embedding is not null && face.EmbeddingModel is { } faceModel && !string.Equals(faceModel, _model, StringComparison.Ordinal))
            await LoadIndexAsync(db, _indexVersion, ct);
        await FinishRecognizerSwitchAsync(db, settings, faces, ct);

        var referencesChanged = false;
        if (face.Embedding is not null && !face.Clustered
            && face.AssignedBy is not (FaceAssignment.Manual or FaceAssignment.Rejected)
            && string.Equals(face.EmbeddingModel, _model, StringComparison.Ordinal))
        {
            var threshold = await settings.GetAsync(FaceSettings.MatchThresholdKey, FaceSettings.DefaultMatchThreshold, ct: ct);
            var clusterSimilarity = 1 - await settings.GetAsync(FaceSettings.ClusterDistanceKey, FaceSettings.DefaultClusterDistance, ct: ct);
            var minFaces = Math.Max(2, await settings.GetAsync(FaceSettings.ClusterMinFacesKey, FaceSettings.DefaultClusterMinFaces, ct: ct));
            var embedding = FaceSettings.FromBytes(face.Embedding);

            var assigned = await SightingPersonAsync(db, face, ct)
                ?? await AssignAsync(faces, face, embedding, observation.NodePersonId, threshold, clusterSimilarity, ct);
            if (assigned is { } direct)
            {
                await AdoptCopiesAsync(db, direct, embedding, face.Id, ct);
            }
            else
            {
                var neighbours = _unassigned
                    .Where(u => u.Key != face.Id && FaceSettings.Similarity(embedding, u.Value.Embedding) >= clusterSimilarity)
                    .Select(u => u.Key).ToList();
                var neighbourEmbeddings = neighbours.Select(id => _unassigned[id].Embedding).ToList();
                if (FaceGrouping.IsEnoughForGroup(embedding, neighbourEmbeddings, minFaces))
                {
                    var match = FaceGrouping.GroupMatch(embedding, neighbourEmbeddings, References, IsNamed, threshold, clusterSimilarity);
                    assigned = match is { } m
                        ? await AttachGroupAsync(db, face, neighbours, m.PersonId, m.Similarity, ct)
                        : await NewGroupAsync(db, face, neighbours, ct);
                }
                else
                {
                    _unassigned[face.Id] = (embedding, face.AtUtc);
                    TrimUnassigned();
                }
            }

            face.Clustered = true;
            await db.SaveChangesAsync(ct);

            if (assigned is { } personId)
            {
                _unassigned.Remove(face.Id);
                var bars = await FaceService.ReferenceBarsAsync(settings, ct);
                if (bars.Allows(face.DetectorScore, face.Quality))
                    referencesChanged = await MaybeRebuildAsync(db, personId, embedding, bars, ct);
                if (_names.GetValueOrDefault(personId) is not null)
                    await FaceService.MarkHeatDirtyAsync(db, db.Faces.Where(f => f.Id == face.Id), ct);
            }
        }
        else if (face.Embedding is not null && !face.Clustered)
        {
            face.Clustered = true;
            await db.SaveChangesAsync(ct);
        }

        if (referencesChanged)
        {
            await faces.BumpGalleryVersionAsync(ct);
            _indexVersion = await settings.GetRawAsync(FaceSettings.GalleryVersionKey, ct: ct);
        }

        // An old face regrouped after a recognizer change: no alert for a sighting long past.
        if (observation.Replay) return;

        // Alerts: who this face is now. Unknown only once the node confirmed it (three looks or the
        // person left) and it isn't a named person.
        var name = face.PersonId is { } pid ? _names.GetValueOrDefault(pid) : null;
        if (face.PersonId is not null && name is null && !_names.ContainsKey(face.PersonId.Value))
            name = await db.People.AsNoTracking().Where(p => p.Id == face.PersonId).Select(p => p.Name).FirstOrDefaultAsync(ct);
        var unknown = face.UnknownConfirmed && name is null;
        if (name is not null || unknown)
        {
            alerts.PublishFace(new FaceAlertEvent(face.Id, face.CameraId, face.MotionSpanId, observation.TrackId, face.AtUtc,
                name is null ? null : face.PersonId, name, unknown,
                observation.ObjectX, observation.ObjectY, observation.ObjectW, observation.ObjectH));
        }
    }

    /// <summary>Steps 1 and 2: the person this face belongs to, or null.</summary>
    private async Task<Guid?> AssignAsync(IFaceService faces, Face face, float[] embedding,
        Guid? nodePersonId, double threshold, double clusterSimilarity, CancellationToken ct)
    {
        if (nodePersonId is { } nodeId)
        {
            var resolved = await faces.ResolveAsync(nodeId, ct);
            var mine = _references.Where(r => r.PersonId == resolved).Select(r => FaceSettings.Similarity(embedding, r.Embedding)).ToList();
            if (mine.Count > 0 && mine.Max() >= threshold - NodeMatchSlack)
                return Assign(face, resolved, mine.Max());
        }

        return FaceGrouping.BestPerson(embedding, References, IsNamed, threshold, clusterSimilarity) is { } best
            ? Assign(face, best.PersonId, best.Similarity)
            : null;

        static Guid Assign(Face face, Guid personId, float score)
        {
            face.PersonId = personId;
            face.AssignedBy = FaceAssignment.Auto;
            face.MatchScore = score;
            return personId;
        }
    }

    private IEnumerable<(Guid PersonId, float[] Embedding)> References => _references.Select(r => (r.PersonId, r.Embedding));

    private bool IsNamed(Guid personId) => _names.GetValueOrDefault(personId) is not null;

    /// <summary>The person another face of the same sighting is already on (the same track, saved
    /// again for a later span), or null. Placed by hand beats grouped automatically. The face follows
    /// it, so one walk past a camera stays one person.</summary>
    private static async Task<Guid?> SightingPersonAsync(ApplicationDbContext db, Face face, CancellationToken ct)
    {
        if (face.DetectedObjectId is not { } objectId) return null;
        var track = await db.DetectedObjects.AsNoTracking().Where(o => o.Id == objectId)
            .Select(o => new { o.TrackId, o.FirstSeenUtc }).FirstOrDefaultAsync(ct);
        if (track is null) return null;
        var from = track.FirstSeenUtc.AddSeconds(-SightingFirstSeenSlackSeconds);
        var to = track.FirstSeenUtc.AddSeconds(SightingFirstSeenSlackSeconds);
        var sibling = await db.Faces.AsNoTracking()
            .Where(f => f.Id != face.Id && f.CameraId == face.CameraId && f.PersonId != null
                && (f.AssignedBy == FaceAssignment.Auto || f.AssignedBy == FaceAssignment.Manual)
                && f.DetectedObject != null && f.DetectedObject.TrackId == track.TrackId
                && f.DetectedObject.FirstSeenUtc >= from && f.DetectedObject.FirstSeenUtc <= to)
            .OrderByDescending(f => f.AssignedBy == FaceAssignment.Manual).ThenByDescending(f => f.Id)
            .Select(f => new { f.PersonId, f.MatchScore }).FirstOrDefaultAsync(ct);
        if (sibling?.PersonId is not { } personId) return null;
        face.PersonId = personId;
        face.AssignedBy = FaceAssignment.Auto;
        face.MatchScore = sibling.MatchScore;
        return personId;
    }

    /// <summary>Track ids are reused, so a sighting is its camera, track id, and first-seen time;
    /// spans of one track can round that time a little differently.</summary>
    private const int SightingFirstSeenSlackSeconds = 2;

    /// <summary>Copies of this face (the same look, saved for other spans of the track) that were
    /// waiting unassigned go to the same person.</summary>
    private async Task AdoptCopiesAsync(ApplicationDbContext db, Guid personId, float[] embedding, long faceId, CancellationToken ct)
    {
        var copies = _unassigned
            .Where(u => u.Key != faceId && FaceSettings.Similarity(embedding, u.Value.Embedding) >= FaceReferenceSelector.CopySimilarity)
            .Select(u => u.Key).ToList();
        if (copies.Count == 0) return;
        await db.Faces.Where(f => copies.Contains(f.Id) && f.PersonId == null && f.AssignedBy != FaceAssignment.Rejected)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.PersonId, personId).SetProperty(f => f.AssignedBy, FaceAssignment.Auto), ct);
        foreach (var id in copies) _unassigned.Remove(id);
    }

    /// <summary>Step 3, when the would-be group's average look matches someone already: the face and
    /// its neighbours join that person instead of becoming a new one.</summary>
    private async Task<Guid> AttachGroupAsync(ApplicationDbContext db, Face face, List<long> neighbours, Guid personId, float score,
        CancellationToken ct)
    {
        face.PersonId = personId;
        face.AssignedBy = FaceAssignment.Auto;
        face.MatchScore = score;
        await db.Faces.Where(f => neighbours.Contains(f.Id) && f.PersonId == null && f.AssignedBy != FaceAssignment.Rejected)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.PersonId, personId).SetProperty(f => f.AssignedBy, FaceAssignment.Auto), ct);
        foreach (var id in neighbours) _unassigned.Remove(id);
        logger.LogInformation("{Count} similar faces matched person {PersonId} together ({Similarity:0.00}).",
            neighbours.Count + 1, personId, score);
        return personId;
    }

    /// <summary>Step 3: enough similar unassigned faces become a new unnamed person.</summary>
    private async Task<Guid> NewGroupAsync(ApplicationDbContext db, Face face, List<long> neighbours, CancellationToken ct)
    {
        var person = new Person { Id = Guid.NewGuid(), EmbeddingModel = _model };
        db.People.Add(person);
        face.PersonId = person.Id;
        face.AssignedBy = FaceAssignment.Auto;
        await db.SaveChangesAsync(ct);
        await db.Faces.Where(f => neighbours.Contains(f.Id) && f.PersonId == null && f.AssignedBy != FaceAssignment.Rejected)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.PersonId, person.Id).SetProperty(f => f.AssignedBy, FaceAssignment.Auto), ct);
        foreach (var id in neighbours) _unassigned.Remove(id);
        _names[person.Id] = null;
        logger.LogInformation("New group of {Count} similar faces (person {PersonId}).", neighbours.Count + 1, person.Id);
        return person.Id;
    }

    /// <summary>Rebuilds a person's reference faces when this face adds variety (or they have room),
    /// and refreshes that person in the index. True when the references changed.</summary>
    private async Task<bool> MaybeRebuildAsync(ApplicationDbContext db, Guid personId, float[] embedding,
        FaceService.ReferenceBars bars, CancellationToken ct)
    {
        var mine = _references.Where(r => r.PersonId == personId).Select(r => r.Embedding).ToList();
        var isMerged = await db.People.AsNoTracking().Where(p => p.Id == personId).Select(p => p.IsMerged).FirstOrDefaultAsync(ct);
        var cap = isMerged ? FaceSettings.MaxReferenceFacesMerged : FaceSettings.MaxReferenceFaces;
        if (!FaceReferenceSelector.AddsVariety(embedding, mine, mine.Count, cap)) return false;

        await FaceService.RebuildReferencesAsync(db, personId, bars, ct);
        var refreshed = await db.PersonReferenceFaces.AsNoTracking()
            .Where(r => r.PersonId == personId && r.EmbeddingModel == _model)
            .Select(r => r.Embedding).ToListAsync(ct);
        _references.RemoveAll(r => r.PersonId == personId);
        _references.AddRange(refreshed.Select(e => new Reference(personId, FaceSettings.FromBytes(e))));
        return true;
    }

    /// <summary>The recognizer people were last switched over to (Faces.ActiveEmbeddingModel); read
    /// once, then kept up to date here.</summary>
    private string? _switchedModel;

    /// <summary>
    /// The nodes switched recognizers: the active model (which follows the newest face) isn't the
    /// one people were last switched over to. Recorded in a setting, so a server restart between the
    /// switch and the first new face doesn't hide it. Every person's reference faces and centroid are
    /// rebuilt for the new model (FaceReembedService has usually re-embedded their references
    /// already), the gallery version bumps so the nodes fetch the new model's gallery, and
    /// RecognizerSwitched has the ungrouped faces recognized again. Nothing to do on a first run with
    /// no faces from another model.
    /// </summary>
    private async Task FinishRecognizerSwitchAsync(ApplicationDbContext db, ISettingsResolver settings, IFaceService faces,
        CancellationToken ct)
    {
        if (_model is null) return;
        _switchedModel ??= await settings.GetRawAsync(FaceSettings.ActiveEmbeddingModelKey, ct: ct) ?? "";
        if (string.Equals(_switchedModel, _model, StringComparison.Ordinal)) return;

        var previous = _switchedModel;
        var model = _model;
        await settings.SetGlobalAsync(FaceSettings.ActiveEmbeddingModelKey, model, ct: ct);
        _switchedModel = model;
        if (previous.Length == 0
            && !await db.Faces.AnyAsync(f => f.EmbeddingModel != null && f.EmbeddingModel != model, ct)
            && !await db.PersonReferenceFaces.AnyAsync(r => r.EmbeddingModel != model, ct))
            return;

        var bars = await FaceService.ReferenceBarsAsync(settings, ct);
        var people = await db.People.AsNoTracking().Select(p => p.Id).ToListAsync(ct);
        foreach (var personId in people) await FaceService.RebuildReferencesAsync(db, personId, bars, ct);
        await faces.BumpGalleryVersionAsync(ct);
        await LoadIndexAsync(db, await settings.GetRawAsync(FaceSettings.GalleryVersionKey, ct: ct), ct);
        logger.LogInformation("Face recognizer switched from {Previous} to {Model}: reference faces rebuilt for {People} people.",
            previous.Length == 0 ? "an earlier model" : previous, _model, people.Count);
        RecognizerSwitched?.Invoke();
    }

    /// <summary>Raised once the server has switched to a new recognizer, so FaceReembedService can
    /// recognize the ungrouped faces again with it.</summary>
    public event Action? RecognizerSwitched;

    private async Task LoadIndexAsync(ApplicationDbContext db, string? version, CancellationToken ct)
    {
        _model = await FaceService.ActiveEmbeddingModelAsync(db, ct);
        var references = await db.PersonReferenceFaces.AsNoTracking().Where(r => r.EmbeddingModel == _model)
            .Select(r => new { r.PersonId, r.Embedding }).ToListAsync(ct);
        _references = [.. references.Select(r => new Reference(r.PersonId, FaceSettings.FromBytes(r.Embedding)))];

        _names.Clear();
        foreach (var p in await db.People.AsNoTracking().Select(p => new { p.Id, p.Name }).ToListAsync(ct))
            _names[p.Id] = p.Name;

        _unassigned.Clear();
        var unassigned = await db.Faces.AsNoTracking()
            .Where(f => f.PersonId == null && f.AssignedBy != FaceAssignment.Rejected && f.Embedding != null
                && f.EmbeddingModel == _model && f.Clustered)
            .OrderByDescending(f => f.AtUtc).Take(MaxUnassignedInMemory)
            .Select(f => new { f.Id, f.Embedding, f.AtUtc }).ToListAsync(ct);
        foreach (var u in unassigned) _unassigned[u.Id] = (FaceSettings.FromBytes(u.Embedding), u.AtUtc);

        _indexVersion = version;
        _indexLoaded = true;
        logger.LogInformation("Face index loaded: {References} reference faces of {People} people, {Unassigned} faces waiting for a group ({Model}).",
            _references.Count, _references.Select(r => r.PersonId).Distinct().Count(), _unassigned.Count, _model);
    }

    private void TrimUnassigned()
    {
        if (_unassigned.Count <= MaxUnassignedInMemory) return;
        foreach (var id in _unassigned.OrderBy(u => u.Value.AtUtc).Take(_unassigned.Count - MaxUnassignedInMemory).Select(u => u.Key).ToList())
            _unassigned.Remove(id);
    }
}
