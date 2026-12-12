using LarisVMS.Infrastructure.Rtsp;

namespace LarisVMS.Tests;

/// <summary>Stream addresses typed in for a camera added by RTSP URL: only rtsp:// and rtsps://, no
/// address a camera can't have, credentials taken out of the address, and the sub stream on the main
/// stream's host so the password only goes to one place.</summary>
public class RtspCameraUrisTests
{
    [Fact]
    public void CredentialsInTheAddressAreTakenOut()
    {
        var parsed = RtspCameraUris.Parse("rtsp://admin:p%40ss%3Aword@192.168.1.50:8554/stream1?channel=1");

        Assert.Equal("admin", parsed.Username);
        Assert.Equal("p@ss:word", parsed.Password);
        Assert.Equal("192.168.1.50", parsed.Uri.Host);
        Assert.Equal(8554, parsed.Uri.Port);
        Assert.Equal("/stream1?channel=1", parsed.Uri.PathAndQuery);
        Assert.Empty(parsed.Uri.UserInfo);
        Assert.DoesNotContain("admin", parsed.Uri.ToString());
        Assert.DoesNotContain("@", parsed.Uri.ToString());
    }

    [Fact]
    public void AnAddressWithoutCredentialsIsKeptAsItIs()
    {
        var parsed = RtspCameraUris.Parse("  rtsps://camera.local/live  ");

        Assert.Null(parsed.Username);
        Assert.Null(parsed.Password);
        Assert.Equal("rtsps", parsed.Uri.Scheme);
        Assert.Equal("camera.local", parsed.Uri.Host);
        Assert.Equal("/live", parsed.Uri.AbsolutePath);
    }

    [Fact]
    public void AUserNameWithoutAPasswordIsKept()
    {
        var parsed = RtspCameraUris.Parse("rtsp://viewer@10.0.0.5/ch0");
        Assert.Equal("viewer", parsed.Username);
        Assert.Null(parsed.Password);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("192.168.1.50/stream1")]
    [InlineData("http://192.168.1.50/stream1")]
    [InlineData("file:///C:/ProgramData/LarisVMS/recordings/x.mp4")]
    [InlineData("rtmp://192.168.1.50/live")]
    public void OnlyRtspAddressesAreAccepted(string input)
    {
        Assert.Throws<ArgumentException>(() => RtspCameraUris.Parse(input));
    }

    [Theory]
    [InlineData("rtsp://127.0.0.1:8554/live")]
    [InlineData("rtsp://[::1]/live")]
    [InlineData("rtsp://169.254.169.254/latest")]
    [InlineData("rtsp://0.0.0.0/live")]
    [InlineData("rtsp://239.1.2.3/live")]
    public void AddressesNoCameraCanHaveAreRefused(string input)
    {
        Assert.Throws<ArgumentException>(() => RtspCameraUris.Parse(input));
    }

    [Fact]
    public void ALinkLocalCameraIsAccepted()
    {
        // A camera without a DHCP lease falls back to 169.254.x.x; only the metadata address is refused.
        Assert.Equal("169.254.10.20", RtspCameraUris.Parse("rtsp://169.254.10.20/live").Uri.Host);
    }

    [Fact]
    public void TheSubStreamMustBeOnTheSameHost()
    {
        var (main, sub) = RtspCameraUris.ParsePair("rtsp://10.0.0.5/main", "rtsp://10.0.0.5:554/sub");
        Assert.NotNull(sub);
        Assert.True(RtspCameraUris.SameHost(main.Uri, sub!.Uri));

        Assert.Throws<ArgumentException>(() => RtspCameraUris.ParsePair("rtsp://10.0.0.5/main", "rtsp://10.0.0.6/sub"));
    }

    [Fact]
    public void ABlankSubStreamMeansNone()
    {
        var (_, sub) = RtspCameraUris.ParsePair("rtsp://10.0.0.5/main", "  ");
        Assert.Null(sub);
    }

    [Fact]
    public void TypedCredentialsWinOverOnesInTheAddress()
    {
        var (main, sub) = RtspCameraUris.ParsePair("rtsp://fromurl:urlpass@10.0.0.5/main", "rtsp://10.0.0.5/sub");

        Assert.Equal(("typed", "typedpass"), RtspCameraUris.Credentials("typed", "typedpass", main, sub));
        Assert.Equal(("fromurl", "urlpass"), RtspCameraUris.Credentials(null, "", main, sub));
        Assert.Equal(("typed", "urlpass"), RtspCameraUris.Credentials("typed", null, main, sub));
    }

    [Fact]
    public void CredentialsCanComeFromTheSubStreamAlone()
    {
        var (main, sub) = RtspCameraUris.ParsePair("rtsp://10.0.0.5/main", "rtsp://admin:secret@10.0.0.5/sub");
        Assert.Equal(("admin", "secret"), RtspCameraUris.Credentials(null, null, main, sub));
    }
}
