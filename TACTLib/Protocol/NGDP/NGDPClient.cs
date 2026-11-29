namespace TACTLib.Protocol.NGDP;

public class NGDPClient : NGDPClientBase
{
    private readonly HttpClient m_httpClient;
    private readonly string m_host;

    public NGDPClient(string host, HttpClient? httpClient = null)
    {
        m_httpClient = httpClient ?? new HttpClient();
        m_host = host;
    }

    public override string Get(string query)
    {
        Logger.Info(nameof(NGDPClient), $"Fetching NGDP {query}");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{m_host}/{query}");
        using var response = m_httpClient.Send(request);
        response.EnsureSuccessStatusCode();

        // read synchronously, without blocking on a task
        using var reader = new StreamReader(response.Content.ReadAsStream());
        return reader.ReadToEnd();
    }

    public override async Task<string> GetAsync(string query, CancellationToken cancellationToken = default)
    {
        Logger.Info(nameof(NGDPClient), $"Fetching NGDP {query}");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{m_host}/{query}");
        using var response = await m_httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public override string GetSummaryQuery() => throw new NotSupportedException("Legacy patch endpoint does have a summary");
    public override string GetVersionsQuery(string product) => $"{product}/versions";
    public override string GetCDNsQuery(string product) => $"{product}/cdns";
    public override string GetBGDLsQuery(string product) => $"{product}/bgdl";
}
