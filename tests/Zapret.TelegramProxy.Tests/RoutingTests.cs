using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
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
    [Fact]
    public void ParseCfDomainsFiltersCommentsWhitespaceInvalidEntriesAndDeduplicates()
    {
        Assert.Equal(20, DcRoutes.FallbackCfDomains.Length);
        Assert.Equal(DcRoutes.FallbackCfDomains, DcRoutes.DefaultCfDomains);
        Assert.Equal("https://raw.githubusercontent.com/Flowseal/tg-ws-proxy/main/.github/cfproxy-domains.txt", DcRoutes.DefaultCfDomainsUrl);

        var content = string.Join("\r\n", [
            "\uFEFF# Header comment",
            "   ",
            "  Alpha.Example.COM  # inline comment",
            "alpha.example.com",
            "BETA.EXAMPLE.ORG",
            "https://scheme.example",
            "path.example/sub",
            "port.example:443",
            "1.1.1.1",
            "2001:db8::1",
            "123.456",
            "localhost",
            "-leading.example",
            "trailing-.example",
            "dotend.example.",
            "bad space.example",
            "sub.domain-1.co.uk"
        ]);
        Assert.Equal(["alpha.example.com", "beta.example.org", "sub.domain-1.co.uk"], DcRoutes.ParseCfDomains(content));
        Assert.Empty(DcRoutes.ParseCfDomains("# only comments\n  \n127.0.0.1\n"));

        var many = string.Join('\n', Enumerable.Range(1, 150).Select(i => $"d{i}.example.com"));
        var capped = DcRoutes.ParseCfDomains(many);
        Assert.Equal(128, capped.Length);
        Assert.Equal("d1.example.com", capped[0]);
        Assert.Equal("d128.example.com", capped[^1]);
    }
    [Fact]
    public async Task DynamicCfDomainsRouteCfProxyAndRespectExplicitOptionsPrecedence()
    {
        var fetchCalls = 0;
        using var catalog = new CfDomainCatalog(_ =>
        {
            Interlocked.Increment(ref fetchCalls);
            return Task.FromResult("# dynamic\ndyn1.example\ndyn2.example\n");
        });
        var seen = new List<RouteTarget>();
        await using var connector = new UpstreamConnector((target, _, _, _) =>
        {
            seen.Add(target);
            return Task.FromResult<IUpstream>(new NullUpstream(target.Kind));
        }, shuffle: _ => { }, cfDomainCatalog: catalog);

        var dynamicOptions = CfOnly(new() { Http2Media = false });
        await using var dynamicResult = await connector.ConnectAsync(Hello(4), dynamicOptions, Ct);
        Assert.Equal("CfProxy", dynamicResult.Route);
        Assert.Single(seen);
        Assert.Equal("kws4.dyn1.example", seen[0].Host);
        Assert.Equal("dyn1.example", seen[0].Domain);
        Assert.Equal(1, fetchCalls);
        // Per-instance catalog must not mutate static DcRoutes.DefaultCfDomains across tests.
        Assert.Equal(DcRoutes.FallbackCfDomains, DcRoutes.DefaultCfDomains);

        seen.Clear();
        using var unusedCatalog = new CfDomainCatalog(_ =>
        {
            Interlocked.Increment(ref fetchCalls);
            return Task.FromResult("should-not-fetch.example\n");
        });
        await using var explicitConnector = new UpstreamConnector((target, _, _, _) =>
        {
            seen.Add(target);
            return Task.FromResult<IUpstream>(new NullUpstream(target.Kind));
        }, shuffle: _ => { }, cfDomainCatalog: unusedCatalog);

        await using var explicitResult = await explicitConnector.ConnectAsync(
            Hello(2), CfOnly(new() { CfDomains = ["explicit.example"], Http2Media = false }), Ct);
        Assert.Equal("kws2.explicit.example", seen[0].Host);
        Assert.Equal(1, fetchCalls);

        // Disabled CfProxy or test DC must never trigger CF domain fetching.
        await Assert.ThrowsAsync<UpstreamConnectionException>(() =>
            explicitConnector.ConnectAsync(Hello(2, test: true), CfOnly(new() { Http2Media = false }), Ct));
        await Assert.ThrowsAsync<UpstreamConnectionException>(() =>
            explicitConnector.ConnectAsync(Hello(2), new TelegramProxyOptions { DcOverrides = [], CfProxy = false, DirectTcp = false }, Ct));
        Assert.Equal(1, fetchCalls);
    }
    [Fact]
    public async Task CfDomainCatalogCachesWithTtlAndCoalescesConcurrentRefreshes()
    {
        var now = DateTimeOffset.Parse("2026-12-14T12:00:00Z");
        var fetchCalls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var catalog = new CfDomainCatalog(
            async ct =>
            {
                var call = Interlocked.Increment(ref fetchCalls);
                await gate.Task.WaitAsync(ct);
                return call == 1 ? "first.example\n" : "second.example\n";
            },
            ttl: TimeSpan.FromHours(1),
            clock: () => now);

        var pending = Enumerable.Range(0, 8).Select(_ => catalog.GetDomainsAsync(Ct)).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(pending);
        Assert.Equal(1, fetchCalls);
        Assert.All(results, r => Assert.Equal(["first.example"], r));

        now = now.AddMinutes(30);
        Assert.Equal(["first.example"], await catalog.GetDomainsAsync(Ct));
        Assert.Equal(1, fetchCalls);

        now = now.AddMinutes(31);
        Assert.Equal(["second.example"], await catalog.GetDomainsAsync(Ct));
        Assert.Equal(2, fetchCalls);
    }
    [Fact]
    public async Task CfDomainCatalogFallsBackOnErrorsTimeoutsHttpFailuresOversizedPayloadsAndInsecureUrls()
    {
        using var networkError = new CfDomainCatalog(_ => throw new HttpRequestException("offline"));
        Assert.Equal(DcRoutes.FallbackCfDomains, await networkError.GetDomainsAsync(Ct));

        using var timeoutCatalog = new CfDomainCatalog(
            async ct => { await Task.Delay(TimeSpan.FromSeconds(5), ct); return "late.example\n"; },
            timeout: TimeSpan.FromMilliseconds(50));
        Assert.Equal(DcRoutes.FallbackCfDomains, await timeoutCatalog.GetDomainsAsync(Ct));

        using var emptyPayload = new CfDomainCatalog(_ => Task.FromResult("# empty\n\n127.0.0.1\n"));
        Assert.Equal(DcRoutes.FallbackCfDomains, await emptyPayload.GetDomainsAsync(Ct));

        using var httpErrorHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var httpErrorCatalog = new CfDomainCatalog(source: "https://example.test/domains.txt", httpHandler: httpErrorHandler);
        Assert.Equal(DcRoutes.FallbackCfDomains, await httpErrorCatalog.GetDomainsAsync(Ct));

        using var oversizedHandler = new StubHttpMessageHandler(_ =>
        {
            var huge = new string('a', CfDomainCatalog.MaxPayloadBytes + 128);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(huge))) };
        });
        using var oversizedCatalog = new CfDomainCatalog(source: "https://example.test/huge.txt", httpHandler: oversizedHandler);
        Assert.Equal(DcRoutes.FallbackCfDomains, await oversizedCatalog.GetDomainsAsync(Ct));

        using var insecureSchemeCatalog = new CfDomainCatalog(source: "http://insecure.example/domains.txt");
        Assert.Equal(DcRoutes.FallbackCfDomains, await insecureSchemeCatalog.GetDomainsAsync(Ct));

        using var insecureRedirectHandler = new StubHttpMessageHandler(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("http://downgrade.example/domains.txt");
            return redirect;
        });
        using var insecureRedirectCatalog = new CfDomainCatalog(source: "https://example.test/start.txt", httpHandler: insecureRedirectHandler);
        Assert.Equal(DcRoutes.FallbackCfDomains, await insecureRedirectCatalog.GetDomainsAsync(Ct));

        using var validRedirectHandler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/start.txt")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://cdn.example.test/final.txt");
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("redirected.example\n", Encoding.UTF8, "text/plain")
            };
        });
        using var validRedirectCatalog = new CfDomainCatalog(source: "https://example.test/start.txt", httpHandler: validRedirectHandler);
        Assert.Equal(["redirected.example"], await validRedirectCatalog.GetDomainsAsync(Ct));
    }
    [Fact]
    public async Task CfDomainCatalogLoadsFromConfigurableLocalFileAndEnvironmentOverride()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"cf-domains-{Guid.NewGuid():N}.txt");
        var previous = Environment.GetEnvironmentVariable("ZAPRET_CF_DOMAINS_URL");
        try
        {
            await File.WriteAllTextAsync(tempFile, "# local override\nlocal-cf.example\n", Ct);
            Environment.SetEnvironmentVariable("ZAPRET_CF_DOMAINS_URL", tempFile);

            using var catalog = new CfDomainCatalog();
            var seen = new List<RouteTarget>();
            await using var connector = new UpstreamConnector((target, _, _, _) =>
            {
                seen.Add(target);
                return Task.FromResult<IUpstream>(new NullUpstream(target.Kind));
            }, shuffle: _ => { }, cfDomainCatalog: catalog);

            await using var result = await connector.ConnectAsync(Hello(1), CfOnly(new() { Http2Media = false }), Ct);
            Assert.Equal("CfProxy", result.Route);
            Assert.Equal("kws1.local-cf.example", seen[0].Host);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZAPRET_CF_DOMAINS_URL", previous);
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
    [Fact]
    public async Task CfDomainCatalogRejectsOversizedLocalFileAndFallsBackToBuiltInDomains()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"cf-domains-oversized-{Guid.NewGuid():N}.txt");
        try
        {
            const string line = "oversized.example.com\n";
            var repeats = (CfDomainCatalog.MaxPayloadBytes / Encoding.UTF8.GetByteCount(line)) + 16;
            await File.WriteAllTextAsync(tempFile, string.Concat(Enumerable.Repeat(line, repeats)), Ct);
            Assert.True(new FileInfo(tempFile).Length > CfDomainCatalog.MaxPayloadBytes);

            using var catalog = new CfDomainCatalog(source: tempFile);
            Assert.Equal(DcRoutes.FallbackCfDomains, await catalog.GetDomainsAsync(Ct));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
    [Fact]
    public async Task CfDomainCatalogDecodesFlowsealUpstreamDomainsAndLeavesCustomComDomainsPlaintext()
    {
        const string flowsealPayload = """
            virkgj.com
            vmmzovy.com
            mkuosckvso.com
            zaewayzmplad.com
            twdmbzcm.com
            awzwsldi.com
            clngqrflngqin.com
            tjacxbqtj.com
            bxaxtxmrw.com
            dmohrsgmohcrwb.com
            vwbmtmoi.com
            khgrre.com
            ulihssf.com
            tmhqsdqmfpmk.com
            xwuwoqbm.com
            orgcnunpj.com
            zhkuldz.com
            zypoljnslxa.com
            efabnxaowuzs.com
            zaftuzsftqdq.com
            """;
        Assert.Equal(DcRoutes.FallbackCfDomains, DcRoutes.ParseCfDomains(flowsealPayload, decodeFlowseal: true));

        using var flowsealHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("virkgj.com\nvmmzovy.com\nmkuosckvso.com\nplain-direct.co.uk\n", Encoding.UTF8, "text/plain")
        });
        using var flowsealCatalog = new CfDomainCatalog(source: DcRoutes.DefaultCfDomainsUrl, httpHandler: flowsealHandler);
        Assert.Equal(["pclead.co.uk", "offshor.co.uk", "cakeisalie.co.uk", "plain-direct.co.uk"], await flowsealCatalog.GetDomainsAsync(Ct));

        using var tooFewHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("virkgj.com\nvmmzovy.com\n", Encoding.UTF8, "text/plain")
        });
        using var tooFewCatalog = new CfDomainCatalog(source: DcRoutes.DefaultCfDomainsUrl, httpHandler: tooFewHandler);
        Assert.Equal(DcRoutes.FallbackCfDomains, await tooFewCatalog.GetDomainsAsync(Ct));

        using var customHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("custom-proxy.com\n", Encoding.UTF8, "text/plain")
        });
        using var customCatalog = new CfDomainCatalog(source: "https://example.test/cfproxy-domains.txt", httpHandler: customHandler);
        Assert.Equal(["custom-proxy.com"], await customCatalog.GetDomainsAsync(Ct));
    }
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
    private static TelegramProxyOptions CfOnly(TelegramProxyOptions options) =>
        options with { WorkerDomains = [], DcOverrides = [], CfProxy = true, DirectTcp = false };
    internal sealed class NullUpstream(string route = "TCP") : IUpstream
    { public string Route => route; public bool Plaintext => false; public ValueTask SendAsync(ReadOnlyMemory<byte> data,CancellationToken ct) => ValueTask.CompletedTask; public ValueTask<int> ReceiveAsync(Memory<byte> data,CancellationToken ct) => ValueTask.FromResult(0); public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
}
