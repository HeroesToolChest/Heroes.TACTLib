using System.Net;
using System.Net.Http.Headers;
using TACTLib.Client;

namespace TACTLib.Protocol;

public class HttpCDNClient : ICDNClient
{
    private static readonly HttpClientHandler s_httpClientHandler = new HttpClientHandler
    {
        // unlikely to be supported by cdn but...
        AutomaticDecompression = DecompressionMethods.All
    };

    private readonly HttpClient m_httpClient;
    private string[] m_cdnHosts = [];
    private string m_cdnPath = "";

    private bool m_log = true;

    public HttpCDNClient(HttpClient? httpClient)
    {
        m_httpClient = httpClient ?? new HttpClient(s_httpClientHandler);
    }

    public virtual void SetClientHandler(ClientHandler handler)
    {
        var hosts = handler.InstallationInfo.Values["CDNHosts"].Split(' ');
        var path = handler.InstallationInfo.Values["CDNPath"];

        Configure(hosts, path);
    }

    public void Configure(IEnumerable<string> cdnHosts, string cdnPath)
    {
        m_cdnHosts = cdnHosts.Select(host =>
        {
            if (host.StartsWith("http", StringComparison.InvariantCultureIgnoreCase)) return host;
            return $"http://{host}";
        }).ToArray();

        m_cdnPath = cdnPath;
    }

    public void ConfigureLogging(bool log)
    {
        m_log = log;
    }

    public virtual byte[]? Fetch(string type, string key, Range? range = null, string? suffix = null)
    {
        key = key.ToLowerInvariant();

        foreach (var host in m_cdnHosts)
        {
            var url = GetUrl(host, type, key, suffix);
            if (m_log) Logger.Info("CDN", $"Fetching file {url}");

            using var requestMessage = CreateRequest(url, range);

            try
            {
                using var response = m_httpClient.Send(requestMessage, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                // read synchronously, without blocking on a task
                using var contentStream = response.Content.ReadAsStream();
                return ReadAll(contentStream, response.Content.Headers.ContentLength);
            }
            catch (Exception e)
            {
                // ignored, the next host is tried
                Logger.Debug("CDN", $"Error fetching {url}: {e}");
            }
        }

        return null;
    }

    public virtual async Task<byte[]?> FetchAsync(string type, string key, Range? range = null, string? suffix = null, CancellationToken cancellationToken = default)
    {
        key = key.ToLowerInvariant();

        foreach (var host in m_cdnHosts)
        {
            var url = GetUrl(host, type, key, suffix);
            if (m_log) Logger.Info("CDN", $"Fetching file {url}");

            using var requestMessage = CreateRequest(url, range);

            try
            {
                using var response = await m_httpClient.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                // ignored, the next host is tried (a timeout is also a TaskCanceledException, but not from cancellationToken)
                Logger.Debug("CDN", $"Error fetching {url}: {e}");
            }
        }

        return null;
    }

    private string GetUrl(string host, string type, string key, string? suffix) => $"{host}/{m_cdnPath}/{type}/{key.AsSpan(0, 2)}/{key.AsSpan(2, 2)}/{key}{suffix}";

    private static HttpRequestMessage CreateRequest(string url, Range? range)
    {
        var requestMessage = new HttpRequestMessage(HttpMethod.Get, url);
        if (range != null)
        {
            requestMessage.Headers.Range = new RangeHeaderValue(range.Value.Start.Value, range.Value.End.Value);
        }
        return requestMessage;
    }

    private static byte[] ReadAll(Stream stream, long? contentLength)
    {
        if (contentLength is { } length and <= int.MaxValue)
        {
            var data = GC.AllocateUninitializedArray<byte>((int)length);
            stream.ReadExactly(data);
            return data;
        }

        using var memoryStream = new MemoryStream();
        stream.CopyTo(memoryStream);
        return memoryStream.ToArray();
    }
}
