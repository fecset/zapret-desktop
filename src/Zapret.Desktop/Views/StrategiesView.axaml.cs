using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Zapret.Desktop;

public sealed partial class StrategiesView : UserControl
{
    private readonly MainViewModel vm;

    public StrategiesView()
    {
        vm = null!;
        InitializeComponent();
    }

    public StrategiesView(MainViewModel vm)
    {
        this.vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    private async void OnTestStrategiesClick(object? sender, RoutedEventArgs e) =>
        await vm.StrategiesVm.TestStrategiesAsync();

    private void OnCancelTestClick(object? sender, RoutedEventArgs e) =>
        vm.StrategiesVm.CancelStrategyTest();

    private async void OnApplyRecommendationClick(object? sender, RoutedEventArgs e) =>
        await vm.StrategiesVm.ApplyRecommendationAsync();

    private async void OnShowHistoryClick(object? sender, RoutedEventArgs e) =>
        await vm.StrategiesVm.ShowSelectedHistoryAsync();

    private async void OnApplyHistoryRecommendationClick(object? sender, RoutedEventArgs e) =>
        await vm.StrategiesVm.ApplySelectedHistoryRecommendationAsync();

    private void OnCloseHistoryClick(object? sender, RoutedEventArgs e) =>
        vm.StrategiesVm.CloseHistory();

    private async void OnSelectStrategyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: StrategyItemViewModel item })
            await vm.StrategiesVm.SelectStrategyAsync(item.Strategy);
    }

    private async void OnStartStrategyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: StrategyItemViewModel item })
            await vm.StrategiesVm.StartStrategyAsync(item.Strategy);
    }
}
