using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;

namespace StreamRecorder.Engine;

/// <summary>Live check for http/https direct links in Fast mode (spec 5).</summary>
internal sealed class HttpProber(HttpClient client) : IProber
{
    private const int MinBodyBytes = 188;   // one MPEG-TS packet
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(11);   // 5 s connect + answer
    private static readonly TimeSpan FirstBytesTimeout = TimeSpan.FromSeconds(6);

    /// <summary>The one shared client of the app.</summary>
    public static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseCookies = false,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("StreamRecorder", AppVersion));
        return http;
    }

    public static string AppVersion =>
        typeof(HttpProber).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.1.0";

    public async Task<ProbeResult> ProbeAsync(string url, CancellationToken ct)
    {
        bool? atVrcdn = null;
        var result = await CheckAsync(url, final => atVrcdn = VrcdnSlots.IsVrcdnHost(final), ct).ConfigureAwait(false);
        return result with { AtVrcdn = atVrcdn };
    }

    /// <param name="responded">Told the address that answered, after redirects. It is not logged or shown.</param>
    private async Task<ProbeResult> CheckAsync(string url, Action<Uri> responded, CancellationToken ct)
    {
        try
        {
            using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headersCts.CancelAfter(HeadersTimeout);
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            // HttpClient ignores the "user:pw@" of a link. Set on this request only: the client is shared, and a redirect drops the header.
            if (request.RequestUri is { IsAbsoluteUri: true, UserInfo: { Length: > 0 } userInfo })
                request.Headers.Authorization = BasicAuth(userInfo);
            using var response = await client.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, headersCts.Token).ConfigureAwait(false);

            if (response.RequestMessage?.RequestUri is { } final) responded(final);

            var code = (int)response.StatusCode;
            if (code == 401)
                return await ReadUnauthorizedAsync(response, ct).ConfigureAwait(false);
            if (code is < 200 or > 299)
                return new ProbeResult(false, $"HTTP {code}");
            if (response.Content.Headers.ContentType?.MediaType?.Equals("text/html", StringComparison.OrdinalIgnoreCase) == true)
                return new ProbeResult(false, "Web page, not a stream");

            using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bodyCts.CancelAfter(FirstBytesTimeout);
            await using var body = await response.Content.ReadAsStreamAsync(bodyCts.Token).ConfigureAwait(false);
            var playlist = url.Split('?')[0].EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
            var buffer = new byte[MinBodyBytes];
            var have = 0;
            while (have < (playlist ? 7 : MinBodyBytes))
            {
                var n = await body.ReadAsync(buffer.AsMemory(have, buffer.Length - have), bodyCts.Token).ConfigureAwait(false);
                if (n == 0) break;
                have += n;
            }

            if (playlist)
                return StartsWith(buffer, have, "#EXTM3U") ? new ProbeResult(true, "Live") : new ProbeResult(false, "No playlist");
            if (have < MinBodyBytes)
                return new ProbeResult(false, "No data");
            return buffer[0] == (byte)'<' ? new ProbeResult(false, "Web page, not a stream") : new ProbeResult(true, "Live");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProbeResult(false, "Timed out");
        }
        catch (HttpRequestException ex)
        {
            return new ProbeResult(false, Describe(ex));
        }
        catch (IOException)
        {
            return new ProbeResult(false, "Connection lost");
        }
    }

    private static AuthenticationHeaderValue BasicAuth(string userInfo)
    {
        if (!userInfo.Contains(':')) userInfo += ":";   // a user name without a password: Basic always needs the colon
        return new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(userInfo))));
    }

    private static async Task<ProbeResult> ReadUnauthorizedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ProbeText.ErrorBodyTimeout);
            await using var body = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var buffer = new byte[ProbeText.MaxErrorBody];
            var have = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cts.Token).ConfigureAwait(false);
            return ProbeText.Unauthorized(System.Text.Encoding.ASCII.GetString(buffer, 0, have), "HTTP");
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return ProbeText.Unauthorized("", "HTTP");   // the reason is extra: without it the status alone counts
        }
    }

    private static bool StartsWith(byte[] buffer, int length, string text) =>
        length >= text.Length && System.Text.Encoding.ASCII.GetString(buffer, 0, text.Length) == text;

    private static string Describe(HttpRequestException ex) => ex.InnerException switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "Connection refused",
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => "Host not found",
        _ => "Connection failed",
    };
}
