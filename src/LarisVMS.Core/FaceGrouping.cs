namespace LarisVMS.Core;

/// <summary>
/// The decisions FaceClusteringService makes when it groups a face, kept free of the database so
/// they can be tested.
///
/// One sighting can reach the server as several faces: a person in view across consecutive
/// detection spans gets a face for each span, all copies of the track's one best look. They count
/// as one face when grouping, so a single walk past a camera never makes a new person by itself.
/// </summary>
public static class FaceGrouping
{
    /// <summary>One of each set of copies (similarity of at least
    /// <see cref="FaceReferenceSelector.CopySimilarity"/>), in the order given.</summary>
    public static List<float[]> DistinctLooks(IEnumerable<float[]> embeddings)
    {
        var kept = new List<float[]>();
        foreach (var e in embeddings)
        {
            if (e.Length == 0) continue;
            if (!kept.Any(k => FaceSettings.Similarity(k, e) >= FaceReferenceSelector.CopySimilarity)) kept.Add(e);
        }
        return kept;
    }

    /// <summary>Whether a face and its unassigned neighbours are enough distinct looks to make a new
    /// person: copies of one look count once.</summary>
    public static bool IsEnoughForGroup(float[] face, IEnumerable<float[]> neighbours, int minFaces) =>
        DistinctLooks(neighbours.Prepend(face)).Count >= Math.Max(2, minFaces);

    /// <summary>
    /// The person an embedding belongs to, by their best reference face: a named person at
    /// <paramref name="matchThreshold"/>, an unnamed group at <paramref name="clusterSimilarity"/>.
    /// Null when nobody reaches their bar.
    /// </summary>
    public static (Guid PersonId, float Similarity)? BestPerson(float[] embedding,
        IEnumerable<(Guid PersonId, float[] Embedding)> references, Func<Guid, bool> isNamed,
        double matchThreshold, double clusterSimilarity)
    {
        var best = new Dictionary<Guid, float>();
        foreach (var (personId, reference) in references)
        {
            var s = FaceSettings.Similarity(embedding, reference);
            if (!best.TryGetValue(personId, out var b) || s > b) best[personId] = s;
        }

        (Guid, float)? chosen = null;
        foreach (var (personId, s) in best)
        {
            var bar = isNamed(personId) ? matchThreshold : clusterSimilarity;
            if (s >= bar && (chosen is null || s > chosen.Value.Item2)) chosen = (personId, s);
        }
        return chosen;
    }

    /// <summary>
    /// The person a would-be new group belongs to after all. Each of its faces may miss everyone on
    /// its own, since one look of a small CCTV face is noisy, but the average of several distinct
    /// looks is steadier. When that average reaches a person's bar, the group is that person.
    /// </summary>
    public static (Guid PersonId, float Similarity)? GroupMatch(float[] face, IEnumerable<float[]> neighbours,
        IEnumerable<(Guid PersonId, float[] Embedding)> references, Func<Guid, bool> isNamed,
        double matchThreshold, double clusterSimilarity)
    {
        var looks = DistinctLooks(neighbours.Prepend(face));
        if (looks.Count < 2) return null;
        var centroid = FaceReferenceSelector.Centroid(looks);
        return centroid is null ? null : BestPerson(centroid, references, isNamed, matchThreshold, clusterSimilarity);
    }
}
