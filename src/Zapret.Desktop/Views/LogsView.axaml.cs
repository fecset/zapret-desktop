using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Zapret.Desktop;

public sealed partial class LogsView : UserControl
{
    private readonly MainViewModel rootVm;
    private readonly DiagnosticsViewModel vm;

    public LogsView()
    {
        rootVm = null!;
        vm = null!;
        InitializeComponent();
    }

    public LogsView(MainViewModel rootVm)
    {
        this.rootVm = rootVm;
        vm = rootVm.DiagnosticsVm;
        InitializeComponent();
        DataContext = vm;
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
            await clipboard.SetTextAsync(string.Join(Environment.NewLine, vm.Logs));
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null) return;
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = "zapret-desktop.log"
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await vm.SaveLogsAsync(stream);
        }
        catch (Exception ex)
        {
            rootVm.ReportError("Не удалось сохранить журнал", ex);
        }
    }

    private void OnClearClick(object? sender, RoutedEventArgs e) => vm.ClearLogs();
}
