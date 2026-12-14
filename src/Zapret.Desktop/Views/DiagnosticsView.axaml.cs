using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace Zapret.Desktop;

public sealed partial class DiagnosticsView : UserControl
{
    private readonly MainWindow owner;
    private readonly DiagnosticsViewModel vm;

    public DiagnosticsView()
    {
        owner = null!;
        vm = null!;
        InitializeComponent();
    }

    public DiagnosticsView(MainWindow owner, DiagnosticsViewModel vm)
    {
        this.owner = owner;
        this.vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    private void OnGoToStrategiesClick(object? sender, RoutedEventArgs e) =>
        owner.NavigateTo("Стратегии");

    private async void OnDiagnoseClick(object? sender, RoutedEventArgs e) =>
        await vm.DiagnoseAsync();

    private async void OnCopyReportClick(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
            await clipboard.SetTextAsync(vm.BuildDiagnosticReport());
    }
}
