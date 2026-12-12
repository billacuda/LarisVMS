using Microsoft.EntityFrameworkCore;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Enums;
using LarisVMS.Core.Interfaces;
using LarisVMS.Infrastructure.Data;
using LarisVMS.Infrastructure.Services;

namespace LarisVMS.Tests;

/// <summary>Cameras added by RTSP URL, without ONVIF: their streams are the addresses given (with no
/// credentials in them), their probe is an RTSP check rather than ONVIF, and editing them changes the
/// stream rows in place.</summary>
public class CameraServiceRtspTests
{
    private sealed class StubProbe : IRtspProbe
    {
        public List<(Uri Uri, string? Username, string? Password)> Calls { get; } = [];
        public Func<Uri, RtspProbeResult> Answer { get; set; } = _ => new RtspProbeResult(true, null, "h264", "aac");

        public Task<RtspProbeResult> ProbeAsync(Uri streamUri, string? username, string? password, CancellationToken ct = default)
        {
            Calls.Add((streamUri, username, password));
            return Task.FromResult(Answer(streamUri));
        }
    }

    /// <summary>Fails the test if anything tries ONVIF: a camera added by RTSP URL has none.</summary>
    private sealed class NoOnvif : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException($"ONVIF request to {request.RequestUri} for a camera added by RTSP URL.");
    }

    private static (ApplicationDbContext Db, CameraService Service, StubProbe Probe) NewService()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var probe = new StubProbe();
        return (db, new CameraService(db, () => new HttpClient(new NoOnvif()), probe), probe);
    }

    private static Task<List<CameraStream>> StreamsAsync(ApplicationDbContext db, Guid cameraId) =>
        db.CameraStreams.AsNoTracking().Where(s => s.CameraId == cameraId).OrderBy(s => s.Role).ToListAsync();

    [Fact]
    public async Task AddingByRtspUrlCreatesTheStreamsWithoutCredentialsInThem()
    {
        var (db, service, probe) = NewService();

        var camera = await service.AddAsync(new AddCameraRequest("Garage", "", null, null, null,
            MainStreamUri: "rtsp://admin:pa%24%24@192.168.1.60:554/main", SubStreamUri: "rtsp://192.168.1.60:554/sub"));

        var saved = await db.Cameras.AsNoTracking().FirstAsync(c => c.Id == camera.Id);
        Assert.True(saved.IsRtspOnly);
        Assert.Equal("", saved.DeviceServiceUri);
        Assert.Equal("192.168.1.60", saved.Host);
        Assert.Equal("admin", saved.Username);
        Assert.Equal("pa$$", saved.Password);

        var streams = await StreamsAsync(db, camera.Id);
        Assert.Equal(new[] { CameraStreamRole.Main, CameraStreamRole.Sub }, streams.Select(s => s.Role));
        Assert.Equal(new[] { CameraService.RtspMainToken, CameraService.RtspSubToken }, streams.Select(s => s.ProfileToken));
        Assert.All(streams, s => Assert.DoesNotContain("admin", s.RtspUri));
        Assert.All(streams, s => Assert.DoesNotContain("@", s.RtspUri));
        Assert.EndsWith("/main", streams[0].RtspUri);

        // Probed straight away, with the credentials taken from the address.
        Assert.Equal(2, probe.Calls.Count);
        Assert.All(probe.Calls, c => Assert.Equal(("admin", "pa$$"), (c.Username, c.Password)));
    }

    [Fact]
    public async Task TheProbeFillsInCodecsAndAudio()
    {
        var (db, service, probe) = NewService();
        probe.Answer = uri => uri.AbsolutePath == "/sub"
            ? new RtspProbeResult(true, null, "h264", null)
            : new RtspProbeResult(true, null, "hevc", "pcm_alaw");

        var camera = await service.AddAsync(new AddCameraRequest("Yard", "", "u", "p", null,
            MainStreamUri: "rtsp://10.0.0.7/main", SubStreamUri: "rtsp://10.0.0.7/sub"));
        var summary = await service.ProbeAsync(camera.Id);

        Assert.Null(summary.Error);
        Assert.Equal(2, summary.StreamCount);
        Assert.False(summary.HasPtz);
        Assert.Null(summary.VideoSourceTokens);

        var streams = await StreamsAsync(db, camera.Id);
        Assert.Equal("hevc", streams[0].Codec);
        Assert.True(streams[0].HasAudio);
        Assert.Equal("pcm_alaw", streams[0].AudioCodec);
        Assert.Equal("h264", streams[1].Codec);
        Assert.False(streams[1].HasAudio);
        Assert.Null(await db.CameraCapabilities.AsNoTracking().FirstOrDefaultAsync(c => c.CameraId == camera.Id));
    }

    [Fact]
    public async Task AFailingStreamIsReportedByTheProbe()
    {
        var (_, service, probe) = NewService();
        probe.Answer = _ => new RtspProbeResult(false, "The camera refused the user name or password.");

        var camera = await service.AddAsync(new AddCameraRequest("Porch", "", "u", "bad", null, MainStreamUri: "rtsp://10.0.0.8/main"));
        var summary = await service.ProbeAsync(camera.Id);

        Assert.Equal(0, summary.StreamCount);
        Assert.Contains("refused", summary.Error);
    }

    [Fact]
    public async Task ASplitAddsNothing()
    {
        var (_, service, _) = NewService();
        var camera = await service.AddAsync(new AddCameraRequest("Porch", "", null, null, null, MainStreamUri: "rtsp://10.0.0.8/main"));

        Assert.Equal(0, await service.SplitChannelsAsync(camera.Id));
    }

    [Fact]
    public async Task EditingChangesTheStreamsInPlace()
    {
        var (db, service, _) = NewService();
        var camera = await service.AddAsync(new AddCameraRequest("Shed", "", "u", "p", null,
            MainStreamUri: "rtsp://10.0.0.9/main", SubStreamUri: "rtsp://10.0.0.9/sub"));
        var before = await StreamsAsync(db, camera.Id);

        await service.UpdateAsync(camera.Id, "Shed", null, null, null, true, null,
            mainStreamUri: "rtsp://10.0.0.9:8554/main2", subStreamUri: "rtsp://10.0.0.9:8554/sub2");

        var after = await StreamsAsync(db, camera.Id);
        Assert.Equal(before.Select(s => s.Id), after.Select(s => s.Id));
        Assert.EndsWith("/main2", after[0].RtspUri);
        Assert.EndsWith("/sub2", after[1].RtspUri);
    }

    [Fact]
    public async Task ABlankSubStreamRemovesIt()
    {
        var (db, service, _) = NewService();
        var camera = await service.AddAsync(new AddCameraRequest("Shed", "", null, null, null,
            MainStreamUri: "rtsp://10.0.0.9/main", SubStreamUri: "rtsp://10.0.0.9/sub"));

        await service.UpdateAsync(camera.Id, "Shed", null, null, null, true, null,
            mainStreamUri: "rtsp://10.0.0.9/main", subStreamUri: "");

        Assert.Equal(new[] { CameraStreamRole.Main }, (await StreamsAsync(db, camera.Id)).Select(s => s.Role));
    }

    [Fact]
    public async Task MovingToAnotherHostNeedsThePasswordAgain()
    {
        var (db, service, _) = NewService();
        var camera = await service.AddAsync(new AddCameraRequest("Gate", "", "admin", "saved", null, MainStreamUri: "rtsp://10.0.0.10/main"));

        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(camera.Id, "Gate", null, null, null, true, null,
            mainStreamUri: "rtsp://203.0.113.9/main"));
        Assert.Equal("10.0.0.10", (await db.Cameras.AsNoTracking().FirstAsync(c => c.Id == camera.Id)).Host);

        await service.UpdateAsync(camera.Id, "Gate", null, null, "saved", true, null, mainStreamUri: "rtsp://203.0.113.9/main");
        Assert.Equal("203.0.113.9", (await db.Cameras.AsNoTracking().FirstAsync(c => c.Id == camera.Id)).Host);
    }

    [Fact]
    public async Task ASubStreamOnAnotherHostIsRefused()
    {
        var (_, service, _) = NewService();
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddAsync(new AddCameraRequest("Gate", "", null, null, null,
            MainStreamUri: "rtsp://10.0.0.10/main", SubStreamUri: "rtsp://10.0.0.11/sub")));
    }

    [Fact]
    public async Task TestStreamUsesTheSavedPasswordOnlyForTheSameHost()
    {
        var (_, service, probe) = NewService();
        var camera = await service.AddAsync(new AddCameraRequest("Gate", "", "admin", "saved", null, MainStreamUri: "rtsp://10.0.0.10/main"));
        probe.Calls.Clear();

        await service.TestRtspStreamsAsync("rtsp://10.0.0.10/other", null, null, null, camera.Id);
        Assert.Equal(("admin", "saved"), (probe.Calls[^1].Username, probe.Calls[^1].Password));

        await service.TestRtspStreamsAsync("rtsp://198.51.100.4/main", null, null, null, camera.Id);
        Assert.Null(probe.Calls[^1].Password);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankNameIsRefusedInsteadOfReachingTheDatabase(string? name)
    {
        var (db, service, _) = NewService();
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddAsync(new AddCameraRequest(name!, "", null, null, null,
            MainStreamUri: "rtsp://10.0.0.20/main")));
        Assert.Empty(db.Cameras);

        var camera = await service.AddAsync(new AddCameraRequest("Drive", "", null, null, null, MainStreamUri: "rtsp://10.0.0.20/main"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(camera.Id, name!, null, null, null, true, null,
            mainStreamUri: "rtsp://10.0.0.20/main"));
        Assert.Equal("Drive", (await db.Cameras.AsNoTracking().FirstAsync(c => c.Id == camera.Id)).Name);
    }

    [Fact]
    public async Task TheNameIsTrimmed()
    {
        var (_, service, _) = NewService();
        var camera = await service.AddAsync(new AddCameraRequest("  Drive  ", "", null, null, null, MainStreamUri: "rtsp://10.0.0.21/main"));
        Assert.Equal("Drive", camera.Name);
    }

    [Theory]
    [InlineData("rtsp://10.0.0.22/main")]
    [InlineData("rtsps://10.0.0.22/main")]
    [InlineData("ftp://10.0.0.22/onvif/device_service")]
    [InlineData("not a url")]
    public async Task AnOnvifCameraNeedsAnHttpDeviceServiceUrl(string deviceServiceUri)
    {
        var (db, service, _) = NewService();
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddAsync(new AddCameraRequest("Drive", deviceServiceUri, null, null, null)));
        Assert.Empty(db.Cameras);
    }

    [Theory]
    [InlineData("http://10.0.0.22/onvif/device_service")]
    [InlineData("https://10.0.0.22/onvif/device_service")]
    public void HttpAndHttpsDeviceServiceUrlsAreAccepted(string deviceServiceUri) =>
        Assert.Equal("10.0.0.22", CameraService.ParseDeviceServiceUri(deviceServiceUri).Host);

    [Fact]
    public async Task TestStreamChecksBothStreams()
    {
        var (_, service, _) = NewService();

        var results = await service.TestRtspStreamsAsync("rtsp://10.0.0.12/main", "rtsp://10.0.0.12/sub", "u", "p");

        Assert.Equal(new[] { "Main", "Sub" }, results.Select(r => r.Role));
        Assert.All(results, r => Assert.True(r.Result.Ok));
    }
}
