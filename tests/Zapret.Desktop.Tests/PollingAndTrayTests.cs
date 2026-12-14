using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Zapret.Core;

namespace Zapret.Desktop.Tests;

public sealed class PollingAndTrayTests
{
    [AvaloniaFact]
    public async Task StatusTimerStopsWhenHiddenToTrayAndRefreshesWithoutBusyOnShow()
    {
        var filters = new CountingFilterService();
        using var app = new TestApplication(filterService: filters);
        var settings = new DesktopSettings
        {
            StartWithWindows = true,
            StartInTray = true,
            MinimizeToTray = true,
            CheckUpdates = false,
            CheckConnectionAfterStart = false
        };
        await app.Settings.SaveAsync(settings, TestContext.Current.CancellationToken);

        var window = new MainWindow(app.ViewModel, exitApplication: () => { });
        var timer = (DispatcherTimer)typeof(MainWindow)
            .GetField("statusTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(window)!;

        try
        {
            // Autostart hidden in tray: timer must NOT start.
            await WindowStartup.StartAsync(window, settings, ["--autostart"]);
            await WaitAsync(() => app.ViewModel.Strategies.Count == 2 && !app.ViewModel.Busy);
            Assert.False(window.IsVisible);
            Assert.False(timer.IsEnabled);

            var filterReadsAfterInit = filters.IpSetCalls + filters.GameCalls;

            // Change external state while hidden, then show window from tray.
            app.Process.NormalState = ZapretRunState.External;
            var busyChanges = new List<bool>();
            app.Coordinator.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(OperationCoordinator.Busy))
                    busyChanges.Add(app.Coordinator.Busy);
            };

            window.Show();
            await WaitAsync(() => app.ViewModel.Status?.State == ZapretRunState.External);
            Assert.True(timer.IsEnabled);
            Assert.Empty(busyChanges);
            Assert.Equal(filterReadsAfterInit, filters.IpSetCalls + filters.GameCalls);

            // Hiding window back to tray stops the 5s polling timer.
            window.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible);
            Assert.False(timer.IsEnabled);
        }
        finally
        {
            await window.ExitAsync();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RefreshStatusAsyncDoesNotAcquireOperationGateOrReadFiltersOrSetBusy()
    {
        var filters = new CountingFilterService();
        using var app = new TestApplication(filterService: filters);
        await app.ViewModel.InitializeAsync();

        var ipsetReadsBefore = filters.IpSetCalls;
        var gameReadsBefore = filters.GameCalls;
        var busyToggled = false;
        app.Coordinator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OperationCoordinator.Busy))
                busyToggled = true;
        };

        // Hold operationGate externally to prove RefreshStatusAsync does not block on it.
        await app.Coordinator.WaitGateAsync(TestContext.Current.CancellationToken);
        try
        {
            app.Process.NormalState = ZapretRunState.Running;
            await app.Engine.RefreshStatusAsync().WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(ZapretRunState.Running, app.Engine.Status?.State);
            Assert.False(busyToggled);
            Assert.Equal(ipsetReadsBefore, filters.IpSetCalls);
            Assert.Equal(gameReadsBefore, filters.GameCalls);
        }
        finally
        {
            app.Coordinator.ReleaseGate();
        }
    }

    [AvaloniaFact]
    public async Task OverlappingRefreshStatusTicksAreSkippedAndStaleGenerationIsDiscarded()
    {
        var slowProcess = new SlowStatusProcessManager();
        using var app = new TestApplication(processManager: slowProcess);

        // Start a background refresh that hangs in process.GetStatusAsync() with Stopped state.
        var firstPoll = app.Engine.RefreshStatusAsync();
        await slowProcess.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Second overlapping poll while first is still running must skip immediately via WaitAsync(0).
        await app.Engine.RefreshStatusAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(1, slowProcess.Calls);

        // While first poll is in-flight, mutate engine state via StartAsync() (advancing StatusGeneration).
        slowProcess.NextState = ZapretRunState.Running;
        await app.Engine.StartAsync();
        Assert.Equal(ZapretRunState.Running, app.Engine.Status?.State);

        // Now let the stale first poll finish with Stopped: it must NOT overwrite Running!
        slowProcess.StaleResult = new(ZapretRunState.Stopped, null, null, null, "Stopped", "NotInstalled");
        slowProcess.Release.TrySetResult();
        await firstPoll;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(ZapretRunState.Running, app.Engine.Status?.State);
    }

    [AvaloniaFact]
    public async Task RefreshStatusAsyncLogsFailureOnUiThreadWhenLogsViewIsBound()
    {
        var process = new ThrowingStatusProcessManager();
        using var app = new TestApplication(processManager: process);
        await app.Settings.SaveAsync(new DesktopSettings { CheckUpdates = false, CheckConnectionAfterStart = false },
            TestContext.Current.CancellationToken);

        var window = new MainWindow(app.ViewModel, exitApplication: () => { });
        window.Show();
        try
        {
            await WaitAsync(() => app.ViewModel.Strategies.Count == 2 && !app.ViewModel.Busy);
            window.GetLogicalDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "Navigation:Логи")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            process.ShouldThrow = true;
            await app.Engine.RefreshStatusAsync();
            await WaitAsync(() => app.DiagnosticsVm.Logs.Any(l => l.Contains("probe boom", StringComparison.Ordinal)));

            var logList = window.GetLogicalDescendants().OfType<ListBox>().Single();
            Assert.Contains(app.DiagnosticsVm.FilteredLogs, l => l.Contains("probe boom", StringComparison.Ordinal));
            Assert.Contains(logList.Items.Cast<string>(), l => l.Contains("probe boom", StringComparison.Ordinal));
        }
        finally
        {
            await window.ExitAsync();
            window.Close();
        }
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Polling condition did not settle.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class CountingFilterService : IFilterService
    {
        public int GameCalls { get; private set; }
        public int IpSetCalls { get; private set; }
        public Task<GameFilterSettings> GetGameFilterAsync(CancellationToken cancellationToken = default)
        {
            GameCalls++;
            return Task.FromResult(new GameFilterSettings(GameFilterMode.Disabled, "1024-65535", "1024-65535"));
        }
        public Task<IpSetMode> GetIpSetModeAsync(CancellationToken cancellationToken = default)
        {
            IpSetCalls++;
            return Task.FromResult(IpSetMode.None);
        }
        public Task SetGameFilterAsync(GameFilterSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetIpSetModeAsync(IpSetMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetFiltersAsync(GameFilterSettings game, IpSetMode ipSet, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class SlowStatusProcessManager : IZapretProcessManager
    {
        public int Calls { get; private set; }
        public ZapretRunState NextState { get; set; } = ZapretRunState.Stopped;
        public ZapretStatus? StaleResult { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action<string, string>? OutputReceived { add { } remove { } }

        public async Task<ZapretStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            var call = ++Calls;
            if (call == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
                return StaleResult!;
            }
            return new ZapretStatus(NextState, NextState == ZapretRunState.Running ? 100 : null, null,
                NextState == ZapretRunState.Running ? "general" : null, "Stopped", "NotInstalled");
        }

        public Task<ZapretStatus> StartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default)
        {
            NextState = ZapretRunState.Running;
            return Task.FromResult(new ZapretStatus(ZapretRunState.Running, 100, DateTimeOffset.UtcNow, strategy.Id, "Running", "NotInstalled"));
        }

        public Task<ZapretStatus> StopAsync(CancellationToken cancellationToken = default)
        {
            NextState = ZapretRunState.Stopped;
            return Task.FromResult(new ZapretStatus(ZapretRunState.Stopped, null, null, null, "NotInstalled", "NotInstalled"));
        }

        public Task<bool> StopOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<ZapretStatus> RestartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => StartAsync(strategy, cancellationToken);
    }

    private sealed class ThrowingStatusProcessManager : IZapretProcessManager
    {
        public bool ShouldThrow { get; set; }
        public event Action<string, string>? OutputReceived { add { } remove { } }
        public Task<ZapretStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            ShouldThrow
                ? Task.FromException<ZapretStatus>(new IOException("probe boom"))
                : Task.FromResult(new ZapretStatus(ZapretRunState.Stopped, null, null, null, "Stopped", "NotInstalled"));
        public Task<ZapretStatus> StartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ZapretStatus(ZapretRunState.Running, 100, DateTimeOffset.UtcNow, strategy.Id, "Running", "NotInstalled"));
        public Task<ZapretStatus> StopAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ZapretStatus(ZapretRunState.Stopped, null, null, null, "NotInstalled", "NotInstalled"));
        public Task<bool> StopOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<ZapretStatus> RestartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => StartAsync(strategy, cancellationToken);
    }
}
