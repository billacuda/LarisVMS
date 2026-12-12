using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using LarisVMS.Core.Enums;
using LarisVMS.Infrastructure.Rtsp;
using LarisVMS.Media;
using LarisVMS.Tests.Rtsp;
using Xunit.Abstractions;

namespace LarisVMS.Tests;

/// <summary>
/// End to end: a camera without ONVIF is just an RTSP stream, and the recorder records it. A small
/// RTSP server (TestRtspServer) streams H.264 that ffmpeg made from a test pattern, and a real
/// RecordingSession (the node's recorder, with the node's ffmpeg arguments) records it to fMP4
/// segments and serves it to live view, with Digest authentication on the way in.
///
/// Needs ffmpeg with libx264 on PATH (CI's Linux job installs it). Without it the test says so in its
/// output and passes, since xUnit 2 can't skip at run time.
/// </summary>
public class RtspRecordingIntegrationTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RecordsAPlainRtspStream()
    {
        var ffmpeg = FfmpegPathResolver.TryDiscover();
        if (ffmpeg is null || !await FfmpegPathResolver.IsRunnableAsync(ffmpeg))
        {
            output.WriteLine("ffmpeg isn't installed, so the RTSP recording test didn't run.");
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "larisvms-rtsp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clip = Path.Combine(root, "clip.h264");
            if (!await MakeClipAsync(ffmpeg, clip))
            {
                output.WriteLine("This ffmpeg can't encode H.264 (no libx264), so the RTSP recording test didn't run.");
                return;
            }

            await using var server = new TestRtspServer(new TestRtspServer.Options
            {
                H264 = await File.ReadAllBytesAsync(clip),
                Fps = 10,
                Username = "admin",
                Password = "secret123",
            });

            // The server's own check of the stream (Test stream) agrees before the recorder starts.
            var probe = await new RtspProbe(_ => true, TimeSpan.FromSeconds(5)).ProbeAsync(server.Uri, "admin", "secret123");
            Assert.True(probe.Ok, probe.Error);
            Assert.Equal("h264", probe.VideoCodec);

            // Credentials go in the way the node puts them in (NodeWorker.InjectCredentials).
            var uri = $"rtsp://admin:secret123@127.0.0.1:{server.Port}/live";
            var session = new RecordingSession(
                new RecordingSessionOptions(ffmpeg, uri, Path.Combine(root, "recordings"), SegmentSeconds: 2, PollIntervalSeconds: 1),
                NullLogger.Instance);

            var resolution = new TaskCompletionSource<StreamResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
            var segment = new TaskCompletionSource<RecordingSegment>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.StreamResolutionDetected += r => resolution.TrySetResult(r);
            session.SegmentCompleted += s => { if (s.SizeBytes > 0) segment.TrySetResult(s); };

            using var stop = new CancellationTokenSource();
            var run = session.RunAsync(stop.Token);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

                var detected = await resolution.Task.WaitAsync(timeout.Token);
                Assert.Equal(640, detected.Width);
                Assert.Equal(360, detected.Height);
                Assert.Equal("h264", detected.Codec);

                var init = await session.WaitForLiveInitSegmentAsync(timeout.Token);
                Assert.True(init.Length > 0);

                var completed = await segment.Task.WaitAsync(timeout.Token);
                Assert.True(File.Exists(completed.FilePath), completed.FilePath);
                Assert.True(new FileInfo(completed.FilePath).Length > 0);
                Assert.Contains($"{Path.DirectorySeparatorChar}utc{Path.DirectorySeparatorChar}", completed.FilePath);
                Assert.True(completed.EndUtc > completed.StartUtc);
                Assert.Equal(StreamRecordingState.Recording, session.State);
                Assert.True(server.PlayCount >= 1);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail($"Nothing recorded within 60 seconds. State {session.State}, last error: {session.LastError}");
            }
            finally
            {
                await stop.CancelAsync();
                try { await run.WaitAsync(TimeSpan.FromSeconds(20)); } catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>A few seconds of test pattern as Annex-B H.264, shaped like a camera's stream: no
    /// B-frames, a keyframe every second, one slice per picture. False if this ffmpeg can't.</summary>
    private static async Task<bool> MakeClipAsync(string ffmpeg, string path)
    {
        var psi = new ProcessStartInfo(ffmpeg) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-nostdin", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=10", "-t", "4",
                     "-c:v", "libx264", "-profile:v", "baseline", "-pix_fmt", "yuv420p", "-bf", "0", "-g", "10",
                     "-threads", "1", "-f", "h264", path })
            psi.ArgumentList.Add(a);
        using var process = Process.Start(psi);
        if (process is null) return false;
        var stderr = process.StandardError.ReadToEndAsync();
        _ = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        await stderr;
        return process.ExitCode == 0 && File.Exists(path) && new FileInfo(path).Length > 0;
    }
}
