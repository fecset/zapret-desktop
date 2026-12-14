using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Zapret.Desktop;

public sealed partial class ListsView : UserControl
{
    private readonly MainWindow owner;
    private readonly ListsViewModel vm;

    public ListsView()
    {
        owner = null!;
        vm = null!;
        InitializeComponent();
    }

    public ListsView(MainWindow owner, ListsViewModel vm)
    {
        this.owner = owner;
        this.vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    private void OnGoToStrategiesClick(object? sender, RoutedEventArgs e) =>
        owner.NavigateTo("Стратегии");

    private async void OnSearchClick(object? sender, RoutedEventArgs e) =>
        await vm.SearchCurrentAsync();

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e) =>
        vm.OpenListsFolder();

    private async void OnAddClick(object? sender, RoutedEventArgs e) =>
        await vm.AddCurrentEntryAsync();

    private async void OnRemoveClick(object? sender, RoutedEventArgs e) =>
        await vm.RemoveCurrentEntryAsync();

    private void OnLineSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: string selected })
            vm.EntryDraft = selected.Trim();
    }
}
