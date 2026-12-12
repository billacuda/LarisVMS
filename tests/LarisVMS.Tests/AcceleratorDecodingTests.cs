using LarisVMS.Core.Enums;
using LarisVMS.Vision.Inference;
using LarisVMS.Vision.Inference.Accelerators;
using LarisVMS.Vision.Inference.Decoders;

namespace LarisVMS.Tests;

/// <summary>The AI accelerator modules' decoders, packing and scheduling, on synthetic tensors — the
/// parts that can be checked without the hardware.</summary>
public class AcceleratorDecodingTests
{
    // A square 320 source on a 320 network: network-normalized boxes map 1:1 to source pixels / 320.
    private static readonly InferenceProfile Square320 = InferenceProfile.Create(320, 320, AspectMode.Stretch, 320, fixedModelInput: true);
    private static readonly DecodeThresholds Thresholds = new(0.5f, 0.45f, 100, ClassAgnosticNms: false);

    [Fact]
    public void SsdDecodesBoxesClassesScoresAndCountInEitherOutputOrder()
    {
        // Two boxes: a person (class 0) at 0.9, a 'n/a' gap (class 11) at 0.95, plus padding past count.
        var boxes = new RawTensor("boxes", [1, 3, 4], [0.25f, 0.5f, 0.75f, 1.0f, 0.1f, 0.1f, 0.2f, 0.2f, 0, 0, 0, 0]);
        var classes = new RawTensor("classes", [1, 3], [0, 11, 0]);
        var scores = new RawTensor("scores", [1, 3], [0.9f, 0.95f, 0.99f]);
        var count = new RawTensor("count", [1], [2]);

        foreach (var outputs in new[] { new[] { boxes, classes, scores, count }, [boxes, scores, classes, count] })
        {
            var detections = AcceleratorDecoding.Decode(AcceleratorDecoder.TfLiteSsd, outputs, Coco90Labels.All, Thresholds, Square320);

            var person = Assert.Single(detections); // the gap class is dropped; the 3rd box is past count
            Assert.Equal("person", person.Label.Name);
            Assert.Equal(0.9, person.Confidence, 3);
            Assert.Equal(160, person.BoundingBox.Left);   // xmin 0.5
            Assert.Equal(80, person.BoundingBox.Top);     // ymin 0.25
            Assert.Equal(320, person.BoundingBox.Right);  // xmax 1.0
            Assert.Equal(240, person.BoundingBox.Bottom); // ymax 0.75
        }
    }

    [Fact]
    public void HailoNmsReadsPerClassCountsAndBoxes()
    {
        var labels = new[] { "person", "bicycle", "car" };
        float[] data =
        [
            1, 0.1f, 0.1f, 0.5f, 0.3f, 0.8f, // person: one box (y0,x0,y1,x1,score)
            0,                               // bicycle: none
            2, 0.0f, 0.0f, 0.2f, 0.2f, 0.3f, // car: one below threshold...
               0.5f, 0.5f, 1.0f, 1.0f, 0.7f, // ...and one above
        ];

        var detections = AcceleratorDecoding.Decode(AcceleratorDecoder.HailoNms, [new RawTensor("nms", [data.Length], data)],
            labels, Thresholds, Square320);

        Assert.Equal(["person", "car"], detections.Select(d => d.Label.Name).Order());
        var car = detections.Single(d => d.Label.Name == "car");
        Assert.Equal(160, car.BoundingBox.Left);
        Assert.Equal(320, car.BoundingBox.Bottom);
    }

    [Fact]
    public void HailoNmsRejectsATruncatedOutput()
    {
        Assert.Throws<DecoderShapeException>(() => AcceleratorDecoding.Decode(AcceleratorDecoder.HailoNms,
            [new RawTensor("nms", [3], [5, 0.1f, 0.2f])], ["person"], Thresholds, Square320));
    }

    [Fact]
    public void DflExpectationIsTheSoftmaxWeightedBin()
    {
        // One cell, one side peaked at bin 3: the expectation is close to 3.
        var box = new float[4 * AcceleratorDecoding.DflBins];
        box[3] = 20f;
        Assert.Equal(3f, AcceleratorDecoding.DflExpectation(box, side: 0, cell: 0, cells: 1), 2);
        // A flat side is the middle of the bins.
        Assert.Equal(7.5f, AcceleratorDecoding.DflExpectation(box, side: 1, cell: 0, cells: 1), 3);
    }

    [Fact]
    public void RknnYoloDecodesADflBoxOnItsGrid()
    {
        // A 2x2 grid on a 320 input (stride 160). In cell 0 (centre at 0.5, 0.5 cells) every side's
        // bins 0 and 1 are equal and the rest ~0, so each side is ~0.5 cells from the centre.
        const int bins = AcceleratorDecoding.DflBins;
        var cells = 4;
        var box = new float[4 * bins * cells];
        for (var side = 0; side < 4; side++)
        {
            box[(side * bins + 0) * cells + 0] = 10f; // cell 0: side distance ≈ 0.5 (bins 0 and 1 equal)
            box[(side * bins + 1) * cells + 0] = 10f;
        }
        var cls = new float[2 * cells];
        cls[0 * cells + 0] = 0.9f; // cell 0 is class 0 ("person")

        var detections = AcceleratorDecoding.Decode(AcceleratorDecoder.RknnYolo,
            [new RawTensor("box", [1, 4 * bins, 2, 2], box), new RawTensor("cls", [1, 2, 2, 2], cls)],
            ["person", "car"], Thresholds, Square320);

        var person = Assert.Single(detections);
        // Centre (0.5, 0.5) cells, ±0.5 cells → 0..1 cell → 0..160 px.
        Assert.Equal(0, person.BoundingBox.Left);
        Assert.Equal(0, person.BoundingBox.Top);
        Assert.Equal(160, person.BoundingBox.Right);
        Assert.Equal(160, person.BoundingBox.Bottom);
    }

    [Fact]
    public void YoloDecodesNormalizedBoxesFromATfLiteExport()
    {
        // [1, 4+2, 1] attribute-major: one anchor, box cx,cy,w,h normalized, class 1 at 0.8.
        var head = new RawTensor("out", [1, 6, 1], [0.5f, 0.5f, 0.5f, 0.5f, 0.1f, 0.8f]);

        var detection = Assert.Single(AcceleratorDecoding.Decode(AcceleratorDecoder.Yolo, [head], ["person", "car"], Thresholds, Square320));

        Assert.Equal("car", detection.Label.Name);
        Assert.Equal(80, detection.BoundingBox.Left);
        Assert.Equal(240, detection.BoundingBox.Right);
    }

    [Fact]
    public void PackingConvertsBgraToRgbAndBgr()
    {
        byte[] bgra = [10, 20, 30, 255, 40, 50, 60, 255];
        var rgb = new byte[6];
        var bgr = new byte[6];

        TensorPacking.BgraToU8(bgra, rgb, rgb: true);
        TensorPacking.BgraToU8(bgra, bgr, rgb: false);

        Assert.Equal([30, 20, 10, 60, 50, 40], rgb);
        Assert.Equal([10, 20, 30, 40, 50, 60], bgr);
    }

    [Fact]
    public void Int8PackingQuantizesTheUnitRange()
    {
        // The common int8 export: real 0-1, scale 1/255, zero point -128 → pixel p becomes p - 128.
        byte[] bgra = [0, 128, 255, 255];
        var packed = new sbyte[3];

        TensorPacking.BgraToI8(bgra, packed, rgb: false, new QuantParams(1f / 255f, -128));

        Assert.Equal([(sbyte)-128, (sbyte)0, (sbyte)127], packed);
    }

    [Fact]
    public void DequantizeAppliesScaleAndZeroPoint()
    {
        var quant = new QuantParams(0.5f, 10);
        var output = new float[2];
        quant.Dequantize(new byte[] { 10, 14 }, output);

        Assert.Equal([0f, 2f], output);
        Assert.Equal(3f, new QuantParams(0, 0).Dequantize(3)); // not quantized: as is
    }

    [Fact]
    public async Task ABusyDeviceDropsTheFrameInsteadOfQueuingForever()
    {
        var scheduler = DeviceScheduler.For("test:" + Guid.NewGuid());
        using var holding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = Task.Run(() => scheduler.TryRun(() => { holding.Set(); release.Wait(); return 1; }, out _));
        holding.Wait();

        var ran = scheduler.TryRun(() => 2, out var result, TimeSpan.FromMilliseconds(50));

        Assert.False(ran);
        Assert.Equal(0, result);
        Assert.Equal(1, scheduler.DroppedFrames);
        release.Set();
        Assert.True(await first);
        Assert.True(scheduler.TryRun(() => 3, out var after));
        Assert.Equal(3, after);
    }

    [Fact]
    public void FixedModelInputsAcceptAnyEvenSizeButOnnxKeepsTheMultipleOf32Rule()
    {
        Assert.Equal(300, InferenceProfile.Create(1920, 1080, AspectMode.Letterbox, 300, fixedModelInput: true).NetworkWidth);
        Assert.Throws<ArgumentOutOfRangeException>(() => InferenceProfile.Create(1920, 1080, AspectMode.Letterbox, 300));
        Assert.Throws<ArgumentOutOfRangeException>(() => InferenceProfile.Create(1920, 1080, AspectMode.Letterbox, 301, fixedModelInput: true));
    }

    [Theory]
    [InlineData("edgetpu", DetectorDevice.EdgeTpu)]
    [InlineData("HAILO", DetectorDevice.Hailo)]
    [InlineData("rknn", DetectorDevice.Rknn)]
    [InlineData(null, DetectorDevice.Ort)]
    [InlineData("ort", DetectorDevice.Ort)]
    [InlineData("something-else", DetectorDevice.Ort)]
    public void DetectorDeviceParsesTheNodesSetting(string? value, DetectorDevice expected) =>
        Assert.Equal(expected, DetectorDevices.Parse(value));

    [Fact]
    public void Coco90HasTheEightyClassesInTheirSlots()
    {
        Assert.Equal(90, Coco90Labels.All.Count);
        Assert.Equal(80, Coco90Labels.All.Count(l => l != Coco90Labels.Gap));
        Assert.Equal(DFineLabels.YoloXCoco, Coco90Labels.All.Where(l => l != Coco90Labels.Gap));
        Assert.Equal("stop sign", Coco90Labels.All[12]);
    }
}

/// <summary>Drop-in accelerator models need a sidecar; the sidecar is validated.</summary>
public sealed class AcceleratorModelCatalogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "larisvms-accel-models-" + Guid.NewGuid().ToString("N"));

    public AcceleratorModelCatalogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void AModelWithoutASidecarIsListedWithTheProblem()
    {
        File.WriteAllText(Path.Combine(_dir, "mine_edgetpu.tflite"), "x");

        var (model, name, problems) = Assert.Single(AcceleratorModelCatalog.Scan(_dir, DetectorDevice.EdgeTpu, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));

        Assert.Null(model);
        Assert.Equal("mine_edgetpu", name);
        Assert.Contains(problems, p => p.Contains("sidecar"));
    }

    [Fact]
    public void ASidecarDescribesTheModel()
    {
        File.WriteAllText(Path.Combine(_dir, "yolo.hef"), "x");
        File.WriteAllText(Path.Combine(_dir, "yolo.json"), """{ "decoder": "HailoNms", "inputSize": 640, "labels": "coco80", "channelOrder": "BGR" }""");

        var (model, _, problems) = Assert.Single(AcceleratorModelCatalog.Scan(_dir, DetectorDevice.Hailo, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));

        Assert.Empty(problems);
        Assert.NotNull(model);
        Assert.Equal(AcceleratorDecoder.HailoNms, model.Decoder);
        Assert.Equal(640, model.InputSize);
        Assert.Equal(80, model.Labels.Count);
        Assert.False(model.Rgb);
    }

    [Fact]
    public void OnlyTheDevicesOwnFormatIsScannedAndBadSidecarsAreExplained()
    {
        File.WriteAllText(Path.Combine(_dir, "a.tflite"), "x");
        File.WriteAllText(Path.Combine(_dir, "b.rknn"), "x");
        File.WriteAllText(Path.Combine(_dir, "b.json"), """{ "decoder": "Nope", "inputSize": 641, "labels": "imagenet" }""");

        var (_, name, problems) = Assert.Single(AcceleratorModelCatalog.Scan(_dir, DetectorDevice.Rknn, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));

        Assert.Equal("b", name);
        Assert.Equal(3, problems.Count); // decoder, inputSize, labels
        Assert.Empty(AcceleratorModelCatalog.Scan(_dir, DetectorDevice.Ort, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
    }

    [Fact]
    public void OnlyTheCoralHasABuiltInModel()
    {
        Assert.NotNull(AcceleratorModelCatalog.BuiltInFor(DetectorDevice.EdgeTpu));
        Assert.Null(AcceleratorModelCatalog.BuiltInFor(DetectorDevice.Hailo)); // no YOLOv6 download: bring your own .hef
        Assert.Null(AcceleratorModelCatalog.BuiltInFor(DetectorDevice.Rknn));
    }

    private void AddHef(string name)
    {
        File.WriteAllText(Path.Combine(_dir, name + ".hef"), "x");
        File.WriteAllText(Path.Combine(_dir, name + ".json"), """{ "decoder": "HailoNms", "inputSize": 640, "labels": "coco80" }""");
    }

    private IReadOnlyList<(AcceleratorModel? Model, string Name, IReadOnlyList<string> Problems)> ScanHailo() =>
        AcceleratorModelCatalog.Scan(_dir, DetectorDevice.Hailo, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    [Fact]
    public void TheOnlyDroppedInModelIsUsedWithoutPickingIt()
    {
        AddHef("yolov6n");
        File.WriteAllText(Path.Combine(_dir, "broken.hef"), "x"); // no sidecar: not usable, so not a second choice

        var model = AcceleratorModelCatalog.OnlyUsable(ScanHailo(), DetectorDevice.Hailo, _dir, out var error);

        Assert.Null(error);
        Assert.Equal("yolov6n", model?.Name);
    }

    [Fact]
    public void NoModelOrSeveralModelsExplainWhatToDo()
    {
        Assert.Null(AcceleratorModelCatalog.OnlyUsable(ScanHailo(), DetectorDevice.Hailo, _dir, out var none));
        Assert.Contains(".hef", none);

        AddHef("a");
        AddHef("b");
        Assert.Null(AcceleratorModelCatalog.OnlyUsable(ScanHailo(), DetectorDevice.Hailo, _dir, out var several));
        Assert.Contains("a, b", several);
        Assert.Contains("Custom model", several);
    }

    [Fact]
    public void TheNpuAsksOpenVinoForLatency()
    {
        Assert.Contains("\"PERFORMANCE_HINT\":\"LATENCY\"", OrtSessionFactory.OpenVinoLoadConfig("NPU", "/cache"));
        Assert.DoesNotContain("PERFORMANCE_HINT", OrtSessionFactory.OpenVinoLoadConfig("GPU", "/cache"));
    }
}
