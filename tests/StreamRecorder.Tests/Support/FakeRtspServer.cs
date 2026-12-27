using System.Net;
using System.Net.Sockets;
using System.Text;

namespace StreamRecorder.Tests;

/// <summary>Minimal RTSP responder on 127.0.0.1: answers every DESCRIBE with a fixed status.</summary>
public sealed class FakeRtspServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public FakeRtspServer(int status = 200)
    {
        Status = status;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Loop();
    }

    public int Port { get; }

    /// <summary>The status of the next answers.</summary>
    public volatile int Status;

    /// <summary>Text of the last request received.</summary>
    public volatile string LastRequest = "";

    public string Url(string path = "/live/test") => $"rtsp://127.0.0.1:{Port}{path}";

    private async Task Loop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => Serve(client));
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
                var request = new StringBuilder();
                var one = new byte[1];
                while (!request.ToString().EndsWith("\r\n\r\n") && await stream.ReadAsync(one, _cts.Token) == 1)
                    request.Append((char)one[0]);
                LastRequest = request.ToString();

                var status = Status;
                var reason = status == 200 ? "OK" : "Not Found";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"RTSP/1.0 {status} {reason}\r\nCSeq: 1\r\n\r\n"), _cts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        await _loop;
        _cts.Dispose();
    }
}
