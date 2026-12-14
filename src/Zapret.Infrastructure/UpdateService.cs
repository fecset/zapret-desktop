using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Serialization;
using Zapret.Core;

namespace Zapret.Infrastructure;

public sealed class GitHubUpdateService(IZapretDistribution distribution, HttpClient client) : IUpdateService
{
    internal static string DefaultUserAgent { get; } = ResolveDefaultUserAgent();

    private static string ResolveDefaultUserAgent()
    {
        const string fallbackVersion = "0.5.3";
        var entry = Assembly.GetEntryAssembly();
        if (entry is not null && string.Equals(entry.GetName().Name, "Zapret.Desktop", StringComparison.OrdinalIgnoreCase))
        {
            var informational = entry.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var plus = informational.IndexOf('+');
                var clean = (plus >= 0 ? informational[..plus] : informational).Trim();
                if (clean.Length > 0 && clean is not ("0.1" or "0.2"))
                    return $"ZapretDesktop/{clean}";
            }
            var asmVersion = entry.GetName().Version;
            if (asmVersion is not null)
            {
                var formatted = asmVersion.ToString(3);
                if (formatted is not ("0.1.0" or "0.2.0"))
                    return $"ZapretDesktop/{formatted}";
            }
        }
        return $"ZapretDesktop/{fallbackVersion}";
    }

    private sealed record Release([property: JsonPropertyName("tag_name")] string Tag,
        [property: JsonPropertyName("html_url")] string Url);
    public Task<UpdateInfo> CheckUpstreamAsync(CancellationToken cancellationToken = default) =>
        CheckReleaseAsync("zapret", distribution.Version ?? "unknown",
            "Flowseal/zapret-discord-youtube", cancellationToken);

    public Task<UpdateInfo> CheckDesktopAsync(string localVersion, CancellationToken cancellationToken = default) =>
        CheckReleaseAsync("Zapret Desktop", localVersion, "fecset/zapret-desktop", cancellationToken);

    private async Task<UpdateInfo> CheckReleaseAsync(string product, string local, string repository,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync<Release>(cancellationToken) ??
            throw new InvalidOperationException("Invalid GitHub release response.");
        var latest = release.Tag.TrimStart('v', 'V');
        var available = Version.TryParse(local, out var installed) &&
            Version.TryParse(latest, out var remote) && remote > installed;
        return new(product, local, latest, release.Url, available);
    }
}
