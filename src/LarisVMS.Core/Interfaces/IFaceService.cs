using LarisVMS.Core.Dtos;

namespace LarisVMS.Core.Interfaces;

/// <summary>
/// People and their faces: listing, naming, merging, moving, and the gallery the nodes match against.
/// Every change that affects recognition bumps the gallery version (FaceSettings.GalleryVersionKey)
/// so the nodes fetch it again, and is written to the audit log. Callers check Faces.View /
/// Faces.Edit and per-camera playback access; <paramref name="cameraIds"/> arguments, where given,
/// limit results to the cameras the viewer may see. A change by a <see cref="FaceActor"/> limited to
/// some cameras throws <see cref="UnauthorizedAccessException"/> when it would touch a person or face
/// seen on a camera outside them.
/// </summary>
public interface IFaceService
{
    Task<List<PersonSummaryDto>> ListPeopleAsync(bool includeHidden, bool includeUnnamed, IReadOnlyCollection<Guid>? cameraIds, CancellationToken ct = default);
    Task<PersonSummaryDto?> GetPersonAsync(Guid personId, CancellationToken ct = default);
    /// <summary>The person a merged-away id now points at (or the id itself).</summary>
    Task<Guid> ResolveAsync(Guid personId, CancellationToken ct = default);
    Task<FacePage> GetFacesAsync(FaceQuery query, CancellationToken ct = default);
    Task<PersonStatsDto> GetStatsAsync(Guid personId, IReadOnlyCollection<Guid>? cameraIds, DateTime? fromUtc, DateTime? toUtc, CancellationToken ct = default);
    Task<(byte[] Image, Guid CameraId)?> GetFaceThumbnailAsync(long faceId, CancellationToken ct = default);
    Task<byte[]?> GetPersonCoverAsync(Guid personId, IReadOnlyCollection<Guid>? cameraIds, CancellationToken ct = default);
    /// <summary>The newest snapshots the person was recognized in, one per snapshot with their best face
    /// there, for picking a cover photo.</summary>
    Task<List<PersonSnapshotDto>> GetPersonSnapshotsAsync(Guid personId, IReadOnlyCollection<Guid>? cameraIds, int max, CancellationToken ct = default);
    /// <summary>Named people, for pickers (alert rules, filters).</summary>
    Task<List<(Guid Id, string Name)>> ListNamedAsync(CancellationToken ct = default);
    /// <summary>The faces in each span, for snapshot name badges: a named person, or null for a face
    /// that matched nobody named.</summary>
    Task<Dictionary<long, List<(Guid PersonId, string Name)?>>> NamesForSpansAsync(IReadOnlyCollection<long> spanIds, CancellationToken ct = default);

    Task RenameAsync(Guid personId, string? name, FaceActor actor, CancellationToken ct = default);
    Task SetHiddenAsync(Guid personId, bool hidden, FaceActor actor, CancellationToken ct = default);
    Task SetCoverAsync(Guid personId, long faceId, FaceActor actor, CancellationToken ct = default);
    /// <summary>Merges <paramref name="mergeIds"/> into <paramref name="keepId"/>: every face, the
    /// reference faces (kept for variety), alert rules, and activity history move over.</summary>
    Task MergeAsync(Guid keepId, IReadOnlyCollection<Guid> mergeIds, FaceActor actor, CancellationToken ct = default);
    /// <summary>Moves faces to <paramref name="targetPersonId"/>, or to a new unnamed person when null
    /// (split off). Placed by hand, so grouping never moves them back.</summary>
    Task<Guid> MoveFacesAsync(IReadOnlyCollection<long> faceIds, Guid? targetPersonId, FaceActor actor, CancellationToken ct = default);
    /// <summary>"Not this person": the faces leave their person for the unassigned faces, and
    /// automatic grouping never places them again.</summary>
    Task RejectFacesAsync(IReadOnlyCollection<long> faceIds, FaceActor actor, CancellationToken ct = default);
    /// <summary>Deletes the person with all their faces and reference faces.</summary>
    Task DeleteAsync(Guid personId, FaceActor actor, CancellationToken ct = default);
    /// <summary>How many saved faces are below the global Faces.Confidence (any face), or below the
    /// current Faces.MinClarity (excluding faces placed by hand and chosen pictures).</summary>
    Task<int> CountUnclearFacesAsync(IReadOnlyCollection<Guid>? cameraIds = null, CancellationToken ct = default);
    /// <summary>Deletes the faces <see cref="CountUnclearFacesAsync"/> counts, and reference faces
    /// copied from faces below the bar; returns how many faces went.</summary>
    Task<int> RemoveUnclearFacesAsync(FaceActor actor, CancellationToken ct = default);
    /// <summary>A new or existing person from faces found in an uploaded photo.</summary>
    Task<Guid> EnrollAsync(Guid? personId, string? name, IReadOnlyList<EnrollFaceItem> faces, FaceActor actor, CancellationToken ct = default);
    Task<List<PersonMergeSuggestion>> GetMergeSuggestionsAsync(int max, IReadOnlyCollection<Guid>? cameraIds = null, CancellationToken ct = default);

    Task<VisionFaceGallery> GetGalleryAsync(CancellationToken ct = default);
    Task BumpGalleryVersionAsync(CancellationToken ct = default);
}
