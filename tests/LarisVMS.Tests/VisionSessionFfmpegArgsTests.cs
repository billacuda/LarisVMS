using LarisVMS.Media;
using LarisVMS.Vision.Capture;

namespace LarisVMS.Tests;

/// <summary>
/// Covers VisionSession.BuildFfmpegArgs — detection/hardware-acceleration overhaul, pass 1's
/// Letterbox pad-filter insertion, on top of the pre-existing CUDA-vs-software decode split. Pure
/// argument assertions, no ffmpeg process involved, same reasoning as MotionSessionFfmpegArgsTests.
/// </summary>
public class VisionSessionFfmpegArgsTests
{
    private static VisionSessionOptions Options(string? hwaccel = null, LetterboxGeometry? letterbox = null,
        bool nv12 = false, int fpsCap = 0, int width = 640, int height = 640) =>
        new("ffmpeg", "rtsp://camera/sub", width, height, hwaccel, letterbox, nv12, fpsCap);

    [Fact]
    public void DefaultPathEmitsBgra()
    {
        var args = VisionSession.BuildFfmpegArgs(Options("cuda"));
        Assert.Equal("bgra", args[args.ToList().IndexOf("-pix_fmt") + 1]);
    }

    [Fact]
    public void Nv12OutputEmitsNv12WithoutTouchingTheScaleChain()
    {
        var args = VisionSession.BuildFfmpegArgs(Options("cuda", nv12: true));
        Assert.Equal("nv12", args[args.ToList().IndexOf("-pix_fmt") + 1]);
        // The GPU scale/hwdownload chain is unchanged — only the output pixel format differs.
        Assert.Equal("scale_cuda=w=640:h=640:format=nv12,hwdownload,format=nv12,showinfo",
            args[args.ToList().IndexOf("-vf") + 1]);
    }

    [Fact]
    public void StretchSoftwarePathHasNoPadFilter()
    {
        var args = VisionSession.BuildFfmpegArgs(Options());
        var vf = args[args.ToList().IndexOf("-vf") + 1];

        Assert.Equal("scale=640:640,showinfo", vf);
    }

    [Fact]
    public void StretchCudaPathHasNoPadFilter()
    {
        var args = VisionSession.BuildFfmpegArgs(Options("cuda"));
        var vf = args[args.ToList().IndexOf("-vf") + 1];

        Assert.Equal("scale_cuda=w=640:h=640:format=nv12,hwdownload,format=nv12,showinfo", vf);
    }

    [Fact]
    public void LetterboxSoftwarePathScalesToTheIntermediateSizeThenPads()
    {
        var letterbox = new LetterboxGeometry(ScaledWidth: 640, ScaledHeight: 360, PadLeft: 0, PadTop: 140);
        var args = VisionSession.BuildFfmpegArgs(Options(letterbox: letterbox));
        var vf = args[args.ToList().IndexOf("-vf") + 1];

        Assert.Equal("scale=640:360,pad=640:640:0:140:color=black,showinfo", vf);
    }

    [Fact]
    public void LetterboxCudaPathPadsAfterTheGpuScaleAndHwdownload()
    {
        // The pad filter must come after hwdownload, not before — pad is a plain CPU filter and
        // scale_cuda's own frame is still in GPU memory until hwdownload runs. Getting this order
        // wrong is exactly the class of hwaccel/CPU-filter mismatch that broke privacy-mask burn-in.
        var letterbox = new LetterboxGeometry(ScaledWidth: 360, ScaledHeight: 640, PadLeft: 140, PadTop: 0);
        var args = VisionSession.BuildFfmpegArgs(Options("cuda", letterbox));
        var vf = args[args.ToList().IndexOf("-vf") + 1];

        Assert.Equal("scale_cuda=w=360:h=640:format=nv12,hwdownload,format=nv12,pad=640:640:140:0:color=black,showinfo", vf);
    }

    [Fact]
    public void PadTargetIsAlwaysTheFullNetworkSizeRegardlessOfLetterboxAxis()
    {
        var letterbox = new LetterboxGeometry(ScaledWidth: 640, ScaledHeight: 290, PadLeft: 0, PadTop: 175);
        var args = VisionSession.BuildFfmpegArgs(Options(letterbox: letterbox));
        var vf = args[args.ToList().IndexOf("-vf") + 1];

        Assert.Contains("pad=640:640:0:175:color=black", vf);
    }

    [Fact]
    public void FpsCapAppendsASelectFilterLastInTheChain()
    {
        var software = VisionSession.BuildFfmpegArgs(Options(fpsCap: 10));
        Assert.Equal("scale=640:640,select='isnan(prev_selected_t)+gte(floor(t*10),floor(prev_selected_t*10)+1)',showinfo", software[software.ToList().IndexOf("-vf") + 1]);

        var letterbox = new LetterboxGeometry(ScaledWidth: 640, ScaledHeight: 360, PadLeft: 0, PadTop: 140);
        var cuda = VisionSession.BuildFfmpegArgs(Options("cuda", letterbox, fpsCap: 12));
        Assert.Equal("scale_cuda=w=640:h=360:format=nv12,hwdownload,format=nv12,pad=640:640:0:140:color=black,select='isnan(prev_selected_t)+gte(floor(t*12),floor(prev_selected_t*12)+1)',showinfo",
            cuda[cuda.ToList().IndexOf("-vf") + 1]);
    }

    [Fact]
    public void ZeroFpsCapAddsNoFilter()
    {
        var args = VisionSession.BuildFfmpegArgs(Options(fpsCap: 0));
        Assert.Equal("scale=640:640,showinfo", args[args.ToList().IndexOf("-vf") + 1]);
    }

    [Fact]
    public void HiResCapturePathScalesToTheLargerCaptureSizeWithNoPad()
    {
        // Pass F: the capture buffer is native-aspect at up to 1280 long edge; CameraDetectionPipeline
        // passes Letterbox: null, so ffmpeg does a plain non-square scale and the in-process
        // BgraOps.LetterboxResize handles the pad for inference.
        var software = VisionSession.BuildFfmpegArgs(Options(width: 1280, height: 720));
        Assert.Equal("scale=1280:720,showinfo", software[software.ToList().IndexOf("-vf") + 1]);

        var cuda = VisionSession.BuildFfmpegArgs(Options("cuda", width: 1280, height: 720, fpsCap: 10));
        Assert.Equal("scale_cuda=w=1280:h=720:format=nv12,hwdownload,format=nv12,select='isnan(prev_selected_t)+gte(floor(t*10),floor(prev_selected_t*10)+1)',showinfo",
            cuda[cuda.ToList().IndexOf("-vf") + 1]);
    }

    [Fact]
    public void CorridorCameraCorrectedToPortraitPadsLeftAndRight()
    {
        // End of the chain AiDetection.Orientation drives: a 480x704 source through
        // InferenceProfile gives ScaledWidth 436 / PadLeft 102 (see InferenceProfileTests), which has
        // to reach ffmpeg as a left/right pad. Pinned against the real command line observed on the
        // recorder, since this is the difference between an undistorted frame and a squashed one.
        var letterbox = new LetterboxGeometry(ScaledWidth: 436, ScaledHeight: 640, PadLeft: 102, PadTop: 0);
        var args = VisionSession.BuildFfmpegArgs(Options("cuda", letterbox));

        Assert.Equal("scale_cuda=w=436:h=640:format=nv12,hwdownload,format=nv12,pad=640:640:102:0:color=black,showinfo",
            args[args.ToList().IndexOf("-vf") + 1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cuda")]
    [InlineData("d3d11va")]
    public void DecodesWithLowLatencyOptionsBeforeTheInput(string? hwaccel)
    {
        // Frame-threaded decode delayed every frame (and so every live-view box) by ~600 ms.
        var args = VisionSession.BuildFfmpegArgs(Options(hwaccel)).ToList();
        var input = args.IndexOf("-i");

        Assert.Equal("slice", args[args.IndexOf("-thread_type") + 1]);
        Assert.Equal("low_delay", args[args.IndexOf("-flags") + 1]);
        Assert.Equal("nobuffer", args[args.IndexOf("-fflags") + 1]);
        Assert.True(args.IndexOf("-thread_type") < input, "decoder options must come before -i");
        Assert.True(args.IndexOf("-flags") < input, "decoder options must come before -i");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cuda")]
    public void StampsPacketsWithArrivalTimeAndPrintsThemLastInTheChain(string? hwaccel)
    {
        // Frames are stamped by RTSP arrival (FrameArrivalStamps), so the wallclock option has to be
        // an input option and showinfo has to see exactly the frames that reach stdout.
        var args = VisionSession.BuildFfmpegArgs(Options(hwaccel, fpsCap: 7)).ToList();

        Assert.Equal("1", args[args.IndexOf("-use_wallclock_as_timestamps") + 1]);
        Assert.True(args.IndexOf("-use_wallclock_as_timestamps") < args.IndexOf("-i"), "must be an input option");
        // Without it ffmpeg rebases the wall-clock pts to start at 0.
        Assert.Contains("-copyts", args);
        Assert.EndsWith(",showinfo", args[args.IndexOf("-vf") + 1]);
    }

    // ── Face frames split off the same decode ───────────────────────────────

    private static VisionSessionOptions WithFaces(VisionSessionOptions options) =>
        // The slot isn't looked at when building args, so a token one saves 66 MB per test.
        options with { Side = new SideOutputOptions(3840, 2160, 4, new LatestFrameSlot(4)) };

    private const string SideUrl = @"\\.\pipe\larisvms-faces-test";

    [Fact]
    public void FaceOutput_WithoutAChannelYet_LeavesTheArgsAsTheyWere()
    {
        Assert.Equal(VisionSession.BuildFfmpegArgs(Options("cuda", nv12: true)),
            VisionSession.BuildFfmpegArgs(WithFaces(Options("cuda", nv12: true))));
    }

    [Fact]
    public void FaceOutput_Software_SplitsOneDecodeIntoTwoOutputs()
    {
        var letterbox = new LetterboxGeometry(ScaledWidth: 640, ScaledHeight: 360, PadLeft: 0, PadTop: 140);
        var args = VisionSession.BuildFfmpegArgs(WithFaces(Options(letterbox: letterbox, fpsCap: 10)), SideUrl).ToList();

        Assert.DoesNotContain("-vf", args);
        Assert.Equal(
            "[0:v]split=2[det][face];" +
            "[det]scale=640:360,pad=640:640:0:140:color=black,select='isnan(prev_selected_t)+gte(floor(t*10),floor(prev_selected_t*10)+1)',showinfo@det[detout];" +
            "[face]select='isnan(prev_selected_t)+gte(floor(t*4),floor(prev_selected_t*4)+1)',scale=3840:2160,showinfo@face[faceout]",
            args[args.IndexOf("-filter_complex") + 1]);

        // Detection to stdout in its own format, then faces as BGRA to the side channel, last.
        var detMap = args.IndexOf("[detout]");
        var faceMap = args.IndexOf("[faceout]");
        Assert.True(detMap > 0 && faceMap > detMap);
        Assert.Equal("-", args[faceMap - 2]);
        Assert.Equal("bgra", args[args.IndexOf("-pix_fmt", faceMap) + 1]);
        Assert.Equal("passthrough", args[args.IndexOf("-fps_mode", faceMap) + 1]);
        Assert.Equal(SideUrl, args[^1]);

        // The pipe exists before ffmpeg opens it; without -y ffmpeg refuses to "overwrite" it.
        Assert.InRange(args.IndexOf("-y"), 0, args.IndexOf("-i") - 1);
    }

    [Fact]
    public void FaceOutput_Cuda_SelectsBeforeScalingSoOnlyKeptFramesLeaveTheGpu()
    {
        var args = VisionSession.BuildFfmpegArgs(WithFaces(Options("cuda", nv12: true)), SideUrl).ToList();

        Assert.Equal(
            "[0:v]split=2[det][face];" +
            "[det]scale_cuda=w=640:h=640:format=nv12,hwdownload,format=nv12,showinfo@det[detout];" +
            "[face]select='isnan(prev_selected_t)+gte(floor(t*4),floor(prev_selected_t*4)+1)'," +
            "scale_cuda=w=3840:h=2160:format=nv12,hwdownload,format=nv12,showinfo@face[faceout]",
            args[args.IndexOf("-filter_complex") + 1]);
        // Detection keeps nv12 for the GPU preprocessing head; faces are always BGRA.
        Assert.Equal("nv12", args[args.IndexOf("-pix_fmt") + 1]);
        Assert.Equal("bgra", args[args.LastIndexOf("-pix_fmt") + 1]);
    }
}

public class FrameSideChannelTests
{
    [Fact]
    public async Task FramesWrittenToTheUrl_ArriveWhole()
    {
        await using var channel = FrameSideChannel.Create(1 << 16);
        var frame = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();

        var writer = Task.Run(async () =>
        {
            Stream stream;
            if (OperatingSystem.IsWindows())
            {
                var pipe = new System.IO.Pipes.NamedPipeClientStream(".", channel.Url[@"\\.\pipe\".Length..], System.IO.Pipes.PipeDirection.Out);
                await pipe.ConnectAsync(5000);
                stream = pipe;
            }
            else
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
                await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(channel.Url["unix:".Length..]));
                stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            await using (stream)
            {
                await stream.WriteAsync(frame);
                await stream.WriteAsync(frame);
            }
        });

        var received = await channel.AcceptAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var buffer = new byte[frame.Length * 2];
        var read = 0;
        while (read < buffer.Length && await received.ReadAsync(buffer.AsMemory(read)) is var n and > 0) read += n;
        await writer;

        Assert.Equal(buffer.Length, read);
        Assert.Equal(frame, buffer[..frame.Length]);
        Assert.Equal(frame, buffer[frame.Length..]);
    }

    [Fact]
    public async Task NobodyConnecting_TimesOut()
    {
        await using var channel = FrameSideChannel.Create(1 << 16);
        await Assert.ThrowsAsync<TimeoutException>(() => channel.AcceptAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None));
    }
}

public class FrameArrivalStampsTests
{
    private const string TimeBase = "[Parsed_showinfo_4 @ 000001d2c3a4b5c0] config in time_base: 1/90000, frame_rate: 25/1";

    // 2026-10-04 16:00:00.250 UTC in 1/90000 units.
    private static readonly DateTime Arrival = new(2026, 10, 4, 16, 0, 0, 250, DateTimeKind.Utc);
    private static readonly long ArrivalPts = (long)((Int128)(Arrival - DateTime.UnixEpoch).Ticks * 90000 / TimeSpan.TicksPerSecond);

    private static string FrameLine(long n, long pts) =>
        $"[Parsed_showinfo_4 @ 000001d2c3a4b5c0] n:{n,4} pts:{pts,7} pts_time:1.7596e+09 duration:   3600 fmt:bgra cl:left sar:1/1 s:640x640 i:P iskey:1 type:I";

    [Fact]
    public async Task ParsesTheArrivalTimeFromPtsAndTimeBase()
    {
        var stamps = new FrameArrivalStamps();
        Assert.True(stamps.TryParseLine(TimeBase));
        Assert.True(stamps.TryParseLine(FrameLine(0, ArrivalPts)));

        var stamp = await stamps.TakeAsync(0, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.NotNull(stamp);
        Assert.InRange((stamp.Value - Arrival).Duration().TotalMilliseconds, 0, 1);
    }

    [Fact]
    public void IgnoresOtherFfmpegOutput()
    {
        var stamps = new FrameArrivalStamps();
        Assert.False(stamps.TryParseLine("Stream #0:0: Video: hevc (Main), yuvj420p(pc), 2560x1440, 20 fps"));
        Assert.False(stamps.TryParseLine("frame=  120 fps=7.0 q=-0.0 size=N/A time=00:00:17.14"));
    }

    [Fact]
    public async Task ReturnsNullImmediatelyWhenFfmpegNeverPrintsShowinfo()
    {
        var stamps = new FrameArrivalStamps();
        var started = DateTime.UtcNow;

        Assert.Null(await stamps.TakeAsync(0, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1), "must not wait for a stamp that will never come");
    }

    [Fact]
    public async Task TwoNamedOutputs_KeepTheirOwnCounters()
    {
        // Real ffmpeg 9 output for a split graph: each output's showinfo is named, and their lines interleave.
        static string Line(string name, long n, long pts) =>
            $"[showinfo@{name} @ 00000237be652600] n:{n,4} pts:{pts,7} pts_time:1.7596e+09 duration:   3600 fmt:bgra";
        var det = new FrameArrivalStamps("det");
        var face = new FrameArrivalStamps("face");
        string[] lines =
        [
            "[showinfo@det @ 00000237be652600] config in time_base: 1/90000, frame_rate: 25/1",
            "[showinfo@face @ 00000237be654780] config in time_base: 1/90000, frame_rate: 25/1",
            Line("det", 0, ArrivalPts),
            Line("face", 0, ArrivalPts),
            Line("det", 1, ArrivalPts + 3600),
            Line("det", 2, ArrivalPts + 7200),
            Line("face", 1, ArrivalPts + 7200),
        ];
        foreach (var line in lines)
        {
            Assert.True(FrameArrivalStamps.IsShowinfoLine(line));
            Assert.True(det.TryParseLine(line) ^ face.TryParseLine(line), line);
        }

        var wait = TimeSpan.FromMilliseconds(20);
        Assert.NotNull(await det.TakeAsync(0, wait, CancellationToken.None));
        Assert.NotNull(await det.TakeAsync(1, wait, CancellationToken.None));
        var detThird = await det.TakeAsync(2, wait, CancellationToken.None);
        Assert.NotNull(await face.TakeAsync(0, wait, CancellationToken.None));
        var faceSecond = await face.TakeAsync(1, wait, CancellationToken.None);

        // Face frame 1 is detection frame 2: same arrival time, 80 ms after the first.
        Assert.NotNull(detThird);
        Assert.Equal(detThird, faceSecond);
        Assert.InRange((faceSecond!.Value - Arrival.AddMilliseconds(80)).Duration().TotalMilliseconds, 0, 1);

        // The unnamed parser (one output) takes none of them.
        Assert.False(new FrameArrivalStamps().TryParseLine(Line("det", 0, ArrivalPts)));
    }

    [Fact]
    public async Task AMissingLineCostsOnlyItsOwnFrame()
    {
        var stamps = new FrameArrivalStamps();
        stamps.TryParseLine(TimeBase);
        stamps.TryParseLine(FrameLine(0, ArrivalPts));
        // Frame 1's line never arrives; frame 2's does.
        stamps.TryParseLine(FrameLine(2, ArrivalPts + 9000));

        var wait = TimeSpan.FromMilliseconds(20);
        Assert.NotNull(await stamps.TakeAsync(0, wait, CancellationToken.None));
        Assert.Null(await stamps.TakeAsync(1, wait, CancellationToken.None));
        var third = await stamps.TakeAsync(2, wait, CancellationToken.None);

        Assert.NotNull(third);
        Assert.InRange((third.Value - Arrival.AddMilliseconds(100)).Duration().TotalMilliseconds, 0, 1);
    }
}
