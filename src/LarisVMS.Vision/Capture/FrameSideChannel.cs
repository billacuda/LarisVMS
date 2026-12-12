using System.IO.Pipes;
using System.Net.Sockets;

namespace LarisVMS.Vision.Capture;

/// <summary>
/// Where a VisionSession's second ffmpeg output (full-resolution face frames) is written: stdout
/// already carries the detection frames and stderr the showinfo stamps, and .NET's Process can't
/// hand ffmpeg a third pipe. So this process listens first and ffmpeg connects to it as an output
/// URL:
/// <list type="bullet">
///   <item>Windows: a named pipe. ffmpeg's file protocol writes to <c>\\.\pipe\name</c>.</item>
///   <item>Linux (and Docker): a Unix domain socket in the temp folder, written to with ffmpeg's
///     <c>unix:</c> protocol, and deleted when this is disposed.</item>
/// </list>
/// One per ffmpeg attempt: create it, start ffmpeg with <see cref="Url"/>, then
/// <see cref="AcceptAsync"/>.
/// </summary>
internal sealed class FrameSideChannel : IAsyncDisposable
{
    private readonly NamedPipeServerStream? _pipe;
    private readonly Socket? _listener;
    private readonly string? _socketPath;
    private Stream? _accepted;

    public string Url { get; }

    private FrameSideChannel(NamedPipeServerStream pipe, string url)
    {
        _pipe = pipe;
        Url = url;
    }

    private FrameSideChannel(Socket listener, string socketPath)
    {
        _listener = listener;
        _socketPath = socketPath;
        Url = "unix:" + socketPath;
    }

    /// <summary>A new channel, already listening. <paramref name="bufferBytes"/> sizes the pipe's
    /// buffer (about one frame), so ffmpeg can write a frame without waiting on the reader.</summary>
    public static FrameSideChannel Create(int bufferBytes)
    {
        var id = Guid.NewGuid().ToString("N")[..16];
        if (OperatingSystem.IsWindows())
        {
            var name = "larisvms-faces-" + id;
            var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, inBufferSize: bufferBytes, outBufferSize: 0);
            return new FrameSideChannel(pipe, @"\\.\pipe\" + name);
        }

        // Short on purpose: a Unix socket path is limited to about 100 bytes.
        var path = Path.Combine(Path.GetTempPath(), "lvms-faces-" + id + ".sock");
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            listener.ReceiveBufferSize = Math.Max(listener.ReceiveBufferSize, bufferBytes);
        }
        catch
        {
            listener.Dispose();
            TryDelete(path);
            throw;
        }
        return new FrameSideChannel(listener, path);
    }

    /// <summary>The stream ffmpeg writes to, once it has connected; a <see cref="TimeoutException"/>
    /// if it doesn't within <paramref name="timeout"/>.</summary>
    public async Task<Stream> AcceptAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            if (_pipe is not null)
            {
                await _pipe.WaitForConnectionAsync(linked.Token).ConfigureAwait(false);
                return _accepted = _pipe;
            }
            var socket = await _listener!.AcceptAsync(linked.Token).ConfigureAwait(false);
            return _accepted = new NetworkStream(socket, ownsSocket: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"ffmpeg didn't connect to the face frame output within {timeout.TotalSeconds:0} s.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_accepted is not null && !ReferenceEquals(_accepted, _pipe))
            await _accepted.DisposeAsync().ConfigureAwait(false);
        if (_pipe is not null) await _pipe.DisposeAsync().ConfigureAwait(false);
        _listener?.Dispose();
        if (_socketPath is not null) TryDelete(_socketPath);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
