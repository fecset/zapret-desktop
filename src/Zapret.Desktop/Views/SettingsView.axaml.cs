using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Zapret.Desktop;

public sealed partial class SettingsView : UserControl
{
    private readonly MainWindow owner;
    private readonly MainViewModel vm;

    public SettingsView()
    {
        owner = null!;
        vm = null!;
        InitializeComponent();
    }

    public SettingsView(MainWindow owner, MainViewModel vm)
    {
        this.owner = owner;
        this.vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    internal Control? UpdatesPanelControl => UpdatesPanelSection;

    private async void OnServiceActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string action })
            await vm.SettingsVm.ServiceActionAsync(action);
    }

    private void OnElevateClick(object? sender, RoutedEventArgs e) =>
        vm.SettingsVm.RequestElevation();

    private async void OnApplyFiltersClick(object? sender, RoutedEventArgs e) =>
        await vm.SettingsVm.ApplyFilterDraftAsync();

    private async void OnApplyFiltersAndRestartClick(object? sender, RoutedEventArgs e) =>
        await vm.SettingsVm.ApplyFilterDraftAsync(restart: true);

    private async void OnSaveSettingsClick(object? sender, RoutedEventArgs e) =>
        await vm.SettingsVm.SaveSettingsAsync();

    private async void OnCheckUpdatesClick(object? sender, RoutedEventArgs e) =>
        await vm.Updates.CheckUpdatesAsync();

    private void OnCancelPreparationClick(object? sender, RoutedEventArgs e) =>
        vm.Updates.CancelPreparation();

    private void OnUpstreamReleaseNotesClick(object? sender, RoutedEventArgs e) =>
        owner.OpenReleaseNotes("zapret");

    private void OnDesktopReleaseNotesClick(object? sender, RoutedEventArgs e) =>
        owner.OpenReleaseNotes("Zapret Desktop");

    private async void OnUpdateDistributionClick(object? sender, RoutedEventArgs e) =>
        await vm.Updates.UpdateDistributionAsync();

    private async void OnUpdateDesktopClick(object? sender, RoutedEventArgs e)
    {
        if (await vm.Updates.UpdateDesktopAsync())
            await owner.CompleteDesktopUpdateExitAsync();
    }

    private async void OnPrepareIpSetClick(object? sender, RoutedEventArgs e) =>
        await vm.Updates.PrepareIpSetUpdateAsync();

    private async void OnApplyIpSetClick(object? sender, RoutedEventArgs e) =>
        await vm.Updates.ApplyIpSetUpdateAsync();

    private async void OnPreviewHostsClick(object? sender, RoutedEventArgs e) =>
        await vm.Updates.PreviewHostsAsync();

    private async void OnApplyHostsClick(object? sender, RoutedEventArgs e) =>
        await vm.Updates.ApplyHostsAsync();

    private async void OnCreateBackupClick(object? sender, RoutedEventArgs e) =>
        await vm.SettingsVm.CreateBackupAsync();

    private async void OnExportZipClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null) return;
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = "zapret-user-data.zip",
                DefaultExtension = "zip"
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await vm.SettingsVm.ExportUserDataAsync(stream);
        }
        catch (Exception ex)
        {
            vm.ReportError("Не удалось экспортировать данные", ex);
        }
    }

    private async void OnImportZipClick(object? sender, RoutedEventArgs e)
    {
        if (!vm.SettingsVm.ValidateRecoveryConsentBeforeImport()) return;
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null) return;
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = false,
                Title = "Импорт пользовательских данных",
                FileTypeFilter = [new FilePickerFileType("ZIP архив") { Patterns = ["*.zip"] }]
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            await vm.SettingsVm.ImportUserDataAsync(stream);
        }
        catch (Exception ex)
        {
            vm.ReportError("Не удалось импортировать данные", ex);
        }
    }

    private async void OnRestoreBackupClick(object? sender, RoutedEventArgs e) =>
        await vm.SettingsVm.RestoreSelectedBackupAsync();

    private async void OnReplaceDiscordFakeClick(object? sender, RoutedEventArgs e) =>
        await vm.SettingsVm.ReplaceFakeAsync("ACTIVE_DISCORD_UDP.bin", vm.SettingsVm.SelectedFakePayload ?? "");

    private async void OnReplaceGameFakeClick(object? sender, RoutedEventArgs e) =>
        await vm.SettingsVm.ReplaceFakeAsync("ACTIVE_GAME_UDP.bin", vm.SettingsVm.SelectedFakePayload ?? "");

    private async void OnRestorePayloadClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RestorablePayloadItem item })
            await vm.SettingsVm.RestorePayloadAsync(item.Target);
    }

    private void OnOpenAuthorLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string url } && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            owner.OpenExternalUri(uri);
    }
}
