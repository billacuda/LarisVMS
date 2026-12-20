using LarisVMS.Core.Interfaces;

namespace LarisVMS.Web.Services;

/// <summary>
/// The page a user lands on when a visit starts (after signing in, or opening the site or the
/// installed app while still signed in): one choice for a browser and one for the installed phone
/// app, saved as user preferences so they follow the user to other devices. Set on Account &gt;
/// Preferences; App.razor does the redirect. A browser starts on the Dashboard and the installed app
/// on Live until the user picks something else. A saved page the user can no longer open falls back
/// to the default.
/// </summary>
public static class StartPage
{
    public const string BrowserKey = "startPage";
    public const string AppKey = "startPageApp";

    /// <summary>One choice: its stored key, where it goes, its label (a language key), and the
    /// permission it needs (null: every signed-in user), the same one the sidebar item checks
    /// (MainLayout.razor).</summary>
    public sealed record Choice(string Key, string Path, string LabelKey, string? Resource, string? Action)
    {
        public bool AllowedFor(PermissionSet granted) => Resource is null || granted.Has(Resource, Action!);
    }

    public static readonly IReadOnlyList<Choice> All =
    [
        new("dashboard", "/", "nav.dashboard", null, null),
        new("live", "/Live", "nav.live", "Cameras", "View"),
        new("map", "/Map", "nav.map", "Cameras", "View"),
        new("playback", "/Playback", "nav.playback", "Playback", "View"),
        new("snapshots", "/Snapshots", "nav.snapshots", "Playback", "View"),
        new("activity", "/Activity", "nav.activity", "Playback", "View"),
        new("bookmarks", "/Bookmarks", "nav.bookmarks", "Playback", "View"),
        new("exports", "/Exports", "nav.exports", "Exports", "View"),
        new("people", "/People", "nav.people", "Faces", "View"),
        new("views", "/Views", "nav.views", "Views", "View"),
        new("cameras", "/Cameras", "nav.cameras", "Cameras", "View"),
        new("notifications", "/Notifications", "nav.notifications", null, null),
    ];

    private static Choice Dashboard => All[0];

    /// <summary>The choices this user may open, in menu order.</summary>
    public static List<Choice> Available(PermissionSet granted) => All.Where(c => c.AllowedFor(granted)).ToList();

    /// <summary>What a user who never chose gets: the Dashboard in a browser; Live in the installed
    /// app, or the Dashboard there too for someone who can't watch cameras.</summary>
    public static Choice Default(PermissionSet granted, bool app)
    {
        var live = All.First(c => c.Key == "live");
        return app && live.AllowedFor(granted) ? live : Dashboard;
    }

    /// <summary>The page for this user: their saved choice if they can still open it, otherwise the
    /// default. An empty saved value means "the default".</summary>
    public static Choice Resolve(PermissionSet granted, IReadOnlyDictionary<string, string> preferences, bool app)
    {
        var saved = preferences.GetValueOrDefault(app ? AppKey : BrowserKey);
        var choice = All.FirstOrDefault(c => string.Equals(c.Key, saved, StringComparison.OrdinalIgnoreCase));
        return choice is not null && choice.AllowedFor(granted) ? choice : Default(granted, app);
    }

    /// <summary>Both start pages for a signed-in user: (browser, installed app).</summary>
    public static async Task<(Choice Browser, Choice App)> ResolveAsync(System.Security.Claims.ClaimsPrincipal user,
        IPermissionService permissions, IUserPreferenceService preferences, CancellationToken ct = default)
    {
        var granted = await permissions.GetGrantedAsync(user, ct);
        var userId = user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var saved = userId is null ? new Dictionary<string, string>() : await preferences.GetAllAsync(userId, ct);
        return (Resolve(granted, saved, app: false), Resolve(granted, saved, app: true));
    }
}
