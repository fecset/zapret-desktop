using System.Net;
using System.Text;
using Zapret.Core;
using Zapret.TelegramProxy.MtProto;
namespace Zapret.TelegramProxy.Routing;

internal static class DcRoutes
{
    public const string DefaultCfDomainsUrl = "https://raw.githubusercontent.com/Flowseal/tg-ws-proxy/main/.github/cfproxy-domains.txt";
    private const int MaxCfDomains = 128;

    public static readonly IReadOnlyDictionary<int,string> Production = new Dictionary<int,string>
    { [1]="149.154.175.50", [2]="149.154.167.51", [3]="149.154.175.100", [4]="149.154.167.91", [5]="149.154.171.5", [203]="91.105.192.100" };
    public static readonly IReadOnlyDictionary<int,string> Test = new Dictionary<int,string>
    { [1]="149.154.175.10", [2]="149.154.167.40", [3]="149.154.175.117" };

    public static readonly string[] FallbackCfDomains =
    [
        "pclead.co.uk", "offshor.co.uk", "cakeisalie.co.uk", "noskomnadzor.co.uk",
        "lovetrue.co.uk", "sorokdva.co.uk", "pyatdesyatdva.co.uk", "kartoshka.co.uk",
        "sorokodin.co.uk", "pyatdesyatodin.co.uk", "notelega.co.uk", "ebally.co.uk",
        "nebally.co.uk", "havegreatday.co.uk", "pomogite.co.uk", "fixtelega.co.uk",
        "sadnews.co.uk", "onedaychamp.co.uk", "stopblocking.co.uk", "nothingthere.co.uk"
    ];

    private static string[] defaultCfDomains = FallbackCfDomains;
    public static string[] DefaultCfDomains => Volatile.Read(ref defaultCfDomains);

    public static string[] ParseCfDomains(string? content, bool decodeFlowseal = false)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var domains = new List<string>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } rawLine)
        {
            var span = rawLine.AsSpan();
            var commentIndex = span.IndexOf('#');
            if (commentIndex >= 0) span = span[..commentIndex];
            span = span.Trim().Trim('\uFEFF').Trim();
            if (span.IsEmpty) continue;

            var candidate = span.ToString().ToLowerInvariant();
            if (decodeFlowseal) candidate = DecodeFlowsealCfDomain(candidate);
            if (!IsValidCfDomain(candidate)) continue;
            if (seen.Add(candidate))
            {
                domains.Add(candidate);
                if (domains.Count >= MaxCfDomains) break;
            }
        }
        return [.. domains];
    }

    internal static string DecodeFlowsealCfDomain(string value)
    {
        if (value.Length <= 4 || !value.EndsWith(".com", StringComparison.OrdinalIgnoreCase))
            return value;
        var prefix = value[..^4];
        var shift = 0;
        foreach (var ch in prefix)
            if (char.IsAsciiLetter(ch)) shift++;
        if (shift == 0) return value;
        var decoded = new char[prefix.Length];
        for (var i = 0; i < prefix.Length; i++)
        {
            var ch = prefix[i];
            if (ch is >= 'a' and <= 'z')
                decoded[i] = (char)('a' + ((ch - 'a' - shift) % 26 + 26) % 26);
            else if (ch is >= 'A' and <= 'Z')
                decoded[i] = (char)('A' + ((ch - 'A' - shift) % 26 + 26) % 26);
            else
                decoded[i] = ch;
        }
        return new string(decoded) + ".co.uk";
    }

    internal static bool IsFlowsealEncodedSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (!Uri.TryCreate(source.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.Contains("/Flowseal/tg-ws-proxy/", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.EndsWith("/cfproxy-domains.txt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidCfDomain(string value)
    {
        if (value.Length is <= 2 or > 253 || !value.Contains('.') || IPAddress.TryParse(value, out _))
            return false;
        var labels = value.Split('.');
        if (labels.Length < 2 || !labels[^1].Any(char.IsAsciiLetter))
            return false;
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                return false;
            foreach (var ch in label)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
                    return false;
            }
        }
        return true;
    }

    public static IEnumerable<string> WsDomains(ClientHello hello)
    {
        var id = hello.Dc == 203 ? 2 : hello.Dc;
        if (hello.Media) yield return $"kws{id}-1.web.telegram.org";
        yield return $"kws{id}.web.telegram.org";
    }
}

internal sealed class CfDomainCatalog : IDisposable
{
    public const int MaxPayloadBytes = 64 * 1024;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(1);
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultFailureCooldown = TimeSpan.FromMinutes(1);
    private const int MaxRedirects = 3;

    private sealed record CacheState(string[] Domains, long ExpiresAtUtcTicks);

    private readonly Func<CancellationToken, Task<string>>? fetch;
    private readonly string? configuredSource;
    private readonly TimeSpan ttl;
    private readonly TimeSpan timeout;
    private readonly TimeSpan failureCooldown;
    private readonly Func<DateTimeOffset> clock;
    private readonly HttpMessageHandler? httpHandler;
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private CacheState state = new(DcRoutes.FallbackCfDomains, long.MinValue);
    private bool disposed;

    internal CfDomainCatalog(
        Func<CancellationToken, Task<string>>? fetch = null,
        string? source = null,
        TimeSpan? ttl = null,
        TimeSpan? timeout = null,
        TimeSpan? failureCooldown = null,
        Func<DateTimeOffset>? clock = null,
        HttpMessageHandler? httpHandler = null)
    {
        this.fetch = fetch;
        configuredSource = source;
        this.ttl = ttl ?? DefaultTtl;
        this.timeout = timeout ?? DefaultTimeout;
        this.failureCooldown = failureCooldown ?? DefaultFailureCooldown;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.httpHandler = httpHandler;
    }

    public string[] CurrentDomains => Volatile.Read(ref state).Domains;

    public async Task<string[]> GetDomainsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();

        var now = clock();
        var current = Volatile.Read(ref state);
        if (now.UtcTicks < current.ExpiresAtUtcTicks)
            return current.Domains;

        await refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            now = clock();
            current = Volatile.Read(ref state);
            if (now.UtcTicks < current.ExpiresAtUtcTicks)
                return current.Domains;

            string[]? fetched = null;
            try
            {
                var effectiveSource = ResolveEffectiveSource();
                var decodeFlowseal = DcRoutes.IsFlowsealEncodedSource(effectiveSource);
                var minValid = decodeFlowseal ? 3 : 1;
                var content = await FetchContentAsync(effectiveSource, ct).ConfigureAwait(false);
                var parsed = DcRoutes.ParseCfDomains(content, decodeFlowseal);
                if (parsed.Length >= minValid)
                    fetched = parsed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to built-in domains on unreachable source, timeout, HTTP error, or invalid payload.
            }

            var updatedNow = clock();
            if (fetched is not null)
            {
                Volatile.Write(ref state, new CacheState(fetched, updatedNow.Add(ttl).UtcTicks));
                return fetched;
            }

            var fallback = DcRoutes.FallbackCfDomains;
            var retryTicks = failureCooldown > TimeSpan.Zero
                ? updatedNow.Add(failureCooldown).UtcTicks
                : long.MinValue;
            Volatile.Write(ref state, new CacheState(fallback, retryTicks));
            return fallback;
        }
        finally
        {
            refreshGate.Release();
        }
    }

    private string? ResolveEffectiveSource()
    {
        if (fetch is not null)
            return configuredSource?.Trim();

        var source = !string.IsNullOrWhiteSpace(configuredSource)
            ? configuredSource.Trim()
            : Environment.GetEnvironmentVariable("ZAPRET_CF_DOMAINS_URL")?.Trim();
        return string.IsNullOrWhiteSpace(source) ? DcRoutes.DefaultCfDomainsUrl : source;
    }

    private async Task<string> FetchContentAsync(string? source, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var fetchCt = timeoutCts.Token;

        if (fetch is not null)
            return await fetch(fetchCt).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(source))
            source = DcRoutes.DefaultCfDomainsUrl;

        if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile)
                return await ReadLocalFileAsync(uri.LocalPath, fetchCt).ConfigureAwait(false);
            if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return await FetchHttpsAsync(uri, fetchCt).ConfigureAwait(false);
            throw new InvalidOperationException($"Unsupported CF domains URI scheme: {uri.Scheme}");
        }

        return await ReadLocalFileAsync(source, fetchCt).ConfigureAwait(false);
    }

    private static async Task<string> ReadLocalFileAsync(string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("CF domains file not found.", path);
        if (info.Length > MaxPayloadBytes)
            throw new InvalidOperationException("CF domains file exceeds 64 KB limit.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        return await ReadBoundedUtf8Async(stream, MaxPayloadBytes, ct).ConfigureAwait(false);
    }

    private async Task<string> FetchHttpsAsync(Uri initialUri, CancellationToken ct)
    {
        var ownsHandler = httpHandler is null;
        var handler = httpHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = timeout,
            UseCookies = false
        };

        using var client = new HttpClient(handler, disposeHandler: ownsHandler);
        client.Timeout = Timeout.InfiniteTimeSpan;

        var currentUri = initialUri;
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.ConnectionClose = true;
            request.Headers.UserAgent.ParseAdd("ZapretDesktop-TelegramProxy/1.0");

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                if (redirects >= MaxRedirects || response.Headers.Location is null)
                    throw new HttpRequestException("Too many or invalid redirects while fetching CF domains.");
                var nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);
                if (!nextUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Insecure redirect blocked: {nextUri.Scheme}");
                currentUri = nextUri;
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxPayloadBytes)
                throw new InvalidOperationException("CF domains response exceeds 64 KB limit.");

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await ReadBoundedUtf8Async(stream, MaxPayloadBytes, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> ReadBoundedUtf8Async(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var bufferStream = new MemoryStream();
        var buffer = new byte[4096];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException("CF domains payload exceeds 64 KB limit.");
            bufferStream.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(bufferStream.GetBuffer(), 0, (int)bufferStream.Length);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        refreshGate.Dispose();
    }
}
