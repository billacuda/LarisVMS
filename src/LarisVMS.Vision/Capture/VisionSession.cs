using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using LarisVMS.Core.Enums;
using LarisVMS.Media;
using Microsoft.Extensions.Logging;

namespace LarisVMS.Vision.Capture;

/// <summary>
/// Supervises one ffmpeg process reading a camera's Sub stream as raw BGRA frames for AI object
/// detection, publishing each into a <see cref="LatestFrameSlot"/> for the inference stage to pick
/// up whenever it's ready.
///
/// With <see cref="VisionSessionOptions.Side"/> set (a camera with faces on), the same ffmpeg also
/// splits full-resolution BGRA frames off its decode for the face worker, written to a
/// <see cref="FrameSideChannel"/> and published into the side's own slot, so the stream is decoded
/// once rather than by two ffmpegs. If that output can't run on this system it's given up
/// (<see cref="SideOutputUnavailable"/>) and detection carries on alone.
///
/// Deliberately a second, independent RTSP session against Sub — not a tap of the live-view
/// WebSocket, not a third leg on RecordingSession's Main-stream tee. This mirrors
/// LarisVMS.Media.MotionSession's own established shape exactly (opens its own RTSP session
/// against Sub for frame-diff motion) and LarisVMS.Media.SubLiveSession's (opens yet another
/// independent RTSP session against Sub for the adaptive-streaming live tile) — both already treat
/// "duplicate the small process-supervision skeleton rather than touch RecordingSession" as the
/// accepted trade-off in this codebase for exactly this kind of analysis workload. See the object
/// detection plan's decision 1 for why an earlier draft (tapping the live-view WebSocket and
/// decoding fMP4 fragments) was dropped in favor of this shape.
///
/// The frame-reading half — raw fixed-size reads off ffmpeg's stdout, publish-and-drop-stale via
/// LatestFrameSlot, GPU-hybrid decode for CUDA — is ported from aitest's own FrameReader/
/// LatestFrameSlot pipeline (g:\Projects\aitest\src\Aitest.Vision\Capture\FrameReader.cs),
/// verified end-to-end against real cameras there. The process-supervision skeleton around it
/// (Idle -&gt; Connecting -&gt; Recording -&gt; Backoff, the stall watchdog, stderr draining) is
/// MotionSession's, not aitest's — aitest never needed reconnect/backoff plumbing this exact
/// shape since it wasn't written against this codebase's own StreamRecordingState-driven sessions.
/// </summary>
public sealed partial class VisionSession(VisionSessionOptions options, LatestFrameSlot slot, ILogger logger)
{
    public StreamRecordingState State { get; private set; } = StreamRecordingState.Idle;
    public DateTime? LastFrameAt { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>The real decoded input resolution of the watched stream, parsed from ffmpeg's own
    /// input banner (display orientation — rotation side data is applied). Null until the first
    /// connection's banner has been read. The pipeline compares this against the dimensions it was
    /// started with to catch a portrait stream that was set up as landscape, and warns pointing at
    /// the camera's AiDetection.Orientation setting (see CameraDetectionPipeline's own
    /// OnInputResolutionDetected for why it only warns rather than reporting the value back).</summary>
    public (int Width, int Height)? DetectedInputResolution { get; private set; }

    /// <summary>Raised once per successful ffmpeg connection, right after that connection's input
    /// banner has been parsed. Fires on every reconnect (not just the first) so a consumer whose
    /// one-shot report failed gets another chance; the consumer is expected to de-dupe.</summary>
    public event Action<int, int>? InputResolutionDetected;

    // ffmpeg prints the input stream summary once per connection, e.g.
    // "Stream #0:0: Video: h264 (Main), yuvj420p(pc, bt709), 720x1280, 15 fps, ...". Mirrors
    // RecordingSession.VideoStreamLine (duplicated rather than crossing LarisVMS.Media's internal
    // boundary — same "duplicate the small skeleton" trade-off this file's own class doc describes).
    [GeneratedRegex(@"Stream #\d+:\d+.*?Video:\s*[A-Za-z0-9_]+.*?(\d{2,5})x(\d{2,5})")]
    private static partial Regex VideoStreamLine { get; }

    // A rotated stream (phone/rotated mount) prints a display-matrix side-data line after the
    // stream summary: "      displaymatrix: rotation of -90.00 degrees". ffmpeg auto-rotates by
    // default (no -noautorotate here), so the frames actually delivered to our -vf chain are in the
    // display orientation — swap W/H when the rotation is a quarter turn.
    [GeneratedRegex(@"rotation of (-?\d+(?:\.\d+)?) degrees")]
    private static partial Regex RotationLine { get; }

    // nv12 = Y plane (W*H) + interleaved UV (W*H/2); BGRA = 4 bytes/pixel.
    private readonly int _frameSize = options.Nv12Output
        ? checked(options.Width * options.Height * 3 / 2)
        : checked(options.Width * options.Height * 4);

    /// <summary>showinfo instance names when there are two outputs (see FrameArrivalStamps).</summary>
    internal const string DetectionStampName = "det";
    internal const string SideStampName = "face";

    /// <summary>How long ffmpeg gets to connect to the face frame output. ffmpeg opens its outputs
    /// after the camera's stream, so this covers connecting to the camera as well.</summary>
    private static readonly TimeSpan SideConnectTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Attempts in a row that reached the camera but got no face frames before the face
    /// output is given up on (an ffmpeg without the unix protocol, a filter the build can't run).</summary>
    private const int SideFailuresBeforeFallback = 2;

    private volatile bool _sideDisabled;
    private int _sideFailures;
    private volatile bool _bannerSeenThisAttempt;
    private long _sideFramesThisAttempt;
    private long _sideFramesTotal;
    private DateTime _sideLastFrameAt;

    /// <summary>Raised once when the face frame output (<see cref="VisionSessionOptions.Side"/>) is
    /// given up on; from then on this session reads detection frames only, as with no side output,
    /// and the face worker should open its own stream instead.</summary>
    public event Action? SideOutputUnavailable;

    /// <summary>Whether face frames come from this session right now.</summary>
    public bool SideOutputActive => options.Side is not null && !_sideDisabled;

    /// <summary>Face frames read since the last call.</summary>
    public long TakeSideFrameCount() => Interlocked.Exchange(ref _sideFramesTotal, 0);

    public async Task RunAsync(CancellationToken ct)
    {
        var consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            State = StreamRecordingState.Connecting;
            Process? process = null;
            FrameSideChannel? channel = null;
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            try
            {
                var side = _sideDisabled ? null : options.Side;
                if (side is not null)
                {
                    try
                    {
                        channel = FrameSideChannel.Create(side.Width * side.Height * 4);
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException or PlatformNotSupportedException)
                    {
                        logger.LogWarning(ex, "Couldn't open the face frame output; faces open their own stream instead.");
                        side = null;
                        _sideDisabled = true;
                        try { SideOutputUnavailable?.Invoke(); }
                        catch (Exception handlerEx) { logger.LogWarning(handlerEx, "SideOutputUnavailable handler threw."); }
                    }
                }
                _bannerSeenThisAttempt = false;
                Interlocked.Exchange(ref _sideFramesThisAttempt, 0);

                process = StartFfmpeg(channel?.Url);
                var stamps = new FrameArrivalStamps(channel is null ? null : DetectionStampName);
                var sideStamps = channel is null ? null : new FrameArrivalStamps(SideStampName);
                var stderrTask = DrainStderrAsync(process, stamps, sideStamps, ct);

                LastFrameAt = DateTime.UtcNow; // grace period before the first frame lands
                _sideLastFrameAt = LastFrameAt.Value;
                var readTask = ReadFramesAsync(process, stamps, attemptCts.Token);
                var watchdogTask = WatchdogAsync(process, channel is not null, attemptCts.Token);
                var sideTask = channel is not null && side is not null
                    ? ReadSideFramesAsync(channel, side, sideStamps!, attemptCts.Token)
                    : null;

                await (sideTask is null ? Task.WhenAny(readTask, watchdogTask) : Task.WhenAny(readTask, watchdogTask, sideTask));
                // Ends the watchdog, and the reader if it's an abandoned process's.
                await attemptCts.CancelAsync();
                if (!process.HasExited) TryKill(process);

                var readers = sideTask is null ? Task.WhenAll(stderrTask, readTask) : Task.WhenAll(stderrTask, readTask, sideTask);
                var exited = await ProcessExit.WaitAsync(process, readers, logger);
                if (exited)
                {
                    await stderrTask;
                    try { await readTask; } catch (OperationCanceledException) { }
                    if (sideTask is not null)
                    {
                        try { await sideTask; }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            logger.LogWarning("Face frames from the shared decode failed: {Reason}", ex.Message);
                        }
                    }
                }

                if (ct.IsCancellationRequested) break;
                if (channel is not null) NoteSideOutcome();

                // Frames arrived, so the camera works: the next retry starts from a short wait again.
                if (State == StreamRecordingState.Recording) consecutiveFailures = 0;
                consecutiveFailures++;
                LastError = exited ? $"ffmpeg exited with code {process.ExitCode}." : ProcessExit.AbandonedMessage;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                consecutiveFailures++;
                LastError = ex.Message;
                logger.LogError(ex, "Vision session failed.");
                if (process is { HasExited: false }) TryKill(process);
            }
            finally
            {
                process?.Dispose();
                if (channel is not null) await channel.DisposeAsync();
            }

            if (ct.IsCancellationRequested) break;

            State = StreamRecordingState.Backoff;
            var backoffSeconds = Math.Min(60, 2 << Math.Min(consecutiveFailures, 5));
            logger.LogInformation("Vision session backing off {Seconds}s before reconnecting (attempt {Attempt}).", backoffSeconds, consecutiveFailures);
            try { await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct); }
            catch (OperationCanceledException) { break; }
        }

        State = StreamRecordingState.Idle;
    }

    private async Task WatchdogAsync(Process process, bool hasSide, CancellationToken ct)
    {
        var sideStallLogged = false;
        while (!process.HasExited && !ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(options.PollIntervalSeconds), ct); }
            catch (OperationCanceledException) { return; }

            var staleFor = DateTime.UtcNow - LastFrameAt!.Value;
            if (staleFor.TotalSeconds > options.StalledThresholdSeconds)
            {
                logger.LogWarning("Vision substream stalled ({StaleFor}s since last frame) — restarting ffmpeg.", (int)staleFor.TotalSeconds);
                return;
            }

            // Faces matter less than detection: face frames stopping while detection frames still
            // come is logged, not restarted for.
            if (hasSide && !sideStallLogged
                && (DateTime.UtcNow - _sideLastFrameAt).TotalSeconds > options.StalledThresholdSeconds)
            {
                sideStallLogged = true;
                logger.LogWarning("Face frames stopped while detection frames still arrive ({StaleFor}s since the last one).",
                    (int)(DateTime.UtcNow - _sideLastFrameAt).TotalSeconds);
            }
        }
    }

    /// <summary>After an attempt with a face output: an attempt that reached the camera (its video
    /// stream line was read) but got no face frames counts against the face output, and enough of
    /// those in a row give it up for this session's life.</summary>
    private void NoteSideOutcome()
    {
        if (Interlocked.Read(ref _sideFramesThisAttempt) > 0)
        {
            _sideFailures = 0;
            return;
        }
        if (!_bannerSeenThisAttempt) return; // the camera itself wasn't reached: not the face output's fault
        if (++_sideFailures < SideFailuresBeforeFallback) return;

        _sideDisabled = true;
        logger.LogWarning("Face frames can't be split off the detection decode on this system (no face frames in {Attempts} attempts that reached the camera). " +
            "Detection continues on its own, and faces open their own stream as before.", SideFailuresBeforeFallback);
        try { SideOutputUnavailable?.Invoke(); }
        catch (Exception ex) { logger.LogWarning(ex, "SideOutputUnavailable handler threw."); }
    }

    /// <summary>Reads the face output: fixed-size BGRA frames, each stamped from its own showinfo
    /// lines and published into the side slot. Only a copy per frame, so ffmpeg (and with it the
    /// detection frames) never waits on face processing.</summary>
    private async Task ReadSideFramesAsync(FrameSideChannel channel, SideOutputOptions side, FrameArrivalStamps stamps, CancellationToken ct)
    {
        var stream = await channel.AcceptAsync(SideConnectTimeout, ct);
        var frameSize = checked(side.Width * side.Height * 4);
        var buffer = ArrayPool<byte>.Shared.Rent(frameSize);
        long frameIndex = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, buffer, frameSize, ct)) return;

                var readAt = DateTime.UtcNow;
                _sideLastFrameAt = readAt;
                Interlocked.Increment(ref _sideFramesThisAttempt);
                Interlocked.Increment(ref _sideFramesTotal);

                var capturedAt = readAt;
                if (await stamps.TakeAsync(frameIndex++, ArrivalStampWait, ct) is { } arrivedAt
                    && readAt - arrivedAt is var delay && delay <= MaxPlausibleDecodeDelay)
                {
                    capturedAt = delay < TimeSpan.Zero ? readAt : arrivedAt;
                }
                side.Slot.Publish(capturedAt, dst => Array.Copy(buffer, dst, frameSize));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // How long a frame read off stdout waits for its showinfo line (see FrameArrivalStamps). The line
    // is printed before the frame is written, so this only covers the two pipes' readers racing.
    private static readonly TimeSpan ArrivalStampWait = TimeSpan.FromMilliseconds(50);

    // An arrival stamp older than this is treated as bogus (an ffmpeg that ignored
    // -use_wallclock_as_timestamps) and the read time is used instead.
    private static readonly TimeSpan MaxPlausibleDecodeDelay = TimeSpan.FromSeconds(10);

    private readonly Lock _decodeDelayLock = new();
    private double _decodeDelaySumMs;
    private double _decodeDelayMaxMs;
    private int _decodeDelayCount;

    /// <summary>Average/max time between a frame arriving over RTSP and being read off ffmpeg's
    /// stdout (decode, scale, download, pipe), over the frames read since the last call. Count 0
    /// when no frame carried an arrival stamp. Resets on read.</summary>
    public (double AvgMs, double MaxMs, int Count) TakeDecodeDelayStats()
    {
        lock (_decodeDelayLock)
        {
            var result = _decodeDelayCount == 0
                ? (0d, 0d, 0)
                : (_decodeDelaySumMs / _decodeDelayCount, _decodeDelayMaxMs, _decodeDelayCount);
            _decodeDelaySumMs = 0;
            _decodeDelayMaxMs = 0;
            _decodeDelayCount = 0;
            return result;
        }
    }

    private async Task ReadFramesAsync(Process process, FrameArrivalStamps stamps, CancellationToken ct)
    {
        var stdout = process.StandardOutput.BaseStream;
        var buffer = ArrayPool<byte>.Shared.Rent(_frameSize);
        long frameIndex = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stdout, buffer, _frameSize, ct)) return; // pipe closed — process exiting

                var readAt = DateTime.UtcNow;
                LastFrameAt = readAt; // the watchdog's notion of "frames are flowing" stays read time
                if (State != StreamRecordingState.Recording) State = StreamRecordingState.Recording;

                var capturedAt = readAt;
                if (await stamps.TakeAsync(frameIndex++, ArrivalStampWait, ct) is { } arrivedAt)
                {
                    var delay = readAt - arrivedAt;
                    if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
                    if (delay <= MaxPlausibleDecodeDelay)
                    {
                        capturedAt = readAt - delay;
                        RecordDecodeDelay(delay.TotalMilliseconds);
                    }
                }

                PublishFrame(buffer, capturedAt);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void RecordDecodeDelay(double ms)
    {
        lock (_decodeDelayLock)
        {
            _decodeDelaySumMs += ms;
            _decodeDelayCount++;
            if (ms > _decodeDelayMaxMs) _decodeDelayMaxMs = ms;
        }
    }

    private void PublishFrame(byte[] buffer, DateTime capturedAt)
    {
        slot.Publish(capturedAt, dst => Array.Copy(buffer, dst, _frameSize));
    }

    // Stream.ReadAsync can return a short read even for a live pipe (no guarantee of filling the
    // buffer in one call) — loops until exactly count bytes are read, or the pipe closes (0-byte
    // read) partway through a frame, which is treated as a clean end-of-stream rather than an
    // error: it's the normal shape of ffmpeg exiting mid-frame. Same contract as
    // MotionSession.ReadExactAsync / aitest's FrameReader.ReadExactlyAsync.
    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private Process StartFfmpeg(string? sideUrl)
    {
        var psi = new ProcessStartInfo
        {
            FileName = options.FfmpegPath,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true, // see RecordingSession.StartFfmpeg's comment on why this is explicit, not inherited
            CreateNoWindow = true
        };

        foreach (var a in BuildFfmpegArgs(options, sideUrl)) psi.ArgumentList.Add(a);

        if (sideUrl is not null && options.Side is { } side)
            logger.LogInformation("Starting vision ffmpeg for {RtspUri} at {Width}x{Height}, plus face frames at {FaceWidth}x{FaceHeight} from the same decode (hwaccel: {Hwaccel}).",
                CredentialScrubber.Scrub(options.RtspUri), options.Width, options.Height, side.Width, side.Height, options.HardwareAcceleration ?? "none");
        else
            logger.LogInformation("Starting vision ffmpeg for {RtspUri} at {Width}x{Height} (hwaccel: {Hwaccel}).",
                CredentialScrubber.Scrub(options.RtspUri), options.Width, options.Height, options.HardwareAcceleration ?? "none");

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null.");
        return process;
    }

    /// <summary>Pure argument construction — internal for direct testing rather than only exercised
    /// through a spawned ffmpeg process, same reasoning as RecordingSession's own
    /// BuildDecodeArgs/BuildCodecArgs/BuildTeeOutputs split and MotionSession.BuildFfmpegArgs.
    ///
    /// GPU-hybrid decode+scale, CUDA only — the only pairing verified end-to-end against real
    /// cameras (in aitest): decode and the first stage of pixel-format conversion happen on the
    /// GPU (scale_cuda -> nv12), and only the already-downscaled frame's final nv12->bgra
    /// conversion finishes on the CPU. scale_cuda's own documented format=bgra option exists in
    /// its filter schema but is not actually implemented by the filter's kernel — requesting it
    /// fails at runtime ("Could not open encoder... Invalid argument"), discovered by testing
    /// against a live stream rather than trusting the documented option list; nv12 is the
    /// confirmed-working output format. Any other -hwaccel value (or none) still requests
    /// hardware decode from ffmpeg where given, but falls back to a plain CPU scale filter —
    /// no other hwaccel+GPU-filter pairing has been verified for this pipeline.
    ///
    /// Pass 1 of the detection/hardware-acceleration overhaul: when options.Letterbox is set, a
    /// `pad=` filter step is inserted after the aspect-preserving scale — plain, always-CPU, and
    /// deliberately NOT attempted as part of scale_cuda's own GPU filter chain the way the scale
    /// itself is. scale_cuda's own option list has already been proven partly aspirational once
    /// (the format=bgra case above) — a hand-rolled GPU letterbox pad is exactly the kind of
    /// unverified pairing that bit privacy-mask burn-in (hwaccel decode + a CPU-only filter broke
    /// outright, v0.112.0). Padding is a fixed, small border write, not a per-pixel resize, so
    /// paying it on the CPU costs far less than the risk of an unverified GPU pairing.</summary>
    internal static IReadOnlyList<string> BuildFfmpegArgs(VisionSessionOptions options, string? sideUrl = null)
    {
        var useGpuScale = string.Equals(options.HardwareAcceleration, "cuda", StringComparison.OrdinalIgnoreCase);

        var args = new List<string> { "-nostdin", "-rtsp_transport", "tcp", "-timeout", "5000000" };

        // The face pipe already exists by the time ffmpeg opens it (this process created it), and
        // ffmpeg treats an existing output as a file it mustn't overwrite: with -nostdin it can't
        // ask, so it prints "already exists. Exiting." and never starts. -y lets it open the pipe.
        if (sideUrl is not null)
            args.Insert(1, "-y");

        // Low-latency decode. Each frame is stamped "captured" when it comes out of this pipe
        // (ReadLoop), and the live-view box overlay positions detections on the video timeline by
        // that stamp. ffmpeg's default H.264 software decode is frame-threaded, which holds back
        // roughly one frame per thread (up to 16): measured 600 ms at 25 fps on a 16-thread CPU,
        // so every box was drawn ~600 ms late and visibly trailed its object. Slice threading
        // keeps multi-core decode without the reorder delay; nobuffer/low_delay stop the
        // demuxer and decoder holding frames back as well. The live-view recorder leg copies
        // video without decoding, so it never had this delay.
        args.AddRange(["-fflags", "nobuffer", "-flags", "low_delay", "-thread_type", "slice"]);

        // Packet pts = the wall-clock time it came off the network, printed per output frame by the
        // trailing showinfo below. Frames are stamped with that rather than when they reach the pipe,
        // so whatever the decode path above still costs (full-res HEVC decode, scale, download)
        // stays out of the stamp as well. See FrameArrivalStamps.
        args.AddRange(["-use_wallclock_as_timestamps", "1"]);

        if (!string.IsNullOrWhiteSpace(options.HardwareAcceleration))
        {
            args.Add("-hwaccel"); args.Add(options.HardwareAcceleration);
            if (useGpuScale)
            {
                // Keeps the decoded frame in GPU memory instead of ffmpeg's default of downloading
                // it immediately after decode — required for scale_cuda below to actually run on
                // the GPU rather than receiving a frame it can't process.
                args.Add("-hwaccel_output_format"); args.Add("cuda");
            }
        }

        args.Add("-i"); args.Add(options.RtspUri);
        args.Add("-an");

        var scaleWidth = options.Letterbox?.ScaledWidth ?? options.Width;
        var scaleHeight = options.Letterbox?.ScaledHeight ?? options.Height;
        var padFilter = options.Letterbox is { } lb
            ? string.Create(CultureInfo.InvariantCulture,
                $",pad={options.Width}:{options.Height}:{lb.PadLeft}:{lb.PadTop}:color=black")
            : "";
        // Frame-rate cap last in the chain (on CPU frames — post-hwdownload for the GPU path) so it
        // only ever runs on frames that survived. Node guarantees FpsCap is below the stream's real
        // rate, so this only drops, never duplicates.
        // select, not fps=: the fps filter looks ahead to pick the frame nearest each output slot, so
        // it only releases a frame once later ones have arrived. Measured at 7 fps from 25: frames
        // left the pipe a median 79 ms late, which (frames being stamped on arrival here) drew every
        // live-view box that much behind its object. This keeps the first frame of each 1/FpsCap s
        // slot the moment it arrives: 0 ms added, same average rate.
        var fpsFilter = options.FpsCap > 0 ? "," + SelectFilter(options.FpsCap) : "";

        // A second output only once there's somewhere for it to go (FrameSideChannel.Url).
        var side = sideUrl is null ? null : options.Side;

        // showinfo last, so it prints exactly one line per frame written to stdout (see
        // FrameArrivalStamps). Plain showinfo, not checksum=0: that option is missing from older
        // ffmpeg builds, and an unknown option would stop vision starting at all. Named per output
        // when there are two, so each output's lines can be told apart.
        var stampFilter = side is null ? ",showinfo" : $",showinfo@{DetectionStampName}";

        var detectionChain = useGpuScale
            ? string.Create(CultureInfo.InvariantCulture,
                $"scale_cuda=w={scaleWidth}:h={scaleHeight}:format=nv12,hwdownload,format=nv12{padFilter}{fpsFilter}{stampFilter}")
            : string.Create(CultureInfo.InvariantCulture,
                $"scale={scaleWidth}:{scaleHeight}{padFilter}{fpsFilter}{stampFilter}");

        if (side is null)
        {
            args.Add("-vf"); args.Add(detectionChain);
        }
        else
        {
            // One decode, two outputs: the detection chain exactly as above, and full-resolution
            // frames for faces. The face branch selects first, so only the frames it keeps (a few a
            // second) are scaled and, on CUDA, downloaded from the GPU.
            var sideSelect = side.FpsCap > 0 ? SelectFilter(side.FpsCap) + "," : "";
            var sideScale = useGpuScale
                ? string.Create(CultureInfo.InvariantCulture, $"scale_cuda=w={side.Width}:h={side.Height}:format=nv12,hwdownload,format=nv12")
                : string.Create(CultureInfo.InvariantCulture, $"scale={side.Width}:{side.Height}");
            args.Add("-filter_complex");
            args.Add($"[0:v]split=2[det][face];[det]{detectionChain}[detout];[face]{sideSelect}{sideScale},showinfo@{SideStampName}[faceout]");
            args.Add("-map"); args.Add("[detout]");
        }

        // Emit each decoded frame exactly once. Without this, ffmpeg converts the output to a
        // constant rate taken from the stream's r_frame_rate — its guess at the least common
        // multiple of observed frame durations, not the real rate. Confirmed live against a real
        // camera reporting r_frame_rate=100 against an actual 20fps: every frame was duplicated
        // five times without this flag.
        args.Add("-fps_mode"); args.Add("passthrough");

        // Keep the wall-clock pts from -use_wallclock_as_timestamps as-is. Without this ffmpeg
        // rebases input timestamps to start at 0, and showinfo printed seconds-since-connect instead
        // of arrival times (confirmed on the recorder: every frame fell back to its read time).
        args.Add("-copyts");

        // Pass 4a: nv12 straight through when the engine has the GPU preprocessing head — no
        // swscale colour conversion on the CPU at all. Otherwise BGRA, as before.
        args.Add("-pix_fmt"); args.Add(options.Nv12Output ? "nv12" : "bgra");
        args.Add("-f"); args.Add("rawvideo");
        args.Add("-");

        if (side is not null)
        {
            // Face frames: always BGRA (what the face worker crops), to the side channel.
            args.Add("-map"); args.Add("[faceout]");
            args.Add("-fps_mode"); args.Add("passthrough");
            args.Add("-pix_fmt"); args.Add("bgra");
            args.Add("-f"); args.Add("rawvideo");
            args.Add(sideUrl!);
        }

        return args;
    }

    /// <summary>Keeps the first frame of each 1/<paramref name="fps"/> s slot, the moment it arrives
    /// (see the frame-rate cap comment in <see cref="BuildFfmpegArgs"/>).</summary>
    private static string SelectFilter(int fps) => string.Create(CultureInfo.InvariantCulture,
        $"select='isnan(prev_selected_t)+gte(floor(t*{fps}),floor(prev_selected_t*{fps})+1)'");

    private async Task DrainStderrAsync(Process process, FrameArrivalStamps stamps, FrameArrivalStamps? sideStamps, CancellationToken ct)
    {
        // Per-connection accumulators for input-resolution parsing (see DetectedInputResolution).
        // rawW/rawH from the first Video stream line; rotationQuarterTurn from a later display-matrix
        // side-data line in the same input banner; emitted once the banner is fully past (the muxer
        // header / stream mapping / first progress line — whichever comes first), so any rotation
        // line has definitely been seen by then.
        int rawW = 0, rawH = 0;
        var rotationQuarterTurn = false;
        var resolutionEmitted = false;

        try
        {
            while (await process.StandardError.ReadLineAsync(ct) is { } line)
            {
                // Several lines per frame — consumed for the arrival stamp, never logged.
                if (stamps.TryParseLine(line)) continue;
                if (sideStamps?.TryParseLine(line) == true) continue;
                if (FrameArrivalStamps.IsShowinfoLine(line)) continue;

                var safeLine = CredentialScrubber.Scrub(line);
                logger.LogDebug("ffmpeg (vision): {Line}", safeLine);

                if (line.Contains("error", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("could not", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("denied", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("refused", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning("ffmpeg (vision): {Line}", safeLine);
                }

                if (!resolutionEmitted)
                {
                    if (rawW == 0 && VideoStreamLine.Match(line) is { Success: true } m)
                    {
                        rawW = int.Parse(m.Groups[1].Value);
                        rawH = int.Parse(m.Groups[2].Value);
                        // The camera's stream opened: whatever fails after this isn't the camera.
                        // Set here, not once the banner is past, since an output ffmpeg can't open
                        // stops it before that point.
                        _bannerSeenThisAttempt = true;
                    }
                    else if (rawW != 0 && RotationLine.Match(line) is { Success: true } rot
                        && double.TryParse(rot.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var deg))
                    {
                        var q = ((int)Math.Round(Math.Abs(deg)) % 360) / 90 % 2;
                        if (q == 1) rotationQuarterTurn = true;
                    }
                    else if (rawW != 0
                        && (line.Contains("Output #", StringComparison.Ordinal)
                            || line.Contains("Stream mapping", StringComparison.Ordinal)
                            || line.StartsWith("frame=", StringComparison.Ordinal)))
                    {
                        resolutionEmitted = true;
                        var (w, h) = rotationQuarterTurn ? (rawH, rawW) : (rawW, rawH);
                        DetectedInputResolution = (w, h);
                        try { InputResolutionDetected?.Invoke(w, h); }
                        catch (Exception ex) { logger.LogDebug(ex, "InputResolutionDetected handler threw."); }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogDebug(ex, "Vision stderr drain ended."); }
    }

    private void TryKill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) { logger.LogDebug(ex, "Failed to kill vision ffmpeg process (may have already exited)."); }
    }
}
