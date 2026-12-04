using System.Net.Http;
using System.Text.Json;

namespace RuckSsh.Services;

/// <summary>
/// Asks GitHub for the latest release, at most once a day (the time is kept in config.json "update").
/// Only shows a status-bar link to the release page; nothing is ever downloaded.
/// </summary>
public static class UpdateCheck
{
    /// <summary>"owner/ruck-ssh" on GitHub. Empty until the first release, and then no check runs.</summary>
    public const string Repository = "adamfarage/ruck-ssh";

    /// <summary>This build's version (Version in RuckSsh.csproj).</summary>
    public static readonly Version Current = typeof(UpdateCheck).Assembly.GetName().Version ?? new Version(0, 0);

    /// <summary>
    /// GET https://api.github.com/repos/&lt;repository&gt;/releases/latest. Returns the tag (without a leading "v") and html_url
    /// when the tag is a newer version than this build and the page is on github.com. Null otherwise, also on any network error.
    /// </summary>
    public static async Task<(string Version, string Url)?> NewerReleaseAsync(string repository)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"RuckSSH/{Current}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{repository}/releases/latest"));
            var tag = Tailscale.Str(doc.RootElement, "tag_name");
            var url = Tailscale.Str(doc.RootElement, "html_url");
            if (tag.StartsWith('v') || tag.StartsWith('V')) tag = tag[1..];
            return Version.TryParse(tag, out var latest) && latest > Current && url.StartsWith("https://github.com/", StringComparison.Ordinal)
                ? (tag, url)
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
