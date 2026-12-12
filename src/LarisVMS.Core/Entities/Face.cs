namespace LarisVMS.Core.Entities;

/// <summary>How a face got its person.</summary>
public enum FaceAssignment
{
    /// <summary>Not assigned to anyone (yet).</summary>
    None = 0,
    /// <summary>Grouped or matched automatically.</summary>
    Auto = 1,
    /// <summary>Someone put it on this person; automatic grouping never moves it.</summary>
    Manual = 2,
    /// <summary>Someone said "not this person": it goes back to the unassigned faces, and automatic
    /// grouping leaves it alone (so it isn't put straight back on the same person).</summary>
    Rejected = 3,
}

/// <summary>
/// The single best face of one tracked person in one AI-detection span — one row per
/// <see cref="DetectedObject"/>, not one per frame, however long the person was in view (the Vision
/// Service keeps the best look per track, across a person hidden and back).
///
/// Linked to its object with ON DELETE SET NULL rather than cascade, so a face can outlive its
/// footage when Faces.UnknownRetentionDays asks for it (<see cref="KeepUntilUtc"/>); otherwise the
/// retention sweep deletes a face as soon as its object is gone. The thumbnail lives here, in the
/// database, so it stays with the face.
/// </summary>
public class Face
{
    public long Id { get; set; }
    public Guid CameraId { get; set; }

    /// <summary>The span (snapshot) it came from. Plain column; null once the span is gone.</summary>
    public long? MotionSpanId { get; set; }
    public long? DetectedObjectId { get; set; }
    public DetectedObject? DetectedObject { get; set; }

    public DateTime AtUtc { get; set; }

    /// <summary>Normalized 0-1 in the camera's frame.</summary>
    public double BoxX { get; set; }
    public double BoxY { get; set; }
    public double BoxW { get; set; }
    public double BoxH { get; set; }

    public double DetectorScore { get; set; }
    public double Quality { get; set; }

    /// <summary>float32 bytes, normalized. Null when the face was too small to recognize.</summary>
    public byte[]? Embedding { get; set; }
    public string? EmbeddingModel { get; set; }

    /// <summary>The embedding's length before it was normalized, as the recognizer gave it: short
    /// for something it can't see a face in (the back of a head). Recorded to find the cutoff that
    /// tells those apart; null for faces from before it was recorded.</summary>
    public float? EmbeddingNorm { get; set; }

    /// <summary>WebP, about 160 px on the long edge.</summary>
    public byte[]? Thumbnail { get; set; }

    public Guid? PersonId { get; set; }
    public Person? Person { get; set; }
    public FaceAssignment AssignedBy { get; set; }

    /// <summary>Similarity to the person it was matched to, when matched.</summary>
    public double? MatchScore { get; set; }

    /// <summary>How many looks were recognized while the person was tracked.</summary>
    public int Looks { get; set; }

    /// <summary>The Vision Service decided this face matched nobody (three looks, or the person left).</summary>
    public bool UnknownConfirmed { get; set; }

    /// <summary>Set when Faces.UnknownRetentionDays keeps an unnamed face longer than its footage:
    /// the retention sweep deletes it after this, not with the footage.</summary>
    public DateTime? KeepUntilUtc { get; set; }

    /// <summary>Whether automatic grouping has looked at this face yet.</summary>
    public bool Clustered { get; set; }
}
