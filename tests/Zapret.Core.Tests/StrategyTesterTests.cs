using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Zapret.Core;
using Zapret.Infrastructure;

namespace Zapret.Core.Tests;

public sealed class StrategyTesterTests
{
    [Fact]
    public async Task RunAsyncThrowsWhenStrategiesAreEmptyWithoutTouchingIpSet()
    {
        using var fixture = new Fixture();
        File.Delete(Path.Combine(fixture.Root, "general.bat"));
        var tester = fixture.CreateTester(new FakeProbe());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tester.RunAsync(new InlineProgress<string>(_ => { }), new InlineProgress<StrategyCheckProgress>(_ => { })));

        Assert.Contains("general*.bat", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(fixture.Original, await File.ReadAllBytesAsync(fixture.IpSet));
    }

    [Fact]
    public async Task RunAsyncThrowsWhenNotAdministrator()
    {
        using var fixture = new Fixture();
        var tester = fixture.CreateTester(new FakeProbe(), isAdmin: false);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            tester.RunAsync(new InlineProgress<string>(_ => { }), new InlineProgress<StrategyCheckProgress>(_ => { })));
    }

    [Fact]
    public async Task RunAsyncThrowsWhenServiceIsInstalled()
    {
        using var fixture = new Fixture();
        var tester = fixture.CreateTester(new FakeProbe(), serviceStatus: "Running");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tester.RunAsync(new InlineProgress<string>(_ => { }), new InlineProgress<StrategyCheckProgress>(_ => { })));
    }

    [Fact]
    public async Task RunAsyncThrowsWhenEngineIsRunning()
    {
        using var fixture = new Fixture();
        var tester = fixture.CreateTester(new FakeProbe(), processState: ZapretRunState.Running);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tester.RunAsync(new InlineProgress<string>(_ => { }), new InlineProgress<StrategyCheckProgress>(_ => { })));
    }

    [Fact]
    public async Task RunAsyncRejectsConcurrentRun()
    {
        using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new FakeProbe((_, _, _, ct) =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct).ContinueWith(_ =>
                (IReadOnlyList<TargetProbeResult>)[new("T", true, [new("HTTP", TargetCheckStatus.Ok)], "1 ms", true, true)],
                TaskScheduler.Default);
        });
        var tester = fixture.CreateTester(probe);

        var first = tester.RunAsync(new InlineProgress<string>(_ => { }), new InlineProgress<StrategyCheckProgress>(_ => { }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tester.RunAsync(new InlineProgress<string>(_ => { }), new InlineProgress<StrategyCheckProgress>(_ => { })));

        release.TrySetResult();
        await first;
    }

    [Fact]
    public async Task RecoveryRestoresTheExactBytesAndRemovesTheInterruptionMarker()
    {
        using var fixture = new Fixture();
        await fixture.InterruptAsync();
        var tester = fixture.CreateTester(new FakeProbe());

        await tester.RecoverInterruptedTestAsync();

        Assert.Equal(fixture.Original, await File.ReadAllBytesAsync(fixture.IpSet));
        Assert.False(File.Exists(fixture.Flag));
        Assert.False(File.Exists(fixture.Backup));

        await tester.RecoverInterruptedTestAsync();
        Assert.Equal(fixture.Original, await File.ReadAllBytesAsync(fixture.IpSet));
    }

    [Fact]
    public async Task MissingBackupCanBeResolvedOnlyAfterAValidIpSetWasRestored()
    {
        using var fixture = new Fixture();
        await fixture.InterruptAsync();
        File.Delete(fixture.Backup);
        var tester = fixture.CreateTester(new FakeProbe());

        await File.WriteAllTextAsync(fixture.IpSet, "not an IP address");
        await Assert.ThrowsAsync<InvalidDataException>(() => ((IStrategyTester)tester).ConfirmRestoredIpSetAsync());
        Assert.True(File.Exists(fixture.Flag));

        await File.WriteAllTextAsync(fixture.IpSet, "# restored\n1.2.3.0/24\n");
        await ((IStrategyTester)tester).ConfirmRestoredIpSetAsync();
        Assert.False(File.Exists(fixture.Flag));

        await tester.RecoverInterruptedTestAsync();
        Assert.Equal("# restored\n1.2.3.0/24\n", await File.ReadAllTextAsync(fixture.IpSet));
    }

    [Fact]
    public async Task MissingBackupPreservesTheMarkerAndReportsRecoveryFailure()
    {
        using var fixture = new Fixture();
        await fixture.InterruptAsync();
        File.Delete(fixture.Backup);
        var tester = fixture.CreateTester(new FakeProbe());

        await Assert.ThrowsAsync<InterruptedTestRecoveryException>(() => tester.RecoverInterruptedTestAsync());
        Assert.True(File.Exists(fixture.Flag));
        Assert.Empty(await File.ReadAllBytesAsync(fixture.IpSet));
    }

    [Fact]
    public async Task RunAsyncParsesTargetsTxtAndOverwritesDuplicatesPreservingOrder()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "utils", "targets.txt"), """
            # comment line
            FirstTarget = "https://old.example/a"
            PingOnly = "PING: 1.1.1.1"
            FirstTarget = "https://updated.example/path"
            """);
        IReadOnlyList<StrategyTarget>? captured = null;
        var probe = new FakeProbe((_, targets, _, _) =>
        {
            captured = targets;
            return Task.FromResult<IReadOnlyList<TargetProbeResult>>(
                [.. targets.Select(t => new TargetProbeResult(t.Name, t.Url is not null, [], "1 ms", true, true))]);
        });
        var tester = fixture.CreateTester(probe);

        await tester.RunAsync(new InlineProgress<string>(_ => { }), new InlineProgress<StrategyCheckProgress>(_ => { }));

        Assert.NotNull(captured);
        Assert.Equal(2, captured!.Count);
        Assert.Equal("FirstTarget", captured[0].Name);
        Assert.Equal("https://updated.example/path", captured[0].Url);
        Assert.Equal("updated.example", captured[0].PingTarget);
        Assert.Equal("PingOnly", captured[1].Name);
        Assert.Null(captured[1].Url);
        Assert.Equal("1.1.1.1", captured[1].PingTarget);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsyncFallsBackTo17DefaultTargetsWhenTargetsTxtMissingOrEmpty(bool createEmptyFile)
    {
        using var fixture = new Fixture();
        if (createEmptyFile)
            await File.WriteAllTextAsync(Path.Combine(fixture.Root, "utils", "targets.txt"), "# only comments\n\n");

        IReadOnlyList<StrategyTarget>? captured = null;
        var probe = new FakeProbe((_, targets, _, _) =>
        {
            captured = targets;
            return Task.FromResult<IReadOnlyList<TargetProbeResult>>(
                [.. targets.Select(t => new TargetProbeResult(t.Name, t.Url is not null, [], "Timeout", false, true))]);
        });
        var tester = fixture.CreateTester(probe);

        await tester.RunAsync(new InlineProgress<string>(_ => { }), new InlineProgress<StrategyCheckProgress>(_ => { }));

        Assert.NotNull(captured);
        Assert.Equal(17, captured!.Count);
        Assert.Equal(12, captured.Count(t => t.Url is not null));
        Assert.Equal(5, captured.Count(t => t.Url is null));
    }

    [Fact]
    public async Task RunAsyncWritesReportFileAndEmitsExpectedProgressLines()
    {
        using var fixture = new Fixture();
        var probe = new FakeProbe((_, targets, _, _) =>
            Task.FromResult<IReadOnlyList<TargetProbeResult>>(
                [new(targets[0].Name, true, [new("HTTP", TargetCheckStatus.Ok), new("TLS1.2", TargetCheckStatus.Ok)], "5 ms", true, true)]));
        var tester = fixture.CreateTester(probe);
        var output = new List<string>();

        var result = await tester.RunAsync(new InlineProgress<string>(output.Add), new InlineProgress<StrategyCheckProgress>(_ => { }));

        Assert.False(result.Cancelled);
        Assert.Equal("general.bat", result.BestStrategy);
        Assert.False(string.IsNullOrWhiteSpace(result.ResultFile));
        Assert.True(File.Exists(result.ResultFile));
        Assert.Contains(output, line => line.Contains("Starting config", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(output, line => line.Contains("All tests finished.", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(output, line => line.Contains("Best config: general.bat", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(output, line => line.StartsWith("Results saved to ", StringComparison.OrdinalIgnoreCase));

        var report = await File.ReadAllTextAsync(result.ResultFile);
        Assert.Contains("Config: general.bat (Type: standard)", report, StringComparison.Ordinal);
        Assert.Contains("=== ANALYTICS ===", report, StringComparison.Ordinal);
        Assert.Contains("Best strategy: general.bat", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task NativeStrategyTargetProbeTreatsAnyHttpStatusAsOkAndDisablesKeepAlive(int statusCode)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var remotePorts = new List<int>();
        var requestMethods = new List<string>();
        var connectionHeaders = new List<string?>();

        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                remotePorts.Add(((IPEndPoint)client.Client.RemoteEndPoint!).Port);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync();
                requestMethods.Add(requestLine?.Split(' ')[0] ?? "");
                string? conn = null;
                while (await reader.ReadLineAsync() is { Length: > 0 } header)
                {
                    if (header.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase))
                        conn = header["Connection:".Length..].Trim();
                }
                connectionHeaders.Add(conn);

                var response = $"HTTP/1.1 {statusCode} Status\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                await stream.FlushAsync();
            }
        });

        using var httpClient = NativeStrategyTargetProbe.CreateHttpClient(SslProtocols.None);
        var url = $"http://127.0.0.1:{port}/check";
        var first = await NativeStrategyTargetProbe.ProbeHttpAsync(
            httpClient, url, HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, CancellationToken.None);
        var second = await NativeStrategyTargetProbe.ProbeHttpAsync(
            httpClient, url, HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, CancellationToken.None);

        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TargetCheckStatus.Ok, first);
        Assert.Equal(TargetCheckStatus.Ok, second);
        Assert.Equal(["HEAD", "HEAD"], requestMethods);
        Assert.Equal(["close", "close"], connectionHeaders);
        Assert.NotEqual(remotePorts[0], remotePorts[1]);
    }

    [Theory]
    [InlineData("http://:80")]
    [InlineData("https://bad host/")]
    [InlineData("not-a-valid-url")]
    [InlineData("ftp://example.com")]
    public async Task NativeStrategyTargetProbeReturnsErrorForMalformedUrlWithoutThrowing(string malformedUrl)
    {
        using var httpClient = NativeStrategyTargetProbe.CreateHttpClient(SslProtocols.None);
        var status = await NativeStrategyTargetProbe.ProbeHttpAsync(
            httpClient, malformedUrl, HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, CancellationToken.None);

        Assert.Equal(TargetCheckStatus.Error, status);
    }

    [Fact]
    public void NativeStrategyTargetProbeClassifiesExceptionsCorrectly()
    {
        Assert.Equal(TargetCheckStatus.Unsupported, NativeStrategyTargetProbe.ClassifyException(new NotSupportedException()));
        Assert.Equal(TargetCheckStatus.Unsupported, NativeStrategyTargetProbe.ClassifyException(new PlatformNotSupportedException()));
        Assert.Equal(TargetCheckStatus.Ssl, NativeStrategyTargetProbe.ClassifyException(new AuthenticationException("TLS failed")));
        Assert.Equal(TargetCheckStatus.Ssl, NativeStrategyTargetProbe.ClassifyException(
            new HttpRequestException(HttpRequestError.SecureConnectionError, "SSL error", null, null)));
        Assert.Equal(TargetCheckStatus.Error, NativeStrategyTargetProbe.ClassifyException(
            new HttpRequestException(HttpRequestError.ConnectionError, "Refused", null, null)));
    }

    [Fact]
    public async Task ProcessOutputReaderReadsLargeStdoutAndStderrConcurrentlyWithoutDeadlock()
    {
        if (!OperatingSystem.IsWindows()) return;

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        const string script = """
            $errChunk = ('E' * 250)
            $outChunk = ('O' * 250)
            for ($i = 0; $i -lt 600; $i++) {
                [Console]::Error.WriteLine("$i-$errChunk")
                [Console]::Out.WriteLine("$i-$outChunk")
            }
            """;
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", script })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start)!;
        try
        {
            var result = await ProcessOutputReader.ReadToEndAsync(process, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(0, result.ExitCode);
            Assert.True(result.StandardOutput.Length > 128 * 1024, $"Expected >128KB stdout, got {result.StandardOutput.Length}");
            Assert.True(result.StandardError.Length > 128 * 1024, $"Expected >128KB stderr, got {result.StandardError.Length}");
            Assert.Contains("599-OOO", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("599-EEE", result.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ZapretTester-tests-" + Guid.NewGuid().ToString("N"));
        public string IpSet => Path.Combine(Root, "lists", "ipset-all.txt");
        public string Backup => Path.Combine(Root, "lists", "ipset-all.test-backup.txt");
        public string Flag => Path.Combine(Root, "ipset_switched.flag");
        public byte[] Original { get; } = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("1.2.3.0/24\r\n")];
        public ZapretDistribution Distribution { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Path.Combine(Root, "lists"));
            Directory.CreateDirectory(Path.Combine(Root, "utils"));
            File.WriteAllBytes(IpSet, Original);
            File.WriteAllText(Path.Combine(Root, "general.bat"), "start \"test\" /min \"%BIN%winws.exe\" --wf-tcp=80");
            Distribution = new ZapretDistribution(Root);
        }

        public NativeStrategyTester CreateTester(
            IStrategyTargetProbe probe,
            bool isAdmin = true,
            string serviceStatus = "NotInstalled",
            ZapretRunState processState = ZapretRunState.Stopped) =>
            new(Distribution, new NoService(serviceStatus), new NoProcess(processState), new Privilege(isAdmin),
                new BatStrategyProvider(Distribution), probe);

        public async Task InterruptAsync()
        {
            await File.WriteAllBytesAsync(Backup, Original);
            await File.WriteAllTextAsync(IpSet, "");
            await File.WriteAllTextAsync(Flag, "");
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class FakeProbe(
        Func<ZapretStrategy, IReadOnlyList<StrategyTarget>, int, CancellationToken, Task<IReadOnlyList<TargetProbeResult>>>? handler = null)
        : IStrategyTargetProbe
    {
        public Task<IReadOnlyList<TargetProbeResult>> ProbeAllAsync(
            ZapretStrategy strategy, IReadOnlyList<StrategyTarget> targets, int maxParallel, CancellationToken cancellationToken) =>
            handler is not null
                ? handler(strategy, targets, maxParallel, cancellationToken)
                : Task.FromResult<IReadOnlyList<TargetProbeResult>>([]);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class Privilege(bool isAdmin = true) : IPrivilegeService
    {
        public bool IsAdministrator => isAdmin;
        public void RestartElevated() => throw new NotSupportedException();
    }

    private sealed class NoService(string status = "NotInstalled") : IServiceManager
    {
        public Task<string> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(status);
        public Task<bool> GetAutoStartAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task InstallAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateStrategyAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StopAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RestartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAutoStartAsync(bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class NoProcess(ZapretRunState state = ZapretRunState.Stopped) : IZapretProcessManager
    {
        public event Action<string, string>? OutputReceived { add { } remove { } }
        public Task<ZapretStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ZapretStatus(state, null, null, null, "Stopped", "NotInstalled"));
        public Task<bool> StopOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<ZapretStatus> StartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => GetStatusAsync(cancellationToken);
        public Task<ZapretStatus> StopAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ZapretStatus> RestartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
