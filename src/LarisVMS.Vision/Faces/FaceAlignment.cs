namespace LarisVMS.Vision.Faces;

/// <summary>
/// The standard ArcFace alignment: a similarity transform (rotation, uniform scale, translation)
/// that best maps a face's five landmarks onto a fixed 112×112 template, then a bilinear warp of the
/// face into that square. Every ArcFace-family recognizer (AuraFace, InsightFace w600k_r50 and
/// glintr100) was trained on faces aligned exactly this way, so getting it right matters more than
/// the recognizer chosen.
/// </summary>
public static class FaceAlignment
{
    public const int Size = 112;

    /// <summary>InsightFace's arcface_dst template for a 112×112 crop.</summary>
    public static readonly PointF2[] Template =
    [
        new(38.2946f, 51.6963f),
        new(73.5318f, 51.5014f),
        new(56.0252f, 71.7366f),
        new(41.5493f, 92.3655f),
        new(70.7299f, 92.2041f),
    ];

    /// <summary>A similarity transform: dst = [A -B; B A] · src + (Tx, Ty).</summary>
    public readonly record struct Similarity(double A, double B, double Tx, double Ty)
    {
        public PointF2 Apply(PointF2 p) => new((float)(A * p.X - B * p.Y + Tx), (float)(B * p.X + A * p.Y + Ty));

        public PointF2 Invert(PointF2 p)
        {
            var det = A * A + B * B;
            if (det <= 0) return p;
            var vx = p.X - Tx;
            var vy = p.Y - Ty;
            return new PointF2((float)((A * vx + B * vy) / det), (float)((-B * vx + A * vy) / det));
        }

        public double Scale => Math.Sqrt(A * A + B * B);
    }

    /// <summary>Least-squares similarity from <paramref name="source"/> onto <paramref name="target"/>
    /// (Umeyama without reflection).</summary>
    public static Similarity Estimate(IReadOnlyList<PointF2> source, IReadOnlyList<PointF2> target)
    {
        var n = Math.Min(source.Count, target.Count);
        if (n == 0) return new Similarity(1, 0, 0, 0);
        double msx = 0, msy = 0, mdx = 0, mdy = 0;
        for (var i = 0; i < n; i++)
        {
            msx += source[i].X; msy += source[i].Y;
            mdx += target[i].X; mdy += target[i].Y;
        }
        msx /= n; msy /= n; mdx /= n; mdy /= n;

        double num1 = 0, num2 = 0, den = 0;
        for (var i = 0; i < n; i++)
        {
            var sx = source[i].X - msx;
            var sy = source[i].Y - msy;
            var dx = target[i].X - mdx;
            var dy = target[i].Y - mdy;
            num1 += sx * dx + sy * dy;
            num2 += sx * dy - sy * dx;
            den += sx * sx + sy * sy;
        }
        if (den <= 0) return new Similarity(1, 0, mdx - msx, mdy - msy);

        var a = num1 / den;
        var b = num2 / den;
        return new Similarity(a, b, mdx - (a * msx - b * msy), mdy - (b * msx + a * msy));
    }

    /// <summary>Warps the face with <paramref name="landmarks"/> out of <paramref name="image"/> into a
    /// 112×112 planar (CHW) float tensor packed per <paramref name="format"/>, and a 112×112 gray copy
    /// (0-255) for the sharpness check.</summary>
    public static (float[] Tensor, float[] Gray) Align(BgraImage image, IReadOnlyList<PointF2> landmarks, FaceInputFormat format)
    {
        var transform = Estimate(landmarks, Template);
        var plane = Size * Size;
        var tensor = new float[3 * plane];
        var gray = new float[plane];
        for (var v = 0; v < Size; v++)
        {
            for (var u = 0; u < Size; u++)
            {
                var src = transform.Invert(new PointF2(u, v));
                var b = image.Sample(src.X, src.Y, 0);
                var g = image.Sample(src.X, src.Y, 1);
                var r = image.Sample(src.X, src.Y, 2);
                var i = v * Size + u;
                var (c0, c1, c2) = format.Rgb ? (r, g, b) : (b, g, r);
                tensor[i] = (c0 - format.Mean) / format.Std;
                tensor[plane + i] = (c1 - format.Mean) / format.Std;
                tensor[2 * plane + i] = (c2 - format.Mean) / format.Std;
                gray[i] = 0.114f * b + 0.587f * g + 0.299f * r;
            }
        }
        return (tensor, gray);
    }
}
