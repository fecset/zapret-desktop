using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed partial class HomeView : UserControl
{
    private readonly MainWindow owner;
    private readonly MainViewModel vm;

    public HomeView()
    {
        owner = null!;
        vm = null!;
        InitializeComponent();
    }

    public HomeView(MainWindow owner, MainViewModel vm)
    {
        this.owner = owner;
        this.vm = vm;
        InitializeComponent();
        DataContext = vm;

        UpdateNetworkCardsLayout();
        RefreshTelegramCard();

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.HomeCardsSideBySide))
                UpdateNetworkCardsLayout();
        };
    }

    internal void RefreshTelegramCard()
    {
        if (vm.TelegramProxy is not { } proxy) return;
        var state = proxy.Snapshot;
        var colorToken = state.State switch
        {
            TelegramProxyState.Running => "Engineering.good",
            TelegramProxyState.Error => "Engineering.bad",
            TelegramProxyState.Starting or TelegramProxyState.Stopping => "Engineering.info",
            _ => "Engineering.secondary"
        };
        var bgToken = state.State switch
        {
            TelegramProxyState.Running => "Engineering.goodBg",
            TelegramProxyState.Error => "Engineering.badBg",
            TelegramProxyState.Starting or TelegramProxyState.Stopping => "Engineering.infoBg",
            _ => "Engineering.active"
        };

        TelegramHomeStatusText.Text = proxy.StatusText.ToUpperInvariant();
        TelegramHomeStatusText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(colorToken);
        TelegramHomeDot[!Border.BackgroundProperty] = new DynamicResourceExtension(colorToken);
        TelegramHomeStatusPill[!Border.BackgroundProperty] = new DynamicResourceExtension(bgToken);

        TelegramHomeAddress.Text = proxy.Address;
        TelegramHomeSummaryText.Text =
            $"Соединений: {state.ActiveConnections} · ↑ {ByteCountConverter.Format(state.BytesSent)} · ↓ {ByteCountConverter.Format(state.BytesReceived)}";
        var err = proxy.Error ?? state.LastError ?? "";
        TelegramHomeErrorText.Text = err;
        TelegramHomeErrorText.IsVisible = err.Length > 0;

        var stopping = proxy.CanConnect || proxy.Stopping;
        TelegramHomeToggleButton.Content = proxy.Stopping ? "Останавливается…"
            : proxy.Starting ? "Запускается…"
            : stopping ? "Остановить прокси" : "Запустить прокси";
        TelegramHomeToggleButton.IsEnabled = proxy.CanStart || proxy.CanStop;
        TelegramHomeToggleButton.IsBusy = proxy.ChangingRunState;
        TelegramHomeToggleButton.Classes.Remove("primary");
        TelegramHomeToggleButton.Classes.Remove("danger");
        TelegramHomeToggleButton.Classes.Add(stopping ? "danger" : "primary");
    }

    private void UpdateNetworkCardsLayout()
    {
        if (vm.TelegramProxy is null)
        {
            HomeNetworkCards.ColumnDefinitions = new ColumnDefinitions("*");
            HomeNetworkCards.RowDefinitions = new RowDefinitions("*");
            HomeNetworkCards.ColumnSpacing = 0;
            HomeNetworkCards.RowSpacing = 0;
            return;
        }

        if (vm.HomeCardsSideBySide)
        {
            HomeNetworkCards.ColumnDefinitions = new ColumnDefinitions("*,360");
            HomeNetworkCards.RowDefinitions = new RowDefinitions("*");
            HomeNetworkCards.ColumnSpacing = 20;
            HomeNetworkCards.RowSpacing = 20;
            Grid.SetColumn(TelegramHomeSection, 1);
            Grid.SetRow(TelegramHomeSection, 0);
        }
        else
        {
            HomeNetworkCards.ColumnDefinitions = new ColumnDefinitions("*");
            HomeNetworkCards.RowDefinitions = new RowDefinitions("Auto,Auto");
            HomeNetworkCards.ColumnSpacing = 20;
            HomeNetworkCards.RowSpacing = 20;
            Grid.SetColumn(TelegramHomeSection, 0);
            Grid.SetRow(TelegramHomeSection, 1);
        }
    }

    private async void OnMainEngineActionClick(object? sender, RoutedEventArgs e)
    {
        if (vm.Engine.IsRunning) await vm.Engine.StopAsync();
        else await vm.Engine.StartAsync();
    }

    private async void OnCheckConnectionClick(object? sender, RoutedEventArgs e) =>
        await vm.Engine.CheckConnectionAsync();

    private void OnToggleTargetDetailsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ConnectionTargetViewModel target })
            target.ToggleExpanded();
    }

    private async void OnUnloadDriverClick(object? sender, RoutedEventArgs e) =>
        await vm.Engine.UnloadDriverAsync();

    private async void OnLaunchStrategySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo &&
            combo.SelectedItem is ZapretStrategy selected &&
            vm.Engine.Strategies.Contains(selected) &&
            combo.IsAttachedToVisualTree() &&
            selected.Id != vm.Engine.SelectedStrategy?.Id)
        {
            await vm.Engine.SelectAsync(selected);
        }
    }

    private async void OnApplyAndRestartClick(object? sender, RoutedEventArgs e) =>
        await vm.Engine.ApplyAndRestartAsync();

    private async void OnQuickDiagnoseClick(object? sender, RoutedEventArgs e)
    {
        owner.NavigateTo("Диагностика");
        await vm.DiagnosticsVm.DiagnoseAsync();
    }

    private void OnQuickStrategiesClick(object? sender, RoutedEventArgs e) =>
        owner.NavigateTo("Стратегии");

    private void OnOpenUpdatesClick(object? sender, RoutedEventArgs e) =>
        owner.OpenUpdatesSection();

    private void OnOpenWhatsNewClick(object? sender, RoutedEventArgs e) =>
        owner.OpenReleaseNotes();

    private async void OnTelegramHomeToggleClick(object? sender, RoutedEventArgs e)
    {
        if (vm.TelegramProxy is not { } proxy) return;
        if (proxy.CanStop) await proxy.StopAsync();
        else await proxy.StartAsync();
    }

    private void OnTelegramHomeSettingsClick(object? sender, RoutedEventArgs e) =>
        owner.NavigateTo("Telegram прокси");
}
