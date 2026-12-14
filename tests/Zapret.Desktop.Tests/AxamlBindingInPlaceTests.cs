using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Zapret.Core;

namespace Zapret.Desktop.Tests;

public sealed class AxamlBindingInPlaceTests
{
    [AvaloniaFact]
    public async Task StateChangesUpdateHomeControlsInPlaceWithoutRebuildingVisualTree()
    {
        var health = new StubHealth();
        using var app = new TestApplication(connection: health);
        await app.Settings.SaveAsync(new DesktopSettings { CheckUpdates = false, CheckConnectionAfterStart = false },
            TestContext.Current.CancellationToken);

        var window = new MainWindow(app.ViewModel, exitApplication: () => { });
        window.Show();
        try
        {
            await WaitAsync(() => app.ViewModel.Strategies.Count == 2 && !app.ViewModel.Busy);

            var homePage = window.GetLogicalDescendants().OfType<HomeView>().Single();
            var engineSection = FindById<Border>(window, "EngineControl");
            var availabilitySection = FindById<Border>(window, "ServiceAvailability");
            var componentSection = FindById<Border>(window, "ComponentStatus");
            var launchSection = FindById<Border>(window, "LaunchStrategy");
            var strategyPicker = FindById<ComboBox>(window, "LaunchStrategyPicker");
            var applyButton = FindById<ActionButton>(window, "ApplyLaunchStrategy");
            var mainAction = window.GetLogicalDescendants().OfType<ActionButton>()
                .Single(b => b.Content as string is "Запустить Zapret" or "Остановить Zapret");

            // 1. Status change: Stopped -> Running
            await app.ViewModel.StartAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Остановить Zapret", mainAction.Content);
            AssertSameControls();

            // 2. SelectedStrategy change
            await app.ViewModel.SelectAsync(app.ViewModel.Strategies.Single(s => s.Id == "general (alt)"));
            Dispatcher.UIThread.RunJobs();
            Assert.Same(app.ViewModel.SelectedStrategy, strategyPicker.SelectedItem);
            AssertSameControls();

            // 3. ConnectionHealth change
            await app.ViewModel.CheckConnectionAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, window.GetLogicalDescendants().OfType<TextBlock>().Count(t => t.Text == "HTTPS доступен"));
            AssertSameControls();

            // 4. FiltersNeedRestart change
            await app.ViewModel.SetGameAsync(GameFilterMode.All, "1024-65535", "1024-65535");
            Dispatcher.UIThread.RunJobs();
            Assert.True(app.ViewModel.FiltersNeedRestart);
            AssertSameControls();

            // 5. Window resize across compact breakpoint
            window.Width = 1150;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertSameControls();

            // 6. Theme change (Dark -> Light)
            app.ViewModel.Draft.Theme = "Light";
            await app.ViewModel.SaveSettingsAsync();
            Dispatcher.UIThread.RunJobs();
            AssertSameControls();

            // 7. Navigate away and back: cached HomeView instance is preserved
            Navigate(window, "Настройки");
            var settingsPage = window.GetLogicalDescendants().OfType<SettingsView>().Single();
            Navigate(window, "Главная");
            Assert.Same(homePage, window.GetLogicalDescendants().OfType<HomeView>().Single());
            Navigate(window, "Настройки");
            Assert.Same(settingsPage, window.GetLogicalDescendants().OfType<SettingsView>().Single());

            void AssertSameControls()
            {
                Assert.Same(homePage, window.GetLogicalDescendants().OfType<HomeView>().Single());
                Assert.Same(engineSection, FindById<Border>(window, "EngineControl"));
                Assert.Same(availabilitySection, FindById<Border>(window, "ServiceAvailability"));
                Assert.Same(componentSection, FindById<Border>(window, "ComponentStatus"));
                Assert.Same(launchSection, FindById<Border>(window, "LaunchStrategy"));
                Assert.Same(strategyPicker, FindById<ComboBox>(window, "LaunchStrategyPicker"));
                Assert.Same(applyButton, FindById<ActionButton>(window, "ApplyLaunchStrategy"));
                Assert.Same(mainAction, window.GetLogicalDescendants().OfType<ActionButton>()
                    .Single(b => b.Content as string is "Запустить Zapret" or "Остановить Zapret"));
            }
        }
        finally
        {
            await window.ExitAsync();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DiagnosticsUpdatesInPlaceWithoutRebuildingDiagnosticsView()
    {
        var diag = new DynamicDiagnostic();
        using var app = new TestApplication(diagnostics: diag);
        await app.Settings.SaveAsync(new DesktopSettings { CheckUpdates = false }, TestContext.Current.CancellationToken);

        var window = new MainWindow(app.ViewModel, exitApplication: () => { });
        window.Show();
        try
        {
            await WaitAsync(() => app.ViewModel.Strategies.Count == 2 && !app.ViewModel.Busy);
            Navigate(window, "Диагностика");

            var diagView = window.GetLogicalDescendants().OfType<DiagnosticsView>().Single();
            var runButton = window.GetLogicalDescendants().OfType<ActionButton>()
                .Single(b => b.Content as string == "Проверить систему");

            await app.ViewModel.DiagnoseAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(diagView, window.GetLogicalDescendants().OfType<DiagnosticsView>().Single());
            Assert.Same(runButton, window.GetLogicalDescendants().OfType<ActionButton>()
                .Single(b => b.Content as string == "Проверить систему"));
            Assert.Contains(window.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "First check");

            diag.Detail = "Updated check";
            await app.ViewModel.DiagnoseAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(diagView, window.GetLogicalDescendants().OfType<DiagnosticsView>().Single());
            Assert.Same(runButton, window.GetLogicalDescendants().OfType<ActionButton>()
                .Single(b => b.Content as string == "Проверить систему"));
            Assert.Contains(window.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "Updated check");
        }
        finally
        {
            await window.ExitAsync();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SettingsYoutubeWsPickerUpdatesDraftPersistsAndSetsRestartNotice()
    {
        using var app = new TestApplication();
        await app.Settings.SaveAsync(new DesktopSettings { CheckUpdates = false, CheckConnectionAfterStart = false },
            TestContext.Current.CancellationToken);

        var window = new MainWindow(app.ViewModel, exitApplication: () => { });
        window.Show();
        try
        {
            await WaitAsync(() => app.ViewModel.Strategies.Count == 2 && !app.ViewModel.Busy);
            await app.ViewModel.StartAsync();
            Navigate(window, "Настройки");

            var picker = FindById<ComboBox>(window, "YoutubeWsModePicker");
            Assert.Equal(YoutubeWsMode.WsDisorder, picker.SelectedItem);
            Assert.Equal("Отключён", YoutubeWsModeConverter.Instance.Convert(YoutubeWsMode.Disabled, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal("ws-disorder (по умолчанию)", YoutubeWsModeConverter.Instance.Convert(YoutubeWsMode.WsDisorder, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal("ws-disorder2", YoutubeWsModeConverter.Instance.Convert(YoutubeWsMode.WsDisorder2, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal("ws-fake", YoutubeWsModeConverter.Instance.Convert(YoutubeWsMode.WsFake, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));

            picker.SelectedItem = YoutubeWsMode.WsFake;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(YoutubeWsMode.WsFake, app.ViewModel.Draft.YoutubeWsMode);

            await app.ViewModel.ApplyFilterDraftAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(YoutubeWsMode.WsFake, app.ViewModel.YoutubeWs);
            Assert.True(app.ViewModel.FiltersNeedRestart);
            Assert.Equal("mode=ws-fake\n", await File.ReadAllTextAsync(
                Path.Combine(app.Distribution.Root, "utils", "youtube_ws.enabled"),
                TestContext.Current.CancellationToken));
        }
        finally
        {
            await window.ExitAsync();
            window.Close();
        }
    }

    private static T FindById<T>(Window w, string id) where T : Control =>
        w.GetLogicalDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static void Navigate(Window window, string page)
    {
        window.GetLogicalDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetAutomationId(b) == "Navigation:" + page)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("AXAML UI did not settle.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class StubHealth : IConnectionHealthService
    {
        public Task<ConnectionHealthResult> CheckAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConnectionHealthResult(DateTimeOffset.UtcNow,
            [
                new("YouTube", "https://www.youtube.com/", true, 200, TimeSpan.FromMilliseconds(50), "OK"),
                new("Discord", "https://discord.com/", true, 200, TimeSpan.FromMilliseconds(40), "OK")
            ]));
    }

    private sealed class DynamicDiagnostic : IDiagnosticService
    {
        public string Detail { get; set; } = "First check";
        public Task<IReadOnlyList<DiagnosticItem>> RunAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiagnosticItem>>([new("Check", true, Detail, "")]);
    }
}
