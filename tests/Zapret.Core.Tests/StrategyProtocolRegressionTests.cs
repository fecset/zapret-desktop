using System.Text;
using Zapret.Core;
using Zapret.Infrastructure;

namespace Zapret.Core.Tests;

public sealed class StrategyProtocolRegressionTests
{
    [Theory]
    [InlineData(0, 3, 0, 0, 1, false)]
    [InlineData(0, 0, 3, 0, 0, false)]
    [InlineData(0, 3, 0, 1, 0, true)]
    public async Task RecommendationRequiresAtLeastOneSuccessfulCheck(
        int httpOk, int httpFailed, int unsupported, int pingOk, int pingFailed, bool recommended)
    {
        using var fixture = new Fixture("general.bat");
        var probe = new FakeProbe((_, _, _, _) => Task.FromResult(BuildResults(httpOk, httpFailed, unsupported, pingOk, pingFailed)));
        var tester = fixture.CreateTester(probe);
        var checks = new List<StrategyCheckProgress>();

        var result = await tester.RunAsync(new Immediate<string>(_ => { }), new Immediate<StrategyCheckProgress>(checks.Add));

        Assert.Equal(recommended ? "general.bat" : null, result.BestStrategy);
        var completed = Assert.Single(checks, check => check.State == StrategyCheckState.Completed);
        Assert.Equal(httpOk, completed.HttpOk);
        Assert.Equal(httpFailed, completed.HttpFailed);
        Assert.Equal(unsupported, completed.Unsupported);
        Assert.Equal(pingOk, completed.PingOk);
        Assert.Equal(pingFailed, completed.PingFailed);
    }

    [Theory]
    [InlineData(2, 0, "general_alt.bat")]
    [InlineData(1, 2, "general_alt.bat")]
    [InlineData(1, 1, "general.bat")]
    public async Task RecommendationRanksCompletedHttpThenPingAndKeepsFirstTie(int secondHttp, int secondPing, string expected)
    {
        using var fixture = new Fixture("general.bat", "general_alt.bat");
        var probe = new FakeProbe((strategy, _, _, _) =>
        {
            var file = Path.GetFileName(strategy.SourceFile);
            return Task.FromResult(file == "general.bat"
                ? BuildResults(httpOk: 1, httpFailed: 0, unsupported: 0, pingOk: 1, pingFailed: 0)
                : BuildResults(httpOk: secondHttp, httpFailed: 0, unsupported: 100, pingOk: secondPing, pingFailed: 0));
        });
        var tester = fixture.CreateTester(probe);

        var result = await tester.RunAsync(new Immediate<string>(_ => { }), new Immediate<StrategyCheckProgress>(_ => { }));

        Assert.Equal(expected, result.BestStrategy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartFailureReportsFailedAndErrorAndContinuesToNextStrategy(bool allFail)
    {
        using var fixture = new Fixture("general.bat", "general_alt.bat");
        var process = new TrackingProcess(name => allFail || name == "general.bat");
        var probe = new FakeProbe((_, _, _, _) => Task.FromResult(BuildResults(3, 0, 0, 1, 0)));
        var tester = fixture.CreateTester(probe, process);
        var checks = new List<StrategyCheckProgress>();
        var output = new List<string>();

        var result = await tester.RunAsync(new Immediate<string>(output.Add), new Immediate<StrategyCheckProgress>(checks.Add));

        Assert.Contains(checks, c => c.FileName == "general.bat" && c.State == StrategyCheckState.Failed);
        Assert.Contains(output, line => line.StartsWith("[ERROR] ", StringComparison.Ordinal));

        if (allFail)
        {
            Assert.Null(result.BestStrategy);
            Assert.DoesNotContain(checks, c => c.State == StrategyCheckState.Completed);
        }
        else
        {
            Assert.Equal("general_alt.bat", result.BestStrategy);
            Assert.Contains(checks, c => c.FileName == "general_alt.bat" && c.State == StrategyCheckState.Completed);
        }
    }

    [Fact]
    public async Task CancellationAfterCompletedStrategyKeepsBestCompletedRecommendationAndRecoversIpSet()
    {
        using var fixture = new Fixture("general.bat", "general_alt.bat");
        Directory.CreateDirectory(fixture.ListsDir);
        await File.WriteAllBytesAsync(fixture.IpSet, fixture.OriginalIpSet);

        var process = new TrackingProcess(_ => false);
        using var cancellation = new CancellationTokenSource();
        var probe = new FakeProbe(async (strategy, _, _, _) =>
        {
            if (Path.GetFileName(strategy.SourceFile) == "general.bat")
            {
                await File.WriteAllBytesAsync(fixture.Backup, fixture.OriginalIpSet);
                await File.WriteAllTextAsync(fixture.IpSet, "");
                await File.WriteAllTextAsync(fixture.Flag, "");
                return BuildResults(3, 0, 0, 1, 0);
            }
            return BuildResults(0, 0, 0, 0, 0);
        });
        var tester = fixture.CreateTester(probe, process);

        var sawCompleted = false;
        var result = await tester.RunAsync(new Immediate<string>(_ => { }),
            new Immediate<StrategyCheckProgress>(check =>
            {
                if (check.State != StrategyCheckState.Completed) return;
                sawCompleted = true;
                cancellation.Cancel();
            }), cancellation.Token);

        Assert.True(sawCompleted);
        Assert.True(result.Cancelled);
        Assert.Equal("general.bat", result.BestStrategy);
        Assert.True(process.StopOwnedCalls >= 2);
        Assert.Equal(fixture.OriginalIpSet, await File.ReadAllBytesAsync(fixture.IpSet));
        Assert.False(File.Exists(fixture.Flag));
    }

    [Fact]
    public async Task CancellationDuringRunningStrategyMarksItCancelledAndStopsOwned()
    {
        using var fixture = new Fixture("general.bat", "general_alt.bat");
        var process = new TrackingProcess(_ => false);
        using var cancellation = new CancellationTokenSource();
        var probe = new FakeProbe((strategy, _, _, ct) =>
        {
            if (Path.GetFileName(strategy.SourceFile) == "general.bat")
                return Task.FromResult(BuildResults(2, 0, 0, 1, 0));

            cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<TargetProbeResult>>([]);
        });
        var tester = fixture.CreateTester(probe, process);
        var checks = new List<StrategyCheckProgress>();

        var result = await tester.RunAsync(new Immediate<string>(_ => { }),
            new Immediate<StrategyCheckProgress>(checks.Add), cancellation.Token);

        Assert.True(result.Cancelled);
        Assert.Equal("general.bat", result.BestStrategy);
        Assert.Contains(checks, c => c.FileName == "general_alt.bat" && c.State == StrategyCheckState.Cancelled);
        Assert.True(process.StopOwnedCalls >= 3);
    }

    private static IReadOnlyList<TargetProbeResult> BuildResults(
        int httpOk, int httpFailed, int unsupported, int pingOk, int pingFailed)
    {
        var list = new List<TargetProbeResult>();
        var tokens = new List<TargetCheckToken>();
        for (var i = 0; i < httpOk; i++) tokens.Add(new("HTTP", TargetCheckStatus.Ok));
        for (var i = 0; i < httpFailed; i++) tokens.Add(new("HTTP", TargetCheckStatus.Error));
        for (var i = 0; i < unsupported; i++) tokens.Add(new("TLS1.3", TargetCheckStatus.Unsupported));

        if (tokens.Count > 0)
        {
            var hasPing = pingOk > 0 || pingFailed > 0;
            list.Add(new("Target0", true, tokens, pingOk > 0 ? "1 ms" : hasPing ? "Timeout" : "n/a", pingOk > 0, hasPing));
            if (pingOk > 0) pingOk--;
            else if (pingFailed > 0) pingFailed--;
        }

        for (var i = 0; i < pingOk; i++)
            list.Add(new($"PingOk{i}", false, [], "1 ms", true, true));
        for (var i = 0; i < pingFailed; i++)
            list.Add(new($"PingFail{i}", false, [], "Timeout", false, true));

        return list;
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "Zapret-protocol-" + Guid.NewGuid().ToString("N"));
        public string ListsDir => Path.Combine(Root, "lists");
        public string IpSet => Path.Combine(ListsDir, "ipset-all.txt");
        public string Backup => Path.Combine(ListsDir, "ipset-all.test-backup.txt");
        public string Flag => Path.Combine(Root, "ipset_switched.flag");
        public byte[] OriginalIpSet { get; } = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("1.2.3.0/24\r\n")];
        public ZapretDistribution Distribution { get; }

        public Fixture(params string[] strategyFiles)
        {
            Directory.CreateDirectory(Root);
            foreach (var file in strategyFiles)
                File.WriteAllText(Path.Combine(Root, file), "start \"test\" /min \"%BIN%winws.exe\" --wf-tcp=80");
            Distribution = new ZapretDistribution(Root);
        }

        public NativeStrategyTester CreateTester(IStrategyTargetProbe probe, IZapretProcessManager? process = null) =>
            new(Distribution, new NoService(), process ?? new TrackingProcess(_ => false), new Privilege(),
                new BatStrategyProvider(Distribution), probe);

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class FakeProbe(
        Func<ZapretStrategy, IReadOnlyList<StrategyTarget>, int, CancellationToken, Task<IReadOnlyList<TargetProbeResult>>> handler)
        : IStrategyTargetProbe
    {
        public Task<IReadOnlyList<TargetProbeResult>> ProbeAllAsync(
            ZapretStrategy strategy, IReadOnlyList<StrategyTarget> targets, int maxParallel, CancellationToken cancellationToken) =>
            handler(strategy, targets, maxParallel, cancellationToken);
    }

    private sealed class Immediate<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    private sealed class Privilege : IPrivilegeService
    {
        public bool IsAdministrator => true;
        public void RestartElevated() => throw new NotSupportedException();
    }

    private sealed class NoService : IServiceManager
    {
        public Task<string> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult("NotInstalled");
        public Task<bool> GetAutoStartAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task InstallAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateStrategyAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StopAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RestartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAutoStartAsync(bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TrackingProcess(Func<string, bool> shouldFailStart) : IZapretProcessManager
    {
        public int StopOwnedCalls { get; private set; }
        public event Action<string, string>? OutputReceived { add { } remove { } }

        public Task<ZapretStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(
            new ZapretStatus(ZapretRunState.Stopped, null, null, null, "NotInstalled", "NotInstalled"));

        public Task<bool> StopOwnedAsync(CancellationToken cancellationToken = default)
        {
            StopOwnedCalls++;
            return Task.FromResult(false);
        }

        public Task<ZapretStatus> StartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default)
        {
            var fileName = Path.GetFileName(strategy.SourceFile);
            if (shouldFailStart(fileName))
                return Task.FromException<ZapretStatus>(new InvalidOperationException($"test start failed for {fileName}"));
            return GetStatusAsync(cancellationToken);
        }

        public Task<ZapretStatus> StopAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ZapretStatus> RestartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
