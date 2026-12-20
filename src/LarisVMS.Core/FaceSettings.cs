namespace LarisVMS.Core;

/// <summary>Setting keys and defaults for face detection and recognition, in one place for the
/// server, the settings pages, and the node config.</summary>
public static class FaceSettings
{
    /// <summary>Per camera (Camera → Node → Global), off by default.</summary>
    public const string EnabledKey = "Faces.Enabled";
    public const string ConfidenceKey = "Faces.Confidence";

    // Global from here on.

    /// <summary>The smallest face (pixels tall, in the face capture) that's kept at all; smaller ones
    /// are ignored. Global only, <see cref="MinFacePxFloor"/> to <see cref="MinFacePxCeiling"/>.</summary>
    public const string MinRecognitionPxKey = "Faces.MinRecognitionPx";
    /// <summary>The least <c>FaceQuality.Score</c> (as a percentage) a face needs to be kept: blurry,
    /// side-on, and barely detected faces fall below it. Global only.</summary>
    public const string MinClarityKey = "Faces.MinClarity";
    public const string DetectorModelKey = "Faces.DetectorModel";
    public const string EmbedderModelKey = "Faces.EmbedderModel";
    public const string MatchThresholdKey = "Faces.MatchThreshold";
    public const string ClusterDistanceKey = "Faces.ClusterDistance";
    public const string ClusterMinFacesKey = "Faces.ClusterMinFaces";
    /// <summary>Days to keep faces nobody has named; 0 means the same as the footage.</summary>
    public const string UnknownRetentionDaysKey = "Faces.UnknownRetentionDays";
    /// <summary>Snapshot cards show the names of recognized people.</summary>
    public const string SnapshotNamesKey = "Snapshots.ShowFaceNames";
    /// <summary>Changes whenever a named person or their reference faces change; nodes compare it.</summary>
    public const string GalleryVersionKey = "Faces.GalleryVersion";
    /// <summary>The recognizer (embedding model name) the server last switched people over to, so a
    /// switch is noticed even when the server restarted in between.</summary>
    public const string ActiveEmbeddingModelKey = "Faces.ActiveEmbeddingModel";

    /// <summary>YuNet scores the back or top of a head 0.5-0.8 and a face it can see 0.8-0.95, so
    /// the bar sits between them. Saved faces under the global value are also never reference faces
    /// and go with "Remove unclear faces".</summary>
    public const double DefaultConfidence = 0.75;

    /// <summary>The face detection confidence setting, held to its range.</summary>
    public static double ClampConfidence(double confidence) => Math.Clamp(confidence, 0.05, 0.99);
    public const int DefaultMinRecognitionPx = 40;
    public const int MinFacePxFloor = 40;
    public const int MinFacePxCeiling = 120;
    public const int DefaultMinClarity = 35;
    public const int MaxMinClarity = 90;

    /// <summary>The minimum face size setting, held to its range.</summary>
    public static int ClampMinFacePx(int px) => Math.Clamp(px, MinFacePxFloor, MinFacePxCeiling);

    /// <summary>The minimum clarity setting, held to its range.</summary>
    public static int ClampMinClarity(int percent) => Math.Clamp(percent, 0, MaxMinClarity);

    /// <summary>Whether a face of this quality (FaceQuality.Score, 0-1) is clear enough to keep.</summary>
    public static bool IsClear(double quality, double minClarityPercent) =>
        quality >= Math.Clamp(minClarityPercent, 0, MaxMinClarity) / 100.0 - 1e-9;
    public const string DefaultDetectorModel = "yunet";
    public const string DefaultEmbedderModel = "auraface";
    /// <summary>The embedding model name the built-in recognizer stores (FaceModelCatalog.AuraFace).</summary>
    public const string DefaultEmbeddingModelName = "auraface-v1";
    public const double DefaultMatchThreshold = 0.45;
    /// <summary>Cosine distance (1 - similarity) within which two faces count as the same person when grouping.</summary>
    public const double DefaultClusterDistance = 0.5;
    public const int DefaultClusterMinFaces = 3;

    /// <summary>Reference faces kept per person; a merged person may keep more (one per distinct look).</summary>
    public const int MaxReferenceFaces = 20;
    public const int MaxReferenceFacesMerged = 40;

    /// <summary>Embeddings are stored as little-endian float32 bytes.</summary>
    public static byte[] ToBytes(float[] embedding)
    {
        var bytes = new byte[embedding.Length * 4];
        Buffer.BlockCopy(embedding, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    public static float[] FromBytes(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 4) return [];
        var values = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, values, 0, values.Length * 4);
        return values;
    }

    public static float Similarity(float[] a, float[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        if (n == 0) return 0;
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
