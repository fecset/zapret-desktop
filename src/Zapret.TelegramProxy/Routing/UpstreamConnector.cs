using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Authentication;
using Zapret.Core;
using Zapret.TelegramProxy.MtProto;
using Zapret.TelegramProxy.Transport;
namespace Zapret.TelegramProxy.Routing;

internal interface IUpstreamConnector : IAsyncDisposable
{
    Task<IUpstream> ConnectAsync(ClientHello hello, TelegramProxyOptions options, CancellationToken ct);
}
internal sealed record RouteTarget(string Kind, string Host, string? Ip, string Path,
    bool Secure = true, int Port = 443, string? Domain = null, string? Sni = null)
{ public string Key => $"{Kind}:{Host}:{Ip}:{Path}:{Secure}:{Sni}"; }

internal sealed class UpstreamConnector : IUpstreamConnector
{
    // Timeouts and cooldown mirror proxy/cf_websocket.py from v1.12.0.
    private const string FrontingSni = "sprinthost.ru";
    private static readonly double[] CfAttemptTimeouts = [3, 3, 5, 5, 10];
    private readonly Func<RouteTarget,ClientHello,TelegramProxyOptions,CancellationToken,Task<IUpstream>>? dial;
    private readonly Action<IList<string>> shuffle;
    private readonly Func<DateTimeOffset> clock;
    private readonly CfDomainCatalog cfDomainCatalog;
    private readonly bool ownsCatalog;
    private readonly ConcurrentDictionary<string,(int Failures, DateTimeOffset Until)> failures = new();
    private readonly ConcurrentDictionary<int,string> preferred = new();
    private readonly ConcurrentDictionary<int,DateTimeOffset> h2RetryAfter = new();
    private readonly SemaphoreSlim attempts = new(32);
    private readonly object wsSync = new();
    private bool wsFrontingFirst;
    private readonly object workerSync = new();
    private bool workerSecureFirst = true;

    internal UpstreamConnector(
        Func<RouteTarget,ClientHello,TelegramProxyOptions,CancellationToken,Task<IUpstream>>? dial = null,
        CfProxyHealth? health = null, Action<IList<string>>? shuffle = null, Func<DateTimeOffset>? clock = null,
        CfDomainCatalog? cfDomainCatalog = null)
    {
        this.dial = dial;
        Health = health ?? new CfProxyHealth();
        this.shuffle = shuffle ?? Shuffle;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        ownsCatalog = cfDomainCatalog is null;
        this.cfDomainCatalog = cfDomainCatalog ?? new CfDomainCatalog(clock: this.clock);
    }

    internal CfProxyHealth Health { get; }
    private DateTimeOffset Now => clock();

    internal static IEnumerable<RouteTarget> Targets(ClientHello hello, TelegramProxyOptions options, string? first = null)
    {
        if (options.DcOverrides.TryGetValue(hello.Dc, out var ip))
            foreach (var domain in DcRoutes.WsDomains(hello)) yield return new("WebSocket", domain, ip, hello.Test ? "/apiws_test" : "/apiws");
        var dst = (hello.Test ? DcRoutes.Test : DcRoutes.Production)[hello.Dc];
        foreach (var worker in options.WorkerDomains) yield return new("Worker", worker, null, $"/apiws?dst={Uri.EscapeDataString(dst)}&dc={hello.Dc}");
        if (options.CfProxy && !hello.Test)
        {
            var domains = (options.CfDomains.Length == 0 ? DcRoutes.DefaultCfDomains : options.CfDomains).ToArray();
            Random.Shared.Shuffle(domains);
            domains = domains.OrderBy(x => x == first ? 0 : 1).ToArray();
            if (hello.Media && options.Http2Media)
                foreach (var domain in domains) yield return new("CfProxy HTTP/2", $"kws{hello.Dc}.{domain}", null, "/api", Domain: domain);
            foreach (var domain in domains) yield return new("CfProxy", $"kws{hello.Dc}.{domain}", null, "/apiws", Domain: domain);
        }
        if (options.DirectTcp) yield return new("TCP", dst, null, "");
    }

    public async Task<IUpstream> ConnectAsync(ClientHello hello, TelegramProxyOptions options, CancellationToken ct)
    {
        await attempts.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var errors = new List<string>();
            preferred.TryGetValue(hello.Dc, out var first);
            var result = await TryWebSocketsAsync(hello, options, errors, ct).ConfigureAwait(false);
            result ??= await TryWorkersAsync(hello, options, errors, ct).ConfigureAwait(false);
            if (result is null && options.CfProxy && !hello.Test)
            {
                var cfDomains = options.CfDomains.Length > 0
                    ? options.CfDomains
                    : await cfDomainCatalog.GetDomainsAsync(ct).ConfigureAwait(false);
                if (hello.Media && options.Http2Media && Health.PrefersTls)
                    result = await TryHttp2Async(hello, options, cfDomains, first, errors, ct).ConfigureAwait(false);
                result ??= await TryCfProxyAsync(hello, options, cfDomains, first, errors, ct).ConfigureAwait(false);
            }
            result ??= await TryTcpAsync(hello, options, errors, ct).ConfigureAwait(false);
            if (result is not null) return result;
            throw new UpstreamConnectionException("Маршруты Telegram DC недоступны: " +
                (errors.Count == 0 ? "повтор ограничен после ошибок" : string.Join(", ", errors.Distinct())));
        }
        finally { attempts.Release(); }
    }

    private async Task<IUpstream?> TryWebSocketsAsync(ClientHello hello, TelegramProxyOptions options, List<string> errors, CancellationToken ct)
    {
        // Match Flowseal _WsPool.get(): direct WS is only used for DCs with explicit IP overrides.
        if (!options.DcOverrides.TryGetValue(hello.Dc, out var ip)) return null;
        var path = hello.Test ? "/apiws_test" : "/apiws";
        bool frontingFirst; lock (wsSync) frontingFirst = wsFrontingFirst;
        var attemptLimit = Math.Min(options.ConnectTimeoutSeconds, 3);
        foreach (var domain in DcRoutes.WsDomains(hello))
        {
            foreach (var fronted in frontingFirst ? new[] { true, false } : new[] { false, true })
            {
                ct.ThrowIfCancellationRequested();
                var target = new RouteTarget(fronted ? "WebSocket Fronting" : "WebSocket", domain, ip, path,
                    Secure: true, Port: 443, Sni: fronted ? FrontingSni : null);
                var ipModeKey = $"ws-ip:{ip}:{fronted}";
                if (InBackoff(target.Key) || InBackoff(ipModeKey)) continue;
                using var attempt = CreateBudget(attemptLimit, ct);
                try
                {
                    var result = await (dial ?? DialAsync)(target, hello, options, attempt.Token).ConfigureAwait(false);
                    failures.TryRemove(target.Key, out _);
                    failures.TryRemove(ipModeKey, out _);
                    lock (wsSync) wsFrontingFirst = fronted;
                    return result;
                }
                catch (Exception ex) when (IsRouteError(ex))
                {
                    ct.ThrowIfCancellationRequested();
                    var timedOut = attempt.IsCancellationRequested || IsTimeout(ex);
                    RecordFailure(target.Key);
                    if (timedOut || IsTlsOrResetFailure(ex)) RecordFailure(ipModeKey);
                    errors.Add(target.Kind + ": " + (timedOut ? "время ожидания истекло" : ConnectionDiagnostics.Describe(ex)));
                }
            }
        }
        return null;
    }

    private async Task<IUpstream?> TryWorkersAsync(ClientHello hello, TelegramProxyOptions options, List<string> errors, CancellationToken ct)
    {
        if (options.WorkerDomains.Length == 0) return null;
        var dst = (hello.Test ? DcRoutes.Test : DcRoutes.Production)[hello.Dc];
        var path = $"/apiws?dst={Uri.EscapeDataString(dst)}&dc={hello.Dc}";
        bool secureFirst; lock (workerSync) secureFirst = workerSecureFirst;
        foreach (var domain in options.WorkerDomains)
        {
            foreach (var secure in secureFirst ? new[] { true, false } : new[] { false, true })
            {
                ct.ThrowIfCancellationRequested();
                var target = new RouteTarget(secure ? "Worker" : "Worker HTTP", domain, null, path, secure, secure ? 443 : 80);
                if (InBackoff(target)) continue;
                using var budget = CreateBudget(options.ConnectTimeoutSeconds, ct);
                try
                {
                    var result = await (dial ?? DialAsync)(target, hello, options, budget.Token).ConfigureAwait(false);
                    failures.TryRemove(target.Key, out _); lock (workerSync) workerSecureFirst = secure; return result;
                }
                catch (Exception ex) when (IsRouteError(ex))
                {
                    ct.ThrowIfCancellationRequested();
                    var timedOut = budget.IsCancellationRequested || IsTimeout(ex);
                    RecordFailure(target);
                    errors.Add(target.Kind + ": " + (timedOut ? "время ожидания истекло" : ConnectionDiagnostics.Describe(ex)));
                    // Retry a worker over HTTP after a TLS timeout or transport/TLS block.
                    if (!secure || (!timedOut && !IsTlsOrResetFailure(ex))) break;
                }
            }
        }
        return null;
    }

    private async Task<IUpstream?> TryHttp2Async(ClientHello hello, TelegramProxyOptions options, string[] cfDomains, string? first, List<string> errors, CancellationToken ct)
    {
        if (h2RetryAfter.TryGetValue(hello.Dc, out var retryAt) && Now < retryAt) return null;
        var totalLimit = Math.Min(options.ConnectTimeoutSeconds, 5);
        var deadline = Now.AddSeconds(totalLimit);
        using var budget = CreateBudget(totalLimit, ct);
        foreach (var domain in OrderedDomains(cfDomains, first))
        {
            if (Health.IsCoolingDown(domain, true, Now)) continue;
            var remaining = deadline - Now;
            if (remaining <= TimeSpan.Zero) break;
            var host = $"kws{hello.Dc}.{domain}";
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(Math.Min(4, remaining.TotalSeconds)));
            var target = new RouteTarget("CfProxy HTTP/2", host, null, "/api", Domain: domain);
            try
            {
                var result = await (dial ?? DialAsync)(target, hello, options, attempt.Token).ConfigureAwait(false);
                Health.MarkSuccess(domain, true); preferred[hello.Dc] = domain;
                h2RetryAfter.TryRemove(hello.Dc, out _);
                return result;
            }
            catch (Exception ex) when (IsRouteError(ex))
            {
                ct.ThrowIfCancellationRequested();
                var timedOut = budget.IsCancellationRequested || attempt.IsCancellationRequested || IsTimeout(ex);
                var tlsBlocked = IsTlsOrResetFailure(ex);
                if (timedOut || tlsBlocked)
                {
                    Health.MarkTimeout(domain, true, Now);
                    h2RetryAfter[hello.Dc] = Now.AddSeconds(30);
                    errors.Add("CfProxy HTTP/2: " + (timedOut ? "время ожидания истекло" : ConnectionDiagnostics.Describe(ex)));
                    break;
                }
                errors.Add("CfProxy HTTP/2: " + ConnectionDiagnostics.Describe(ex));
            }
        }
        return null;
    }

    private async Task<IUpstream?> TryCfProxyAsync(ClientHello hello, TelegramProxyOptions options, string[] cfDomains, string? first, List<string> errors, CancellationToken ct)
    {
        if (!options.CfProxy || hello.Test) return null;
        var domains = OrderedDomains(cfDomains, first);
        if (domains.Count == 0) return null;
        var retrySingleDomain = domains.Count == 1;
        if (retrySingleDomain) domains.Add(domains[0]);
        var timeouts = 0;
        var modeSwitches = 0;
        var tlsFirst = Health.PrefersTls;
        for (var index = 0; index < domains.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var domain = domains[index];
            var host = $"kws{hello.Dc}.{domain}";
            var useTls = tlsFirst != (modeSwitches % 2 == 1);
            if (retrySingleDomain && index == 1 && modeSwitches == 0) useTls = !tlsFirst;
            if (Health.IsCoolingDown(domain, useTls, Now))
            {
                if (!Health.IsCoolingDown(domain, !useTls, Now)) useTls = !useTls;
                else continue;
            }
            // v1.12.0 gives each attempt its own timeout instead of one family-wide
            // budget, so a slow TLS attempt cannot exhaust the whole route.
            var limit = CfAttemptTimeouts[Math.Min(timeouts, CfAttemptTimeouts.Length - 1)];
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(limit));
            var target = new RouteTarget(useTls ? "CfProxy" : "CfProxy HTTP", host, null, "/apiws", useTls, useTls ? 443 : 80, domain);
            try
            {
                var result = await (dial ?? DialAsync)(target, hello, options, attempt.Token).ConfigureAwait(false);
                Health.MarkSuccess(domain, useTls); preferred[hello.Dc] = domain; return result;
            }
            catch (Exception ex) when (IsRouteError(ex))
            {
                ct.ThrowIfCancellationRequested();
                var timedOut = attempt.IsCancellationRequested || IsTimeout(ex);
                var tlsBlocked = useTls && IsTlsOrResetFailure(ex);
                errors.Add(target.Kind + ": " + (timedOut ? "время ожидания истекло" : ConnectionDiagnostics.Describe(ex)));
                if (timedOut)
                {
                    Health.MarkTimeout(domain, useTls, Now);
                    timeouts++;
                    modeSwitches++;
                    if (timeouts >= CfAttemptTimeouts.Length) break;
                    continue;
                }
                if (tlsBlocked)
                {
                    // TSPU/ISP may reset TLS :443 immediately with TCP RST or TLS error;
                    // quarantine TLS for this domain and switch to plain HTTP :80 on the next attempt.
                    Health.MarkTimeout(domain, useTls, Now);
                    modeSwitches++;
                    continue;
                }
                // Non-transport HTTP errors fall through to the next candidate without long backoff.
                if (retrySingleDomain) break;
            }
        }
        return null;
    }

    private async Task<IUpstream?> TryTcpAsync(ClientHello hello, TelegramProxyOptions options, List<string> errors, CancellationToken ct)
    {
        if (!options.DirectTcp) return null;
        var target = new RouteTarget("TCP", (hello.Test ? DcRoutes.Test : DcRoutes.Production)[hello.Dc], null, "");
        if (InBackoff(target)) return null;
        using var budget = CreateBudget(options.ConnectTimeoutSeconds, ct);
        try
        {
            var result = await (dial ?? DialAsync)(target, hello, options, budget.Token).ConfigureAwait(false);
            failures.TryRemove(target.Key, out _); return result;
        }
        catch (Exception ex) when (IsRouteError(ex))
        {
            ct.ThrowIfCancellationRequested();
            RecordFailure(target);
            errors.Add("TCP: " + (budget.IsCancellationRequested || IsTimeout(ex) ? "время ожидания истекло" : ConnectionDiagnostics.Describe(ex)));
            return null;
        }
    }

    private List<string> OrderedDomains(string[] cfDomains, string? first)
    {
        var domains = cfDomains.ToList();
        shuffle(domains);
        if (first is not null)
        {
            var index = domains.IndexOf(first);
            if (index > 0) { domains.RemoveAt(index); domains.Insert(0, first); }
        }
        return domains;
    }

    private static CancellationTokenSource CreateBudget(int seconds, CancellationToken ct)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        return budget;
    }

    private static void Shuffle(IList<string> values)
    {
        for (var i = values.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }

    private bool InBackoff(RouteTarget target) => InBackoff(target.Key);
    private bool InBackoff(string key) =>
        failures.TryGetValue(key, out var failed) && failed.Until > Now;

    private void RecordFailure(RouteTarget target) => RecordFailure(target.Key);
    private void RecordFailure(string key)
    {
        var count = failures.TryGetValue(key, out var failed) ? failed.Failures + 1 : 1;
        failures[key] = (count, Now.AddSeconds(Math.Min(30 * Math.Pow(2, Math.Min(count - 1, 7)), 3600)));
    }

    private static bool IsRouteError(Exception ex) =>
        ex is HttpRequestException or System.Net.WebSockets.WebSocketException or SocketException or IOException or OperationCanceledException or TimeoutException or AuthenticationException;

    private static bool IsTimeout(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException or OperationCanceledException) return true;
            if (current is SocketException { SocketErrorCode: SocketError.TimedOut }) return true;
        }
        return false;
    }

    private static bool IsTlsOrResetFailure(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException) return true;
            if (current is HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.SecureConnectionError or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded })
                return true;
            if (current is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.ConnectionRefused or SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.Shutdown })
                return true;
        }
        return false;
    }

    private static async Task<IUpstream> DialAsync(RouteTarget target, ClientHello hello, TelegramProxyOptions options, CancellationToken ct)
    {
        if (target.Kind == "CfProxy HTTP/2") return await Http2Upstream.ConnectAsync(target.Host, hello.Protocol, options.MaxPacketSize, ct).ConfigureAwait(false);
        if (target.Kind != "TCP") return await WebSocketUpstream.ConnectAsync(target.Host, target.Ip, target.Path, target.Kind,
            options.MaxPacketSize + 4, ct, secure: target.Secure, port: target.Port, sni: target.Sni).ConfigureAwait(false);
        var tcp = new TcpClient { NoDelay = true };
        try { await tcp.ConnectAsync(target.Host, target.Port, ct).ConfigureAwait(false); return new TcpUpstream(tcp, "TCP"); }
        catch { tcp.Dispose(); throw; }
    }
    public ValueTask DisposeAsync() { attempts.Dispose(); if (ownsCatalog) cfDomainCatalog.Dispose(); return ValueTask.CompletedTask; }
}
