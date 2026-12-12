namespace LarisVMS.Vision.Faces;

/// <summary>
/// How good a look at a face one detection is, 0 to 1, used to keep each tracked person's single
/// best face and to decide when a new look is worth recognizing again. It multiplies:
/// the detector's own confidence; size (faces under about 80 px tall lose detail fast); how frontal
/// the face is (a turned head puts the nose off the line between the eyes); and sharpness (variance of
/// the Laplacian of the aligned gray face, low for motion blur and out-of-focus faces).
/// </summary>
public static class FaceQuality
{
    /// <summary>Face height at which the size factor reaches 1.</summary>
    public const float FullSizePixels = 80f;

    /// <summary>Laplacian variance at which the sharpness factor reaches 1.</summary>
    public const double FullSharpness = 250.0;

    public static double Score(FaceBox face, float[] alignedGray)
    {
        var size = Math.Clamp(face.Height / FullSizePixels, 0.1, 1.0);
        return Math.Clamp(face.Score, 0, 1) * size * Frontalness(face.Landmarks) * Sharpness(alignedGray);
    }

    /// <summary>Whether the five landmarks are laid out like a face seen from the front or the side:
    /// the viewer's left eye left of the right eye, both eyes above the nose, the nose above both
    /// mouth corners, every point inside the box (with a little margin), and the eyes far enough
    /// apart for the box. A detector that fires on the back or top of a head puts its "landmarks"
    /// anywhere, and this drops most of those before anything is saved.</summary>
    public static bool IsPlausible(FaceBox face)
    {
        var p = face.Landmarks;
        if (p.Length < 5 || face.Width <= 0 || face.Height <= 0) return false;
        var (leftEye, rightEye, nose, leftMouth, rightMouth) = (p[0], p[1], p[2], p[3], p[4]);

        var mx = face.Width * 0.1f;
        var my = face.Height * 0.1f;
        foreach (var q in p)
        {
            if (q.X < face.X - mx || q.X > face.Right + mx || q.Y < face.Y - my || q.Y > face.Bottom + my)
                return false;
        }

        if (rightEye.X - leftEye.X < face.Width * MinEyeSpan) return false;
        if (nose.Y <= Math.Max(leftEye.Y, rightEye.Y)) return false;
        if (Math.Min(leftMouth.Y, rightMouth.Y) <= nose.Y) return false;
        return rightMouth.X > leftMouth.X;
    }

    /// <summary>The least distance between the eyes, as a fraction of the box width, that
    /// <see cref="IsPlausible"/> accepts. A strong profile is about 0.25.</summary>
    public const float MinEyeSpan = 0.2f;

    /// <summary>1 for a face looking straight at the camera, falling towards 0.2 as the nose moves
    /// out to one eye (a profile).</summary>
    public static double Frontalness(IReadOnlyList<PointF2> landmarks)
    {
        if (landmarks.Count < 3) return 0.5;
        var left = landmarks[0];
        var right = landmarks[1];
        var nose = landmarks[2];
        // Signed: eyes the wrong way round are not a face looking at the camera.
        var eyeDistance = right.X - left.X;
        if (eyeDistance < 1) return 0.2;
        var mid = (left.X + right.X) / 2;
        var offset = Math.Abs(nose.X - mid) / (eyeDistance / 2);
        return Math.Clamp(1.0 - 0.8 * offset, 0.2, 1.0);
    }

    public static double Sharpness(float[] gray)
    {
        var size = FaceAlignment.Size;
        if (gray.Length < size * size) return 0.5;
        double sum = 0, sumSq = 0;
        var count = 0;
        // Inner area only: the warp leaves black corners where the face was near the crop edge.
        for (var y = 8; y < size - 8; y++)
        {
            for (var x = 8; x < size - 8; x++)
            {
                var i = y * size + x;
                double lap = 4 * gray[i] - gray[i - 1] - gray[i + 1] - gray[i - size] - gray[i + size];
                sum += lap;
                sumSq += lap * lap;
                count++;
            }
        }
        if (count == 0) return 0.5;
        var mean = sum / count;
        var variance = sumSq / count - mean * mean;
        return Math.Clamp(variance / FullSharpness, 0.15, 1.0);
    }
}
