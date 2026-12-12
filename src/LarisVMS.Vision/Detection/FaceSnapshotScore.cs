namespace LarisVMS.Vision.Detection;

/// <summary>
/// How good a face snapshot of a person is, for choosing a person span's snapshot. Once a clear face
/// has been seen, the person's snapshot is taken from the frame that face was seen in, and only a
/// better face replaces it — a later, bigger body shot of someone who has turned away no longer
/// wins (see CameraDetectionPipeline's face-locked person snapshot).
///
/// A recognized face (matched to a person in the gallery) always beats an unknown one; within the
/// same tier the higher <see cref="Quality"/> (FaceQuality.Score, 0-1) wins, by at least
/// <see cref="ImprovementMargin"/> so a person standing still doesn't re-crop on every look.
/// </summary>
public readonly record struct FaceSnapshotScore(bool Recognized, double Quality)
{
    public const double ImprovementMargin = 0.05;

    /// <summary>True when this face should replace <paramref name="current"/> (null: nothing staged yet).</summary>
    public bool Beats(FaceSnapshotScore? current)
    {
        if (current is not { } c) return true;
        if (Recognized != c.Recognized) return Recognized;
        return Quality > c.Quality + ImprovementMargin;
    }
}

/// <summary>A normalized (0-1) box, for the face snapshot's crop area.</summary>
public readonly record struct NormalizedBox(double X, double Y, double W, double H)
{
    /// <summary>The smallest box holding both, clamped to the frame.</summary>
    public NormalizedBox Union(NormalizedBox other)
    {
        var x0 = Math.Clamp(Math.Min(X, other.X), 0, 1);
        var y0 = Math.Clamp(Math.Min(Y, other.Y), 0, 1);
        var x1 = Math.Clamp(Math.Max(X + W, other.X + other.W), 0, 1);
        var y1 = Math.Clamp(Math.Max(Y + H, other.Y + other.H), 0, 1);
        return new NormalizedBox(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }
}
