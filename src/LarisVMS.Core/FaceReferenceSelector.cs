namespace LarisVMS.Core;

/// <summary>
/// Picks which reference faces a person keeps when there are more than the cap: the most redundant
/// face (the one most similar to another kept face) goes first, lower quality breaking ties. That
/// keeps one face for each distinct look — daylight and night IR, with and without glasses, front
/// and side — instead of twenty near-identical daylight shots, so a merged person is recognized in
/// every look they were merged from.
///
/// Before that, two kinds of face are set aside: copies (the same look saved again for another
/// span of one track), and outliers, faces like none of the person's others. Variety alone would
/// keep an outlier first, and an outlier is almost always the back of a head or a face put on the
/// wrong person, which then matches strangers. A real second look (night IR, glasses) still
/// resembles at least one other face of the person.
/// </summary>
public static class FaceReferenceSelector
{
    /// <param name="Enrolled">An uploaded photo: never set aside as an outlier.</param>
    public readonly record struct Candidate(long Key, float[] Embedding, double Quality, bool Enrolled = false);

    /// <summary>Similarity at or above which two faces are copies of one look.</summary>
    public const double CopySimilarity = 0.999;

    /// <summary>A face whose best similarity to every other candidate is below this is an outlier.
    /// Faces of different people score about 0.1-0.3 with this recognizer; one person's about 0.4+.</summary>
    public const double OutlierSimilarity = 0.3;

    /// <summary>The fewest candidates for outliers to be set aside: with two or three there's no
    /// telling which one is the odd one out.</summary>
    public const int MinCandidatesForOutliers = 4;

    /// <summary>The keys to keep, at most <paramref name="cap"/>.</summary>
    public static HashSet<long> Select(IReadOnlyList<Candidate> candidates, int cap)
    {
        var kept = WithoutOutliers(WithoutCopies(candidates.Where(c => c.Embedding.Length > 0)));
        while (kept.Count > Math.Max(1, cap))
        {
            var dropIndex = 0;
            var worstRedundancy = double.MinValue;
            for (var i = 0; i < kept.Count; i++)
            {
                var redundancy = double.MinValue;
                for (var j = 0; j < kept.Count; j++)
                {
                    if (i == j) continue;
                    var s = FaceSettings.Similarity(kept[i].Embedding, kept[j].Embedding);
                    if (s > redundancy) redundancy = s;
                }
                // Of two equally redundant faces, drop the worse one.
                if (redundancy > worstRedundancy + 1e-6
                    || (Math.Abs(redundancy - worstRedundancy) <= 1e-6 && kept[i].Quality < kept[dropIndex].Quality))
                {
                    worstRedundancy = redundancy;
                    dropIndex = i;
                }
            }
            kept.RemoveAt(dropIndex);
        }
        return [.. kept.Select(c => c.Key)];
    }

    /// <summary>One of each set of copies: the enrolled one, else the better one.</summary>
    private static List<Candidate> WithoutCopies(IEnumerable<Candidate> candidates)
    {
        var kept = new List<Candidate>();
        foreach (var c in candidates.OrderByDescending(c => c.Enrolled).ThenByDescending(c => c.Quality))
        {
            if (!kept.Any(k => FaceSettings.Similarity(k.Embedding, c.Embedding) >= CopySimilarity)) kept.Add(c);
        }
        return kept;
    }

    private static List<Candidate> WithoutOutliers(List<Candidate> candidates)
    {
        if (candidates.Count < MinCandidatesForOutliers) return candidates;
        var kept = candidates.Where((c, i) => c.Enrolled || candidates.Where((_, j) => j != i)
            .Any(o => FaceSettings.Similarity(c.Embedding, o.Embedding) >= OutlierSimilarity)).ToList();
        // Nothing resembles anything else: no consensus to judge by, so leave it to variety.
        return kept.Count == 0 ? candidates : kept;
    }

    /// <summary>Whether a new face adds something a person's references don't already cover: it is
    /// less similar to all of them than <paramref name="maxSimilarity"/>, or there's room.</summary>
    public static bool AddsVariety(float[] embedding, IEnumerable<float[]> references, int count, int cap, double maxSimilarity = 0.85)
    {
        if (count < cap) return true;
        foreach (var r in references)
            if (FaceSettings.Similarity(embedding, r) >= maxSimilarity) return false;
        return true;
    }

    /// <summary>The normalized mean of the embeddings, or null when there are none.</summary>
    public static float[]? Centroid(IEnumerable<float[]> embeddings)
    {
        float[]? sum = null;
        foreach (var e in embeddings)
        {
            if (e.Length == 0) continue;
            sum ??= new float[e.Length];
            for (var i = 0; i < Math.Min(sum.Length, e.Length); i++) sum[i] += e[i];
        }
        if (sum is null) return null;
        FaceSettings.Normalize(sum);
        return sum;
    }
}
