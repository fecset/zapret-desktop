using System.Net.Sockets;
using System.Security.Authentication;
using Zapret.Core;
using Zapret.TelegramProxy.MtProto;
using Zapret.TelegramProxy.Routing;
using Zapret.TelegramProxy.Transport;
namespace Zapret.TelegramProxy.Tests;

public sealed class RoutingTests
{
    internal static ClientHello Hello(int dc = 4, bool media = false, bool test = false) => new(dc, media, test, ObfuscatedTransport.Padded, new byte[48]);
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    [Fact]
    public void RoutesMatchFlowsealOrderAndDcTables()
    {
        var options = new TelegramProxyOptions { WorkerDomains = ["worker.example"], CfDomains = ["cf.example"] };
        var targets = UpstreamConnector.Targets(Hello(media: true), options).ToArray();
        Assert.Equal(new[] { "WebSocket", "WebSocket", "Worker", "CfProxy HTTP/2", "CfProxy", "TCP" }, targets.Select(x => x.Kind));
        Assert.Equal("kws4-1.web.telegram.org", targets[0].Host); Assert.Equal("149.154.167.220", targets[0].Ip);
        Assert.Equal("/apiws?dst=149.154.167.91&dc=4", targets[2].Path); Assert.Equal("149.154.167.91", targets[^1].Host);
        Assert.Equal("kws2.web.telegram.org", DcRoutes.WsDomains(Hello(203)).Single());
        var test = UpstreamConnector.Targets(Hello(2, test: true), options).ToArray(); Assert.DoesNotContain(test, x => x.Kind.StartsWith("CfProxy"));
        Assert.Equal("/apiws_test", test[0].Path); Assert.Equal("149.154.167.40", test[^1].Host);
    }
    [Fact]
    public async Task FailedWebSocketTriesFrontingFallsThroughToTcpAndIsBackedOff()
    {
        var seen = new List<(string Kind, string? Sni)>();
        await using var connector = new UpstreamConnector((target, _, _, _) =>
        { seen.Add((target.Kind, target.Sni)); return target.Kind == "TCP" ? Task.FromResult<IUpstream>(new NullUpstream()) : throw new IOException("unavailable"); });
        var options = new TelegramProxyOptions { CfProxy = false };
        await using var first = await connector.ConnectAsync(Hello(), options, Ct);
        Assert.Equal(new[] { ("WebSocket", (string?)null), ("WebSocket Fronting", "sprinthost.ru"), ("TCP", null) }, seen);
        seen.Clear(); await using var second = await connector.ConnectAsync(Hello(), options, Ct);
        Assert.Equal(new[] { ("TCP", (string?)null) }, seen);
    }
    [Fact]
    public async Task DirectWebSocketIsSkippedWithoutDcOverride()
    {
        var seen = new List<string>();
        await using var connector = new UpstreamConnector((target, _, _, _) =>
        { seen.Add(target.Kind); return Task.FromResult<IUpstream>(new NullUpstream(target.Kind)); }, shuffle: _ => { });
        var options = new TelegramProxyOptions { CfDomains = ["cf.example"], Http2Media = false, DirectTcp = false };
        await using var dc1 = await connector.ConnectAsync(Hello(1), options, Ct);
        Assert.Equal("CfProxy", dc1.Route);
        Assert.Equal(new[] { "CfProxy" }, seen);
    }
    [Fact]
    public async Task DirectWebSocketRemembersFrontingAndBacksOffTimedOutIpAcrossDcs()
    {
        var now = DateTimeOffset.Parse("2026-12-12T12:00:00Z");
        var seen = new List<(string Kind, string? Sni)>();
        await using (var connector = new UpstreamConnector((target, _, _, _) =>
        {
            seen.Add((target.Kind, target.Sni));
            return target.Sni == "sprinthost.ru" ? Task.FromResult<IUpstream>(new NullUpstream(target.Kind)) : throw new TimeoutException();
        }, clock: () => now))
        {
            var options = new TelegramProxyOptions { CfProxy = false, DirectTcp = false };
            await using var first = await connector.ConnectAsync(Hello(4), options, Ct);
            Assert.Equal("WebSocket Fronting", first.Route);
            Assert.Equal(new[] { ("WebSocket", (string?)null), ("WebSocket Fronting", "sprinthost.ru") }, seen);
            seen.Clear();
            await using var second = await connector.ConnectAsync(Hello(2), options, Ct);
            Assert.Equal("WebSocket Fronting", second.Route);
            Assert.Equal(new (string, string?)[] { ("WebSocket Fronting", "sprinthost.ru") }, seen);
        }

        seen.Clear();
        await using (var connector = new UpstreamConnector((target, _, _, _) =>
        {
            seen.Add((target.Kind, target.Sni));
            if (target.Kind.StartsWith("WebSocket")) throw new TimeoutException();
            return Task.FromResult<IUpstream>(new NullUpstream(target.Kind));
        }, shuffle: _ => { }, clock: () => now))
        {
            var options = new TelegramProxyOptions { CfDomains = ["cf.example"], Http2Media = false, DirectTcp = false };
            await using var dc4 = await connector.ConnectAsync(Hello(4), options, Ct);
            Assert.Equal("CfProxy", dc4.Route);
            seen.Clear();
            // DC2 shares 149.154.167.220 with DC4, so timed-out direct WS is skipped immediately.
            await using var dc2 = await connector.ConnectAsync(Hello(2), options, Ct);
            Assert.Equal("CfProxy", dc2.Route);
            Assert.Equal(new[] { ("CfProxy", (string?)null) }, seen);
        }
    }
    [Fact]
    public async Task WorkerRetriesPlainHttpAfterTlsTimeoutOrReset()
    {
        var seen = new List<(string Kind, bool Secure)>();
        await using var connector = new UpstreamConnector(async (target, _, _, token) =>
        {
            seen.Add((target.Kind, target.Secure));
            if (target.Secure) { await Task.Delay(Timeout.InfiniteTimeSpan, token); throw new InvalidOperationException(); }
            return new NullUpstream("Worker HTTP");
        });
        var options = new TelegramProxyOptions { WorkerDomains = ["worker.example"], DcOverrides = [], CfProxy = false, DirectTcp = false, ConnectTimeoutSeconds = 1 };
        await using var result = await connector.ConnectAsync(Hello(1), options, Ct);
        Assert.Equal("Worker HTTP", result.Route); Assert.Equal(new[] { ("Worker", true), ("Worker HTTP", false) }, seen);
    }
    [Fact]
    public async Task CfProxyFallsBackToPlaintextAfterTlsTimeout()
    {
        var seen = new List<(string Kind, bool Secure, int Port)>();
        await using var connector = new UpstreamConnector((target, _, _, _) =>
        {
            seen.Add((target.Kind, target.Secure, target.Port));
            return target.Kind == "CfProxy" ? throw new TimeoutException() : Task.FromResult<IUpstream>(new NullUpstream(target.Kind));
        }, shuffle: _ => { });
        var options = CfOnly(new() { CfDomains = ["cf.example"], Http2Media = false });
        await using var result = await connector.ConnectAsync(Hello(media: true), options, Ct);
        Assert.Equal("CfProxy HTTP", result.Route);
        Assert.Equal(new[] { ("CfProxy", true, 443), ("CfProxy HTTP", false, 80) }, seen);
        Assert.False(connector.Health.PrefersTls); Assert.Equal(1, connector.Health.PlainSuccesses);
    }
    [Fact]
    public async Task CfProxyFallsBackToPlaintextAfterTlsResetOrAuthFailure()
    {
        var seen = new List<(string Kind, bool Secure, int Port)>();
        await using var connector = new UpstreamConnector((target, _, _, _) =>
        {
            seen.Add((target.Kind, target.Secure, target.Port));
            if (target.Secure) throw new IOException("reset", new SocketException((int)SocketError.ConnectionReset));
            return Task.FromResult<IUpstream>(new NullUpstream(target.Kind));
        }, shuffle: _ => { });
        var options = CfOnly(new() { CfDomains = ["a.example", "b.example"], Http2Media = false });
        await using var result = await connector.ConnectAsync(Hello(), options, Ct);
        Assert.Equal("CfProxy HTTP", result.Route);
        Assert.Equal(new[] { ("CfProxy", true, 443), ("CfProxy HTTP", false, 80) }, seen);
        Assert.False(connector.Health.PrefersTls);

        seen.Clear();
        await using var authConnector = new UpstreamConnector((target, _, _, _) =>
        {
            seen.Add((target.Kind, target.Secure, target.Port));
            if (target.Secure) throw new AuthenticationException("tls blocked");
            return Task.FromResult<IUpstream>(new NullUpstream(target.Kind));
        }, shuffle: _ => { });
        await using var singleResult = await authConnector.ConnectAsync(Hello(), CfOnly(new() { CfDomains = ["only.example"], Http2Media = false }), Ct);
        Assert.Equal("CfProxy HTTP", singleResult.Route);
        Assert.Equal(new[] { ("CfProxy", true, 443), ("CfProxy HTTP", false, 80) }, seen);
    }
    [Fact]
    public async Task TimedOutCfModeIsSkippedForThirtySecondsAcrossDcsAndThenRetried()
    {
        var now = DateTimeOffset.Parse("2026-12-05T12:00:00Z"); var tlsUp = false; var seen = new List<(string Kind, bool Secure)>();
        await using var connector = new UpstreamConnector((target, _, _, _) =>
        {
            seen.Add((target.Kind, target.Secure));
            if (!target.Secure) throw new IOException("plain unavailable");
            return tlsUp ? Task.FromResult<IUpstream>(new NullUpstream("CfProxy")) : throw new TimeoutException();
        }, shuffle: _ => { }, clock: () => now);
        var options = CfOnly(new() { CfDomains = ["cf.example"], Http2Media = false });
        await Assert.ThrowsAsync<UpstreamConnectionException>(() => connector.ConnectAsync(Hello(4), options, Ct));
        Assert.Equal(new[] { ("CfProxy", true), ("CfProxy HTTP", false) }, seen);
        seen.Clear();
        // Cooldown is keyed by base domain (cf.example), so DC2 also skips timed-out TLS.
        await Assert.ThrowsAsync<UpstreamConnectionException>(() => connector.ConnectAsync(Hello(2), options, Ct));
        Assert.Equal(new[] { ("CfProxy HTTP", false) }, seen);
        now = now.AddSeconds(31); tlsUp = true; seen.Clear();
        await using var result = await connector.ConnectAsync(Hello(2), options, Ct);
        Assert.Equal("CfProxy", result.Route); Assert.Equal(new[] { ("CfProxy", true) }, seen);
    }
    [Fact]
    public async Task CancellationDuringAttemptDoesNotQuarantineDomain()
    {
        await using var connector = new UpstreamConnector(async (_, _, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token); throw new InvalidOperationException();
        }, shuffle: _ => { });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var options = CfOnly(new() { CfDomains = ["cf.example"], Http2Media = false });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connector.ConnectAsync(Hello(), options, cancellation.Token));
        Assert.False(connector.Health.IsCoolingDown("cf.example", true, DateTimeOffset.UtcNow));
        Assert.False(connector.Health.IsCoolingDown("cf.example", false, DateTimeOffset.UtcNow));
    }
    [Fact]
    public async Task MediaHttp2IsSkippedOncePlaintextBecomesPreferredOrAfterSetupCooldown()
    {
        var now = DateTimeOffset.Parse("2026-12-12T12:00:00Z");
        var options = CfOnly(new() { CfDomains = ["cf.example"], Http2Media = true });
        var preferred = new List<string>();
        await using (var connector = new UpstreamConnector((target, _, _, _) =>
        { preferred.Add(target.Kind); return Task.FromResult<IUpstream>(new NullUpstream(target.Kind)); }, shuffle: _ => { }, clock: () => now))
        {
            await using var result = await connector.ConnectAsync(Hello(media: true), options, Ct);
            Assert.Equal("CfProxy HTTP/2", result.Route);
        }
        var health = new CfProxyHealth(); health.MarkSuccess("cf.example", false); preferred.Clear();
        await using (var connector = new UpstreamConnector((target, _, _, _) =>
        { preferred.Add(target.Kind); return Task.FromResult<IUpstream>(new NullUpstream(target.Kind)); }, health, _ => { }, clock: () => now))
        {
            await using var result = await connector.ConnectAsync(Hello(media: true), options, Ct);
            Assert.Equal("CfProxy HTTP", result.Route); Assert.DoesNotContain("CfProxy HTTP/2", preferred);
        }
        preferred.Clear();
        await using (var connector = new UpstreamConnector((target, _, _, _) =>
        {
            preferred.Add(target.Kind);
            if (target.Kind == "CfProxy HTTP/2") throw new TimeoutException();
            return target.Secure ? throw new TimeoutException() : Task.FromResult<IUpstream>(new NullUpstream(target.Kind));
        }, shuffle: _ => { }, clock: () => now))
        {
            await using var first = await connector.ConnectAsync(Hello(media: true), CfOnly(new() { CfDomains = ["a.example", "b.example"], Http2Media = true }), Ct);
            Assert.Equal("CfProxy HTTP", first.Route);
            Assert.True(connector.Health.IsCoolingDown("a.example", true, now));
        }
    }
    [Fact]
    public async Task DisabledDirectRouteCannotBeChosenAndCancellationPropagates()
    {
        await using var connector = new UpstreamConnector((_, _, _, _) => throw new IOException("unavailable"));
        await Assert.ThrowsAsync<UpstreamConnectionException>(() => connector.ConnectAsync(Hello(), new TelegramProxyOptions { CfProxy = false, DirectTcp = false }, Ct));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connector.ConnectAsync(Hello(), new(), cancellation.Token));
    }
    private static TelegramProxyOptions CfOnly(TelegramProxyOptions options) =>
        options with { WorkerDomains = [], DcOverrides = [], CfProxy = true, DirectTcp = false };
    internal sealed class NullUpstream(string route = "TCP") : IUpstream
    { public string Route => route; public bool Plaintext => false; public ValueTask SendAsync(ReadOnlyMemory<byte> data,CancellationToken ct) => ValueTask.CompletedTask; public ValueTask<int> ReceiveAsync(Memory<byte> data,CancellationToken ct) => ValueTask.FromResult(0); public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
}
