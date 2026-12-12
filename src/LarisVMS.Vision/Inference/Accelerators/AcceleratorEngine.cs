using System.Collections.Concurrent;
using System.Diagnostics;
using LarisVMS.Vision.Inference.Decoders;
using Microsoft.Extensions.Logging;
using YoloDotNet.Models;

namespace LarisVMS.Vision.Inference.Accelerators;

/// <summary>One loaded model on one AI accelerator module (a TFLite interpreter with the Edge TPU
/// delegate, a HailoRT network group, an RKNN context). Takes the pipeline's network-sized BGRA frame,
/// packs it itself (it knows its own input type and quantization) and returns dequantized outputs.
/// Not thread-safe: <see cref="DeviceScheduler"/> runs one call at a time per device.</summary>
public interface IAcceleratorRuntime : IDisposable
{
    /// <summary>Input size the loaded model really has (checked against the sidecar/catalog value).</summary>
    (int Width, int Height) InputSize { get; }

    IReadOnlyList<RawTensor> Run(byte[] bgraFrame, bool rgb);
}

/// <summary>Thrown when an accelerator's native runtime library isn't installed (or won't load). The
/// message names the package to install.</summary>
public sealed class NativeRuntimeUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// One gate per physical accelerator: a Coral or an RKNN NPU runs one inference at a time, and a Hailo
/// vdevice is driven one frame at a time here too. Cameras sharing a device wait their turn — but never
/// longer than <see cref="MaxWait"/>: an overloaded device drops that camera's frame (an empty result,
/// the same as a frame with nothing in it) rather than letting every camera's latency grow without
/// bound. The wait is reported (<see cref="AverageWaitMilliseconds"/>) so overload shows up in /backend.
/// </summary>
public sealed class DeviceScheduler
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromMilliseconds(500);

    private static readonly ConcurrentDictionary<string, DeviceScheduler> ByDevice = new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private double _averageWaitMs;
    private long _dropped;

    public string DeviceKey { get; }

    internal DeviceScheduler(string deviceKey) => DeviceKey = deviceKey;

    public static DeviceScheduler For(string deviceKey) => ByDevice.GetOrAdd(deviceKey, k => new DeviceScheduler(k));

    /// <summary>Every device in use, for the /backend report.</summary>
    public static IReadOnlyCollection<DeviceScheduler> All => ByDevice.Values.ToList();

    /// <summary>Running average queue wait, milliseconds (exponentially weighted).</summary>
    public double AverageWaitMilliseconds => Volatile.Read(ref _averageWaitMs);

    /// <summary>Frames dropped because the device stayed busy past <see cref="MaxWait"/>.</summary>
    public long DroppedFrames => Interlocked.Read(ref _dropped);

    /// <summary>Runs <paramref name="work"/> on the device, or returns false (frame dropped) when it
    /// stays busy past <paramref name="maxWait"/>.</summary>
    public bool TryRun<T>(Func<T> work, out T? result, TimeSpan? maxWait = null)
    {
        var started = Stopwatch.GetTimestamp();
        if (!_gate.Wait(maxWait ?? MaxWait))
        {
            Interlocked.Increment(ref _dropped);
            Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            result = default;
            return false;
        }
        try
        {
            Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            result = work();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Record(double waitMs)
    {
        // Lock-free EWMA; a lost update between racing cameras only nudges a diagnostic number.
        var current = Volatile.Read(ref _averageWaitMs);
        Volatile.Write(ref _averageWaitMs, current == 0 ? waitMs : current * 0.9 + waitMs * 0.1);
    }
}

/// <summary>
/// Loaded runtimes shared by every camera using the same model on the same device — a Coral holds one
/// model's weights in its on-chip memory, so each camera loading its own copy would only thrash it.
/// Reference-counted: the runtime is disposed when the last camera's engine lets go.
/// </summary>
public static class SharedAcceleratorRuntimes
{
    private sealed class Entry(IAcceleratorRuntime runtime)
    {
        public IAcceleratorRuntime Runtime { get; } = runtime;
        public int References;
    }

    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock Gate = new();

    public static IAcceleratorRuntime Acquire(string key, Func<IAcceleratorRuntime> create)
    {
        lock (Gate)
        {
            if (!Entries.TryGetValue(key, out var entry))
            {
                entry = new Entry(create());
                Entries[key] = entry;
            }
            entry.References++;
            return entry.Runtime;
        }
    }

    public static void Release(string key)
    {
        IAcceleratorRuntime? toDispose = null;
        lock (Gate)
        {
            if (Entries.TryGetValue(key, out var entry) && --entry.References <= 0)
            {
                Entries.Remove(key);
                toDispose = entry.Runtime;
            }
        }
        toDispose?.Dispose();
    }
}

/// <summary>
/// The <see cref="IDetectionEngine"/> for an AI accelerator module: one camera's view of a shared
/// <see cref="IAcceleratorRuntime"/> — its own <see cref="InferenceProfile"/> (box mapping back to this
/// camera's source frame), labels and decoder, with every call going through the device's
/// <see cref="DeviceScheduler"/>. <c>iou</c> only matters for a decoder that runs NMS here.
/// </summary>
public sealed class AcceleratorEngine : IDetectionEngine
{
    private readonly AcceleratorModel _model;
    private readonly InferenceProfile _profile;
    private readonly DeviceScheduler _scheduler;
    private readonly string _runtimeKey;
    private readonly IAcceleratorRuntime _runtime;
    private readonly ILogger _logger;
    private bool _loggedDrop;
    private bool _disposed;

    public double? LastInferenceMilliseconds { get; private set; }

    public AcceleratorEngine(AcceleratorModel model, InferenceProfile profile, string deviceKey,
        Func<IAcceleratorRuntime> createRuntime, ILogger logger)
    {
        _model = model;
        _profile = profile;
        _logger = logger;
        _scheduler = DeviceScheduler.For(deviceKey);
        _runtimeKey = $"{deviceKey}|{model.Path}";
        _runtime = SharedAcceleratorRuntimes.Acquire(_runtimeKey, createRuntime);

        var (w, h) = _runtime.InputSize;
        if (w != profile.NetworkWidth || h != profile.NetworkHeight)
        {
            SharedAcceleratorRuntimes.Release(_runtimeKey);
            throw new InvalidOperationException(
                $"Model {model.Name} takes {w}x{h} input but is described as {profile.NetworkWidth}x{profile.NetworkHeight} — " +
                $"fix 'inputSize' in its .json sidecar.");
        }
        logger.LogInformation("{Device} detection: model {Model} ({W}x{H}, {Decoder} decoder) on {Key}.",
            DetectorDevices.DisplayName(model.Device), model.Name, w, h, model.Decoder, deviceKey);
    }

    public List<ObjectDetection> Detect(byte[] frame, double confidence, double iou)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var started = Stopwatch.GetTimestamp();
        if (!_scheduler.TryRun(() => _runtime.Run(frame, _model.Rgb), out var outputs) || outputs is null)
        {
            if (!_loggedDrop)
            {
                _loggedDrop = true;
                _logger.LogWarning("The {Device} stayed busy for over {Ms} ms, so frames are being dropped — it is shared by more " +
                    "cameras than it keeps up with. Lower Detection FPS or move cameras to another device. (Logged once.)",
                    DetectorDevices.DisplayName(_model.Device), DeviceScheduler.MaxWait.TotalMilliseconds);
            }
            return [];
        }
        LastInferenceMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        var thresholds = new DecodeThresholds((float)confidence, (float)iou, _model.MaxDetections, ClassAgnosticNms: false);
        return AcceleratorDecoding.Decode(_model.Decoder, outputs, _model.Labels, thresholds, _profile);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SharedAcceleratorRuntimes.Release(_runtimeKey);
    }
}
