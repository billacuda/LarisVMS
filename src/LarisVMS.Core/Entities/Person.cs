namespace LarisVMS.Core.Entities;

/// <summary>
/// One person recognized by face. Created unnamed when enough similar faces group together (the way
/// Immich does it); someone with Faces.Edit names it. A named person is in the gallery every node
/// matches live faces against, through their <see cref="ReferenceFaces"/>.
/// </summary>
public class Person
{
    public Guid Id { get; set; }

    /// <summary>Null for a group of faces nobody has named yet.</summary>
    public string? Name { get; set; }

    /// <summary>Hidden people stay recognized but are left off the People page by default.</summary>
    public bool IsHidden { get; set; }

    /// <summary>The face shown for this person. Plain column, no foreign key; a deleted face falls
    /// back to the newest one.</summary>
    public long? CoverFaceId { get; set; }

    /// <summary>Average of the reference embeddings (float32 bytes), normalized. Only used to rank
    /// candidates quickly; matching compares every reference.</summary>
    public byte[]? CentroidEmbedding { get; set; }
    public string? EmbeddingModel { get; set; }

    /// <summary>True once two or more people were merged into this one: it then keeps more
    /// reference faces, one per distinct look.</summary>
    public bool IsMerged { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }

    public List<PersonReferenceFace> ReferenceFaces { get; set; } = [];
}
