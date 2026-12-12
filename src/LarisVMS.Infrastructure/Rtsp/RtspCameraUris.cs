using System.Net;
using LarisVMS.Core.Localization;
using LarisVMS.Core.Security;
using LarisVMS.Infrastructure.Security;

namespace LarisVMS.Infrastructure.Rtsp;

/// <summary>A stream address typed in for a camera added by RTSP URL: the address as stored (no user
/// name or password in it) and any credentials that were written into it.</summary>
public sealed record ParsedRtspUri(Uri Uri, string? Username, string? Password);

/// <summary>
/// Checks and cleans up the stream addresses of a camera added by RTSP URL, without ONVIF. Only
/// rtsp:// and rtsps:// are accepted (StreamUris: ffmpeg would also open file: and others on the
/// node). Credentials written into an address (rtsp://user:pass@host/...) are taken out of it: they're
/// stored encrypted with the camera like any other camera's, and the node puts them back in when it
/// connects (NodeWorker.InjectCredentials). The sub stream must be on the main stream's host, so the
/// camera's password only ever goes to the one host it was entered for.
/// </summary>
public static class RtspCameraUris
{
    public static ParsedRtspUri Parse(string? input)
    {
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text) || !Uri.TryCreate(text, UriKind.Absolute, out var uri) || !StreamUris.IsAllowed(uri))
            throw new ArgumentException(Loc.T("server.camera.rtspUrlInvalid"));

        // A literal address no camera can have (this machine, cloud metadata). A name is checked when
        // it's resolved, by RtspProbe; the node connects to whatever the name resolves to there.
        if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var literal) && !OutboundGuard.IsCameraAddress(literal))
            throw new ArgumentException(Loc.T("server.camera.rtspAddressRefused", new { host = uri.Host }));

        string? username = null, password = null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var colon = uri.UserInfo.IndexOf(':');
            username = Uri.UnescapeDataString(colon < 0 ? uri.UserInfo : uri.UserInfo[..colon]);
            password = colon < 0 ? null : Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]);
            if (username.Length == 0) username = null;
        }

        // Rebuilt from its parts rather than through UriBuilder, which would keep an empty "@".
        var clean = new Uri($"{uri.Scheme}://{uri.Authority}{uri.PathAndQuery}");
        return new ParsedRtspUri(clean, username, password);
    }

    /// <summary>Main and optional sub stream, checked together. Credentials come from the main
    /// stream's address, or the sub's if only it has them.</summary>
    public static (ParsedRtspUri Main, ParsedRtspUri? Sub) ParsePair(string? main, string? sub)
    {
        var parsedMain = Parse(main);
        if (string.IsNullOrWhiteSpace(sub)) return (parsedMain, null);

        var parsedSub = Parse(sub);
        if (!SameHost(parsedMain.Uri, parsedSub.Uri))
            throw new ArgumentException(Loc.T("server.camera.rtspSubOtherHost", new { host = parsedMain.Uri.Host }));
        return (parsedMain, parsedSub);
    }

    public static bool SameHost(Uri a, Uri b) =>
        string.Equals(a.IdnHost.Trim('[', ']'), b.IdnHost.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The credentials to store: what was typed in the user name and password fields wins,
    /// then what was written into an address.</summary>
    public static (string? Username, string? Password) Credentials(string? typedUsername, string? typedPassword,
        ParsedRtspUri main, ParsedRtspUri? sub)
    {
        var fromUri = main.Username is not null ? main : sub?.Username is not null ? sub : null;
        var username = string.IsNullOrWhiteSpace(typedUsername) ? fromUri?.Username : typedUsername;
        var password = string.IsNullOrWhiteSpace(typedPassword) ? fromUri?.Password : typedPassword;
        return (username, password);
    }
}
