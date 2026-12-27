using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace StreamRecorder.Tests;

/// <summary>
/// Local HTTP server on 127.0.0.1 (free port) for tests. Per path it is one of:
/// Offline (401 with a short text, like VRCDN), Live (an endless MPEG-TS made by one ffmpeg process,
/// many clients at once) or a fixed answer. <see cref="EndStream"/> closes every client of a path.
/// Needs tools\ffmpeg\ffmpeg.exe for Live. Dispose kills every ffmpeg it started.
/// </summary>
public sealed class TestStreamServer : IAsyncDisposable
{
    // -re on both inputs, otherwise the sine would run far ahead of the video
    private static readonly string[] LiveArgs =
    [
        "-hide_banner", "-loglevel", "error",
        "-re", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30",
        "-re", "-f", "lavfi", "-i", "sine=frequency=440",
        "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-g", "30",
        "-c:a", "aac", "-f", "mpegts", "pipe:1",
    ];

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Answer> _paths = new();
    private readonly Dictionary<string, int> _requests = new();
    private readonly HashSet<string> _away = [];
    private readonly Task _acceptLoop;

    public TestStreamServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoop();
    }

    public int Port { get; }

    public string Url(string path, string scheme = "http") => $"{scheme}://127.0.0.1:{Port}{path}";

    /// <summary>Answers 401 with a short text body.</summary>
    public void SetOffline(string path) =>
        SetFixed(path, 401, "text/plain", "Unauthorized: this stream is offline.");

    public void SetFixed(string path, int status, string contentType, string body)
    {
        Stop(path);
        lock (_gate) _paths[path] = new FixedAnswer(status, contentType, Encoding.UTF8.GetBytes(body));
    }

    /// <summary>Answers 200 with a fixed body (a short MPEG-TS, say) and closes.</summary>
    public void SetFixedBytes(string path, byte[] body)
    {
        Stop(path);
        lock (_gate) _paths[path] = new FixedAnswer(200, "video/mp2t", body);
    }

    /// <summary>Serves an endless MPEG-TS from its own ffmpeg process. Does nothing if the path is already live.</summary>
    public void SetLive(string path)
    {
        lock (_gate)
        {
            if (_paths.TryGetValue(path, out var current) && current is LiveFeed) return;
            _paths[path] = new LiveFeed(TestTools.Ffmpeg ?? throw new InvalidOperationException("ffmpeg.exe not found"), LiveArgs);
        }
    }

    /// <summary>The stream ends: ffmpeg stops, all client connections are closed, the path answers 401 again.</summary>
    public void EndStream(string path)
    {
        Stop(path);
        SetOffline(path);
    }

    /// <summary>
    /// A network cut: every client of the live path is reset (RST), and while <paramref name="away"/> is on, new requests
    /// get 401 like VRCDN does for a stream that is over. The feed itself goes on, so its timestamps keep running.
    /// </summary>
    public void Cut(string path, bool away = false)
    {
        LiveFeed? feed;
        lock (_gate)
        {
            if (away) _away.Add(path);
            feed = _paths.GetValueOrDefault(path) as LiveFeed;
        }
        feed?.ResetClients();
    }

    /// <summary>The network is back: new requests get the live stream again.</summary>
    public void Restore(string path)
    {
        lock (_gate) _away.Remove(path);
    }

    /// <summary>How many requests the path has had so far.</summary>
    public int RequestCount(string path)
    {
        lock (_gate) return _requests.GetValueOrDefault(path);
    }

    /// <summary>How many clients are connected to a live path right now.</summary>
    public int ClientCount(string path)
    {
        lock (_gate) return _paths.GetValueOrDefault(path) is LiveFeed feed ? feed.ClientCount : 0;
    }

    private void Stop(string path)
    {
        LiveFeed? feed;
        lock (_gate)
        {
            feed = _paths.GetValueOrDefault(path) as LiveFeed;
            _paths.Remove(path);
        }
        feed?.Dispose();
    }

    private async Task AcceptLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => Handle(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task Handle(TcpClient client)
    {
        var keep = false;
        try
        {
            var stream = client.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var path = await ReadPath(stream, timeout.Token).ConfigureAwait(false);
            if (path == null) return;

            Answer? answer;
            bool away;
            lock (_gate)
            {
                _requests[path] = _requests.GetValueOrDefault(path) + 1;
                answer = _paths.GetValueOrDefault(path);
                away = _away.Contains(path);
            }

            switch (answer)
            {
                case LiveFeed when away:
                    await Send(stream, 401, "text/plain", Encoding.UTF8.GetBytes("Unauthorized: this stream is offline.")).ConfigureAwait(false);
                    break;
                case LiveFeed feed:
                    await Send(stream, 200, "video/mp2t", null).ConfigureAwait(false);
                    keep = feed.Add(client);
                    break;
                case FixedAnswer fixedAnswer:
                    await Send(stream, fixedAnswer.Status, fixedAnswer.ContentType, fixedAnswer.Body).ConfigureAwait(false);
                    break;
                default:
                    await Send(stream, 404, "text/plain", Encoding.UTF8.GetBytes("Not found")).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            if (!keep) client.Dispose();
        }
    }

    private static async Task<string?> ReadPath(NetworkStream stream, CancellationToken ct)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (head.Length < 8192 && await stream.ReadAsync(one, ct).ConfigureAwait(false) == 1)
        {
            head.Append((char)one[0]);
            if (head.Length >= 4 && head.ToString(head.Length - 4, 4) == "\r\n\r\n")
            {
                var parts = head.ToString().Split(' ');
                return parts.Length > 1 ? parts[1].Split('?')[0] : null;
            }
        }
        return null;
    }

    private static async Task Send(NetworkStream stream, int status, string contentType, byte[]? body)
    {
        var reason = status switch { 200 => "OK", 401 => "Unauthorized", 404 => "Not Found", _ => "Status" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nConnection: close\r\n" +
                   (body != null ? $"Content-Length: {body.Length}\r\n" : "") + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
        if (body != null) await stream.WriteAsync(body).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        List<LiveFeed> feeds;
        lock (_gate)
        {
            feeds = _paths.Values.OfType<LiveFeed>().ToList();
            _paths.Clear();
        }
        foreach (var feed in feeds) feed.Dispose();
        await _acceptLoop.ConfigureAwait(false);
        _cts.Dispose();
    }

    private abstract class Answer;

    private sealed class FixedAnswer(int status, string contentType, byte[] body) : Answer
    {
        public int Status { get; } = status;
        public string ContentType { get; } = contentType;
        public byte[] Body { get; } = body;
    }

    /// <summary>One ffmpeg process whose output goes to every connected client.</summary>
    private sealed class LiveFeed : Answer, IDisposable
    {
        private readonly Process _ffmpeg;
        private readonly CancellationTokenSource _cts = new();
        private readonly List<TcpClient> _clients = [];
        private readonly Task _pump;

        public LiveFeed(string ffmpegPath, string[] args)
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            _ffmpeg = new Process { StartInfo = psi };
            _ffmpeg.ErrorDataReceived += (_, _) => { };   // the pipe must be read, the text is not needed
            _ffmpeg.Start();
            _ffmpeg.BeginErrorReadLine();
            _pump = Task.Run(Pump);
        }

        public int ClientCount
        {
            get { lock (_clients) return _clients.Count; }
        }

        /// <summary>Takes over the connection. False when the feed already ended (the caller closes it).</summary>
        public bool Add(TcpClient client)
        {
            if (_cts.IsCancellationRequested) return false;
            lock (_clients) _clients.Add(client);
            return true;
        }

        private async Task Pump()
        {
            var buffer = new byte[16 * 1024];
            try
            {
                var output = _ffmpeg.StandardOutput.BaseStream;
                while (!_cts.IsCancellationRequested)
                {
                    var n = await output.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    TcpClient[] snapshot;
                    lock (_clients) snapshot = [.. _clients];
                    foreach (var client in snapshot)
                        await WriteTo(client, buffer.AsMemory(0, n)).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
            finally
            {
                CloseClients();
            }
        }

        private async Task WriteTo(TcpClient client, ReadOnlyMemory<byte> data)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await client.GetStream().WriteAsync(data, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                lock (_clients) _clients.Remove(client);
                client.Dispose();
            }
        }

        /// <summary>Closes every client with a reset, not a clean end.</summary>
        public void ResetClients()
        {
            lock (_clients)
            {
                foreach (var client in _clients)
                {
                    client.LingerState = new LingerOption(true, 0);
                    client.Dispose();
                }
                _clients.Clear();
            }
        }

        private void CloseClients()
        {
            lock (_clients)
            {
                foreach (var client in _clients) client.Dispose();
                _clients.Clear();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _ffmpeg.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            _ffmpeg.WaitForExit(5000);
            _pump.Wait(TimeSpan.FromSeconds(5));
            CloseClients();
            _ffmpeg.Dispose();
            _cts.Dispose();
        }
    }
}
