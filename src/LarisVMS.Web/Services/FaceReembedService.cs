using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using LarisVMS.Core;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Interfaces;
using LarisVMS.Infrastructure.Data;
using LarisVMS.Infrastructure.Services;

namespace LarisVMS.Web.Services;

/// <summary>
/// Carries people over to a new face recognizer. Embeddings from two recognizers can't be compared,
/// so after a switch every named person would otherwise be a stranger until they were named again.
/// This has a node recognize each reference face's stored thumbnail again with the configured models
/// and adds the result as a reference face in the new model. The old ones are kept, so switching back
/// needs no second pass.
///
/// Then, once the server is on the new recognizer, the ungrouped faces are recognized again too and
/// grouped again, so faces that matched nobody under the old model can now match.
///
/// Queued when Faces.EmbedderModel is saved with a new value, when the server switches recognizer,
/// or by hand from Detection settings.
/// It is resumable: a reference that already has its twin in the new model is skipped. When the
/// nodes are already on the new model, the people's references and centroids are rebuilt and the
/// gallery version bumps. Otherwise FaceClusteringService does that when the first new face arrives.
/// </summary>
public sealed class FaceReembedService(IServiceScopeFactory scopeFactory, NodeControlClient nodeControl,
    FaceClusteringService clustering, ILogger<FaceReembedService> logger) : BackgroundService
{
    private const int BatchSize = 16;
    private const int Attempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(20);

    private readonly Channel<bool> _trigger = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Where the last run is. Model is the recognizer's embedding model name, once a node has
    /// said it.</summary>
    public sealed record ReembedStatus(bool Running, int Done, int Total, string? Model, string? Error, DateTime? FinishedUtc);

    public ReembedStatus Status { get; private set; } = new(false, 0, 0, null, null, null);

    /// <summary>Asks for a run; a run already waiting covers this one too.</summary>
    public void Queue() => _trigger.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Once the server is on the new recognizer, the ungrouped faces can be recognized again.
        clustering.RecognizerSwitched += Queue;
        try
        {
            await foreach (var _ in _trigger.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await RunAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Re-embedding reference faces failed.");
                    Status = Status with { Running = false, Error = ex.Message, FinishedUtc = DateTime.UtcNow };
                }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private sealed record Source(long Id, Guid PersonId, string EmbeddingModel, byte[] Thumbnail, double Quality, long? SourceFaceId);

    private async Task RunAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsResolver>();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeService>();
        var faces = scope.ServiceProvider.GetRequiredService<IFaceService>();

        var detector = await settings.GetAsync(FaceSettings.DetectorModelKey, FaceSettings.DefaultDetectorModel, ct: ct);
        var embedder = await settings.GetAsync(FaceSettings.EmbedderModelKey, FaceSettings.DefaultEmbedderModel, ct: ct);

        var sources = (await db.PersonReferenceFaces.AsNoTracking().Where(r => r.Thumbnail != null)
                .Select(r => new { r.Id, r.PersonId, r.EmbeddingModel, r.Thumbnail, r.Quality, r.SourceFaceId })
                .ToListAsync(ct))
            .Select(r => new Source(r.Id, r.PersonId, r.EmbeddingModel, r.Thumbnail!, r.Quality, r.SourceFaceId))
            .ToList();
        Status = new ReembedStatus(true, 0, sources.Count, null, null, null);
        if (sources.Count == 0)
        {
            await ReembedUngroupedAsync(db, nodes, detector, embedder, null, ct);
            Status = Status with { Running = false, Done = Status.Total, FinishedUtc = DateTime.UtcNow };
            return;
        }
        logger.LogInformation("Re-embedding up to {Count} reference faces with {Detector} + {Embedder}.", sources.Count, detector, embedder);

        // The recognizer's embedding model name comes back with the first batch; until then nothing
        // can be skipped.
        string? model = null;
        var pending = new Queue<Source>(sources);
        HashSet<(Guid, long)> twinsByFace = [];
        HashSet<(Guid, string)> twinsByThumbnail = [];
        var touched = new HashSet<Guid>();
        var done = 0;
        var added = 0;
        var missed = 0;

        while (pending.Count > 0)
        {
            var batch = new List<Source>();
            while (batch.Count < BatchSize && pending.TryDequeue(out var s))
            {
                if (model is not null && (s.EmbeddingModel == model || HasTwin(s)))
                {
                    done++;
                    continue;
                }
                batch.Add(s);
            }
            if (batch.Count == 0) break;

            var response = await EmbedAsync(nodes, new EmbedFacesRequest(detector, embedder,
                [.. batch.Select(s => new EmbedFaceInput(s.Id, s.Thumbnail))]), ct);
            if (model is null)
            {
                model = response.Items.FirstOrDefault()?.EmbeddingModel;
                if (string.IsNullOrWhiteSpace(model)) throw new InvalidOperationException("The node didn't say which recognizer it used.");
                // Twins already in the new model (an earlier run, or references from new faces).
                var existing = await db.PersonReferenceFaces.AsNoTracking().Where(r => r.EmbeddingModel == model)
                    .Select(r => new { r.PersonId, r.SourceFaceId, r.Thumbnail }).ToListAsync(ct);
                twinsByFace = [.. existing.Where(r => r.SourceFaceId != null).Select(r => (r.PersonId, r.SourceFaceId!.Value))];
                twinsByThumbnail = [.. existing.Where(r => r.SourceFaceId == null && r.Thumbnail != null).Select(r => (r.PersonId, Hash(r.Thumbnail!)))];
                Status = Status with { Model = model };
            }

            var byKey = batch.ToDictionary(s => s.Id);
            foreach (var result in response.Items)
            {
                if (!byKey.TryGetValue(result.Key, out var s)) continue;
                done++;
                if (s.EmbeddingModel == model || HasTwin(s)) continue;
                if (result.Embedding is not { Length: > 0 } embedding || !embedding.All(float.IsFinite))
                {
                    missed++;
                    continue;
                }
                db.PersonReferenceFaces.Add(new PersonReferenceFace
                {
                    PersonId = s.PersonId, Embedding = FaceSettings.ToBytes(embedding), EmbeddingModel = model,
                    Thumbnail = s.Thumbnail, Quality = s.Quality, SourceFaceId = s.SourceFaceId,
                });
                if (s.SourceFaceId is { } faceId) twinsByFace.Add((s.PersonId, faceId));
                else twinsByThumbnail.Add((s.PersonId, Hash(s.Thumbnail)));
                touched.Add(s.PersonId);
                added++;
            }
            await db.SaveChangesAsync(ct);
            Status = Status with { Done = done };
        }

        // Already on the new model: rebuild now. Otherwise FaceClusteringService does it when the
        // first face from the new model arrives.
        if (touched.Count > 0 && await FaceService.ActiveEmbeddingModelAsync(db, ct) == model)
        {
            var bars = await FaceService.ReferenceBarsAsync(settings, ct);
            foreach (var personId in touched) await FaceService.RebuildReferencesAsync(db, personId, bars, ct);
            await faces.BumpGalleryVersionAsync(ct);
            clustering.Invalidate();
        }
        logger.LogInformation("Re-embedded reference faces for {Model}: {Added} added for {People} people, {Missed} with no face found.",
            model, added, touched.Count, missed);

        await ReembedUngroupedAsync(db, nodes, detector, embedder, model, ct);
        Status = Status with { Running = false, Done = Status.Total, FinishedUtc = DateTime.UtcNow };

        bool HasTwin(Source s) => s.SourceFaceId is { } faceId
            ? twinsByFace.Contains((s.PersonId, faceId))
            : twinsByThumbnail.Contains((s.PersonId, Hash(s.Thumbnail)));
    }

    /// <summary>
    /// Ungrouped faces (no person, not rejected) recognized again with the new recognizer and sent
    /// back through grouping. They may now match a named person, or each other. Only once the server
    /// is on the new recognizer: until then grouping compares with the old model's faces, so the run
    /// that follows the switch (FaceClusteringService.RecognizerSwitched) does it. Each face's old
    /// embedding is replaced; switching back re-embeds it again.
    /// </summary>
    private async Task ReembedUngroupedAsync(ApplicationDbContext db, INodeService nodes, string detector, string embedder,
        string? model, CancellationToken ct)
    {
        var active = await FaceService.ActiveEmbeddingModelAsync(db, ct);
        if (model is not null && model != active)
        {
            logger.LogInformation("Ungrouped faces will be re-embedded once the first face from {Model} arrives.", model);
            return;
        }

        var ids = await db.Faces.AsNoTracking()
            .Where(f => f.PersonId == null && f.AssignedBy != FaceAssignment.Rejected && f.Embedding != null
                && f.Thumbnail != null && f.EmbeddingModel != active)
            .OrderByDescending(f => f.AtUtc).Select(f => f.Id).Take(MaxUngroupedFaces).ToListAsync(ct);
        if (ids.Count == 0) return;
        Status = Status with { Total = Status.Total + ids.Count };
        logger.LogInformation("Re-embedding {Count} ungrouped faces for {Model}.", ids.Count, active);

        var regrouped = 0;
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            var rows = await db.Faces.Where(f => chunk.Contains(f.Id)).ToListAsync(ct);
            var response = await EmbedAsync(nodes, new EmbedFacesRequest(detector, embedder,
                [.. rows.Select(f => new EmbedFaceInput(f.Id, f.Thumbnail!))]), ct);
            // The nodes answered with another recognizer than the server is on: leave these be.
            if (response.Items.FirstOrDefault()?.EmbeddingModel is { } answered && answered != active)
            {
                logger.LogWarning("The node re-embedded with {Answered}, not {Active}; ungrouped faces left as they are.", answered, active);
                return;
            }

            var byId = rows.ToDictionary(f => f.Id);
            var changed = new List<Face>();
            foreach (var result in response.Items)
            {
                if (!byId.TryGetValue(result.Key, out var face)) continue;
                if (result.Embedding is not { Length: > 0 } embedding || !embedding.All(float.IsFinite)) continue;
                face.Embedding = FaceSettings.ToBytes(embedding);
                face.EmbeddingModel = result.EmbeddingModel;
                face.EmbeddingNorm = null;
                face.MatchScore = null;
                face.Clustered = false;
                changed.Add(face);
            }
            await db.SaveChangesAsync(ct);
            Status = Status with { Done = Status.Done + chunk.Length };

            if (changed.Count == 0) continue;
            var objectIds = changed.Where(f => f.DetectedObjectId != null).Select(f => f.DetectedObjectId!.Value).ToList();
            var objects = await db.DetectedObjects.AsNoTracking()
                .Where(o => objectIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, ct);
            foreach (var face in changed)
            {
                var obj = face.DetectedObjectId is { } oid ? objects.GetValueOrDefault(oid) : null;
                clustering.Publish(new FaceObservation(face.Id, face.CameraId, face.MotionSpanId, obj?.TrackId ?? 0, face.AtUtc,
                    null, null, face.UnknownConfirmed, true, obj?.BoxX, obj?.BoxY, obj?.BoxW, obj?.BoxH, Replay: true));
                regrouped++;
            }
        }
        logger.LogInformation("Sent {Count} re-embedded ungrouped faces to be grouped again ({Model}).", regrouped, active);
    }

    /// <summary>The newest ungrouped faces re-embedded in one run; older ones keep their embedding
    /// (and age out with their footage).</summary>
    private const int MaxUngroupedFaces = 5000;

    /// <summary>One batch, through the first node that answers. The first call can time out while a
    /// node loads the models, so it's tried again after a pause.</summary>
    private async Task<EmbedFacesResponse> EmbedAsync(INodeService nodes, EmbedFacesRequest request, CancellationToken ct)
    {
        string? error = null;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            foreach (var node in (await nodes.ListAsync(ct)).OrderByDescending(n => n.LastSeenAt))
            {
                var (result, nodeError) = await nodeControl.EmbedFacesAsync(node, request, ct);
                if (result is not null) return result;
                error = nodeError ?? error;
            }
            if (attempt < Attempts) await Task.Delay(RetryDelay, ct);
        }
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(error)
            ? "No node could re-embed the faces. Turn face detection on for a camera on a node first."
            : error);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
