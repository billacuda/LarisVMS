namespace LarisVMS.Core.Dtos;

/// <summary>One person on the People page. LastSeenUtc is UTC; pages show it in the viewer's time.</summary>
public record PersonSummaryDto(Guid Id, string? Name, bool IsHidden, int FaceCount, long? CoverFaceId,
    DateTime? FirstSeenUtc, DateTime? LastSeenUtc, int ReferenceCount);

/// <summary>One appearance of a person (or an unassigned face).</summary>
public record FaceDto(long Id, Guid CameraId, string CameraName, DateTime AtUtc, long? SpanId,
    Guid? PersonId, string? PersonName, double? MatchScore, double Quality, bool Manual, bool HasEmbedding);

public record FacePage(List<FaceDto> Items, int Total);

/// <summary>A snapshot (motion span) a person was recognized in, with their best face in it — what the
/// Person page offers as a cover photo. AtUtc is UTC.</summary>
public record PersonSnapshotDto(long SpanId, Guid CameraId, DateTime AtUtc, long FaceId);

/// <summary>Filters for a person's appearances. Times are UTC.</summary>
public record FaceQuery(Guid? PersonId, IReadOnlyCollection<Guid>? CameraIds, DateTime? FromUtc, DateTime? ToUtc,
    int Skip = 0, int Take = 60, bool UnassignedOnly = false);

/// <summary>Counts for the Person page: per camera, and every appearance time (UTC, newest 20,000) for the
/// weekday × hour chart the browser draws in the viewer's own time. Total, the cameras, first/last seen,
/// and the times include the person's activity history (PersonActivityHourly), so they outlast the
/// footage; an appearance known only from that history is timed at the middle of its hour. FaceCount is
/// only the faces still kept.</summary>
public record PersonStatsDto(int Total, DateTime? FirstSeenUtc, DateTime? LastSeenUtc,
    List<PersonCameraCount> Cameras, List<DateTime> TimesUtc, int FaceCount = 0);

public record PersonCameraCount(Guid CameraId, string CameraName, int Count);

/// <summary>Two people who may be the same: their closest reference faces are this similar.</summary>
public record PersonMergeSuggestion(Guid A, string? NameA, long? CoverA, Guid B, string? NameB, long? CoverB, double Similarity);

/// <summary>Another person already has this name (names are unique, ignoring case). The way to make
/// them one person is to merge them.</summary>
public sealed class PersonNameTakenException(string name) : Exception($"There's already a person named {name}.")
{
    public string Name { get; } = name;
}

/// <summary>A face a node's Vision Service found in an uploaded photo, for enrolling a person.</summary>
public record EnrollFaceItem(double X, double Y, double W, double H, double Score, float[] Embedding, string EmbeddingModel, byte[]? Thumbnail);

/// <summary>Web -> Node -> Vision Service (POST /faces/enroll): find and recognize the faces in a photo.</summary>
public record EnrollPhotoRequest(byte[] Image);

public record EnrollPhotoResponse(List<EnrollFaceItem> Faces);

/// <summary>Web -> Node -> Vision Service (POST /faces/embed): recognize the face in each stored face
/// thumbnail again with the named models, so reference faces carry over to a new recognizer.</summary>
public record EmbedFacesRequest(string DetectorModel, string EmbedderModel, List<EmbedFaceInput> Items);

/// <summary>One thumbnail to recognize again; <paramref name="Key"/> comes back with its result.</summary>
public record EmbedFaceInput(long Key, byte[] Image);

/// <summary>Embedding is null when no face was found in the thumbnail.</summary>
public record EmbedFaceResult(long Key, float[]? Embedding, string EmbeddingModel);

public record EmbedFacesResponse(List<EmbedFaceResult> Items);

/// <summary>Who is changing people or faces, for the audit log, and the cameras they may act on:
/// null <see cref="CameraIds"/> means every camera. A plain user name (tests, background work) is
/// unrestricted.</summary>
public record FaceActor(string UserName, string? UserId = null, string? Ip = null, IReadOnlyCollection<Guid>? CameraIds = null)
{
    public static implicit operator FaceActor(string userName) => new(userName);
}
