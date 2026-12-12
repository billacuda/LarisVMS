namespace LarisVMS.Vision.Faces;

/// <summary>
/// Turns face detector outputs into <see cref="FaceBox"/>es in the pixel space of the detector's own
/// input. Pure arithmetic, no ONNX Runtime, so it is unit-tested directly.
/// </summary>
public static class FaceDecoders
{
    private static readonly int[] Strides = [8, 16, 32];

    /// <summary>
    /// YuNet (OpenCV zoo, face_detection_yunet_2023mar): per stride s in {8, 16, 32}, outputs
    /// <c>cls_s</c> and <c>obj_s</c> (one value per grid cell), <c>bbox_s</c> (4 per cell: centre
    /// offset in cells, log size in cells) and <c>kps_s</c> (10 per cell: five landmark offsets in
    /// cells). Score is sqrt(cls * obj), the same as OpenCV's FaceDetectorYN.
    /// </summary>
    public static List<FaceBox> DecodeYuNet(IReadOnlyDictionary<string, float[]> outputs, int inputWidth, int inputHeight,
        float scoreThreshold, float nmsThreshold = 0.3f, int topK = 50)
    {
        var faces = new List<FaceBox>();
        foreach (var stride in Strides)
        {
            if (!outputs.TryGetValue($"cls_{stride}", out var cls) || !outputs.TryGetValue($"obj_{stride}", out var obj)
                || !outputs.TryGetValue($"bbox_{stride}", out var bbox) || !outputs.TryGetValue($"kps_{stride}", out var kps))
                continue;

            var cols = inputWidth / stride;
            var rows = inputHeight / stride;
            var cells = Math.Min(rows * cols, Math.Min(cls.Length, obj.Length));
            for (var idx = 0; idx < cells; idx++)
            {
                var score = MathF.Sqrt(Math.Clamp(cls[idx], 0f, 1f) * Math.Clamp(obj[idx], 0f, 1f));
                if (score < scoreThreshold) continue;
                if (bbox.Length < (idx + 1) * 4 || kps.Length < (idx + 1) * 10) break;

                var r = idx / cols;
                var c = idx % cols;
                var cx = (c + bbox[idx * 4]) * stride;
                var cy = (r + bbox[idx * 4 + 1]) * stride;
                var w = MathF.Exp(bbox[idx * 4 + 2]) * stride;
                var h = MathF.Exp(bbox[idx * 4 + 3]) * stride;

                var landmarks = new PointF2[5];
                for (var n = 0; n < 5; n++)
                    landmarks[n] = new PointF2((kps[idx * 10 + 2 * n] + c) * stride, (kps[idx * 10 + 2 * n + 1] + r) * stride);

                faces.Add(new FaceBox(cx - w / 2, cy - h / 2, w, h, score, landmarks));
            }
        }
        return Nms(faces, nmsThreshold, topK);
    }

    /// <summary>
    /// InsightFace SCRFD (e.g. buffalo_l's det_10g.onnx), with keypoints: nine outputs in the order
    /// scores (8, 16, 32), boxes (8, 16, 32), keypoints (8, 16, 32), two anchors per grid cell. Boxes
    /// are distances from the anchor centre to each side, keypoints offsets from it, both in strides.
    /// <paramref name="outputs"/> must be in the model's own output order.
    /// </summary>
    public static List<FaceBox> DecodeScrfd(IReadOnlyList<float[]> outputs, int inputWidth, int inputHeight,
        float scoreThreshold, float nmsThreshold = 0.4f, int topK = 50, int anchorsPerCell = 2)
    {
        var faces = new List<FaceBox>();
        if (outputs.Count < 9) return faces;
        for (var level = 0; level < Strides.Length; level++)
        {
            var stride = Strides[level];
            var scores = outputs[level];
            var boxes = outputs[level + 3];
            var points = outputs[level + 6];
            var cols = inputWidth / stride;
            var rows = inputHeight / stride;
            var anchors = rows * cols * anchorsPerCell;
            for (var a = 0; a < Math.Min(anchors, scores.Length); a++)
            {
                var score = scores[a];
                if (score < scoreThreshold) continue;
                if (boxes.Length < (a + 1) * 4 || points.Length < (a + 1) * 10) break;

                var cell = a / anchorsPerCell;
                var ax = cell % cols * stride;
                var ay = cell / cols * stride;
                var x1 = ax - boxes[a * 4] * stride;
                var y1 = ay - boxes[a * 4 + 1] * stride;
                var x2 = ax + boxes[a * 4 + 2] * stride;
                var y2 = ay + boxes[a * 4 + 3] * stride;

                var landmarks = new PointF2[5];
                for (var n = 0; n < 5; n++)
                    landmarks[n] = new PointF2(ax + points[a * 10 + 2 * n] * stride, ay + points[a * 10 + 2 * n + 1] * stride);

                faces.Add(new FaceBox(x1, y1, x2 - x1, y2 - y1, score, landmarks));
            }
        }
        return Nms(faces, nmsThreshold, topK);
    }

    internal static List<FaceBox> Nms(List<FaceBox> faces, float iouThreshold, int topK)
    {
        faces.Sort((a, b) => b.Score.CompareTo(a.Score));
        var kept = new List<FaceBox>();
        foreach (var f in faces)
        {
            if (kept.Count >= topK) break;
            var overlaps = false;
            foreach (var k in kept)
            {
                if (Iou(f, k) > iouThreshold) { overlaps = true; break; }
            }
            if (!overlaps) kept.Add(f);
        }
        return kept;
    }

    internal static float Iou(FaceBox a, FaceBox b)
    {
        var ix = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X));
        var iy = Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y));
        var inter = ix * iy;
        var union = a.Width * a.Height + b.Width * b.Height - inter;
        return union <= 0 ? 0 : inter / union;
    }
}
