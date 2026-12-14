using Zapret.Core;
using Zapret.Infrastructure;

namespace Zapret.Core.Tests;

public sealed class ServiceManagerTests
{
    [Fact]
    public async Task StoppingServiceAlsoUnloadsItsNetworkDriver()
    {
        using var fixture = new Fixture();
        await fixture.Manager.StopAsync();
        Assert.Equal("Stopped", fixture.System.State);
        Assert.Equal(new[] { "stop WinDivert", "delete WinDivert" }, fixture.Drivers.Commands);
    }

    [Fact]
    public async Task FailedServiceStopDoesNotUnloadTheDriver()
    {
        using var fixture = new Fixture();
        fixture.System.StopCode = 5;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.StopAsync());
        Assert.Equal("Running", fixture.System.State);
        Assert.Empty(fixture.Drivers.Commands);
    }

    [Fact]
    public async Task RepeatedStopCanCleanUpADriverLeftByAnAlreadyStoppedService()
    {
        using var fixture = new Fixture();
        fixture.System.State = "Stopped";
        await fixture.Manager.StopAsync();
        await fixture.Manager.StopAsync();
        Assert.Equal(new[] { "stop WinDivert", "delete WinDivert" }, fixture.Drivers.Commands);
    }

    [Fact]
    public async Task UpdatedArgumentsAndStrategyAreUsedOnTheNextServiceStart()
    {
        using var fixture = new Fixture();
        await fixture.Manager.UpdateStrategyAsync(fixture.Strategy);
        await fixture.Manager.RestartAsync();
        Assert.EndsWith("\"--wf-tcp=80,4000\" \"--filter-udp=6000\"", fixture.System.RunningImagePath);
        Assert.Equal("general (ALT)", fixture.System.StrategyName);
        Assert.False(await fixture.Manager.GetAutoStartAsync());
    }

    [Theory]
    [InlineData("install")]
    [InlineData("start")]
    [InlineData("restart")]
    public async Task ExistingWinwsBlocksServiceLaunch(string action)
    {
        using var fixture = new Fixture();
        fixture.System.State = action == "install" ? "NotInstalled" : "Stopped";
        fixture.System.HasConflictingWinwsProcesses = true;
        var previous = fixture.System.State;
        await Assert.ThrowsAsync<InvalidOperationException>(() => action switch
        {
            "install" => fixture.Manager.InstallAsync(fixture.Strategy),
            "start" => fixture.Manager.StartAsync(),
            _ => fixture.Manager.RestartAsync()
        });
        Assert.Equal(previous, fixture.System.State);
        Assert.Null(fixture.System.RunningImagePath);
        Assert.Null(fixture.System.ConfiguredImagePath);
    }

    [Fact]
    public async Task FailedConfigurationKeepsThePreviousStrategyMetadata()
    {
        using var fixture = new Fixture();
        fixture.System.ConfigError = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.UpdateStrategyAsync(fixture.Strategy));
        Assert.Equal("general", fixture.System.StrategyName);
        Assert.Null(fixture.System.ConfiguredImagePath);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("start")]
    [InlineData("restart")]
    public async Task SecondWinwsIsRejectedBeforeMutatingARunningService(string action)
    {
        using var fixture = new Fixture();
        fixture.System.HasConflictingWinwsProcesses = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => action switch
        {
            "update" => fixture.Manager.UpdateStrategyAsync(fixture.Strategy),
            "start" => fixture.Manager.StartAsync(),
            _ => fixture.Manager.RestartAsync()
        });
        Assert.Equal("Running", fixture.System.State);
        Assert.Equal("general", fixture.System.StrategyName);
        Assert.Null(fixture.System.ConfiguredImagePath);
    }

    [Fact]
    public async Task InstallRollsBackServiceCreationWhenStartFails()
    {
        using var fixture = new Fixture();
        fixture.System.State = "NotInstalled";
        fixture.System.StartCode = 5;

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.InstallAsync(fixture.Strategy));

        Assert.Equal("NotInstalled", fixture.System.State);
        Assert.Contains(fixture.System.Commands, args => args is ["create", "zapret", ..]);
        Assert.Contains(fixture.System.Commands, args => args is ["delete", "zapret"]);
    }

    [Fact]
    public async Task InstallRollsBackServiceCreationWithUncancelledTokenWhenCancelledDuringStart()
    {
        using var fixture = new Fixture();
        fixture.System.State = "NotInstalled";
        using var cts = new CancellationTokenSource();
        CancellationToken? deleteToken = null;
        fixture.System.OnRun = (args, ct) =>
        {
            if (args[0] == "start")
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            if (args[0] == "delete") deleteToken = ct;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Manager.InstallAsync(fixture.Strategy, cts.Token));

        Assert.Equal("NotInstalled", fixture.System.State);
        Assert.NotNull(deleteToken);
        Assert.False(deleteToken.Value.CanBeCanceled);
        Assert.Contains(fixture.System.Commands, args => args is ["delete", "zapret"]);
    }

    [Theory]
    [InlineData("description")]
    [InlineData("metadata")]
    public async Task InstallRollsBackServiceCreationWhenPostCreateStepFails(string step)
    {
        using var fixture = new Fixture();
        fixture.System.State = "NotInstalled";
        if (step == "description") fixture.System.DescriptionCode = 5;
        else fixture.System.ThrowOnSetStrategyName = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.InstallAsync(fixture.Strategy));

        Assert.Equal("NotInstalled", fixture.System.State);
        Assert.Contains(fixture.System.Commands, args => args is ["delete", "zapret"]);
    }

    [Fact]
    public async Task InstallThrowsAggregateExceptionWhenRollbackDeleteFails()
    {
        using var fixture = new Fixture();
        fixture.System.State = "NotInstalled";
        fixture.System.StartCode = 5;
        fixture.System.DeleteCode = 5;

        var error = await Assert.ThrowsAsync<AggregateException>(() => fixture.Manager.InstallAsync(fixture.Strategy));

        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.All(error.InnerExceptions, inner => Assert.IsType<InvalidOperationException>(inner));
    }

    [Theory]
    [InlineData(1060)]
    [InlineData(1072)]
    public async Task InstallTreatsAlreadyDeletedRollbackCodesAsSuccess(int deleteCode)
    {
        using var fixture = new Fixture();
        fixture.System.State = "NotInstalled";
        fixture.System.StartCode = 5;
        fixture.System.DeleteCode = deleteCode;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.InstallAsync(fixture.Strategy));
        Assert.Contains("запустить службу", error.Message);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "ZapretService-tests-" + Guid.NewGuid().ToString("N"));
        public ServiceSystem System { get; } = new();
        public DriverTestSystem Drivers { get; } = new();
        public ScServiceManager Manager { get; }
        public ZapretStrategy Strategy { get; }
        public Fixture()
        {
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            File.WriteAllText(Path.Combine(root, "bin", "winws.exe"), "unused fixture");
            Drivers.ServiceStatus = () => System.State;
            Drivers.BeforeCommand = _ => Assert.Equal("Stopped", System.State);
            Manager = new(new ZapretDistribution(root), new Privilege(), System, Drivers.Driver);
            Strategy = new("general (alt)", "general (ALT)", "General (ALT)", "general (ALT).bat",
                ["--wf-tcp=80,4000", "--filter-udp=6000"], "", false, false, false);
        }
        public void Dispose() => Directory.Delete(root, recursive: true);
    }

    private sealed class Privilege : IPrivilegeService
    {
        public bool IsAdministrator => true;
        public void RestartElevated() => throw new NotSupportedException();
    }

    private sealed class ServiceSystem : IZapretServiceSystem
    {
        public List<string[]> Commands { get; } = [];
        public string State { get; set; } = "Running";
        public bool HasConflictingWinwsProcesses { get; set; }
        public bool ConfigError { get; set; }
        public int StopCode { get; set; }
        public int DescriptionCode { get; set; }
        public int StartCode { get; set; }
        public int DeleteCode { get; set; }
        public bool ThrowOnSetStrategyName { get; set; }
        public Action<string[], CancellationToken>? OnRun { get; set; }
        public string StrategyName { get; private set; } = "general";
        public string? ConfiguredImagePath { get; private set; }
        public string? RunningImagePath { get; private set; }
        public Task<string> GetStatusAsync(CancellationToken cancellationToken) => Task.FromResult(State);
        public Task<bool> GetAutoStartAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        public void SetStrategyName(string strategyName)
        {
            if (ThrowOnSetStrategyName) throw new InvalidOperationException("Registry write failed");
            StrategyName = strategyName;
        }
        public Task<(int Code, string Output)> RunAsync(string[] args, CancellationToken cancellationToken)
        {
            Commands.Add(args);
            OnRun?.Invoke(args, cancellationToken);
            if (args[0] == "stop" && StopCode != 0) return Task.FromResult((StopCode, "Access denied"));
            if (args[0] == "description" && DescriptionCode != 0) return Task.FromResult((DescriptionCode, "Description failed"));
            if (args[0] == "start" && StartCode != 0) return Task.FromResult((StartCode, "Start failed"));
            if (args[0] == "delete")
            {
                if (DeleteCode != 0) return Task.FromResult((DeleteCode, "Delete failed"));
                State = "NotInstalled";
                return Task.FromResult((0, ""));
            }
            var binPath = Array.IndexOf(args, "binPath=");
            if (args[0] == "config" && ConfigError) return Task.FromResult((5, "Access denied"));
            if (binPath >= 0) ConfiguredImagePath = args[binPath + 1];
            if (args[0] == "start") { State = "Running"; RunningImagePath = ConfiguredImagePath; }
            if (args[0] == "stop") State = "Stopped";
            if (args[0] == "create") State = "Stopped";
            return Task.FromResult((0, ""));
        }
    }
}
