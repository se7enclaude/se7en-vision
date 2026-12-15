using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace PhoneRemote.Tunnel;

/// <summary>
/// Checks from the outside that a trycloudflare.com address really reaches this PC.
/// Cloudflare hands out the address before its DNS record exists (it can take several minutes), so a
/// link shown too early leads to "server not found". The probe asks public DNS-over-HTTPS resolvers
/// (never the box's resolver, which would remember the "not found" answer), then opens the address on
/// the IP it got and expects this server's own ping answer.
/// </summary>
public static class TunnelProbe
{
    public const string PingPath = "/vision-ping";

    /// <summary>Random per run: the answer proves the address reaches this very instance.</summary>
    public static string Secret { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static readonly string[] Resolvers =
    [
        "https://1.1.1.1/dns-query?name={0}&type=A",
        "https://8.8.8.8/resolve?name={0}&type=A",
    ];

    private static readonly HttpClient Doh = new() { Timeout = TimeSpan.FromSeconds(6) };

    public enum Result { Reachable, NoDns, NotReachable }

    public static async Task<Result> CheckAsync(string host, CancellationToken ct)
    {
        var ip = await ResolveAsync(host, ct);
        if (ip == null) return Result.NoDns;
        return await PingAsync(host, ip, ct) ? Result.Reachable : Result.NotReachable;
    }

    public static async Task<IPAddress?> ResolveAsync(string host, CancellationToken ct)
    {
        bool anyAnswered = false;
        foreach (var r in Resolvers)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, string.Format(r, Uri.EscapeDataString(host)));
                req.Headers.Accept.ParseAdd("application/dns-json");
                using var resp = await Doh.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) continue;
                anyAnswered = true;
                var ip = ParseDnsJson(await resp.Content.ReadAsStringAsync(ct));
                if (ip != null) return ip;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { } // next resolver
        }
        if (anyAnswered) return null; // the public resolvers say: not published yet
        // Public resolvers unreachable (filtered network): fall back to the system's resolver.
        try
        {
            var all = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);
            return all.FirstOrDefault();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    /// <summary>First A record of a DNS-over-HTTPS JSON answer (Status 0), else null.</summary>
    public static IPAddress? ParseDnsJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("Status", out var st) || st.GetInt32() != 0) return null;
            if (!root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array) return null;
            foreach (var a in answers.EnumerateArray())
            {
                if (a.TryGetProperty("type", out var t) && t.GetInt32() == 1 &&
                    a.TryGetProperty("data", out var d) && IPAddress.TryParse(d.GetString(), out var ip))
                    return ip;
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static async Task<bool> PingAsync(string host, IPAddress ip, CancellationToken ct)
    {
        var handler = new SocketsHttpHandler
        {
            // TLS and the Host header still use the name; only the TCP connection goes to the IP found above.
            ConnectCallback = async (ctx, token) =>
            {
                var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await s.ConnectAsync(new IPEndPoint(ip, ctx.DnsEndPoint.Port), token); return new NetworkStream(s, ownsSocket: true); }
                catch { s.Dispose(); throw; }
            },
            PooledConnectionLifetime = TimeSpan.Zero,
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            using var resp = await http.GetAsync($"https://{host}{PingPath}", ct);
            if (!resp.IsSuccessStatusCode) return false;
            return (await resp.Content.ReadAsStringAsync(ct)).Trim() == Secret;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }
}
