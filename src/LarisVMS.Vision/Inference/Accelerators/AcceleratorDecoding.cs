using LarisVMS.Vision.Inference.Decoders;
using YoloDotNet.Models;

namespace LarisVMS.Vision.Inference.Accelerators;

/// <summary>
/// Turns an accelerator model's outputs (<see cref="RawTensor"/>, already dequantized) into
/// <see cref="ObjectDetection"/> in source-frame pixels, through the same candidate list → NMS →
/// <see cref="InferenceProfile.MapBoxToSource"/> step the ONNX decoders use
/// (<see cref="UltralyticsDecoder.SuppressAndMap"/>). Pure; unit-tested with synthetic tensors.
/// Labels named <see cref="Coco90Labels.Gap"/> (or blank) are gaps in a class map and never reported.
/// </summary>
public static class AcceleratorDecoding
{
    public static List<ObjectDetection> Decode(AcceleratorDecoder decoder, IReadOnlyList<RawTensor> outputs,
        IReadOnlyList<string> labels, DecodeThresholds thresholds, InferenceProfile profile) => decoder switch
    {
        AcceleratorDecoder.TfLiteSsd => DecodeSsd(outputs, labels, thresholds, profile),
        AcceleratorDecoder.Yolo => DecodeYolo(outputs, labels, thresholds, profile),
        AcceleratorDecoder.HailoNms => DecodeHailoNms(outputs, labels, thresholds, profile),
        AcceleratorDecoder.RknnYolo => DecodeRknnYolo(outputs, labels, thresholds, profile),
        _ => throw new ArgumentOutOfRangeException(nameof(decoder), decoder, null),
    };

    private static bool IsReportable(IReadOnlyList<string> labels, int cls) =>
        cls >= 0 && cls < labels.Count && !string.IsNullOrWhiteSpace(labels[cls])
        && !string.Equals(labels[cls], Coco90Labels.Gap, StringComparison.OrdinalIgnoreCase);

    private static List<ObjectDetection> Finish(List<(double Cx, double Cy, double W, double H, int Class, double Score)> candidates,
        IReadOnlyList<string> labels, DecodeThresholds thresholds, InferenceProfile profile, bool alreadySuppressed)
    {
        candidates.RemoveAll(c => !IsReportable(labels, c.Class));
        // A model that ran its own NMS keeps every box it returned (IoU above 1 suppresses nothing).
        var t = alreadySuppressed ? thresholds with { Iou = 1.01f } : thresholds;
        return UltralyticsDecoder.SuppressAndMap(candidates, labels, t, profile);
    }

    /// <summary>TFLite_Detection_PostProcess: four outputs — boxes <c>[1,N,4]</c> (ymin,xmin,ymax,xmax,
    /// normalized), classes <c>[1,N]</c>, scores <c>[1,N]</c>, count <c>[1]</c>. Told apart by shape, and
    /// classes from scores by classes being whole numbers (TF versions differ in output order).</summary>
    internal static List<ObjectDetection> DecodeSsd(IReadOnlyList<RawTensor> outputs, IReadOnlyList<string> labels,
        DecodeThresholds thresholds, InferenceProfile profile)
    {
        var boxes = outputs.FirstOrDefault(o => o.Shape.Length == 3 && o.Shape[^1] == 4)
            ?? throw new DecoderShapeException("SSD decoder: no [1,N,4] boxes output.");
        var count = outputs.FirstOrDefault(o => o != boxes && o.ElementCount == 1);
        var perBox = outputs.Where(o => o != boxes && o != count && o.Shape.Length == 2).ToList();
        if (perBox.Count != 2) throw new DecoderShapeException($"SSD decoder: expected classes and scores outputs, found {perBox.Count}.");

        static bool AllWhole(RawTensor t) => t.Data.All(v => MathF.Abs(v - MathF.Round(v)) < 1e-4f);
        var classes = AllWhole(perBox[0]) && !AllWhole(perBox[1]) ? perBox[0] : AllWhole(perBox[1]) ? perBox[1] : perBox[0];
        var scores = classes == perBox[0] ? perBox[1] : perBox[0];

        var n = boxes.Shape[1];
        if (count is not null) n = Math.Clamp((int)count.Data[0], 0, n);
        n = Math.Min(n, Math.Min(classes.ElementCount, scores.ElementCount));

        var candidates = new List<(double, double, double, double, int, double)>();
        for (var i = 0; i < n; i++)
        {
            var score = scores.Data[i];
            if (score < thresholds.Confidence) continue;
            double y0 = boxes.Data[i * 4], x0 = boxes.Data[i * 4 + 1], y1 = boxes.Data[i * 4 + 2], x1 = boxes.Data[i * 4 + 3];
            if (x1 <= x0 || y1 <= y0) continue;
            candidates.Add(((x0 + x1) / 2, (y0 + y1) / 2, x1 - x0, y1 - y0, (int)MathF.Round(classes.Data[i]), score));
        }
        return Finish(candidates, labels, thresholds, profile, alreadySuppressed: true);
    }

    /// <summary>A YOLO head <c>[1, 4+nc, N]</c> or <c>[1, N, 4+nc]</c>: the Ultralytics decode. Boxes in
    /// input pixels, or already normalized (Ultralytics TFLite exports) when every box value is at
    /// most about 1.</summary>
    internal static List<ObjectDetection> DecodeYolo(IReadOnlyList<RawTensor> outputs, IReadOnlyList<string> labels,
        DecodeThresholds thresholds, InferenceProfile profile)
    {
        var head = outputs.FirstOrDefault(o => o.Shape.Length == 3)
            ?? throw new DecoderShapeException("YOLO decoder: no rank-3 output.");
        var attrs = 4 + labels.Count;
        var attrMajor = head.Shape[1] == attrs;
        var anchors = attrMajor ? head.Shape[2] : head.Shape[1];
        var maxBox = 0f;
        for (var n = 0; n < Math.Min(anchors, 2000); n++)
            for (var k = 0; k < 4; k++)
                maxBox = MathF.Max(maxBox, head.Data[attrMajor ? k * anchors + n : n * attrs + k]);
        var normalized = maxBox <= 1.5f;

        var detections = UltralyticsDecoder.DecodeCore(head.Data, head.Shape[1], head.Shape[2], head.Shape[0], labels,
            thresholds, profile, batchSlot: 0,
            netW: normalized ? 1 : profile.NetworkWidth, netH: normalized ? 1 : profile.NetworkHeight);
        detections.RemoveAll(d => !IsReportable(labels, d.Label.Index));
        return detections;
    }

    /// <summary>HAILO_NMS_BY_CLASS, float32: for each class in order, a count, then that many
    /// <c>y_min, x_min, y_max, x_max, score</c> (normalized). Every class is present (count 0 when empty).</summary>
    internal static List<ObjectDetection> DecodeHailoNms(IReadOnlyList<RawTensor> outputs, IReadOnlyList<string> labels,
        DecodeThresholds thresholds, InferenceProfile profile)
    {
        var data = (outputs.Count > 0 ? outputs[0].Data : null) ?? throw new DecoderShapeException("Hailo NMS decoder: no output.");
        var candidates = new List<(double, double, double, double, int, double)>();
        var at = 0;
        for (var cls = 0; cls < labels.Count && at < data.Length; cls++)
        {
            var count = (int)data[at++];
            if (count < 0 || at + count * 5 > data.Length)
                throw new DecoderShapeException($"Hailo NMS decoder: class {cls} says {count} boxes, past the end of the output.");
            for (var i = 0; i < count; i++, at += 5)
            {
                double y0 = data[at], x0 = data[at + 1], y1 = data[at + 2], x1 = data[at + 3], score = data[at + 4];
                if (score < thresholds.Confidence || x1 <= x0 || y1 <= y0) continue;
                candidates.Add(((x0 + x1) / 2, (y0 + y1) / 2, x1 - x0, y1 - y0, cls, score));
            }
        }
        return Finish(candidates, labels, thresholds, profile, alreadySuppressed: true);
    }

    public const int DflBins = 16;

    /// <summary>rknn_model_zoo YOLOv8: per stride a box branch <c>[1,64,h,w]</c> (4 sides x 16 DFL bins)
    /// and a class branch <c>[1,nc,h,w]</c> of sigmoid scores; a <c>[1,1,h,w]</c> score-sum branch, if
    /// present, is skipped. Branches are paired by grid size; the stride is input size / grid width.</summary>
    internal static List<ObjectDetection> DecodeRknnYolo(IReadOnlyList<RawTensor> outputs, IReadOnlyList<string> labels,
        DecodeThresholds thresholds, InferenceProfile profile)
    {
        var nc = labels.Count;
        var grids = outputs.Where(o => o.Shape.Length == 4).GroupBy(o => (H: o.Shape[2], W: o.Shape[3]));
        var candidates = new List<(double, double, double, double, int, double)>();
        Span<float> dist = stackalloc float[4];
        foreach (var grid in grids)
        {
            var box = grid.FirstOrDefault(o => o.Shape[1] == 4 * DflBins);
            var cls = grid.FirstOrDefault(o => o.Shape[1] == nc && o != box);
            if (box is null || cls is null) continue;
            int gh = grid.Key.H, gw = grid.Key.W, cells = gh * gw;
            var strideX = profile.NetworkWidth / (double)gw;
            var strideY = profile.NetworkHeight / (double)gh;

            for (var cell = 0; cell < cells; cell++)
            {
                var best = 0f;
                var bestClass = -1;
                for (var c = 0; c < nc; c++)
                {
                    var s = cls.Data[c * cells + cell];
                    if (s > best) { best = s; bestClass = c; }
                }
                if (bestClass < 0 || best < thresholds.Confidence) continue;

                for (var side = 0; side < 4; side++) dist[side] = DflExpectation(box.Data, side, cell, cells);
                var gx = cell % gw + 0.5;
                var gy = cell / gw + 0.5;
                var x0 = (gx - dist[0]) * strideX;
                var y0 = (gy - dist[1]) * strideY;
                var x1 = (gx + dist[2]) * strideX;
                var y1 = (gy + dist[3]) * strideY;
                if (x1 <= x0 || y1 <= y0) continue;
                candidates.Add(((x0 + x1) / 2 / profile.NetworkWidth, (y0 + y1) / 2 / profile.NetworkHeight,
                    (x1 - x0) / profile.NetworkWidth, (y1 - y0) / profile.NetworkHeight, bestClass, best));
            }
        }
        return Finish(candidates, labels, thresholds, profile, alreadySuppressed: false);
    }

    /// <summary>Distribution focal loss: softmax over a side's 16 bins, then its expected bin index —
    /// the distance (in grid cells) from the cell centre to that box side.</summary>
    internal static float DflExpectation(float[] box, int side, int cell, int cells)
    {
        var max = float.MinValue;
        for (var b = 0; b < DflBins; b++) max = MathF.Max(max, box[(side * DflBins + b) * cells + cell]);
        float sum = 0, weighted = 0;
        for (var b = 0; b < DflBins; b++)
        {
            var e = MathF.Exp(box[(side * DflBins + b) * cells + cell] - max);
            sum += e;
            weighted += e * b;
        }
        return sum > 0 ? weighted / sum : 0;
    }
}
