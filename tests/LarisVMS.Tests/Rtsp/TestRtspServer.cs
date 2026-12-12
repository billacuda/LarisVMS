using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace LarisVMS.Tests.Rtsp;

/// <summary>
/// A small RTSP server for tests, standing in for a camera without ONVIF. It answers OPTIONS,
/// DESCRIBE, SETUP (RTP over the RTSP connection, interleaved TCP, which is all the recorder asks for),
/// PLAY, GET_PARAMETER, and TEARDOWN, optionally behind Digest authentication, and after PLAY streams
/// an Annex-B H.264 file as RTP (RFC 6184: single NAL units, or FU-A fragments for large ones), looped,
/// at the given frame rate. Without a file it only describes a stream, which is enough for probe tests.
/// </summary>
internal sealed class TestRtspServer : IAsyncDisposable
{
    internal sealed record Options
    {
        /// <summary>Annex-B H.264 to stream after PLAY; null describes a stream but sends nothing.</summary>
        public byte[]? H264 { get; init; }
        public int Fps { get; init; } = 10;
        /// <summary>Digest credentials DESCRIBE needs; null needs none.</summary>
        public string? Username { get; init; }
        public string? Password { get; init; }
        /// <summary>Extra SDP media sections after the video one (an audio line, for probe tests).</summary>
        public string? ExtraSdp { get; init; }
        /// <summary>Replaces the video section's rtpmap encoding ("H265/90000", "JPEG/90000").</summary>
        public string VideoRtpmap { get; init; } = "H264/90000";
        /// <summary>Answer DESCRIBE with this status instead (404, for instance).</summary>
        public int? DescribeStatus { get; init; }
        /// <summary>Accept connections but never answer.</summary>
        public bool Silent { get; init; }
    }

    public const string Realm = "LarisVMS test";
    public const string Nonce = "4e1f2a3b5c6d";

    private readonly Options _options;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly List<byte[]> _accessUnits = [];
    private readonly byte[]? _sps, _pps;

    public int DescribeCount;
    public int PlayCount;
    public string? LastAuthorization;

    public TestRtspServer(Options? options = null)
    {
        _options = options ?? new Options();
        if (_options.H264 is { } h264) (_sps, _pps) = SplitAccessUnits(h264, _accessUnits);
        _listener.Start();
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public Uri Uri => new($"rtsp://127.0.0.1:{Port}/live");

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var writeLock = new SemaphoreSlim(1, 1);
        using var playing = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        Task? streaming = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var request = await ReadRequestAsync(stream, _stop.Token);
                if (request is null) break;
                if (_options.Silent) continue;

                var (method, uri, headers) = request.Value;
                var cseq = headers.GetValueOrDefault("CSeq", "0");
                string response;
                switch (method)
                {
                    case "OPTIONS":
                        response = Response(200, "OK", cseq, "Public: OPTIONS, DESCRIBE, SETUP, PLAY, GET_PARAMETER, TEARDOWN\r\n");
                        break;
                    case "DESCRIBE":
                        Interlocked.Increment(ref DescribeCount);
                        LastAuthorization = headers.GetValueOrDefault("Authorization");
                        if (_options.Username is not null && !Authorized(LastAuthorization, method))
                        {
                            response = Response(401, "Unauthorized", cseq, $"WWW-Authenticate: Digest realm=\"{Realm}\", nonce=\"{Nonce}\"\r\n");
                        }
                        else if (_options.DescribeStatus is { } status)
                        {
                            response = Response(status, status == 404 ? "Not Found" : "Error", cseq, "");
                        }
                        else
                        {
                            var sdp = Sdp();
                            response = Response(200, "OK", cseq,
                                $"Content-Base: {uri.TrimEnd('/')}/\r\nContent-Type: application/sdp\r\nContent-Length: {Encoding.UTF8.GetByteCount(sdp)}\r\n", sdp);
                        }
                        break;
                    case "SETUP":
                        var transport = headers.GetValueOrDefault("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1");
                        if (!transport.Contains("TCP", StringComparison.OrdinalIgnoreCase))
                        {
                            response = Response(461, "Unsupported Transport", cseq, "");
                            break;
                        }
                        response = Response(200, "OK", cseq, $"Transport: {transport}\r\nSession: 12345678;timeout=60\r\n");
                        break;
                    case "PLAY":
                        Interlocked.Increment(ref PlayCount);
                        response = Response(200, "OK", cseq, "Session: 12345678\r\nRange: npt=0.000-\r\n");
                        await WriteAsync(stream, writeLock, Encoding.ASCII.GetBytes(response), _stop.Token);
                        if (_accessUnits.Count > 0 && streaming is null)
                            streaming = StreamAsync(stream, writeLock, playing.Token);
                        continue;
                    case "GET_PARAMETER":
                    case "SET_PARAMETER":
                        response = Response(200, "OK", cseq, "Session: 12345678\r\n");
                        break;
                    case "TEARDOWN":
                        response = Response(200, "OK", cseq, "Session: 12345678\r\n");
                        await WriteAsync(stream, writeLock, Encoding.ASCII.GetBytes(response), _stop.Token);
                        return;
                    default:
                        response = Response(501, "Not Implemented", cseq, "");
                        break;
                }
                await WriteAsync(stream, writeLock, Encoding.ASCII.GetBytes(response), _stop.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            await playing.CancelAsync();
            if (streaming is not null) try { await streaming; } catch { /* connection gone */ }
        }
    }

    private static string Response(int status, string reason, string cseq, string headers, string body = "") =>
        $"RTSP/1.0 {status} {reason}\r\nCSeq: {cseq}\r\n{headers}\r\n{body}";

    private string Sdp()
    {
        var fmtp = _sps is not null && _pps is not null
            ? $"a=fmtp:96 packetization-mode=1;profile-level-id={Convert.ToHexString(_sps.AsSpan(1, 3))};sprop-parameter-sets={Convert.ToBase64String(_sps)},{Convert.ToBase64String(_pps)}\r\n"
            : "a=fmtp:96 packetization-mode=1\r\n";
        return "v=0\r\n"
            + "o=- 0 0 IN IP4 127.0.0.1\r\n"
            + "s=LarisVMS test\r\n"
            + "c=IN IP4 0.0.0.0\r\n"
            + "t=0 0\r\n"
            + "a=control:*\r\n"
            + "m=video 0 RTP/AVP 96\r\n"
            + $"a=rtpmap:96 {_options.VideoRtpmap}\r\n"
            + fmtp
            + "a=control:trackID=0\r\n"
            + (_options.ExtraSdp ?? "");
    }

    /// <summary>RFC 2617 Digest without qop, the form this server's challenge asks for.</summary>
    private bool Authorized(string? authorization, string method)
    {
        if (authorization is null || !authorization.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase)) return false;
        var p = authorization[7..].Split(',')
            .Select(part => part.Trim().Split('=', 2))
            .Where(kv => kv.Length == 2)
            .ToDictionary(kv => kv[0].Trim().ToLowerInvariant(), kv => kv[1].Trim().Trim('"'));
        if (p.GetValueOrDefault("username") != _options.Username || p.GetValueOrDefault("nonce") != Nonce) return false;
        var ha1 = Md5($"{_options.Username}:{Realm}:{_options.Password}");
        var ha2 = Md5($"{method}:{p.GetValueOrDefault("uri")}");
        var expected = p.ContainsKey("qop")
            ? Md5($"{ha1}:{Nonce}:{p.GetValueOrDefault("nc")}:{p.GetValueOrDefault("cnonce")}:auth:{ha2}")
            : Md5($"{ha1}:{Nonce}:{ha2}");
        return string.Equals(expected, p.GetValueOrDefault("response"), StringComparison.OrdinalIgnoreCase);
    }

#pragma warning disable CA5351 // RTSP Digest is MD5.
    private static string Md5(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
#pragma warning restore CA5351

    private static async Task WriteAsync(Stream stream, SemaphoreSlim writeLock, byte[] data, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct);
        try { await stream.WriteAsync(data, ct); }
        finally { writeLock.Release(); }
    }

    /// <summary>One request (method, URI, headers), skipping interleaved '$' frames (the client's RTCP).
    /// Null when the client closed the connection.</summary>
    private static async Task<(string Method, string Uri, Dictionary<string, string> Headers)?> ReadRequestAsync(Stream stream, CancellationToken ct)
    {
        var one = new byte[1];
        var text = new List<byte>();
        while (true)
        {
            if (await stream.ReadAsync(one, ct) == 0) return null;
            if (text.Count == 0 && one[0] == (byte)'$')
            {
                var header = new byte[3];
                await stream.ReadExactlyAsync(header, ct);
                var length = (header[1] << 8) | header[2];
                await stream.ReadExactlyAsync(new byte[length], ct);
                continue;
            }
            text.Add(one[0]);
            var n = text.Count;
            if (n >= 4 && text[n - 4] == '\r' && text[n - 3] == '\n' && text[n - 2] == '\r' && text[n - 1] == '\n') break;
        }

        var lines = Encoding.ASCII.GetString(text.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var first = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        if (headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var bodyLength) && bodyLength > 0)
            await stream.ReadExactlyAsync(new byte[bodyLength], ct);
        return (first[0], first.Length > 1 ? first[1] : "", headers);
    }

    private async Task StreamAsync(Stream stream, SemaphoreSlim writeLock, CancellationToken ct)
    {
        ushort sequence = 0;
        uint frame = 0;
        var interval = TimeSpan.FromSeconds(1.0 / _options.Fps);
        var next = DateTime.UtcNow;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                foreach (var au in _accessUnits)
                {
                    var timestamp = (uint)(frame * (90000 / _options.Fps));
                    var nals = SplitNals(au);
                    for (var i = 0; i < nals.Count; i++)
                    {
                        foreach (var packet in Packetize(nals[i], lastNal: i == nals.Count - 1, timestamp, () => sequence++))
                            await WriteAsync(stream, writeLock, packet, ct);
                    }
                    frame++;
                    next += interval;
                    var wait = next - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private const int MaxPayload = 1400;

    /// <summary>RTP packets for one NAL unit, each framed for the RTSP connection ('$', channel 0, length).</summary>
    private static IEnumerable<byte[]> Packetize(byte[] nal, bool lastNal, uint timestamp, Func<ushort> nextSequence)
    {
        if (nal.Length <= MaxPayload)
        {
            yield return Frame(Rtp(nal, marker: lastNal, timestamp, nextSequence()));
            yield break;
        }

        var indicator = (byte)((nal[0] & 0xE0) | 28);
        var type = (byte)(nal[0] & 0x1F);
        var offset = 1;
        while (offset < nal.Length)
        {
            var size = Math.Min(MaxPayload - 2, nal.Length - offset);
            var start = offset == 1;
            var end = offset + size >= nal.Length;
            var payload = new byte[size + 2];
            payload[0] = indicator;
            payload[1] = (byte)(type | (start ? 0x80 : 0) | (end ? 0x40 : 0));
            Buffer.BlockCopy(nal, offset, payload, 2, size);
            yield return Frame(Rtp(payload, marker: lastNal && end, timestamp, nextSequence()));
            offset += size;
        }
    }

    private static byte[] Rtp(byte[] payload, bool marker, uint timestamp, ushort sequence)
    {
        var packet = new byte[12 + payload.Length];
        packet[0] = 0x80;
        packet[1] = (byte)((marker ? 0x80 : 0) | 96);
        packet[2] = (byte)(sequence >> 8);
        packet[3] = (byte)sequence;
        packet[4] = (byte)(timestamp >> 24);
        packet[5] = (byte)(timestamp >> 16);
        packet[6] = (byte)(timestamp >> 8);
        packet[7] = (byte)timestamp;
        packet[8] = 0x12; packet[9] = 0x34; packet[10] = 0x56; packet[11] = 0x78;
        Buffer.BlockCopy(payload, 0, packet, 12, payload.Length);
        return packet;
    }

    private static byte[] Frame(byte[] rtp)
    {
        var framed = new byte[4 + rtp.Length];
        framed[0] = (byte)'$';
        framed[1] = 0;
        framed[2] = (byte)(rtp.Length >> 8);
        framed[3] = (byte)rtp.Length;
        Buffer.BlockCopy(rtp, 0, framed, 4, rtp.Length);
        return framed;
    }

    /// <summary>NAL units of an Annex-B byte stream, without their start codes.</summary>
    internal static List<byte[]> SplitNals(byte[] data)
    {
        var nals = new List<byte[]>();
        var starts = new List<(int Index, int CodeLength)>();
        for (var i = 0; i + 2 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            if (data[i + 2] == 1) { starts.Add((i, 3)); i += 2; }
            else if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1) { starts.Add((i, 4)); i += 3; }
        }
        for (var s = 0; s < starts.Count; s++)
        {
            var begin = starts[s].Index + starts[s].CodeLength;
            var end = s + 1 < starts.Count ? starts[s + 1].Index : data.Length;
            if (end > begin) nals.Add(data[begin..end]);
        }
        return nals;
    }

    /// <summary>Groups the stream into access units (a picture each, with the SPS/PPS/SEI before it),
    /// each kept as Annex-B again, and returns the first SPS and PPS for the SDP.</summary>
    private static (byte[]? Sps, byte[]? Pps) SplitAccessUnits(byte[] h264, List<byte[]> accessUnits)
    {
        byte[]? sps = null, pps = null;
        var current = new MemoryStream();
        foreach (var nal in SplitNals(h264))
        {
            var type = nal[0] & 0x1F;
            if (type == 7) sps ??= nal;
            if (type == 8) pps ??= nal;
            if (type == 9) continue; // access unit delimiter
            current.Write([0, 0, 0, 1]);
            current.Write(nal);
            if (type is 1 or 5)
            {
                accessUnits.Add(current.ToArray());
                current = new MemoryStream();
            }
        }
        return (sps, pps);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try { await _acceptLoop; } catch { /* stopping */ }
        _stop.Dispose();
    }
}
