using LarisVMS.Infrastructure.Rtsp;
using LarisVMS.Tests.Rtsp;

namespace LarisVMS.Tests;

/// <summary>The server's RTSP check of a camera added by RTSP URL (Test stream and its Re-probe):
/// one DESCRIBE against a real socket, Digest authentication, and the codecs read from the SDP.</summary>
public class RtspProbeTests
{
    // TestRtspServer listens on loopback, which the real probe refuses (no camera is this machine).
    private static RtspProbe LoopbackProbe(int timeoutSeconds = 5) => new(_ => true, TimeSpan.FromSeconds(timeoutSeconds));

    private const string AacAudio = "m=audio 0 RTP/AVP 97\r\na=rtpmap:97 MPEG4-GENERIC/16000/1\r\na=control:trackID=1\r\n";

    [Fact]
    public async Task ReadsVideoAndAudioCodecs()
    {
        await using var server = new TestRtspServer(new TestRtspServer.Options { ExtraSdp = AacAudio });

        var result = await LoopbackProbe().ProbeAsync(server.Uri, null, null);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("h264", result.VideoCodec);
        Assert.Equal("aac", result.AudioCodec);
        Assert.Equal(1, server.DescribeCount);
    }

    [Fact]
    public async Task AnswersADigestChallenge()
    {
        await using var server = new TestRtspServer(new TestRtspServer.Options { Username = "admin", Password = "s3cret!" });

        var result = await LoopbackProbe().ProbeAsync(server.Uri, "admin", "s3cret!");

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, server.DescribeCount);
        Assert.StartsWith("Digest ", server.LastAuthorization);
        Assert.DoesNotContain("s3cret!", server.LastAuthorization);
    }

    [Fact]
    public async Task AWrongPasswordIsReported()
    {
        await using var server = new TestRtspServer(new TestRtspServer.Options { Username = "admin", Password = "right" });

        var result = await LoopbackProbe().ProbeAsync(server.Uri, "admin", "wrong");

        Assert.False(result.Ok);
        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.Equal(2, server.DescribeCount);
    }

    [Fact]
    public async Task NoCredentialsForACameraThatNeedsThemIsReported()
    {
        await using var server = new TestRtspServer(new TestRtspServer.Options { Username = "admin", Password = "right" });

        var result = await LoopbackProbe().ProbeAsync(server.Uri, null, null);

        Assert.False(result.Ok);
        Assert.Equal(1, server.DescribeCount);
    }

    [Fact]
    public async Task ANotFoundStreamIsReportedWithItsStatus()
    {
        await using var server = new TestRtspServer(new TestRtspServer.Options { DescribeStatus = 404 });

        var result = await LoopbackProbe().ProbeAsync(server.Uri, null, null);

        Assert.False(result.Ok);
        Assert.Contains("404", result.Error);
    }

    [Fact]
    public async Task ACameraThatNeverAnswersTimesOut()
    {
        await using var server = new TestRtspServer(new TestRtspServer.Options { Silent = true });

        var started = DateTime.UtcNow;
        var result = await LoopbackProbe(timeoutSeconds: 1).ProbeAsync(server.Uri, null, null);

        Assert.False(result.Ok);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task VideoBrowsersCantPlayIsReported()
    {
        await using var server = new TestRtspServer(new TestRtspServer.Options { VideoRtpmap = "JPEG/90000" });

        var result = await LoopbackProbe().ProbeAsync(server.Uri, null, null);

        Assert.False(result.Ok);
        Assert.Equal("mjpeg", result.VideoCodec);
    }

    [Fact]
    public async Task TheRealProbeRefusesThisMachine()
    {
        await using var server = new TestRtspServer();

        var result = await new RtspProbe().ProbeAsync(server.Uri, null, null);

        Assert.False(result.Ok);
        Assert.Equal(0, server.DescribeCount);
    }

    [Fact]
    public async Task OnlyRtspIsProbed()
    {
        var result = await LoopbackProbe().ProbeAsync(new Uri("http://127.0.0.1/stream"), null, null);
        Assert.False(result.Ok);
    }

    [Fact]
    public void SdpCodecsByName()
    {
        const string sdp = "v=0\r\n"
            + "m=video 0 RTP/AVP 98\r\na=rtpmap:98 H265/90000\r\na=control:trackID=0\r\n"
            + "m=audio 0 RTP/AVP 8\r\na=rtpmap:8 PCMA/8000\r\na=control:trackID=1\r\n";
        Assert.Equal(("hevc", "pcm_alaw"), RtspProbe.ParseSdp(sdp));
    }

    [Fact]
    public void SdpStaticPayloadTypesNeedNoRtpmap()
    {
        const string sdp = "v=0\nm=video 0 RTP/AVP 96\na=rtpmap:96 H264/90000\nm=audio 0 RTP/AVP 0\n";
        Assert.Equal(("h264", "pcm_mulaw"), RtspProbe.ParseSdp(sdp));
    }

    [Fact]
    public void SdpVideoOnly()
    {
        Assert.Equal<(string?, string?)>(("h264", null), RtspProbe.ParseSdp("v=0\r\nm=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\n"));
        Assert.Equal<(string?, string?)>((null, null), RtspProbe.ParseSdp("v=0\r\n"));
    }

    [Fact]
    public void SdpCodecIsTheFirstPayloadTypes()
    {
        // Two payload types offered: the section's codec is the first one listed on its m= line.
        const string sdp = "m=video 0 RTP/AVP 97 96\r\na=rtpmap:96 H264/90000\r\na=rtpmap:97 H265/90000\r\n";
        Assert.Equal("hevc", RtspProbe.ParseSdp(sdp).Video);
    }

    [Fact]
    public void BasicAuthenticationWhenThatsAllThatsOffered()
    {
        var header = RtspProbe.Authorization(["Basic realm=\"cam\""], "DESCRIBE", "rtsp://10.0.0.5/live", "admin", "pw");
        Assert.Equal("Basic " + Convert.ToBase64String("admin:pw"u8.ToArray()), header);
    }

    [Fact]
    public void DigestIsPreferredAndAnswersQop()
    {
        var header = RtspProbe.Authorization(
            ["Basic realm=\"cam\"", "Digest realm=\"cam\", nonce=\"abc\", qop=\"auth\", opaque=\"xyz\""],
            "DESCRIBE", "rtsp://10.0.0.5/live", "admin", "pw");

        Assert.NotNull(header);
        Assert.StartsWith("Digest ", header);
        Assert.Contains("qop=auth", header);
        Assert.Contains("cnonce=", header);
        Assert.Contains("opaque=\"xyz\"", header);
        Assert.DoesNotContain("pw", header!.Replace("response=", ""));
    }

    [Fact]
    public void NoChallengeToAnswer()
    {
        Assert.Null(RtspProbe.Authorization([], "DESCRIBE", "rtsp://10.0.0.5/live", "admin", "pw"));
    }
}
