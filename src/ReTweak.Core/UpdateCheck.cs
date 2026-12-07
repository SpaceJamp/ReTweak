using System.Text.Json;

namespace ReTweak.Core;

/// <summary>
/// Is a newer build released? Asks GitHub for the latest release of <see cref="Repo"/> and only says so: nothing is
/// downloaded or run (ReTweak runs as administrator, and its builds aren't code-signed). The release page opens in the
/// browser, where the installer is attached.
/// </summary>
public static class UpdateCheck
{
    public const string Repo = "SpaceJamp/ReTweak";
    private static readonly HttpClient Http = MakeClient();

    private static HttpClient MakeClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1 << 20 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ReTweak"); // GitHub requires one; nothing about the user
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>The newer build and its release page, or null: none newer, a build without a number, or a failed check.</summary>
    public static async Task<(int Build, string Url)?> CheckAsync(CancellationToken ct = default)
    {
        try { return Newer(await Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct), BuildInfo.Build); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Diag.Debug(DiagCategory.App, "update check failed", new { ex.Message });
            return null;
        }
    }

    /// <summary>
    /// From GitHub's latest-release JSON: its build (tag "b386") and page, when newer than <paramref name="current"/>. Only a
    /// page of this repo's releases is returned, since it's opened in the browser. A build without a number (0) never nags.
    /// </summary>
    public static (int Build, string Url)? Newer(string json, int current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // Not a release (a proxy's "null", an array, a number tag): GetString and TryGetProperty threw past the catch.
        if (root.ValueKind != JsonValueKind.Object) return null;
        string? tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        string? url = root.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (tag is not ['b', .. var digits] || !int.TryParse(digits, out int build) || url is null
            || !url.StartsWith($"https://github.com/{Repo}/releases/", StringComparison.Ordinal))
            return null;
        return current > 0 && build > current ? (build, url) : null;
    }
}
