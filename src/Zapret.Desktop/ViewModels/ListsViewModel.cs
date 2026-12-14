using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed class ListsViewModel : ObservableObject
{
    private readonly IListService lists;
    private readonly OperationCoordinator coordinator;
    private readonly IUserDataBackupService? backups;

    private string? selectedListFile;
    private string searchQuery = "";
    private string entryDraft = "";
    private string shownCountText = "";
    private bool isPageActive;
    private bool isSearching;
    private bool isAdding;
    private bool isRemoving;
    private bool suppressAutoSearch;

    public ListsViewModel(
        IListService lists,
        OperationCoordinator coordinator,
        IUserDataBackupService? backups = null)
    {
        this.lists = lists;
        this.coordinator = coordinator;
        this.backups = backups;

        coordinator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OperationCoordinator.IsTestingStrategies))
            {
                OnPropertyChanged(nameof(IsRestricted));
                OnPropertyChanged(nameof(CanEditEntry));
                if (!coordinator.IsTestingStrategies && isPageActive && SelectedListFile is not null)
                    _ = SearchCurrentAsync();
            }
        };
    }

    public IReadOnlyList<string> ListFiles => lists?.AvailableFiles ?? [];
    public ObservableCollection<string> ListLines { get; } = [];
    public bool HasFiles => ListFiles.Count > 0;
    public bool IsRestricted => coordinator.IsTestingStrategies;
    public string StrategyTestRestriction => OperationCoordinator.StrategyTestRestriction;

    public string? SelectedListFile
    {
        get => selectedListFile;
        set
        {
            if (!SetProperty(ref selectedListFile, value)) return;
            NotifyEditorMetadata();
            if (suppressAutoSearch) return;
            SearchQuery = "";
            EntryDraft = "";
            if (!IsRestricted && isPageActive && value is not null)
                _ = SearchListAsync(value, "");
        }
    }

    public string SearchQuery
    {
        get => searchQuery;
        set => SetProperty(ref searchQuery, value ?? "");
    }

    public string EntryDraft
    {
        get => entryDraft;
        set
        {
            if (SetProperty(ref entryDraft, value ?? ""))
                OnPropertyChanged(nameof(CanEditEntry));
        }
    }

    public string ShownCountText
    {
        get => shownCountText;
        private set => SetProperty(ref shownCountText, value);
    }

    public bool IsIpSetFile => (SelectedListFile ?? "").StartsWith("ipset-", StringComparison.OrdinalIgnoreCase);
    public string EditorTitle => IsIpSetFile ? "Добавить IP-адрес или подсеть" : "Добавить домен";
    public string EntryPlaceholder => IsIpSetFile ? "Например, 1.2.3.4/24" : "Например, example.com";
    public string AddButtonLabel => IsIpSetFile ? "Добавить IP" : "Добавить домен";
    public bool CanEditEntry => !IsRestricted && !string.IsNullOrWhiteSpace(EntryDraft);

    public bool IsSearching
    {
        get => isSearching;
        private set => SetProperty(ref isSearching, value);
    }

    public bool IsAdding
    {
        get => isAdding;
        private set => SetProperty(ref isAdding, value);
    }

    public bool IsRemoving
    {
        get => isRemoving;
        private set => SetProperty(ref isRemoving, value);
    }

    public void SetPageActive(bool active)
    {
        isPageActive = active;
        if (!active) return;
        RefreshListFiles();
        if (!IsRestricted && SelectedListFile is not null)
            _ = SearchCurrentAsync();
    }

    public void RefreshListFiles()
    {
        OnPropertyChanged(nameof(ListFiles));
        OnPropertyChanged(nameof(HasFiles));
        var current = SelectedListFile;
        if (current is null || !ListFiles.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            suppressAutoSearch = true;
            try
            {
                SelectedListFile = FindDefaultFile();
            }
            finally
            {
                suppressAutoSearch = false;
            }
        }
    }

    public Task SearchCurrentAsync()
    {
        var file = SelectedListFile ?? ListFiles.FirstOrDefault();
        return file is null ? Task.CompletedTask : SearchListAsync(file, SearchQuery);
    }

    public Task SearchListAsync(string file, string query) => coordinator.RunAsync(async () =>
    {
        ListLines.Clear();
        foreach (var line in await lists.SearchAsync(file, query)) ListLines.Add(line);
        ShownCountText = string.IsNullOrWhiteSpace(query)
            ? ListLines.Count == 500
                ? $"Показаны первые 500 строк файла {file}. Для остальных строк используйте поиск."
                : $"Показано строк файла {file}: {ListLines.Count}."
            : $"Найдено совпадений: {ListLines.Count} (не более 500).";
    }, setActivity: active => IsSearching = active);

    public async Task AddCurrentEntryAsync()
    {
        var file = SelectedListFile ?? ListFiles.FirstOrDefault();
        if (file is null) return;
        if (!await AddListEntryAsync(file, EntryDraft)) return;
        SearchQuery = "";
        await SearchListAsync(file, "");
        EntryDraft = "";
    }

    public async Task RemoveCurrentEntryAsync()
    {
        var file = SelectedListFile ?? ListFiles.FirstOrDefault();
        if (file is null) return;
        if (!await RemoveListEntryAsync(file, EntryDraft)) return;
        SearchQuery = "";
        await SearchListAsync(file, "");
        EntryDraft = "";
    }

    public Task<bool> AddListEntryAsync(string file, string entry) => coordinator.RunAsync(async () =>
    {
        if (!await lists.WouldChangeAsync(file, entry, remove: false))
        {
            coordinator.SetMessage("Такая запись уже есть в выбранном списке. Файл не изменён.");
            return;
        }
        await BackupBeforeChangeAsync("Перед изменением " + file);
        await lists.AddEntryAsync(file, entry);
        coordinator.SetMessage($"Запись добавлена в {file}");
        coordinator.Log("INFO", $"Список {file} изменён");
    }, setActivity: active => IsAdding = active);

    public Task<bool> RemoveListEntryAsync(string file, string entry) => coordinator.RunAsync(async () =>
    {
        if (!await lists.WouldChangeAsync(file, entry, remove: true)) return;
        await BackupBeforeChangeAsync("Перед изменением " + file);
        await lists.RemoveEntryAsync(file, entry);
        coordinator.SetMessage($"Запись удалена из {file}");
        coordinator.Log("INFO", $"Список {file} изменён");
    }, setActivity: active => IsRemoving = active);

    public void OpenListsFolder() => lists.OpenFolder();

    private string? FindDefaultFile()
    {
        var files = ListFiles;
        return files.FirstOrDefault(name => name.Equals("list-general.txt", StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault();
    }

    private void NotifyEditorMetadata()
    {
        OnPropertyChanged(nameof(IsIpSetFile));
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(EntryPlaceholder));
        OnPropertyChanged(nameof(AddButtonLabel));
    }

    private async Task BackupBeforeChangeAsync(string reason)
    {
        if (backups is null) return;
        await backups.CreateAutomaticAsync(reason);
        coordinator.NotifyBackupsChanged();
    }
}
