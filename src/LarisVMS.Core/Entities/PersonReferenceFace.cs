namespace LarisVMS.Core.Entities;

/// <summary>
/// One face kept on a person for recognition: the embedding and a small thumbnail, copied off a
/// <see cref="Face"/> (or an uploaded photo) so it stays when that face's footage is deleted. A
/// person keeps up to FaceSettings.MaxReferenceFaces of them (more once merged), chosen for variety
/// rather than quality alone — one per distinct look (daylight, night IR, glasses, a side angle) — so
/// any of those looks is recognized. Deleted with the person.
/// </summary>
public class PersonReferenceFace
{
    public long Id { get; set; }
    public Guid PersonId { get; set; }
    public Person Person { get; set; } = null!;

    public byte[] Embedding { get; set; } = [];
    public string EmbeddingModel { get; set; } = string.Empty;
    public byte[]? Thumbnail { get; set; }
    public double Quality { get; set; }

    /// <summary>The face it was copied from. Plain column; null for an uploaded photo.</summary>
    public long? SourceFaceId { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;
}
