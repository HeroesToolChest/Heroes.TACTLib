using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using TACTLib.Client;

namespace TACTLib.Protocol;

public class HttpCDNClient : ICDNClient
{
    /// <summary>
    /// The default <see cref="BodyReadIdleTimeout"/>, 30 seconds.
    /// </summary>
    public static readonly TimeSpan DefaultBodyReadIdleTimeout = TimeSpan.FromSeconds(30);

    private const int UnknownLengthBufferSize = 81920;

    private static readonly HttpClientHandler s_httpClientHandler = new HttpClientHandler
    {
        // unlikely to be supported by cdn but...
        AutomaticDecompression = DecompressionMethods.All
    };

    private readonly HttpClient m_httpClient;
    private string[] m_cdnHosts = [];
    private string m_cdnPath = "";
    private TimeSpan m_bodyReadIdleTimeout = DefaultBodyReadIdleTimeout;

    private bool m_log = true;

    public HttpCDNClient(HttpClient? httpClient)
    {
        m_httpClient = httpClient ?? new HttpClient(s_httpClientHandler);
    }

    /// <summary>
    /// Gets or sets how long the body of a response can go without receiving any data before the download is abandoned and the next CDN host is tried.
    /// The requests return as soon as the headers are read, so <see cref="HttpClient.Timeout"/> only covers waiting for the headers, and without this a connection
    /// that stalls while sending the body would wait forever. It restarts each time data arrives, so a slow download that keeps receiving data is not abandoned.
    /// The default is 30 seconds. <see cref="Timeout.InfiniteTimeSpan"/> turns it off.
    /// <para>
    /// For <see cref="Fetch"/>, a stalled read is stopped by disposing the response stream, and with <see cref="SocketsHttpHandler"/> the connection is only closed
    /// after its <see cref="SocketsHttpHandler.ResponseDrainTimeout"/> (2 seconds by default), so the download is abandoned that much later.
    /// <see cref="FetchAsync"/> abandons it right away.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and is not <see cref="Timeout.InfiniteTimeSpan"/>, or it is more than <see cref="int.MaxValue"/> milliseconds.</exception>
    public TimeSpan BodyReadIdleTimeout
    {
        get => m_bodyReadIdleTimeout;
        set
        {
            if (value != Timeout.InfiniteTimeSpan && (value <= TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"The value must be positive and at most {int.MaxValue} milliseconds, or {nameof(Timeout)}.{nameof(Timeout.InfiniteTimeSpan)}.");
            }

            m_bodyReadIdleTimeout = value;
        }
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

                using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return await ReadAllAsync(contentStream, response.Content.Headers.ContentLength, cancellationToken).ConfigureAwait(false);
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

    private byte[] ReadAll(Stream stream, long? contentLength)
    {
        TimeSpan idleTimeout = m_bodyReadIdleTimeout;
        using CancellationTokenSource idleTimeoutSource = new();

        // a synchronous read can't take a token, so the stream is disposed to make a stalled read throw
        // (SocketsHttpHandler first tries to drain it for its ResponseDrainTimeout, so the read throws that much later)
        using CancellationTokenRegistration registration = idleTimeoutSource.Token.Register(stream.Dispose);

        try
        {
            if (contentLength is { } length and <= int.MaxValue)
            {
                byte[] data = GC.AllocateUninitializedArray<byte>((int)length);
                int totalRead = 0;

                while (totalRead < data.Length)
                {
                    idleTimeoutSource.CancelAfter(idleTimeout);

                    int read = stream.Read(data, totalRead, data.Length - totalRead);

                    if (read == 0)
                        throw new EndOfStreamException($"The response ended after {totalRead} of {data.Length} bytes.");

                    totalRead += read;
                }

                return data;
            }

            using MemoryStream memoryStream = new();
            byte[] buffer = ArrayPool<byte>.Shared.Rent(UnknownLengthBufferSize);

            try
            {
                while (true)
                {
                    idleTimeoutSource.CancelAfter(idleTimeout);
                    int read = stream.Read(buffer, 0, buffer.Length);

                    if (read == 0) 
                        break;

                    memoryStream.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return memoryStream.ToArray();
        }
        catch (Exception e) when (idleTimeoutSource.IsCancellationRequested)
        {
            throw CreateIdleTimeoutException(idleTimeout, e);
        }
    }

    private async Task<byte[]> ReadAllAsync(Stream stream, long? contentLength, CancellationToken cancellationToken)
    {
        TimeSpan idleTimeout = m_bodyReadIdleTimeout;
        using CancellationTokenSource idleTimeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken idleTimeoutToken = idleTimeoutSource.Token;

        try
        {
            if (contentLength is { } length and <= int.MaxValue)
            {
                byte[] data = GC.AllocateUninitializedArray<byte>((int)length);
                int totalRead = 0;

                while (totalRead < data.Length)
                {
                    idleTimeoutSource.CancelAfter(idleTimeout);

                    int read = await stream.ReadAsync(data.AsMemory(totalRead), idleTimeoutToken).ConfigureAwait(false);

                    if (read == 0) 
                        throw new EndOfStreamException($"The response ended after {totalRead} of {data.Length} bytes.");

                    totalRead += read;
                }

                return data;
            }

            using MemoryStream memoryStream = new();

            byte[] buffer = ArrayPool<byte>.Shared.Rent(UnknownLengthBufferSize);

            try
            {
                while (true)
                {
                    idleTimeoutSource.CancelAfter(idleTimeout);

                    int read = await stream.ReadAsync(buffer.AsMemory(), idleTimeoutToken).ConfigureAwait(false);

                    if (read == 0) 
                        break;

                    memoryStream.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return memoryStream.ToArray();
        }
        catch (Exception e) when (idleTimeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw CreateIdleTimeoutException(idleTimeout, e);
        }
    }

    private static TimeoutException CreateIdleTimeoutException(TimeSpan idleTimeout, Exception innerException) =>
        new($"No data was received for {idleTimeout.TotalSeconds} seconds while reading the response body.", innerException);
}
