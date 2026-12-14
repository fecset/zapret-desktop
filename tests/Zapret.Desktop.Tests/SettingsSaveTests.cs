using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Zapret.Core;
using Zapret.Desktop;

namespace Zapret.Desktop.Tests;

public sealed class SettingsSaveTests
{
    [Fact]
    public async Task ChangingOnlyStartInTrayIsPersisted()
    {
        var store = new FailingSettingsStore { FailNextSave = false };
        var viewModel = CreateViewModel(store, new StartupState());
        viewModel.Draft.StartWithWindows = true;
        await viewModel.SaveSettingsAsync();
        viewModel.Draft.StartInTray = true;
        await viewModel.SaveSettingsAsync();
        Assert.Equal(2, store.SaveAttempts);
        Assert.True(store.Saved.StartInTray);
        Assert.True(viewModel.Settings.StartInTray);
        var draft = new SettingsDraft();
        draft.Load(store.Saved, new(GameFilterMode.Disabled, "1024-65535", "1024-65535"), IpSetMode.None);
        Assert.True(draft.StartInTray);
        Assert.True(draft.ToSettings(store.Saved).StartInTray);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedSettingsTransactionRestoresStartupStateAndCanBeRetried(bool failSavingSettings)
    {
        var store = new FailingSettingsStore { FailNextSave = failSavingSettings };
        var startup = new StartupState { FailEnablingAfterChange = !failSavingSettings };
        var viewModel = CreateViewModel(store, startup);
        viewModel.Draft.StartWithWindows = true;
        viewModel.Draft.Theme = "Light";

        await viewModel.SaveSettingsAsync();

        Assert.False(startup.Enabled);
        Assert.False(viewModel.Settings.StartWithWindows);
        Assert.False(viewModel.Draft.StartWithWindows);
        Assert.Equal("System", viewModel.Settings.Theme);
        Assert.Equal("Light", viewModel.Draft.Theme);
        Assert.True(viewModel.MessageIsError);

        startup.FailEnablingAfterChange = false;
        viewModel.Draft.StartWithWindows = true;
        await viewModel.SaveSettingsAsync();

        Assert.True(startup.Enabled);
        Assert.True(store.Saved.StartWithWindows);
        Assert.True(viewModel.Settings.StartWithWindows);
        Assert.True(viewModel.Draft.StartWithWindows);
        Assert.Equal("Light", store.Saved.Theme);
        Assert.False(viewModel.MessageIsError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedStartupRollbackShowsActualStateAndAllowsSavingAgain(bool retryEnabled)
    {
        var store = new FailingSettingsStore();
        var startup = new StartupState { FailDisabling = true };
        var viewModel = CreateViewModel(store, startup);
        viewModel.Draft.StartWithWindows = true;

        await viewModel.SaveSettingsAsync();

        Assert.True(startup.Enabled);
        Assert.True(viewModel.Settings.StartWithWindows);
        Assert.True(viewModel.Draft.StartWithWindows);
        Assert.False(store.Saved.StartWithWindows);
        Assert.True(viewModel.MessageIsError);
        Assert.Contains("autostart rollback failed", viewModel.Message);

        startup.FailDisabling = false;
        viewModel.Draft.StartWithWindows = retryEnabled;
        await viewModel.SaveSettingsAsync();

        Assert.Equal(retryEnabled, startup.Enabled);
        Assert.Equal(retryEnabled, store.Saved.StartWithWindows);
        Assert.Equal(retryEnabled, viewModel.Settings.StartWithWindows);
        Assert.Equal(retryEnabled, viewModel.Draft.StartWithWindows);
        Assert.Equal(2, store.SaveAttempts);
        Assert.False(viewModel.Coordinator.MessageIsError);
    }

    [AvaloniaFact]
    public async Task ServiceAutoStartCheckBoxRevertsWhenServiceFailsAndButtonsRespectRestrictions()
    {
        var service = new FailingAutoStartServiceManager();
        using var app = new TestApplication(serviceManager: service, featureServices: true);
        await app.Settings.SaveAsync(new DesktopSettings { CheckUpdates = false, CheckConnectionAfterStart = false },
            TestContext.Current.CancellationToken);

        var window = new MainWindow(app.ViewModel, exitApplication: () => { });
        window.Show();
        try
        {
            await WaitAsync(() => app.ViewModel.Strategies.Count == 2 && !app.ViewModel.Busy);
            window.GetLogicalDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "Navigation:Настройки")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var autoCheck = window.GetLogicalDescendants().OfType<CheckBox>()
                .Single(c => c.Content as string == "Запускать службу вместе с Windows");
            Assert.False(autoCheck.IsChecked);

            autoCheck.IsChecked = true;
            await WaitAsync(() => app.ViewModel.Message.Contains("access denied", StringComparison.Ordinal) && !app.ViewModel.Busy);
            Dispatcher.UIThread.RunJobs();
            Assert.False(autoCheck.IsChecked);
            Assert.False(app.Engine.ServiceAutoStart);

            var test = app.ViewModel.TestStrategiesAsync();
            await app.Tester.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.False(FindButton(window, "Запустить службу").IsEnabled);
                Assert.False(FindButton(window, "Удалить службу").IsEnabled);
                Assert.False(autoCheck.IsEnabled);
                Assert.False(FindButton(window, "Восстановить выбранную копию").IsEnabled);
            }
            finally
            {
                app.Tester.Cleanup.TrySetResult();
                await test;
            }
        }
        finally
        {
            await window.ExitAsync();
            window.Close();
        }
    }

    private static Button FindButton(Window window, string content) =>
        window.GetLogicalDescendants().OfType<Button>().Single(b => b.Content as string == content);

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Settings UI did not settle.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class FailingAutoStartServiceManager : IServiceManager
    {
        public Task<string> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult("Stopped");
        public Task<bool> GetAutoStartAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task InstallAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateStrategyAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetAutoStartAsync(bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("access denied"));
    }

    private static (SettingsViewModel Settings, OperationCoordinator Coordinator) CreateSettingsAndCoordinator(ISettingsStore store, IStartupService startup)
    {
        var coordinator = new OperationCoordinator();
        var engine = new EngineViewModel(null!, null!, null!, null!, null!, store, null!, null!, coordinator);
        var settings = new SettingsViewModel(null!, store, startup, null!, engine, coordinator);
        return (settings, coordinator);
    }

    private sealed class TestViewModelWrapper(SettingsViewModel settings, OperationCoordinator coordinator)
    {
        public OperationCoordinator Coordinator => coordinator;
        public SettingsDraft Draft => settings.Draft;
        public DesktopSettings Settings => settings.Settings;
        public string Message => coordinator.Message;
        public bool MessageIsError => coordinator.MessageIsError;
        public Task SaveSettingsAsync() => settings.SaveSettingsAsync();
    }

    private static TestViewModelWrapper CreateViewModel(ISettingsStore store, IStartupService startup)
    {
        var (settings, coordinator) = CreateSettingsAndCoordinator(store, startup);
        return new TestViewModelWrapper(settings, coordinator);
    }

    private sealed class FailingSettingsStore : ISettingsStore
    {
        public DesktopSettings Saved { get; private set; } = new();
        public int SaveAttempts { get; private set; }
        public bool FailNextSave { get; set; } = true;
        public Task<DesktopSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Saved);
        public Task SaveAsync(DesktopSettings settings, CancellationToken cancellationToken = default)
        {
            SaveAttempts++;
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new IOException("settings save failed");
            }
            Saved = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class StartupState : IStartupService
    {
        public bool Enabled { get; private set; }
        public bool FailDisabling { get; set; }
        public bool FailEnablingAfterChange { get; set; }
        public bool IsEnabled() => Enabled;
        public void SetEnabled(bool enabled)
        {
            if (!enabled && FailDisabling) throw new IOException("autostart rollback failed");
            Enabled = enabled;
            if (enabled && FailEnablingAfterChange) throw new IOException("autostart registration failed after changing state");
        }
        public bool MigrateLegacyRegistration() => false;
    }
}
