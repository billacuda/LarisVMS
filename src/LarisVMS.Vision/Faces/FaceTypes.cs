namespace LarisVMS.Vision.Faces;

/// <summary>A 2-D point in pixels.</summary>
public readonly record struct PointF2(float X, float Y);

/// <summary>One face a face detector found, in the pixel space of the image it was given. Landmarks
/// are the standard five: left eye, right eye, nose tip, left mouth corner, right mouth corner (the
/// viewer's left and right).</summary>
public sealed record FaceBox(float X, float Y, float Width, float Height, float Score, PointF2[] Landmarks)
{
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float CenterX => X + Width / 2;
    public float CenterY => Y + Height / 2;

    public FaceBox Offset(float dx, float dy, float scale) => new(
        X * scale + dx, Y * scale + dy, Width * scale, Height * scale, Score,
        [.. Landmarks.Select(p => new PointF2(p.X * scale + dx, p.Y * scale + dy))]);
}

/// <summary>A BGRA8888 image held in a plain byte array, stride = Width * 4.</summary>
public sealed record BgraImage(byte[] Pixels, int Width, int Height)
{
    public static BgraImage Crop(byte[] source, int sourceWidth, int sourceHeight, int x, int y, int width, int height)
    {
        x = Math.Clamp(x, 0, Math.Max(0, sourceWidth - 1));
        y = Math.Clamp(y, 0, Math.Max(0, sourceHeight - 1));
        width = Math.Clamp(width, 1, sourceWidth - x);
        height = Math.Clamp(height, 1, sourceHeight - y);
        var pixels = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(source, ((y + row) * sourceWidth + x) * 4, pixels, row * width * 4, width * 4);
        return new BgraImage(pixels, width, height);
    }

    /// <summary>Bilinear sample of one channel (0 = B, 1 = G, 2 = R) at a sub-pixel position. Outside
    /// the image reads as 0.</summary>
    public float Sample(float x, float y, int channel)
    {
        if (x < 0 || y < 0 || x > Width - 1 || y > Height - 1) return 0;
        var x0 = (int)x;
        var y0 = (int)y;
        var x1 = Math.Min(x0 + 1, Width - 1);
        var y1 = Math.Min(y0 + 1, Height - 1);
        var fx = x - x0;
        var fy = y - y0;
        float P(int px, int py) => Pixels[(py * Width + px) * 4 + channel];
        var top = P(x0, y0) + (P(x1, y0) - P(x0, y0)) * fx;
        var bottom = P(x0, y1) + (P(x1, y1) - P(x0, y1)) * fx;
        return top + (bottom - top) * fy;
    }
}

/// <summary>How a face model's input is packed: pixel order, then (value - Mean) / Std per channel.</summary>
public sealed record FaceInputFormat(bool Rgb, float Mean, float Std)
{
    /// <summary>YuNet: BGR, raw 0-255 values.</summary>
    public static readonly FaceInputFormat YuNet = new(Rgb: false, Mean: 0f, Std: 1f);

    /// <summary>InsightFace SCRFD: RGB, (v - 127.5) / 128.</summary>
    public static readonly FaceInputFormat Scrfd = new(Rgb: true, Mean: 127.5f, Std: 128f);

    /// <summary>ArcFace-style recognizers (AuraFace, InsightFace w600k/glintr100): RGB, (v - 127.5) / 127.5.</summary>
    public static readonly FaceInputFormat ArcFace = new(Rgb: true, Mean: 127.5f, Std: 127.5f);
}

/// <summary>Which output layout a face detector produces.</summary>
public enum FaceDetectorKind
{
    YuNet,
    Scrfd,
}

/// <summary>One face model as the Vision Service loads it: built in (downloaded through the node) or
/// dropped into <c>models/faces/</c> with a same-named JSON sidecar.</summary>
public sealed record FaceModelSpec(
    string Name,
    string Task,
    string FileName,
    FaceDetectorKind DetectorKind,
    FaceInputFormat Input,
    /// <summary>Fixed square input size the model wants; 0 when the model takes any size (YuNet).</summary>
    int InputSize,
    /// <summary>The name stored with every embedding, so faces from different recognizers are never
    /// compared with each other.</summary>
    string EmbeddingModel)
{
    public const string DetectionTask = "face-detection";
    public const string EmbeddingTask = "face-embedding";

    public bool IsDetector => Task == DetectionTask;
}
