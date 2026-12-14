using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly MainViewModel vm;
    private readonly Action<Uri> openReleasePage;
    private readonly Action? exitApplication;
    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer feedbackTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly DispatcherTimer telegramStatsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<string, Button> navButtons = [];
    private readonly Dictionary<string, Control> cachedPages = [];

    private HomeView? homeView;
    private StrategiesView? strategiesView;
    private ListsView? listsView;
    private TelegramProxyView? telegramProxyView;
    private DiagnosticsView? diagnosticsView;
    private LogsView? logsView;
    private SettingsView? settingsView;

    private bool exitAllowed;
    private bool exitInProgress;
    private Task? initialization;

    public MainWindow()
    {
        vm = null!;
        openReleasePage = _ => { };
        InitializeComponent();
    }

    public MainWindow(MainViewModel vm, Action<Uri>? openReleasePage = null, Action? exitApplication = null)
    {
        this.vm = vm;
        this.exitApplication = exitApplication;
        this.openReleasePage = openReleasePage ?? (uri => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }));

        EngineeringTheme.Install(Application.Current!);
        InitializeComponent();

        Classes.Add("engineering");
        Icon = BrandMark.CreateWindowIcon();
        MinHeight = vm.TelegramProxy is null ? 620 : 740;
        FontFamily = EngineeringTheme.Font;

        DataContext = vm;

        RegisterNavigation();
        AddResizeGrips(RootGrid);

        vm.UpdateViewportMetrics(Width);
        Show("Главная");
        UpdateTelegramSidebarStatus();

        PropertyChanged += (_, change) =>
        {
            if (change.Property == WindowStateProperty || change.Property == CanResizeProperty)
            {
                foreach (var grip in resizeGrips) grip.IsVisible = CanResize && WindowState == WindowState.Normal;
                if (MaximizeButton.Content is WindowCaptionIcon maximizeIcon)
                    maximizeIcon.Glyph = WindowState == WindowState.Maximized
                        ? WindowCaptionGlyph.Restore
                        : WindowCaptionGlyph.Maximize;
            }
            else if (change.Property == IsVisibleProperty)
            {
                if (!IsVisible)
                {
                    statusTimer.Stop();
                    telegramStatsTimer.Stop();
                }
                else if (initialization is not null)
                {
                    if (!statusTimer.IsEnabled) statusTimer.Start();
                    _ = vm.RefreshStatusAsync();
                    if (vm.TelegramProxy?.CanConnect == true && !telegramStatsTimer.IsEnabled)
                        telegramStatsTimer.Start();
                }
            }
        };

        SizeChanged += (_, _) => vm.UpdateViewportMetrics(Bounds.Width);

        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || vm.CurrentPage != "Главная") return;
            foreach (var picker in this.GetVisualDescendants().OfType<ComboBox>())
                picker.IsDropDownOpen = false;
            if (vm.Engine.CollapseAllConnectionDetails())
                e.Handled = true;
        };

        vm.Coordinator.PropertyChanged += OnCoordinatorPropertyChanged;
        vm.SettingsVm.ThemeChanged += () => Dispatcher.UIThread.Post(ApplyTheme);

        if (vm.TelegramProxy is { } proxy)
        {
            proxy.PropertyChanged += (_, _) =>
            {
                if (Dispatcher.UIThread.CheckAccess()) RefreshTelegramTimersAndSidebar();
                else Dispatcher.UIThread.Post(RefreshTelegramTimersAndSidebar);
            };
            telegramStatsTimer.Tick += (_, _) => RefreshTelegramTimersAndSidebar();
        }

        Opened += async (_, _) => await InitializeAsync();
        statusTimer.Tick += async (_, _) => await vm.RefreshStatusAsync();
        feedbackTimer.Tick += (_, _) => { feedbackTimer.Stop(); FeedbackPanel.IsVisible = false; };
        Closed += (_, _) => { statusTimer.Stop(); feedbackTimer.Stop(); telegramStatsTimer.Stop(); };
        Closing += (_, e) =>
        {
            if (!exitAllowed && vm.Settings.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
            }
            else if (!exitAllowed)
            {
                e.Cancel = true;
                _ = ExitAsync();
            }
        };
    }

    internal bool ExitReady => exitAllowed;

    public Task InitializeAsync() => initialization ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        try { await vm.InitializeAsync(); }
        catch (Exception ex) { vm.Log("ERROR", ex.ToString()); }
        ApplyTheme();
        if (IsVisible && !statusTimer.IsEnabled) statusTimer.Start();
        if (vm.Settings.CheckUpdates && !vm.CheckingUpdates)
            await vm.CheckUpdatesAsync();
    }

    public async Task ExitAsync()
    {
        if (exitInProgress) return;
        exitInProgress = true;
        try
        {
            if (!await vm.StopOwnedForExitAsync())
            {
                Show();
                Activate();
                return;
            }
            if (vm.TelegramProxy is not null) await vm.TelegramProxy.ShutdownAsync();
            exitAllowed = true;
            CompleteExit();
        }
        catch (Exception ex)
        {
            exitAllowed = false;
            vm.ResumeAfterFailedExit(ex);
            Show();
            Activate();
        }
        finally
        {
            exitInProgress = false;
        }
    }

    public void OpenTelegramProxy()
    {
        Show("Telegram прокси");
        base.Show();
        Activate();
    }

    internal void NavigateTo(string name) => Show(name);

    internal void OpenUpdatesSection()
    {
        Show("Настройки");
        ScrollUpdatesToCenter();
    }

    internal void OpenReleaseNotes(string? product = null)
    {
        var update = vm.Updates.GetReleaseNotesTarget(product);
        if (update is null) return;
        if (!UpdatesViewModel.TryValidateReleaseUri(update, product, out var url) || url is null)
        {
            vm.ReportError("Не удалось открыть «Что нового»", new InvalidOperationException("Недоверенный адрес страницы релиза."));
            return;
        }
        OpenExternalUri(url, "Не удалось открыть страницу релиза");
    }

    internal void OpenExternalUri(Uri url, string errorContext = "Не удалось открыть ссылку")
    {
        try { openReleasePage(url); }
        catch (Exception ex) { vm.ReportError(errorContext, ex); }
    }

    internal async Task CompleteDesktopUpdateExitAsync()
    {
        if (vm.TelegramProxy is not null) await vm.TelegramProxy.ShutdownAsync();
        CompleteExit();
    }

    internal void ApplyTheme()
    {
        Application.Current!.RequestedThemeVariant = vm.Settings.Theme switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        RequestedThemeVariant = Application.Current.RequestedThemeVariant;
    }

    private void CompleteExit()
    {
        exitAllowed = true;
        if (exitApplication is not null)
        {
            exitApplication();
            return;
        }
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private void OnCoordinatorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(OperationCoordinator.FeedbackVersion)) return;
        void Update()
        {
            FeedbackText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(
                vm.MessageIsError ? "Engineering.bad" : "Engineering.secondary");
            FeedbackPanel.IsVisible = !string.IsNullOrWhiteSpace(vm.Message);
            feedbackTimer.Stop();
            if (FeedbackPanel.IsVisible && !vm.MessageIsError) feedbackTimer.Start();
        }
        if (Dispatcher.UIThread.CheckAccess()) Update();
        else Dispatcher.UIThread.Post(Update);
    }

    private void RefreshTelegramTimersAndSidebar()
    {
        if (vm.TelegramProxy is not { } proxy) return;
        UpdateTelegramSidebarStatus();
        telegramProxyView?.RefreshFromProxy();
        homeView?.RefreshTelegramCard();
        if (proxy.CanConnect && IsVisible && !telegramStatsTimer.IsEnabled) telegramStatsTimer.Start();
        else if (!proxy.CanConnect || !IsVisible) telegramStatsTimer.Stop();
    }

    private void UpdateTelegramSidebarStatus()
    {
        if (vm.TelegramProxy is not { } proxy) return;
        var colorToken = proxy.Snapshot.State switch
        {
            TelegramProxyState.Running => "Engineering.good",
            TelegramProxyState.Error => "Engineering.bad",
            TelegramProxyState.Starting or TelegramProxyState.Stopping => "Engineering.info",
            _ => "Engineering.secondary"
        };
        var bgToken = proxy.CanConnect ? "Engineering.goodBg" : "Engineering.active";
        TelegramSidebarText.Text = proxy.StatusText;
        ToolTip.SetTip(TelegramSidebarText, proxy.StatusText);
        TelegramSidebarText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(colorToken);
        TelegramSidebarDot[!Border.BackgroundProperty] = new DynamicResourceExtension(colorToken);
        TelegramSidebarStatusPanel[!Border.BackgroundProperty] = new DynamicResourceExtension(bgToken);
    }

    private void RegisterNavigation()
    {
        navButtons["Главная"] = NavHome;
        navButtons["Стратегии"] = NavStrategies;
        navButtons["Списки"] = NavLists;
        navButtons["Telegram прокси"] = NavTelegramProxy;
        navButtons["Диагностика"] = NavDiagnostics;
        navButtons["Логи"] = NavLogs;
        navButtons["Настройки"] = NavSettings;
    }

    private void UpdateNavigation()
    {
        foreach (var (name, button) in navButtons)
        {
            var isActive = name == vm.CurrentPage;
            if (isActive) button.Classes.Add("active");
            else button.Classes.Remove("active");
            AutomationProperties.SetHelpText(button, isActive ? "Текущий раздел" : null);
        }
    }

    private void Show(string name)
    {
        var pageChanged = vm.CurrentPage != name;
        var target = GetOrCreatePage(name);

        if (name is "Списки" or "Логи")
        {
            if (!pageChanged && ReferenceEquals(FillHost.Child, target))
            {
                UpdateNavigation();
                return;
            }
            PageHost.Children.Clear();
            FillHost.Child = target;
        }
        else
        {
            if (!pageChanged && PageHost.Children.Count == 1 && ReferenceEquals(PageHost.Children[0], target))
            {
                UpdateNavigation();
                return;
            }
            FillHost.Child = null;
            PageHost.Children.Clear();
            PageHost.Children.Add(target);
            PageScroll.Offset = default;
        }

        vm.Navigate(name);
        UpdateNavigation();
        UpdateLayout();
    }

    private Control GetOrCreatePage(string name)
    {
        if (cachedPages.TryGetValue(name, out var existing)) return existing;
        Control created = name switch
        {
            "Главная" => homeView ??= new HomeView(this, vm),
            "Стратегии" => strategiesView ??= new StrategiesView(vm),
            "Списки" => listsView ??= new ListsView(this, vm.Lists),
            "Telegram прокси" => telegramProxyView ??= new TelegramProxyView(this, vm),
            "Диагностика" => diagnosticsView ??= new DiagnosticsView(this, vm.DiagnosticsVm),
            "Логи" => logsView ??= new LogsView(vm),
            "Настройки" => settingsView ??= new SettingsView(this, vm),
            _ => homeView ??= new HomeView(this, vm)
        };
        cachedPages[name] = created;
        return created;
    }

    private void ScrollUpdatesToCenter()
    {
        var updatesPanel = settingsView?.UpdatesPanelControl;
        if (updatesPanel is null) return;
        PageScroll.UpdateLayout();
        var origin = updatesPanel.TranslatePoint(new Point(0, 0), PageHost);
        if (origin is null) return;
        var viewport = PageScroll.Viewport.Height;
        var extent = PageScroll.Extent.Height;
        var panelHeight = updatesPanel.Bounds.Height;
        var target = origin.Value.Y - Math.Max(0, (viewport - panelHeight) / 2);
        PageScroll.Offset = new Vector(0, Math.Clamp(target, 0, Math.Max(0, extent - viewport)));
    }

    private void OnNavigateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string pageName })
            Show(pageName);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is Button) return;
        if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else BeginMoveDrag(e);
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnDismissFeedbackClick(object? sender, RoutedEventArgs e)
    {
        feedbackTimer.Stop();
        FeedbackPanel.IsVisible = false;
    }
}
