using LarisVMS.Core.Interfaces;
using LarisVMS.Web.Services;

namespace LarisVMS.Tests;

/// <summary>The page a visit starts on (Account &gt; Preferences): the Dashboard in a browser and
/// Live in the installed app until the user picks something, and never a page they can't open.</summary>
public class StartPageTests
{
    private static PermissionSet Granted(params (string, string)[] pairs) => new(false, pairs.ToHashSet());

    private static readonly PermissionSet Viewer = Granted(("Cameras", "View"), ("Playback", "View"));

    [Fact]
    public void Defaults_DashboardInABrowser_LiveInTheApp()
    {
        var none = new Dictionary<string, string>();
        Assert.Equal("/", StartPage.Resolve(Viewer, none, app: false).Path);
        Assert.Equal("/Live", StartPage.Resolve(Viewer, none, app: true).Path);
    }

    [Fact]
    public void TheAppDefault_IsTheDashboard_ForSomeoneWhoCantWatchCameras()
    {
        Assert.Equal("/", StartPage.Resolve(PermissionSet.None, new Dictionary<string, string>(), app: true).Path);
    }

    [Fact]
    public void ASavedChoice_IsUsed_SeparatelyForBrowserAndApp()
    {
        var saved = new Dictionary<string, string> { [StartPage.BrowserKey] = "playback", [StartPage.AppKey] = "snapshots" };
        Assert.Equal("/Playback", StartPage.Resolve(Viewer, saved, app: false).Path);
        Assert.Equal("/Snapshots", StartPage.Resolve(Viewer, saved, app: true).Path);
    }

    [Fact]
    public void ASavedPageTheUserCanNoLongerOpen_FallsBackToTheDefault()
    {
        var saved = new Dictionary<string, string> { [StartPage.BrowserKey] = "people", [StartPage.AppKey] = "live" };
        var noCameras = Granted(("Playback", "View"));
        Assert.Equal("/", StartPage.Resolve(noCameras, saved, app: false).Path);
        Assert.Equal("/", StartPage.Resolve(noCameras, saved, app: true).Path);
    }

    [Fact]
    public void AnEmptyOrUnknownValue_MeansTheDefault()
    {
        var saved = new Dictionary<string, string> { [StartPage.BrowserKey] = "", [StartPage.AppKey] = "https://evil.example" };
        Assert.Equal("/", StartPage.Resolve(Viewer, saved, app: false).Path);
        Assert.Equal("/Live", StartPage.Resolve(Viewer, saved, app: true).Path);
    }

    [Fact]
    public void Available_ListsOnlyPagesTheUserCanOpen()
    {
        var keys = StartPage.Available(Granted(("Playback", "View"))).Select(c => c.Key).ToList();
        Assert.Contains("dashboard", keys);
        Assert.Contains("playback", keys);
        Assert.Contains("notifications", keys);
        Assert.DoesNotContain("live", keys);
        Assert.DoesNotContain("people", keys);
        Assert.All(StartPage.All, c => Assert.StartsWith("/", c.Path));
    }
}
