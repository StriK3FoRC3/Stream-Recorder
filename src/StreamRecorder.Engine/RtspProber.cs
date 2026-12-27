using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace StreamRecorder.Engine;

/// <summary>Live check for rtsp/rtsps links: an RTSP DESCRIBE must answer 200 (spec 5).</summary>
internal sealed partial class RtspProber : IProber
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    [GeneratedRegex(@"^RTSP/1\.\d\s+(\d{3})")]
    private static partial Regex StatusLine();

    public async Task<ProbeResult> ProbeAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        try
        {
            var uri = StreamUrl.Validate(url);
            var secure = uri.Scheme == "rtsps";
            var port = uri.Port > 0 ? uri.Port : secure ? 322 : 554;

            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(uri.Host, port, cts.Token).ConfigureAwait(false);
            Stream stream = tcp.GetStream();
            if (secure)
            {
                var tls = new SslStream(stream);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.Host }, cts.Token).ConfigureAwait(false);
                stream = tls;
            }

            // credentials travel in the Authorization header, not in the request line
            var target = $"{uri.Scheme}://{uri.Host}{(uri.Port > 0 ? ":" + uri.Port : "")}{uri.PathAndQuery}";
            var auth = uri.UserInfo.Length > 0
                ? $"Authorization: Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(uri.UserInfo)))}\r\n"
                : "";
            var request = $"DESCRIBE {target} RTSP/1.0\r\nCSeq: 1\r\nUser-Agent: StreamRecorder/{HttpProber.AppVersion}\r\n{auth}Accept: application/sdp\r\n\r\n";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(request), cts.Token).ConfigureAwait(false);

            var status = await ReadLineAsync(stream, cts.Token).ConfigureAwait(false);
            var match = StatusLine().Match(status);
            if (!match.Success)
                return new ProbeResult(false, "No RTSP answer");
            var code = match.Groups[1].Value;
            return code == "200" ? new ProbeResult(true, "Live") : new ProbeResult(false, $"RTSP {code}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProbeResult(false, "Timed out");
        }
        catch (SocketException ex)
        {
            return new ProbeResult(false, ex.SocketErrorCode == SocketError.ConnectionRefused ? "Connection refused" : "Connection failed");
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or Core.UserInputException)
        {
            return new ProbeResult(false, "Connection failed");
        }
    }

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < 512 && await stream.ReadAsync(one, ct).ConfigureAwait(false) == 1)
        {
            if (one[0] == '\n') break;
            bytes.Add(one[0]);
        }
        return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
    }
}
