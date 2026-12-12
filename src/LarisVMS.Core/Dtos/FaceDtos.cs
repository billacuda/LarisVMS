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
/// weekday × hour chart the browser draws in the viewer's own time.</summary>
public record PersonStatsDto(int Total, DateTime? FirstSeenUtc, DateTime? LastSeenUtc,
    List<PersonCameraCount> Cameras, List<DateTime> TimesUtc);

public record PersonCameraCount(Guid CameraId, string CameraName, int Count);

/// <summary>Two people who may be the same: their closest reference faces are this similar.</summary>
public record PersonMergeSuggestion(Guid A, string? NameA, long? CoverA, Guid B, string? NameB, long? CoverB, double Similarity);

/// <summary>A face a node's Vision Service found in an uploaded photo, for enrolling a person.</summary>
public record EnrollFaceItem(double X, double Y, double W, double H, double Score, float[] Embedding, string EmbeddingModel, byte[]? Thumbnail);

/// <summary>Web -> Node -> Vision Service (POST /faces/enroll): find and recognize the faces in a photo.</summary>
public record EnrollPhotoRequest(byte[] Image);

public record EnrollPhotoResponse(List<EnrollFaceItem> Faces);
