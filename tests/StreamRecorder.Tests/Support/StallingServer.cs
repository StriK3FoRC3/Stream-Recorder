using System.Net;
using System.Net.Sockets;
using System.Text;

namespace StreamRecorder.Tests;

/// <summary>
/// Local HTTP server on 127.0.0.1 for stall tests. It answers 200, passes on a live stream for a while
/// (or nothing at all), then goes silent but keeps the connection open, like a stream that froze.
/// </summary>
public sealed class StallingServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly string? _sourceUrl;
    private readonly TimeSpan _forwardFor;
    private readonly List<Task> _clients = [];
    private readonly Task _acceptLoop;

    /// <param name="sourceUrl">A live stream to copy from, or null to send nothing.</param>
    /// <param name="forwardFor">How long to pass the stream on before going silent.</param>
    public StallingServer(string? sourceUrl, TimeSpan forwardFor)
    {
        _sourceUrl = sourceUrl;
        _forwardFor = forwardFor;
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/stall.ts";
        _acceptLoop = AcceptLoop();
    }

    public string Url { get; }

    private async Task AcceptLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                lock (_clients) _clients.Add(Task.Run(() => Serve(client)));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n") && await stream.ReadAsync(one, _cts.Token).ConfigureAwait(false) == 1)
                    head.Append((char)one[0]);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nConnection: close\r\n\r\n"), _cts.Token).ConfigureAwait(false);

                if (_sourceUrl != null) await Forward(stream).ConfigureAwait(false);
                await Task.Delay(Timeout.Infinite, _cts.Token).ConfigureAwait(false);   // silent, but still connected
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        }
    }

    private async Task Forward(NetworkStream to)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        window.CancelAfter(_forwardFor);
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await http.GetAsync(_sourceUrl, HttpCompletionOption.ResponseHeadersRead, window.Token).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(window.Token).ConfigureAwait(false);
            await body.CopyToAsync(to, window.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested) { }   // the window is over
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        await _acceptLoop.ConfigureAwait(false);
        Task[] clients;
        lock (_clients) clients = [.. _clients];
        await Task.WhenAll(clients).ConfigureAwait(false);
        _cts.Dispose();
    }
}
