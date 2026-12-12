using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Interfaces;
using LarisVMS.Core.Localization;
using LarisVMS.Core.Security;
using LarisVMS.Infrastructure.Security;

namespace LarisVMS.Infrastructure.Rtsp;

/// <summary>
/// Checks a camera's RTSP stream from the server, without ffmpeg (the server needn't have it): one
/// DESCRIBE, answering a Digest or Basic challenge once, and the codecs read from the SDP that comes
/// back. That shows whether the address answers, whether the credentials work, and whether the video
/// is something LarisVMS can record and browsers can play (H.264 or H.265). Used by Cameras/Edit's
/// Test stream, and as the probe of a camera added by RTSP URL (CameraService.ProbeAsync).
///
/// Connects only to addresses a camera can have (OutboundGuard.IsCameraAddress: not this machine or
/// cloud metadata), and for rtsps:// applies the same certificate policy as the ONVIF client
/// (CameraCertificatePins). Answers are capped in size and the whole exchange in time.
/// </summary>
public sealed partial class RtspProbe : IRtspProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private const int MaxResponseBytes = 64 * 1024;

    private readonly Func<IPAddress, bool> _allowed;
    private readonly TimeSpan _timeout;

    public RtspProbe() : this(OutboundGuard.IsCameraAddress, DefaultTimeout) { }

    /// <summary>For tests: an in-process RTSP server listens on loopback, which cameras never are.</summary>
    internal RtspProbe(Func<IPAddress, bool> allowed, TimeSpan timeout)
    {
        _allowed = allowed;
        _timeout = timeout;
    }

    public async Task<RtspProbeResult> ProbeAsync(Uri streamUri, string? username, string? password, CancellationToken ct = default)
    {
        if (!StreamUris.IsAllowed(streamUri))
            return new RtspProbeResult(false, Loc.T("server.camera.rtspUrlInvalid"));

        // Never sent with credentials in it: they go in the Authorization header only.
        var requestUri = $"{streamUri.Scheme}://{streamUri.Authority}{streamUri.PathAndQuery}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            await using var stream = await ConnectAsync(streamUri, timeout.Token);
            var response = await SendAsync(stream, "DESCRIBE", requestUri, cseq: 1, authorization: null, timeout.Token);

            if (response.Status == 401 && !string.IsNullOrEmpty(username))
            {
                var authorization = Authorization(response.Headers("WWW-Authenticate"), "DESCRIBE", requestUri, username, password ?? "");
                if (authorization is not null)
                    response = await SendAsync(stream, "DESCRIBE", requestUri, cseq: 2, authorization, timeout.Token);
            }

            if (response.Status == 401)
                return new RtspProbeResult(false, Loc.T("server.rtsp.unauthorized"));
            if (response.Status != 200)
                return new RtspProbeResult(false, Loc.T("server.rtsp.status", new { status = $"{response.Status} {response.Reason}".Trim() }));

            var (video, audio) = ParseSdp(response.Body);
            if (video is null)
                return new RtspProbeResult(false, Loc.T("server.rtsp.noVideo"), null, audio);
            if (video is not ("h264" or "hevc"))
                return new RtspProbeResult(false, Loc.T("server.rtsp.unsupportedVideo", new { codec = video }), video, audio);
            return new RtspProbeResult(true, null, video, audio);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new RtspProbeResult(false, Loc.T("server.rtsp.timedOut", new { seconds = (int)_timeout.TotalSeconds }));
        }
        catch (RtspProbeException ex)
        {
            return new RtspProbeResult(false, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException)
        {
            return new RtspProbeResult(false, Loc.T("server.rtsp.cantConnect", new { host = streamUri.Host, message = ex.Message }));
        }
    }

    private sealed class RtspProbeException(string message) : Exception(message);

    private async Task<Stream> ConnectAsync(Uri uri, CancellationToken ct)
    {
        var host = uri.IdnHost.Trim('[', ']');
        var port = uri.Port > 0 ? uri.Port : uri.Scheme == "rtsps" ? 322 : 554;
        IPAddress[] addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        var allowed = addresses.Where(_allowed).ToList();
        if (allowed.Count == 0)
            throw new RtspProbeException(Loc.T("server.camera.rtspAddressRefused", new { host = uri.Host }));

        Socket? socket = null;
        SocketException? last = null;
        foreach (var address in allowed)
        {
            socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), ct);
                break;
            }
            catch (SocketException ex)
            {
                last = ex;
                socket.Dispose();
                socket = null;
            }
        }
        if (socket is null) throw last!;

        Stream stream = new NetworkStream(socket, ownsSocket: true);
        if (uri.Scheme != "rtsps") return stream;

#pragma warning disable S4830 // Deliberate: camera certificates are self-signed; pinning applies when it's on.
        var tls = new SslStream(stream, leaveInnerStreamOpen: false,
            (_, certificate, _, _) => CameraCertificatePins.Shared.Check(host, certificate));
#pragma warning restore S4830
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct);
        }
        catch
        {
            await tls.DisposeAsync();
            throw;
        }
        return tls;
    }

    private sealed record RtspResponse(int Status, string Reason, IReadOnlyList<KeyValuePair<string, string>> HeaderList, string Body)
    {
        public IEnumerable<string> Headers(string name) =>
            HeaderList.Where(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value);
    }

    private static async Task<RtspResponse> SendAsync(Stream stream, string method, string uri, int cseq, string? authorization, CancellationToken ct)
    {
        var request = new StringBuilder()
            .Append(method).Append(' ').Append(uri).Append(" RTSP/1.0\r\n")
            .Append("CSeq: ").Append(cseq).Append("\r\n")
            .Append("Accept: application/sdp\r\n")
            .Append("User-Agent: LarisVMS\r\n");
        if (authorization is not null) request.Append("Authorization: ").Append(authorization).Append("\r\n");
        request.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), ct);
        await stream.FlushAsync(ct);
        return await ReadResponseAsync(stream, ct);
    }

    private static async Task<RtspResponse> ReadResponseAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            await ReadMoreAsync(stream, buffer, chunk, ct);
            headerEnd = IndexOfHeaderEnd(buffer.GetBuffer(), (int)buffer.Length);
        }

        var lines = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, headerEnd).Split("\r\n");
        var statusLine = lines[0].Split(' ', 3);
        if (statusLine.Length < 2 || !statusLine[0].StartsWith("RTSP/", StringComparison.Ordinal) || !int.TryParse(statusLine[1], out var status))
            throw new RtspProbeException(Loc.T("server.rtsp.notRtsp"));

        var headers = new List<KeyValuePair<string, string>>();
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers.Add(new(line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }

        var contentLength = headers.Where(h => string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            .Select(h => int.TryParse(h.Value, out var n) ? n : 0).FirstOrDefault();
        if (contentLength is < 0 or > MaxResponseBytes)
            throw new RtspProbeException(Loc.T("server.rtsp.tooLarge"));

        var bodyStart = headerEnd + 4;
        while (buffer.Length - bodyStart < contentLength)
            await ReadMoreAsync(stream, buffer, chunk, ct);

        var body = Encoding.UTF8.GetString(buffer.GetBuffer(), bodyStart, contentLength);
        return new RtspResponse(status, statusLine.Length > 2 ? statusLine[2] : "", headers, body);
    }

    private static async Task ReadMoreAsync(Stream stream, MemoryStream buffer, byte[] chunk, CancellationToken ct)
    {
        var read = await stream.ReadAsync(chunk, ct);
        if (read == 0) throw new IOException(Loc.T("server.rtsp.closed"));
        buffer.Write(chunk, 0, read);
        if (buffer.Length > MaxResponseBytes) throw new RtspProbeException(Loc.T("server.rtsp.tooLarge"));
    }

    private static int IndexOfHeaderEnd(byte[] data, int length)
    {
        for (var i = 0; i + 3 < length; i++)
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        return -1;
    }

    [GeneratedRegex(@"(\w+)\s*=\s*(?:""([^""]*)""|([^,\s]+))")]
    private static partial Regex AuthParam { get; }

    /// <summary>The Authorization header answering a 401's challenges: Digest when offered (RFC 2617,
    /// what cameras use), otherwise Basic. Null when there's no challenge this can answer.</summary>
    internal static string? Authorization(IEnumerable<string> challenges, string method, string uri, string username, string password)
    {
        var list = challenges.ToList();
        var digest = list.FirstOrDefault(c => c.StartsWith("Digest", StringComparison.OrdinalIgnoreCase));
        if (digest is not null)
        {
            var p = AuthParam.Matches(digest[6..]).ToDictionary(
                m => m.Groups[1].Value.ToLowerInvariant(),
                m => m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
            if (!p.TryGetValue("nonce", out var nonce)) return null;
            var realm = p.GetValueOrDefault("realm", "");
            var ha1 = Md5Hex($"{username}:{realm}:{password}");
            var ha2 = Md5Hex($"{method}:{uri}");
            var header = new StringBuilder($"Digest username=\"{username}\", realm=\"{realm}\", nonce=\"{nonce}\", uri=\"{uri}\"");
            var qopAuth = p.TryGetValue("qop", out var qop)
                && qop.Split(',').Any(q => string.Equals(q.Trim(), "auth", StringComparison.OrdinalIgnoreCase));
            if (qopAuth)
            {
                const string nc = "00000001";
                var cnonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
                header.Append($", response=\"{Md5Hex($"{ha1}:{nonce}:{nc}:{cnonce}:auth:{ha2}")}\", qop=auth, nc={nc}, cnonce=\"{cnonce}\"");
            }
            else
            {
                header.Append($", response=\"{Md5Hex($"{ha1}:{nonce}:{ha2}")}\"");
            }
            if (p.TryGetValue("opaque", out var opaque)) header.Append($", opaque=\"{opaque}\"");
            if (p.TryGetValue("algorithm", out var algorithm)) header.Append($", algorithm={algorithm}");
            return header.ToString();
        }

        if (list.Any(c => c.StartsWith("Basic", StringComparison.OrdinalIgnoreCase)))
            return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        return null;
    }

    // MD5 is what RTSP Digest authentication is defined with (RFC 2617); cameras offer nothing else.
#pragma warning disable CA5351
    private static string Md5Hex(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text))); // nosemgrep
#pragma warning restore CA5351

    /// <summary>The first video and first audio codec an SDP describes, by ffmpeg's names: each media
    /// section's codec is its first payload type's, from its a=rtpmap line or, for the static payload
    /// types, the RTP/AVP table. Null for a kind the SDP has no section for.</summary>
    internal static (string? Video, string? Audio) ParseSdp(string sdp)
    {
        string? video = null, audio = null;
        string? kind = null, firstPayload = null;
        string? sectionCodec = null;

        void EndSection()
        {
            if (kind is null) return;
            var codec = sectionCodec ?? StaticPayload(kind, firstPayload);
            if (kind == "video") video ??= codec;
            else if (kind == "audio") audio ??= codec;
        }

        foreach (var raw in sdp.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                EndSection();
                var parts = line[2..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                kind = parts.Length > 0 ? parts[0].ToLowerInvariant() : null;
                firstPayload = parts.Length > 3 ? parts[3] : null;
                sectionCodec = null;
            }
            else if (kind is not null && sectionCodec is null && line.StartsWith("a=rtpmap:", StringComparison.OrdinalIgnoreCase))
            {
                var rest = line[9..];
                var space = rest.IndexOf(' ');
                if (space < 0 || rest[..space] != firstPayload) continue;
                var encoding = rest[(space + 1)..].Split('/')[0].Trim();
                sectionCodec = CodecName(kind, encoding);
            }
        }
        EndSection();
        return (video, audio);
    }

    private static string CodecName(string kind, string encoding) => encoding.ToUpperInvariant() switch
    {
        "H264" => "h264",
        "H265" or "HEVC" => "hevc",
        "JPEG" => "mjpeg",
        "MP4V-ES" => "mpeg4",
        "MPEG4-GENERIC" or "MP4A-LATM" => "aac",
        "PCMA" => "pcm_alaw",
        "PCMU" => "pcm_mulaw",
        "L16" => "pcm_s16be",
        var g when g.StartsWith("G726", StringComparison.Ordinal) => "adpcm_g726",
        _ => encoding.ToLowerInvariant(),
    };

    private static string? StaticPayload(string kind, string? payload) => (kind, payload) switch
    {
        ("audio", "0") => "pcm_mulaw",
        ("audio", "8") => "pcm_alaw",
        ("video", "26") => "mjpeg",
        _ => null,
    };
}
