using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed record RestorablePayloadItem(string Target, string ButtonLabel);

public sealed class SettingsViewModel : ObservableObject
{
    private readonly IFilterService filters;
    private readonly ISettingsStore settingsStore;
    private readonly IStartupService startup;
    private readonly IFakePayloadService fakes;
    private readonly EngineViewModel engine;
    private readonly OperationCoordinator coordinator;
    private readonly IUserDataBackupService? backups;
    private readonly IPayloadRecoveryService? payloadRecovery;

    private bool settingsSavePending;
    private GameFilterSettings game = new(GameFilterMode.Disabled, "1024-65535", "1024-65535");
    private IpSetMode ipset;
    private YoutubeWsMode youtubeWs = YoutubeWsMode.WsDisorder;
    private string? selectedFakePayload;
    private IReadOnlyDictionary<string, PayloadInspection> payloadStates = new Dictionary<string, PayloadInspection>();
    private UserDataBackupInfo? selectedBackup;
    private bool recoveryConsent;
    private bool serviceAutoStart;

    private bool isSavingSettings;
    private bool isApplyingFilters;
    private bool isApplyingAndRestartingFilters;
    private bool isCreatingBackup;
    private bool isExporting;
    private bool isImporting;
    private bool isRestoringBackup;
    private string? activeServiceAction;
    private string? activeFakeTarget;
    private string? activeRestoreTarget;

    public SettingsViewModel(
        IFilterService filters,
        ISettingsStore settingsStore,
        IStartupService startup,
        IFakePayloadService fakes,
        EngineViewModel engine,
        OperationCoordinator coordinator,
        IUserDataBackupService? backups = null,
        IPayloadRecoveryService? payloadRecovery = null)
    {
        this.filters = filters;
        this.settingsStore = settingsStore;
        this.startup = startup;
        this.fakes = fakes;
        this.engine = engine;
        this.coordinator = coordinator;
        this.backups = backups;
        this.payloadRecovery = payloadRecovery;

        selectedFakePayload = FakePayloads.FirstOrDefault();
        serviceAutoStart = engine.ServiceAutoStart;

        engine.FiltersRefreshed += (nextGame, nextIpSet, nextYoutubeWs) =>
        {
            Game = nextGame;
            IpSet = nextIpSet;
            YoutubeWs = nextYoutubeWs;
        };
        engine.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EngineViewModel.Settings))
            {
                OnPropertyChanged(nameof(Settings));
            }
            else if (e.PropertyName is nameof(EngineViewModel.Status) or nameof(EngineViewModel.ServiceAutoStart)
                or nameof(EngineViewModel.SelectedStrategy) or nameof(EngineViewModel.IsAdministrator))
            {
                if (e.PropertyName == nameof(EngineViewModel.ServiceAutoStart))
                    SetProperty(ref serviceAutoStart, engine.ServiceAutoStart, nameof(ServiceAutoStart));
                NotifyServiceAndFilterStates();
            }
        };
        coordinator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OperationCoordinator.Busy) or nameof(OperationCoordinator.IsPreparingData)
                or nameof(OperationCoordinator.IsTestingStrategies))
            {
                NotifyServiceAndFilterStates();
                OnPropertyChanged(nameof(CanFeatureAction));
            }
            else if (e.PropertyName == nameof(OperationCoordinator.RecoveryRequired))
            {
                OnPropertyChanged(nameof(RecoveryRequired));
            }
        };
        coordinator.BackupsChanged += () => _ = ReloadBackupsAsync();
    }

    public DesktopSettings Settings
    {
        get => engine.Settings;
        private set
        {
            engine.Settings = value;
            OnPropertyChanged();
        }
    }

    public SettingsDraft Draft { get; } = new();
    public ObservableCollection<UserDataBackupInfo> Backups { get; } = [];
    public ObservableCollection<RestorablePayloadItem> RestorablePayloads { get; } = [];

    public IReadOnlyList<GameFilterMode> GameModes { get; } = Enum.GetValues<GameFilterMode>();
    public IReadOnlyList<IpSetMode> IpSetModes { get; } = Enum.GetValues<IpSetMode>();
    public IReadOnlyList<YoutubeWsMode> YoutubeWsModes { get; } = Enum.GetValues<YoutubeWsMode>();
    public IReadOnlyList<string> ThemeOptions { get; } = ["System", "Light", "Dark"];
    public IReadOnlyList<string> FakePayloads => fakes?.GetAvailablePayloads() ?? [];

    public GameFilterSettings Game
    {
        get => game;
        private set => SetProperty(ref game, value);
    }

    public IpSetMode IpSet
    {
        get => ipset;
        private set => SetProperty(ref ipset, value);
    }

    public YoutubeWsMode YoutubeWs
    {
        get => youtubeWs;
        private set => SetProperty(ref youtubeWs, value);
    }

    public string? SelectedFakePayload
    {
        get => selectedFakePayload;
        set => SetProperty(ref selectedFakePayload, value);
    }

    public IReadOnlyDictionary<string, PayloadInspection> PayloadStates
    {
        get => payloadStates;
        private set
        {
            if (!SetProperty(ref payloadStates, value)) return;
            UpdateRestorablePayloads();
        }
    }

    public bool ShowDiscordRestore => PayloadStates.TryGetValue("ACTIVE_DISCORD_UDP.bin", out var state) && state.CanRestore && !state.IsOriginal;
    public bool ShowGameRestore => PayloadStates.TryGetValue("ACTIVE_GAME_UDP.bin", out var state) && state.CanRestore && !state.IsOriginal;
    public bool ShowPayloadRecoverySection => RestorablePayloads.Count > 0;

    public UserDataBackupInfo? SelectedBackup
    {
        get => selectedBackup;
        set => SetProperty(ref selectedBackup, value);
    }

    public bool HasNoBackups => Backups.Count == 0;
    public bool RecoveryRequired => coordinator.RecoveryRequired;

    public bool RecoveryConsent
    {
        get => recoveryConsent;
        set => SetProperty(ref recoveryConsent, value);
    }

    public bool ServiceAutoStart
    {
        get => serviceAutoStart;
        set
        {
            if (!SetProperty(ref serviceAutoStart, value)) return;
            _ = SetServiceAutoStartAsync(value);
        }
    }

    private async Task SetServiceAutoStartAsync(bool enabled)
    {
        try
        {
            await engine.ServiceAsync(enabled ? "auto" : "manual");
        }
        finally
        {
            if (serviceAutoStart != engine.ServiceAutoStart)
            {
                Dispatcher.UIThread.Post(() =>
                    SetProperty(ref serviceAutoStart, engine.ServiceAutoStart, nameof(ServiceAutoStart)));
            }
        }
    }

    // Service presentation properties
    public string ServiceStatusText =>
        $"Сейчас: {EngineViewModel.FormatServiceLabel(engine.Status?.ServiceStatus)}. Служба позволяет запускать Zapret вместе с Windows.";

    public bool ShowServiceConflictWarning => engine.Status?.State is ZapretRunState.Running or ZapretRunState.External;
    public bool ShowServiceInstall => engine.Status?.ServiceStatus == "NotInstalled";
    public bool ShowServiceRunningActions => engine.Status?.ServiceStatus == "Running";
    public bool ShowServiceStoppedActions => engine.Status?.ServiceStatus is not null and not "NotInstalled" and not "Running";
    public bool ShowRemoveService => engine.Status?.ServiceStatus is not null and not "NotInstalled";
    public bool ShowServiceAutoStart => engine.Status?.ServiceStatus is not null and not "NotInstalled";
    public bool ShowElevationButton => !engine.IsAdministrator;

    public bool CanEngineAction => !coordinator.Busy && !coordinator.IsTestingStrategies;
    public bool CanApplyAndRestartFilters => !coordinator.Busy && !coordinator.IsTestingStrategies &&
        engine.SelectedStrategy is not null && engine.Status?.State != ZapretRunState.External;
    public bool CanFeatureAction => !coordinator.Busy && !coordinator.IsPreparingData && !coordinator.IsTestingStrategies;

    public bool IsSavingSettings { get => isSavingSettings; private set => SetProperty(ref isSavingSettings, value); }
    public bool IsApplyingFilters { get => isApplyingFilters; private set => SetProperty(ref isApplyingFilters, value); }
    public bool IsApplyingAndRestartingFilters { get => isApplyingAndRestartingFilters; private set => SetProperty(ref isApplyingAndRestartingFilters, value); }
    public bool IsCreatingBackup { get => isCreatingBackup; private set => SetProperty(ref isCreatingBackup, value); }
    public bool IsExporting { get => isExporting; private set => SetProperty(ref isExporting, value); }
    public bool IsImporting { get => isImporting; private set => SetProperty(ref isImporting, value); }
    public bool IsRestoringBackup { get => isRestoringBackup; private set => SetProperty(ref isRestoringBackup, value); }
    public bool IsReplacingDiscordFake => activeFakeTarget == "ACTIVE_DISCORD_UDP.bin";
    public bool IsReplacingGameFake => activeFakeTarget == "ACTIVE_GAME_UDP.bin";

    public string? ActiveServiceAction
    {
        get => activeServiceAction;
        private set
        {
            if (!SetProperty(ref activeServiceAction, value)) return;
            OnPropertyChanged(nameof(IsInstallingService));
            OnPropertyChanged(nameof(IsStoppingService));
            OnPropertyChanged(nameof(IsRestartingService));
            OnPropertyChanged(nameof(IsStartingService));
            OnPropertyChanged(nameof(IsRemovingService));
        }
    }

    public bool IsInstallingService => ActiveServiceAction == "install";
    public bool IsStoppingService => ActiveServiceAction == "stop";
    public bool IsRestartingService => ActiveServiceAction == "restart";
    public bool IsStartingService => ActiveServiceAction == "start";
    public bool IsRemovingService => ActiveServiceAction == "remove";

    public string? ActiveRestoreTarget
    {
        get => activeRestoreTarget;
        private set => SetProperty(ref activeRestoreTarget, value);
    }

    public bool IsRestoringTarget(string target) => ActiveRestoreTarget == target;

    public event Action? ThemeChanged;
    public event Action? UserDataReloaded;

    public async Task ServiceActionAsync(string action)
    {
        ActiveServiceAction = action;
        try { await engine.ServiceAsync(action); }
        finally { ActiveServiceAction = null; }
    }

    public void RequestElevation() => engine.RequestElevation();

    public void SyncStartupRegistration()
    {
        try
        {
            Settings.StartWithWindows = startup.IsEnabled();
            if (startup.MigrateLegacyRegistration())
                coordinator.Log("INFO", "Автозапуск приложения перенесён в Планировщик заданий Windows.");
        }
        catch (Exception ex)
        {
            coordinator.Log("WARN", "Не удалось обновить автозапуск приложения: " + ex.Message);
            coordinator.SetMessage("Не удалось обновить автозапуск. Повторно сохраните настройки: " + ex.Message);
        }
        OnPropertyChanged(nameof(Settings));
    }

    public void LoadDraftFromCurrent() => Draft.Load(Settings, Game, IpSet, YoutubeWs);

    public async Task LoadFeatureDataAsync()
    {
        try
        {
            await ReloadBackupsAsync();
            await LoadPayloadStatesAsync();
        }
        catch (Exception ex)
        {
            coordinator.Log("WARN", "Не удалось прочитать резервные копии или историю: " + ex.Message);
        }
    }

    public Task RefreshFeatureDataAsync() => coordinator.RunAsync(LoadFeatureDataAsync);

    internal async Task BackupBeforeChangeAsync(string reason)
    {
        if (backups is null) return;
        await backups.CreateAutomaticAsync(reason);
        await ReloadBackupsAsync();
    }

    internal async Task ReloadBackupsAsync()
    {
        if (backups is null) return;
        var items = await backups.GetBackupsAsync();
        Backups.Clear();
        foreach (var item in items) Backups.Add(item);
        if (SelectedBackup is null || !Backups.Any(b => b.Id == SelectedBackup.Id))
            SelectedBackup = Backups.FirstOrDefault();
        OnPropertyChanged(nameof(HasNoBackups));
    }

    internal async Task LoadPayloadStatesAsync()
    {
        if (payloadRecovery is null) return;
        var states = new Dictionary<string, PayloadInspection>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in new[] { "ACTIVE_DISCORD_UDP.bin", "ACTIVE_GAME_UDP.bin" })
            states[target] = await payloadRecovery.InspectAsync(target);
        PayloadStates = states;
    }

    public Task SaveSettingsAsync() => coordinator.RunAsync(async () =>
    {
        var updated = Draft.ToSettings(Settings);
        if (!settingsSavePending && updated.StartWithWindows == Settings.StartWithWindows &&
            updated.StartZapretOnLaunch == Settings.StartZapretOnLaunch &&
            updated.StartInTray == Settings.StartInTray &&
            updated.MinimizeToTray == Settings.MinimizeToTray &&
            updated.CheckUpdates == Settings.CheckUpdates &&
            updated.CheckConnectionAfterStart == Settings.CheckConnectionAfterStart &&
            updated.Theme == Settings.Theme)
        {
            coordinator.SetMessage("Настройки не изменились");
            return;
        }
        var previousStartup = startup.IsEnabled();
        try
        {
            startup.SetEnabled(updated.StartWithWindows);
            await settingsStore.SaveAsync(updated);
        }
        catch (Exception failure)
        {
            settingsSavePending = true;
            var failures = new List<Exception> { failure };
            try { startup.SetEnabled(previousStartup); }
            catch (Exception rollback) { failures.Add(rollback); }
            try
            {
                Settings.StartWithWindows = startup.IsEnabled();
                Draft.StartWithWindows = Settings.StartWithWindows;
                OnPropertyChanged(nameof(Settings));
            }
            catch (Exception refresh)
            {
                failures.Add(new InvalidOperationException("Не удалось проверить фактическое состояние автозапуска.", refresh));
            }
            if (failures.Count > 1)
                throw new AggregateException("Не удалось сохранить настройки. Проверьте состояние автозапуска и повторите сохранение.", failures);
            throw;
        }
        settingsSavePending = false;
        Settings = updated;
        ThemeChanged?.Invoke();
        coordinator.SetMessage("Настройки сохранены");
    }, setActivity: active => IsSavingSettings = active);

    public async Task ApplyFilterDraftAsync(bool restart = false)
    {
        if (coordinator.IsPreparingData)
        {
            coordinator.SetMessage("Перед применением фильтров завершите или отмените подготовку данных.");
            return;
        }
        var gameDraft = Draft.GameFilter;
        var ipsetDraft = Draft.IpSetMode;
        var youtubeWsDraft = Draft.YoutubeWsMode;
        var saved = false;
        async Task ApplyAsync()
        {
            FilterRules.Validate(gameDraft, ipsetDraft);
            if (gameDraft == await filters.GetGameFilterAsync() &&
                ipsetDraft == await filters.GetIpSetModeAsync() &&
                youtubeWsDraft == await filters.GetYoutubeWsModeAsync())
            {
                coordinator.SetMessage("Фильтры не изменились");
                if (restart) await engine.ApplyAndRestartCoreAsync();
                return;
            }
            await BackupBeforeChangeAsync("Перед применением фильтров");
            await filters.SetFiltersAsync(gameDraft, ipsetDraft, youtubeWsDraft);
            saved = true;
            Game = await filters.GetGameFilterAsync();
            IpSet = await filters.GetIpSetModeAsync();
            YoutubeWs = await filters.GetYoutubeWsModeAsync();
            await engine.MarkChangedFiltersAsync();
            coordinator.SetMessage("Фильтры сохранены. Изменения вступят в силу при следующем запуске Zapret.");
            if (restart) await engine.ApplyAndRestartCoreAsync();
        }

        if (restart)
            await engine.RunEngineActionAsync(ApplyAsync, setActivity: active => IsApplyingAndRestartingFilters = active);
        else
            await coordinator.RunAsync(ApplyAsync, setActivity: active => IsApplyingFilters = active);

        if (restart && saved && coordinator.Message.StartsWith("Ошибка:", StringComparison.Ordinal))
            coordinator.SetMessage("Ошибка: фильтры сохранены, но перезапуск не выполнен. " + coordinator.Message[7..]);
    }

    public Task SetGameAsync(GameFilterMode mode, string tcp, string udp) => coordinator.RunAsync(async () =>
    {
        var value = new GameFilterSettings(mode, tcp, udp);
        FilterRules.Validate(value, await filters.GetIpSetModeAsync());
        if (value == await filters.GetGameFilterAsync())
        {
            coordinator.SetMessage("Game Filter не изменился");
            return;
        }
        await BackupBeforeChangeAsync("Перед изменением Game Filter");
        await filters.SetGameFilterAsync(value);
        Game = await filters.GetGameFilterAsync();
        Draft.SetGame(Game);
        await engine.MarkChangedFiltersAsync();
        coordinator.SetMessage("Game Filter изменён. Перезапустите активную стратегию.");
        coordinator.Log("INFO", $"Game Filter: {mode}");
    });

    public Task SetIpSetAsync(IpSetMode mode) => coordinator.RunAsync(async () =>
    {
        FilterRules.Validate(await filters.GetGameFilterAsync(), mode);
        if (mode == await filters.GetIpSetModeAsync())
        {
            coordinator.SetMessage("IPSet Filter не изменился");
            return;
        }
        await BackupBeforeChangeAsync("Перед изменением IPSet Filter");
        await filters.SetIpSetModeAsync(mode);
        IpSet = await filters.GetIpSetModeAsync();
        Draft.IpSetMode = IpSet;
        await engine.MarkChangedFiltersAsync();
        coordinator.SetMessage("IPSet Filter изменён. Перезапустите активную стратегию.");
        coordinator.Log("INFO", $"IPSet Filter: {mode}");
    });

    public Task SetYoutubeWsAsync(YoutubeWsMode mode) => coordinator.RunAsync(async () =>
    {
        if (mode == await filters.GetYoutubeWsModeAsync())
        {
            coordinator.SetMessage("Режим YouTube WS не изменился");
            return;
        }
        await BackupBeforeChangeAsync("Перед изменением YouTube WS");
        await filters.SetYoutubeWsModeAsync(mode);
        YoutubeWs = await filters.GetYoutubeWsModeAsync();
        Draft.YoutubeWsMode = YoutubeWs;
        await engine.MarkChangedFiltersAsync();
        coordinator.SetMessage("Режим YouTube WS изменён. Перезапустите активную стратегию.");
        coordinator.Log("INFO", $"YouTube WS: {mode}");
    });

    public Task ReplaceFakeAsync(string target, string source) => coordinator.RunAsync(async () =>
    {
        await BackupBeforeChangeAsync("Перед заменой " + target);
        await fakes.ReplaceAsync(target, source);
        await LoadPayloadStatesAsync();
        coordinator.SetMessage("Активный fake payload заменён. Перезапустите стратегию.");
        coordinator.Log("INFO", $"Заменён {target} из {source}");
    }, setActivity: active =>
    {
        activeFakeTarget = active ? target : null;
        OnPropertyChanged(nameof(IsReplacingDiscordFake));
        OnPropertyChanged(nameof(IsReplacingGameFake));
    });

    public Task RestorePayloadAsync(string target) => coordinator.RunAsync(async () =>
    {
        await engine.RequireStoppedForFilesAsync();
        await BackupBeforeChangeAsync("Перед восстановлением " + target);
        await Required(payloadRecovery).RestoreOriginalAsync(target);
        await LoadPayloadStatesAsync();
        coordinator.SetMessage("Замена файла отменена. Перезапустите стратегию, чтобы применить изменение.");
    }, setActivity: active => ActiveRestoreTarget = active ? target : null);

    public Task CreateBackupAsync() => coordinator.RunAsync(async () =>
    {
        await engine.RequireStoppedForFilesAsync();
        await Required(backups).CreateAsync("Ручная резервная копия");
        await ReloadBackupsAsync();
        coordinator.SetMessage("Резервная копия создана");
    }, setActivity: active => IsCreatingBackup = active);

    public Task ExportUserDataAsync(Stream destination) => coordinator.RunAsync(async () =>
    {
        await engine.RequireStoppedForFilesAsync();
        await Required(backups).ExportAsync(destination);
        coordinator.SetMessage("Пользовательские данные экспортированы");
    }, setActivity: active => IsExporting = active);

    public Task ImportUserDataAsync(Stream source) => coordinator.RunAsync(async () =>
    {
        await engine.RequireStoppedForFilesAsync(allowRecovery: true);
        await Required(backups).ImportAsync(source);
        await engine.ConfirmRecoveryAsync();
        await ReloadUserDataAsync(resetDraft: true);
        coordinator.SetMessage("Данные импортированы");
    }, setActivity: active => IsImporting = active);

    public Task RestoreBackupAsync(string id) => coordinator.RunAsync(async () =>
    {
        await engine.RequireStoppedForFilesAsync(allowRecovery: true);
        await Required(backups).RestoreAsync(id);
        await engine.ConfirmRecoveryAsync();
        await ReloadUserDataAsync(resetDraft: true);
        coordinator.SetMessage("Резервная копия восстановлена");
    }, setActivity: active => IsRestoringBackup = active);

    public Task RestoreSelectedBackupAsync()
    {
        if (SelectedBackup is not { } backup) return Task.CompletedTask;
        if (RecoveryRequired && !RecoveryConsent)
        {
            coordinator.ReportError("Восстановление не подтверждено",
                new InvalidOperationException("Отметьте подтверждение восстановления из выбранной копии."));
            return Task.CompletedTask;
        }
        return RestoreBackupAsync(backup.Id);
    }

    public bool ValidateRecoveryConsentBeforeImport()
    {
        if (!RecoveryRequired || RecoveryConsent) return true;
        coordinator.ReportError("Восстановление не подтверждено",
            new InvalidOperationException("Отметьте подтверждение восстановления из выбранной копии."));
        return false;
    }

    internal async Task RefreshFiltersAsync()
    {
        Game = await filters.GetGameFilterAsync();
        IpSet = await filters.GetIpSetModeAsync();
        YoutubeWs = await filters.GetYoutubeWsModeAsync();
    }

    internal async Task ReloadUserDataAsync(bool resetDraft = false)
    {
        var loaded = await settingsStore.LoadAsync();
        loaded.StartWithWindows = startup.IsEnabled();
        Settings = loaded;
        await engine.ReloadStrategiesAsync();
        Game = await filters.GetGameFilterAsync();
        IpSet = await filters.GetIpSetModeAsync();
        YoutubeWs = await filters.GetYoutubeWsModeAsync();
        if (resetDraft) Draft.Load(Settings, Game, IpSet, YoutubeWs);
        coordinator.FiltersNeedRestart = false;
        OnPropertyChanged(nameof(FakePayloads));
        if (SelectedFakePayload is null || !FakePayloads.Contains(SelectedFakePayload))
            SelectedFakePayload = FakePayloads.FirstOrDefault();
        UserDataReloaded?.Invoke();
        if (resetDraft) ThemeChanged?.Invoke();
        await LoadFeatureDataAsync();
    }

    private void UpdateRestorablePayloads()
    {
        RestorablePayloads.Clear();
        foreach (var (target, label) in new[] { ("ACTIVE_DISCORD_UDP.bin", "Discord"), ("ACTIVE_GAME_UDP.bin", "игр") })
        {
            if (PayloadStates.TryGetValue(target, out var state) && state.CanRestore && !state.IsOriginal)
                RestorablePayloads.Add(new RestorablePayloadItem(target, "Отменить замену для " + label));
        }
        OnPropertyChanged(nameof(ShowDiscordRestore));
        OnPropertyChanged(nameof(ShowGameRestore));
        OnPropertyChanged(nameof(ShowPayloadRecoverySection));
    }

    private void NotifyServiceAndFilterStates()
    {
        OnPropertyChanged(nameof(ServiceStatusText));
        OnPropertyChanged(nameof(ShowServiceConflictWarning));
        OnPropertyChanged(nameof(ShowServiceInstall));
        OnPropertyChanged(nameof(ShowServiceRunningActions));
        OnPropertyChanged(nameof(ShowServiceStoppedActions));
        OnPropertyChanged(nameof(ShowRemoveService));
        OnPropertyChanged(nameof(ShowServiceAutoStart));
        OnPropertyChanged(nameof(ShowElevationButton));
        OnPropertyChanged(nameof(ServiceAutoStart));
        OnPropertyChanged(nameof(CanEngineAction));
        OnPropertyChanged(nameof(CanApplyAndRestartFilters));
    }

    private static T Required<T>(T? instance) where T : class =>
        instance ?? throw new InvalidOperationException("Компонент недоступен в этой конфигурации приложения.");
}
