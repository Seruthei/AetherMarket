using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace AetherMarket;

/// <summary>Posts to a Discord webhook of your own when something sold or needs you, for when you're not looking at the game.</summary>
internal static partial class Notify
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly List<string> waiting = new();
    private static DateTime firstWaiting;

    [GeneratedRegex(@"^https://([a-z]+\.)?discord(app)?\.com/api/webhooks/\d+/[\w-]+$")] private static partial Regex Hook();
    [GeneratedRegex(@"^\d{15,22}$")] private static partial Regex UserId();

    public static bool Valid(string url) => Hook().IsMatch(url.Trim());
    public static bool ValidUser(string id) => UserId().IsMatch(id.Trim());

    /// <summary>
    /// Queues a line. Lines from the same few seconds go out as one post (several sales often arrive together, and
    /// Discord only takes a few posts at a time). Framework thread.
    /// </summary>
    public static void Send(Configuration cfg, string text)
    {
        if (!Valid(cfg.NotifyWebhook) || string.IsNullOrWhiteSpace(text)) return;
        if (waiting.Count == 0) firstWaiting = DateTime.Now;
        if (waiting.Count < 40) waiting.Add(text);
    }

    /// <summary>Framework thread, once a second: sends what's been waiting for a few seconds.</summary>
    public static void Tick(Configuration cfg, bool now = false)
    {
        if (waiting.Count == 0 || (!now && (DateTime.Now - firstWaiting).TotalSeconds < 5)) return;
        var text = string.Join("\n", waiting);
        waiting.Clear();
        _ = Post(cfg, text, ping: false);
    }

    /// <summary>Right away, with a ping if you set one up: for what can't wait (a Game Master, a run that broke).</summary>
    public static void Urgent(Configuration cfg, string text)
    {
        if (Valid(cfg.NotifyWebhook)) _ = Post(cfg, text, ping: true);
    }

    /// <summary>Null when Discord took it, otherwise why not.</summary>
    public static async Task<string?> Post(Configuration cfg, string text, bool ping)
    {
        try
        {
            if (!Valid(cfg.NotifyWebhook)) return "That isn't a Discord webhook link";
            if (text.Length > 1800) text = text[..1800] + "...";
            ping &= ValidUser(cfg.NotifyUser);
            var body = JsonSerializer.Serialize(new
            {
                content = (ping ? $"<@{cfg.NotifyUser.Trim()}> " : "") + text,
                username = "AetherMarket",
                // Only you can be pinged, whatever the text says.
                allowed_mentions = new { parse = Array.Empty<string>(), users = ping ? new[] { cfg.NotifyUser.Trim() } : Array.Empty<string>() },
            });
            using var reply = await Http.PostAsync(cfg.NotifyWebhook.Trim(), new StringContent(body, Encoding.UTF8, "application/json")).ConfigureAwait(false);
            if (reply.IsSuccessStatusCode) return null;
            // Only the number: the full answer could repeat the link, which is a secret.
            return (int)reply.StatusCode switch
            {
                401 or 403 or 404 => "Discord doesn't know that webhook any more. Make a new one",
                429 => "Discord says to slow down",
                var code => $"Discord answered with error {code}",
            };
        }
        catch (Exception ex)
        {
            Services.Log.Warning("A notification couldn't be sent: " + ex.GetType().Name);
            return "Discord couldn't be reached";
        }
    }
}
