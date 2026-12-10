using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AetherMarket;

/// <summary>
/// The one place that talks to Universalis (universalis.app): the undercut watcher, the GC seals page and Make gil
/// all go through here, so they share a connection, a name and the same patience.
/// Requests carry a world, data center or region name and item IDs. Nothing about you.
/// </summary>
public static class UniversalisApi
{
    public const string Base = "https://universalis.app/api/v2/";

    private static readonly HttpClient Http = Create();

    private static HttpClient Create()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("AetherMarket/0.2");
        return c;
    }

    /// <summary>One ID on its own gets a differently shaped reply, so it's sent with a second (harmless) one.</summary>
    public static string Ids(uint[] ids) => ids.Length > 1 ? string.Join(",", ids) : $"{ids[0]},{(ids[0] == 2 ? 3 : 2)}";

    /// <summary>
    /// GET, trying again when Universalis is busy or times out (it often is for a moment). "{}" when it says none of
    /// it exists (404); null when it kept failing.
    /// </summary>
    public static async Task<string?> Text(string url, CancellationToken ct, int attempts = 3)
    {
        for (int attempt = 0, wait = 1500; attempt < attempts; attempt++, wait *= 2)
        {
            if (attempt > 0) await Task.Delay(wait, ct);
            try
            {
                using var r = await Http.GetAsync(url, ct);
                if (r.IsSuccessStatusCode) return await r.Content.ReadAsStringAsync(ct);
                if ((int)r.StatusCode == 404) return "{}";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* timed out */ }
            catch (HttpRequestException) { /* try again */ }
            catch (System.IO.IOException) { /* the connection dropped mid-reply */ }
        }
        return null;
    }
}
