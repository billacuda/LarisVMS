namespace LarisVMS.Vision.Faces;

/// <summary>One named person as the Vision Service matches against: every reference embedding the
/// server keeps for them (one per distinct look, so a person merged from a daylight and a night-IR
/// cluster matches either look).</summary>
public sealed record GalleryPerson(Guid PersonId, string Name, IReadOnlyList<float[]> Embeddings);

/// <summary>The best gallery match for one face.</summary>
public readonly record struct FaceMatch(Guid PersonId, string Name, float Similarity, float Margin);

/// <summary>
/// The named people this node recognizes, pushed by the node from the server whenever it changes.
/// Matching compares a face's embedding with every reference embedding by cosine similarity (the
/// embeddings are L2-normalized, so a dot product) and keeps each person's best; brute force is fast
/// enough for galleries in the tens of thousands of references. Replaced as a whole, never mutated,
/// so a match running on another thread always sees one consistent gallery.
/// </summary>
public sealed class FaceGallery
{
    private sealed record Snapshot(string Version, string EmbeddingModel, IReadOnlyList<GalleryPerson> People);

    private volatile Snapshot _current = new("", "", []);

    public string Version => _current.Version;
    public string EmbeddingModel => _current.EmbeddingModel;
    public int PeopleCount => _current.People.Count;

    public void Replace(string version, string embeddingModel, IReadOnlyList<GalleryPerson> people)
        => _current = new Snapshot(version, embeddingModel, people);

    public string? NameOf(Guid personId) => _current.People.FirstOrDefault(p => p.PersonId == personId)?.Name;

    /// <summary>The closest person at or above <paramref name="threshold"/>, or null. Margin is the gap
    /// to the next-best person, which separates a confident match from a coin toss between two
    /// similar people.</summary>
    public FaceMatch? Match(float[] embedding, string embeddingModel, float threshold)
    {
        var snapshot = _current;
        if (snapshot.People.Count == 0 || !string.Equals(snapshot.EmbeddingModel, embeddingModel, StringComparison.OrdinalIgnoreCase))
            return null;

        GalleryPerson? best = null;
        float bestScore = float.MinValue, secondScore = float.MinValue;
        foreach (var person in snapshot.People)
        {
            var personBest = float.MinValue;
            foreach (var reference in person.Embeddings)
            {
                var s = Dot(embedding, reference);
                if (s > personBest) personBest = s;
            }
            if (personBest > bestScore)
            {
                secondScore = bestScore;
                bestScore = personBest;
                best = person;
            }
            else if (personBest > secondScore)
            {
                secondScore = personBest;
            }
        }

        if (best is null || bestScore < threshold) return null;
        var margin = secondScore == float.MinValue ? bestScore : bestScore - secondScore;
        return new FaceMatch(best.PersonId, best.Name, bestScore, margin);
    }

    public static float Dot(float[] a, float[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        var sum = 0f;
        for (var i = 0; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    public static void Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x * x;
        var norm = (float)Math.Sqrt(sum);
        if (norm <= 0) return;
        for (var i = 0; i < v.Length; i++) v[i] /= norm;
    }
}
