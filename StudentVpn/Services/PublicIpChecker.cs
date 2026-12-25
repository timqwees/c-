namespace StudentVpn.Services;

public static class PublicIpChecker
{
    static readonly string[] Endpoints =
    [
        "https://api.ipify.org",
        "https://ifconfig.me/ip",
        "https://icanhazip.com"
    ];

    public static async Task<string?> GetAsync(CancellationToken cancellationToken = default)
    {
        using var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("QTV/1.0");

        foreach (var endpoint in Endpoints)
        {
            try
            {
                var response = await client.GetAsync(endpoint, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    continue;

                var value = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
                if (System.Net.IPAddress.TryParse(value, out _))
                    return value;
            }
            catch
            {
                // Try the next independent public-IP service.
            }
        }

        return null;
    }
}
