using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace Backstage.Core;

/// <summary>Looks for a newer version on GitHub. Only runs if the user said yes, and never downloads or installs anything.</summary>
public static class Updates
{
    public const string Page = "https://github.com/devzuka/Backstage/releases/latest";
    const string Api = "https://api.github.com/repos/devzuka/Backstage/releases/latest";

    public static Version Mine { get; } = Assembly.GetExecutingAssembly().GetName().Version is { } v ? new(v.Major, v.Minor, v.Build) : new(0, 0, 0);

    /// <summary>"v1.2.0" becomes 1.2.0. Null for anything else.</summary>
    internal static Version? Parse(string? tag) =>
        tag != null && Version.TryParse(tag.TrimStart('v', 'V'), out var v) ? new(v.Major, v.Minor, Math.Max(0, v.Build)) : null;

    public static bool IsNewer(string? tag) => Parse(tag) is { } v && v > Mine;

    public static bool Due(Settings s, DateTime now) => s.CheckUpdates == true && (now - s.LastUpdateCheck > TimeSpan.FromHours(24) || s.LastUpdateCheck > now);

    /// <summary>The newest published version, or null if GitHub couldn't be reached.</summary>
    public static async Task<string?> LatestAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1_000_000 };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Backstage");
            using var doc = JsonDocument.Parse(await http.GetStringAsync(Api));
            return doc.RootElement.TryGetProperty("tag_name", out var t) ? Parse(t.GetString())?.ToString() : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) { return null; }
    }
}
