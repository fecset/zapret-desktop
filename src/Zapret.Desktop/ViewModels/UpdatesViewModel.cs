using CommunityToolkit.Mvvm.ComponentModel;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed class UpdatesViewModel : ObservableObject
{
    private readonly IUpdateService updates;
    private readonly EngineViewModel engine;
    private readonly SettingsViewModel settings;
    private readonly DiagnosticsViewModel diagnostics;
    private readonly OperationCoordinator coordinator;
    private readonly IManagedUpdateService? managedUpdates;
    private readonly IUserDataBackupService? backups;

    private UpdateInfo? upstreamUpdate;
    private UpdateInfo? desktopUpdate;
    private bool checkingUpdates;
    private string? updateError;
    private ManagedUpdatePlan? distributionUpdatePlan;
    private ManagedUpdatePlan? desktopUpdatePlan;
    private ManagedUpdateResult? lastDistributionUpdate;
    private IpSetUpdatePlan? ipSetUpdatePlan;
    private HostsUpdatePreview? hostsPreview;
    private DataUpdateResult? hostsUpdateResult;
    private DesktopUpdateOutcome? desktopUpdateOutcome;

    private CancellationTokenSource? preparationCancellation;
    private TaskCompletionSource? preparationCompletion;
    private string preparationMessage = "";
    private double? preparationProgress;
    private string preparationStage = "";
    private string preparationDetail = "";

    private bool isUpdatingDistribution;
    private bool isUpdatingDesktop;
    private bool isPreparingIpSet;
    private bool isApplyingIpSet;
    private bool isPreviewingHosts;
    private bool isApplyingHosts;

    public UpdatesViewModel(
        IUpdateService updates,
        EngineViewModel engine,
        SettingsViewModel settings,
        DiagnosticsViewModel diagnostics,
        OperationCoordinator coordinator,
        IManagedUpdateService? managedUpdates = null,
        IUserDataBackupService? backups = null)
    {
        this.updates = updates;
        this.engine = engine;
        this.settings = settings;
        this.diagnostics = diagnostics;
        this.coordinator = coordinator;
        this.managedUpdates = managedUpdates;
        this.backups = backups;

        coordinator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OperationCoordinator.Busy) or nameof(OperationCoordinator.IsTestingStrategies))
                NotifyCommandStates();
        };
        engine.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EngineViewModel.UpstreamVersion) && UpstreamUpdate is not null)
                NotifyUpdatePresentation();
        };
    }

    public UpdateInfo? UpstreamUpdate
    {
        get => upstreamUpdate;
        private set
        {
            if (!SetProperty(ref upstreamUpdate, value)) return;
            NotifyUpdatePresentation();
        }
    }

    public UpdateInfo? DesktopUpdate
    {
        get => desktopUpdate;
        private set
        {
            if (!SetProperty(ref desktopUpdate, value)) return;
            NotifyUpdatePresentation();
        }
    }

    public bool CheckingUpdates
    {
        get => checkingUpdates;
        private set
        {
            if (!SetProperty(ref checkingUpdates, value)) return;
            OnPropertyChanged(nameof(CanCheckUpdates));
            OnPropertyChanged(nameof(UpstreamStatusText));
            OnPropertyChanged(nameof(DesktopStatusText));
        }
    }

    public string? UpdateError
    {
        get => updateError;
        private set
        {
            if (!SetProperty(ref updateError, value)) return;
            OnPropertyChanged(nameof(UpstreamStatusText));
            OnPropertyChanged(nameof(DesktopStatusText));
        }
    }

    public ManagedUpdatePlan? DistributionUpdatePlan
    {
        get => distributionUpdatePlan;
        private set
        {
            if (!SetProperty(ref distributionUpdatePlan, value)) return;
            OnPropertyChanged(nameof(ShowDistributionPlanSummary));
            OnPropertyChanged(nameof(DistributionPlanSummary));
            OnPropertyChanged(nameof(ShowUpstreamUpdateButton));
            OnPropertyChanged(nameof(UpstreamUpdateButtonLabel));
        }
    }

    public ManagedUpdatePlan? DesktopUpdatePlan
    {
        get => desktopUpdatePlan;
        private set
        {
            if (!SetProperty(ref desktopUpdatePlan, value)) return;
            OnPropertyChanged(nameof(ShowDesktopPlanSummary));
            OnPropertyChanged(nameof(DesktopPlanSummary));
            OnPropertyChanged(nameof(ShowDesktopUpdateButton));
            OnPropertyChanged(nameof(DesktopUpdateButtonLabel));
        }
    }

    public ManagedUpdateResult? LastDistributionUpdate
    {
        get => lastDistributionUpdate;
        private set => SetProperty(ref lastDistributionUpdate, value);
    }

    public IpSetUpdatePlan? IpSetUpdatePlan
    {
        get => ipSetUpdatePlan;
        private set
        {
            if (!SetProperty(ref ipSetUpdatePlan, value)) return;
            OnPropertyChanged(nameof(HasIpSetPlan));
            OnPropertyChanged(nameof(IpSetPlanSummaryText));
        }
    }

    public HostsUpdatePreview? HostsPreview
    {
        get => hostsPreview;
        private set
        {
            if (!SetProperty(ref hostsPreview, value)) return;
            OnPropertyChanged(nameof(HasHostsPreview));
            OnPropertyChanged(nameof(HostsPreviewStatusText));
            OnPropertyChanged(nameof(HostsPreviewStatusTone));
            OnPropertyChanged(nameof(ShowHostsChangeSummary));
            OnPropertyChanged(nameof(HostsChangeSummaryText));
            OnPropertyChanged(nameof(HostsCurrentContent));
            OnPropertyChanged(nameof(HostsProposedContent));
            OnPropertyChanged(nameof(CanApplyHosts));
            OnPropertyChanged(nameof(HostsApplyTip));
        }
    }

    public DataUpdateResult? HostsUpdateResult
    {
        get => hostsUpdateResult;
        private set
        {
            if (!SetProperty(ref hostsUpdateResult, value)) return;
            OnPropertyChanged(nameof(HasHostsResult));
            OnPropertyChanged(nameof(HostsResultSummary));
        }
    }

    public DesktopUpdateOutcome? DesktopUpdateOutcome
    {
        get => desktopUpdateOutcome;
        private set
        {
            if (!SetProperty(ref desktopUpdateOutcome, value)) return;
            OnPropertyChanged(nameof(ShowDesktopOutcome));
            OnPropertyChanged(nameof(DesktopOutcomeTitle));
            OnPropertyChanged(nameof(DesktopOutcomeTone));
            OnPropertyChanged(nameof(DesktopOutcomeDetail));
            OnPropertyChanged(nameof(ShowDesktopOutcomeUpstreamHint));
            OnPropertyChanged(nameof(DesktopOutcomeUpstreamHint));
        }
    }

    public bool PreparingData => preparationCancellation is not null;

    public string PreparationMessage
    {
        get => preparationMessage;
        private set => SetProperty(ref preparationMessage, value);
    }

    public double? PreparationProgress => preparationProgress;
    public bool PreparationIndeterminate => preparationProgress is null;
    public string PreparationStage => preparationStage;
    public string PreparationDetail => preparationDetail;
    public double PreparationProgressValue => (preparationProgress ?? 0) * 100;
    public string PreparationProgressStageText => string.IsNullOrWhiteSpace(preparationDetail)
        ? preparationStage
        : preparationStage + " · " + preparationDetail;
    public string PreparationProgressPercentText => preparationProgress is { } progress ? $"{progress * 100:F0}%" : "";
    public bool HasPreparationProgressPercent => preparationProgress is not null;

    // UI Presentation Properties
    public bool HasAvailableUpdates => UpstreamUpdate?.Available == true || DesktopUpdate?.Available == true;

    public string UpdateNoticeTitle
    {
        get
        {
            var count = (UpstreamUpdate?.Available == true ? 1 : 0) + (DesktopUpdate?.Available == true ? 1 : 0);
            return count > 1 ? "Доступны обновления" : "Доступно обновление";
        }
    }

    public string UpdateNoticeDetails
    {
        get
        {
            var available = new[] { UpstreamUpdate, DesktopUpdate }.Where(x => x?.Available == true);
            return string.Join("\n", available.Select(x =>
                $"{DisplayProduct(x!.Product)} {x.LocalVersion} → {x.LatestVersion}"));
        }
    }

    public bool HasWhatsNew => (DesktopUpdate?.Available == true ? DesktopUpdate : UpstreamUpdate) is not null;

    public string WhatsNewLabel
    {
        get
        {
            var notes = DesktopUpdate?.Available == true ? DesktopUpdate : UpstreamUpdate;
            return notes is null ? "Что нового" : "Что нового в " + DisplayProduct(notes.Product);
        }
    }

    public string? WhatsNewTip
    {
        get
        {
            var notes = DesktopUpdate?.Available == true ? DesktopUpdate : UpstreamUpdate;
            return notes is null ? null : $"Что нового в {DisplayProduct(notes.Product)} {notes.LatestVersion}";
        }
    }

    public string UpstreamStatusText => FormatUpdateStatus(UpstreamUpdate);
    public string DesktopStatusText => FormatUpdateStatus(DesktopUpdate);
    public string UpstreamStatusTone => UpstreamUpdate?.Available == true ? "warn" : UpstreamUpdate is null ? "muted" : "good";
    public string DesktopStatusTone => DesktopUpdate?.Available == true ? "warn" : DesktopUpdate is null ? "muted" : "good";

    public bool ShowUpstreamReleaseNotes => UpstreamUpdate is not null;
    public bool ShowDesktopReleaseNotes => DesktopUpdate is not null;
    public bool ShowUpstreamUpdateButton => DistributionUpdatePlan is not null || UpstreamUpdate?.Available == true;
    public bool ShowDesktopUpdateButton => DesktopUpdatePlan is not null || DesktopUpdate?.Available == true;
    public string UpstreamUpdateButtonLabel => DistributionUpdatePlan is null ? "Обновить zapret" : "Установить zapret";
    public string DesktopUpdateButtonLabel => DesktopUpdatePlan is null ? "Обновить и перезапустить Desktop" : "Установить и перезапустить Desktop";
    public bool ShowDistributionPlanSummary => DistributionUpdatePlan is not null;
    public string DistributionPlanSummary => DistributionUpdatePlan?.Summary ?? "";
    public bool ShowDesktopPlanSummary => DesktopUpdatePlan is not null;
    public string DesktopPlanSummary => DesktopUpdatePlan?.Summary ?? "";

    public bool ShowDesktopOutcome => DesktopUpdateOutcome is not null;
    public string DesktopOutcomeTitle => DesktopUpdateOutcome is { } outcome
        ? (outcome.Success ? $"Zapret Desktop {outcome.Version} обновлён" : "Обновление Zapret Desktop не установлено")
        : "";
    public string DesktopOutcomeTone => DesktopUpdateOutcome?.Success == true ? "good" : "bad";
    public string DesktopOutcomeDetail => DesktopUpdateOutcome?.Detail ?? "";
    public bool ShowDesktopOutcomeUpstreamHint => DesktopUpdateOutcome?.Success == true && UpstreamUpdate?.Available == true;
    public string DesktopOutcomeUpstreamHint => ShowDesktopOutcomeUpstreamHint
        ? $"Установлен zapret {UpstreamUpdate!.LocalVersion}; доступен {UpstreamUpdate.LatestVersion}. Обновите zapret отдельно."
        : "";

    public bool HasIpSetPlan => IpSetUpdatePlan is not null;
    public string IpSetPlanSummaryText => IpSetUpdatePlan is { } ipset ? ipset.Summary + $" · {ipset.EntryCount} записей" : "";
    public bool HasHostsPreview => HostsPreview is not null;
    public string HostsPreviewStatusText => HostsPreview?.HasChanges == true
        ? "Предпросмотр: файл Windows ещё не изменён."
        : "Изменений нет. Эти адреса уже записаны в hosts; повторная запись и резервная копия не нужны.";
    public string HostsPreviewStatusTone => HostsPreview?.HasChanges == true ? "text" : "good";
    public bool ShowHostsChangeSummary => HostsPreview?.HasChanges == true;
    public string HostsChangeSummaryText => HostsPreview is not { HasChanges: true } hosts ? ""
        : hosts.AddedCount == 0 && hosts.RemovedCount == 0
            ? "Адреса те же; изменится текст служебного блока. Остальные строки сохранятся."
            : $"Сопоставлений добавится: {hosts.AddedCount}. Удалится: {hosts.RemovedCount}. Остальные записи сохранятся.";
    public string HostsCurrentContent => HostsPreview?.CurrentContent ?? "";
    public string HostsProposedContent => HostsPreview?.ProposedContent ?? "";
    public bool CanApplyHosts => HostsPreview?.HasChanges == true && !PreparingData && !coordinator.IsTestingStrategies && !coordinator.Busy;
    public string? HostsApplyTip => HostsPreview?.HasChanges == false ? "Изменений нет — применять нечего" : null;
    public bool HasHostsResult => HostsUpdateResult is not null;
    public string HostsResultSummary => HostsUpdateResult?.Summary ?? "";

    public bool CanCheckUpdates => !CheckingUpdates;
    public bool CanFeatureAction => !coordinator.Busy && !PreparingData && !coordinator.IsTestingStrategies;
    public bool CanStartUpdateAction => !PreparingData && !coordinator.Busy && !coordinator.IsTestingStrategies;

    public bool IsUpdatingDistribution { get => isUpdatingDistribution; private set => SetProperty(ref isUpdatingDistribution, value); }
    public bool IsUpdatingDesktop { get => isUpdatingDesktop; private set => SetProperty(ref isUpdatingDesktop, value); }
    public bool IsPreparingIpSet { get => isPreparingIpSet; private set => SetProperty(ref isPreparingIpSet, value); }
    public bool IsApplyingIpSet { get => isApplyingIpSet; private set => SetProperty(ref isApplyingIpSet, value); }
    public bool IsPreviewingHosts { get => isPreviewingHosts; private set => SetProperty(ref isPreviewingHosts, value); }
    public bool IsApplyingHosts { get => isApplyingHosts; private set => SetProperty(ref isApplyingHosts, value); }

    public async Task CheckUpdatesAsync()
    {
        if (CheckingUpdates) return;
        CheckingUpdates = true;
        UpdateError = null;
        try
        {
            async Task<UpdateInfo?> CheckAsync(Func<Task<UpdateInfo>> check, string product)
            {
                try { return await check(); }
                catch (Exception ex)
                {
                    coordinator.Log("WARN", $"Не удалось проверить обновления {product}: {ex.Message}");
                    return null;
                }
            }

            var upstreamTask = CheckAsync(() => updates.CheckUpstreamAsync(), "zapret");
            var desktopTask = CheckAsync(() => updates.CheckDesktopAsync(engine.DesktopVersion), "Zapret Desktop");
            await Task.WhenAll(upstreamTask, desktopTask);
            UpstreamUpdate = await upstreamTask;
            DesktopUpdate = await desktopTask;

            if (UpstreamUpdate is null || DesktopUpdate is null)
            {
                UpdateError = "Не удалось проверить " + string.Join(" и ", new[]
                {
                    UpstreamUpdate is null ? "zapret" : null,
                    DesktopUpdate is null ? "Zapret Desktop" : null
                }.Where(x => x is not null)) + ". Проверьте подключение к интернету.";
            }

            var available = new[] { UpstreamUpdate, DesktopUpdate }.Where(x => x?.Available == true)
                .Select(x => $"{x!.Product} {x.LatestVersion}").ToArray();
            var message = available.Length > 0
                ? "Доступны обновления: " + string.Join(", ", available)
                : UpdateError ?? "Установлены актуальные версии zapret и Zapret Desktop";
            coordinator.SetMessage(message);
            coordinator.Log("INFO", message);
        }
        finally
        {
            CheckingUpdates = false;
        }
    }

    public Task PrepareDistributionUpdateAsync() => PrepareAsync("Загружаем и проверяем обновление zapret.",
        (progress, token) => Required(managedUpdates).PrepareDistributionAsync(progress, token), plan =>
        {
            DistributionUpdatePlan = plan;
            coordinator.SetMessage("Обновление zapret загружено и проверено. Теперь его можно установить.");
        }, previousPlanId: () => DistributionUpdatePlan?.Id);

    public async Task UpdateDistributionAsync()
    {
        IsUpdatingDistribution = true;
        try
        {
            if (DistributionUpdatePlan is null)
            {
                await PrepareDistributionUpdateAsync();
                if (DistributionUpdatePlan is null || coordinator.ExitRequested) return;
            }
            await ApplyDistributionUpdateAsync();
        }
        finally
        {
            IsUpdatingDistribution = false;
        }
    }

    public Task ApplyDistributionUpdateAsync() => coordinator.RunAsync(async () =>
    {
        var (wasProcess, wasService) = await engine.StopForUpdateAsync();
        var restarted = true;
        try
        {
            await BackupBeforeChangeAsync("Перед обновлением zapret");
            var result = await Required(managedUpdates).ApplyDistributionAsync(
                DistributionUpdatePlan ?? throw new InvalidOperationException("Сначала загрузите обновление zapret."));
            LastDistributionUpdate = result;
            DistributionUpdatePlan = null;
            MarkDistributionInstalled(result.Version);
            await settings.ReloadUserDataAsync();
            if (!wasService)
                await engine.RefreshServiceStrategyIfInstalledAsync();
        }
        finally
        {
            if (wasProcess || wasService)
            {
                try { await engine.RestartAfterUpdateAsync(wasProcess, wasService); }
                catch (Exception ex)
                {
                    restarted = false;
                    coordinator.Log("WARN", "Не удалось перезапустить Zapret после обновления: " + ex.Message);
                }
            }
        }
        coordinator.SetMessage(restarted
            ? LastDistributionUpdate.Summary
            : LastDistributionUpdate.Summary + " Запустите Zapret вручную: автоматический перезапуск не удался.");
    }, setActivity: active => IsUpdatingDistribution = active);

    public Task RollbackDistributionUpdateAsync() => coordinator.RunAsync(async () =>
    {
        await engine.RequireStoppedForFilesAsync(unloadDriver: true);
        var result = LastDistributionUpdate ?? throw new InvalidOperationException("Нет обновления для отката.");
        await Required(managedUpdates).RollbackDistributionAsync(result);
        LastDistributionUpdate = null;
        await settings.ReloadUserDataAsync();
        await engine.RefreshServiceStrategyIfInstalledAsync();
        if (UpstreamUpdate is not null)
        {
            UpstreamUpdate = UpstreamUpdate with
            {
                LocalVersion = engine.UpstreamVersion,
                Available = !string.Equals(engine.UpstreamVersion, UpstreamUpdate.LatestVersion, StringComparison.OrdinalIgnoreCase)
            };
        }
        coordinator.SetMessage("Предыдущая версия zapret восстановлена");
    });

    public Task PrepareDesktopUpdateAsync() => PrepareAsync("Загружаем и проверяем обновление Desktop.",
        (progress, token) => Required(managedUpdates).PrepareDesktopAsync(engine.DesktopVersion, progress, token), plan =>
        {
            DesktopUpdatePlan = plan;
            coordinator.SetMessage("Обновление Desktop загружено и проверено. Установка выполняется после выхода.");
        }, previousPlanId: () => DesktopUpdatePlan?.Id);

    public async Task<bool> InstallDesktopUpdateForExitAsync()
    {
        if (DesktopUpdatePlan is null || coordinator.Busy || PreparingData)
        {
            coordinator.SetMessage("Сначала загрузите обновление и дождитесь завершения текущей операции.");
            return false;
        }
        if (StopForExitAsync is not null && !await StopForExitAsync(true)) return false;
        try
        {
            await engine.EnsureStoppedForDesktopUpdateAsync();
            var scheduled = await Required(managedUpdates).ScheduleDesktopUpdateAsync(DesktopUpdatePlan, Environment.ProcessId);
            coordinator.Log("INFO", scheduled.Summary + " Журнал: " + scheduled.LogPath);
            return true;
        }
        catch (Exception ex)
        {
            coordinator.ExitRequested = false;
            coordinator.ReportError("Не удалось запланировать обновление", ex);
            return false;
        }
    }

    public async Task<bool> UpdateDesktopAsync()
    {
        IsUpdatingDesktop = true;
        try
        {
            if (DesktopUpdatePlan is null)
            {
                await PrepareDesktopUpdateAsync();
                if (DesktopUpdatePlan is null || coordinator.ExitRequested) return false;
            }
            return await InstallDesktopUpdateForExitAsync();
        }
        finally
        {
            IsUpdatingDesktop = false;
        }
    }

    public Task PrepareIpSetUpdateAsync() => PrepareAsync("Загружаем список IP-адресов.",
        token => Required(managedUpdates).PrepareIpSetAsync(token), plan => IpSetUpdatePlan = plan,
        previousPlanId: () => IpSetUpdatePlan?.Id,
        setActivity: active => IsPreparingIpSet = active);

    public Task ApplyIpSetUpdateAsync() => coordinator.RunAsync(async () =>
    {
        await engine.RequireStoppedForFilesAsync();
        await BackupBeforeChangeAsync("Перед обновлением IPSet");
        var result = await Required(managedUpdates).ApplyIpSetAsync(
            IpSetUpdatePlan ?? throw new InvalidOperationException("Сначала загрузите IPSet."));
        IpSetUpdatePlan = null;
        await settings.RefreshFiltersAsync();
        coordinator.SetMessage(result.Summary);
    }, setActivity: active => IsApplyingIpSet = active);

    public Task PreviewHostsAsync() => PrepareAsync("Готовим предпросмотр hosts.",
        token => Required(managedUpdates).PreviewHostsAsync(token), preview =>
        {
            HostsPreview = preview;
            HostsUpdateResult = null;
            coordinator.SetMessage(preview.HasChanges
                ? "Предпросмотр готов. Файл hosts ещё не изменён."
                : "Изменений нет: hosts уже содержит эти адреса.");
        }, previousPlanId: () => HostsPreview?.Id,
        setActivity: active => IsPreviewingHosts = active);

    public Task ApplyHostsAsync() => coordinator.RunAsync(async () =>
    {
        var preview = HostsPreview ?? throw new InvalidOperationException("Сначала просмотрите изменения hosts.");
        if (preview.HasChanges) await engine.RequireStoppedForFilesAsync();
        var result = await Required(managedUpdates).ApplyHostsAsync(preview);
        HostsPreview = null;
        HostsUpdateResult = result;
        if (result.Changed)
        {
            coordinator.SetMessage(result.Summary + " Обновляем диагностику...");
            await diagnostics.RefreshDiagnosticsCoreAsync();
        }
        coordinator.SetMessage(result.Summary);
    }, setActivity: active => IsApplyingHosts = active);

    public void CancelPreparation() => preparationCancellation?.Cancel();

    public async Task ReadDesktopUpdateOutcomeAsync()
    {
        if (managedUpdates is null) return;
        try
        {
            DesktopUpdateOutcome = await managedUpdates.ReadDesktopUpdateOutcomeAsync();
            if (DesktopUpdateOutcome is { } outcome)
            {
                var msg = outcome.Success
                    ? $"Zapret Desktop {outcome.Version} обновлён. {outcome.Detail}"
                    : "Ошибка: " + outcome.Detail;
                coordinator.SetMessage(msg);
                coordinator.Log(outcome.Success ? "INFO" : "ERROR", msg);
            }
        }
        catch (Exception ex)
        {
            coordinator.Log("WARN", "Не удалось прочитать результат обновления: " + ex.Message);
            coordinator.StartupWarnings.Add("Не удалось прочитать результат последнего обновления Desktop. Проверьте журнал установки.");
        }
    }

    internal Func<bool, Task<bool>>? StopForExitAsync { get; set; }

    internal async Task WaitForPendingPreparationAsync()
    {
        if (preparationCompletion is { } pending)
            await pending.Task;
    }

    internal async Task DiscardPendingPreparationsAsync(bool preserveDesktopUpdate)
    {
        var ids = new[]
        {
            DistributionUpdatePlan?.Id,
            preserveDesktopUpdate ? null : DesktopUpdatePlan?.Id,
            IpSetUpdatePlan?.Id,
            HostsPreview?.Id
        };
        foreach (var id in ids.Where(id => id is not null).Distinct())
            await DiscardPreparedPlanAsync(id);
        DistributionUpdatePlan = null;
        if (!preserveDesktopUpdate) DesktopUpdatePlan = null;
        IpSetUpdatePlan = null;
        HostsPreview = null;
    }

    public UpdateInfo? GetReleaseNotesTarget(string? product = null)
    {
        if (product == "zapret") return UpstreamUpdate;
        if (product == "Zapret Desktop") return DesktopUpdate;
        return DesktopUpdate?.Available == true ? DesktopUpdate : UpstreamUpdate;
    }

    public static bool TryValidateReleaseUri(UpdateInfo? update, string? product, out Uri? url)
    {
        url = null;
        if (update is null) return false;
        var repository = product switch
        {
            "zapret" => "Flowseal/zapret-discord-youtube",
            "Zapret Desktop" => "fecset/zapret-desktop",
            _ => update.Product.Contains("Desktop", StringComparison.OrdinalIgnoreCase)
                ? "fecset/zapret-desktop"
                : "Flowseal/zapret-discord-youtube"
        };
        if (!Uri.TryCreate(update.ReleaseUrl, UriKind.Absolute, out url) ||
            url.Scheme != Uri.UriSchemeHttps ||
            url.Host != "github.com" ||
            url.Port != 443 ||
            url.UserInfo.Length != 0 ||
            !url.AbsolutePath.StartsWith($"/{repository}/releases/", StringComparison.Ordinal))
        {
            url = null;
            return false;
        }
        return true;
    }

    private Task PrepareAsync<T>(string label, Func<CancellationToken, Task<T>> prepare, Action<T> publish,
        Func<string?>? previousPlanId = null, Action<bool>? setActivity = null) =>
        PrepareAsync(label, (_, token) => prepare(token), publish, previousPlanId, setActivity);

    private async Task PrepareAsync<T>(string label,
        Func<IProgress<ManagedUpdateProgress>, CancellationToken, Task<T>> prepare, Action<T> publish,
        Func<string?>? previousPlanId = null, Action<bool>? setActivity = null)
    {
        if (coordinator.Busy || PreparingData || coordinator.ExitRequested)
        {
            coordinator.SetMessage("Дождитесь завершения текущей операции или отмените подготовку.");
            return;
        }
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        preparationCancellation = cancellation;
        preparationCompletion = completion;
        coordinator.IsPreparingData = true;
        setActivity?.Invoke(true);
        PreparationMessage = label + " Можно продолжать управлять Zapret или отменить подготовку.";
        preparationProgress = null;
        preparationStage = "Подготовка";
        preparationDetail = "";
        NotifyPreparationChanged();

        var progress = new Progress<ManagedUpdateProgress>(value =>
        {
            if (preparationCancellation != cancellation) return;
            preparationProgress = value.Fraction;
            preparationStage = value.Stage;
            preparationDetail = FormatProgressDetail(value);
            NotifyPreparationProgressChanged();
        });

        try
        {
            var result = await Task.Run(() => prepare(progress, cancellation.Token), cancellation.Token);
            if (cancellation.IsCancellationRequested || coordinator.ExitRequested)
            {
                await DiscardPreparedPlanAsync(PreparedPlanId(result));
                if (!coordinator.ExitRequested) coordinator.SetMessage("Подготовка отменена. Установленные файлы не изменены.");
                return;
            }
            var previous = previousPlanId?.Invoke();
            publish(result);
            if (previous != PreparedPlanId(result)) await DiscardPreparedPlanAsync(previous);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!coordinator.ExitRequested) coordinator.SetMessage("Подготовка отменена. Установленные файлы не изменены.");
        }
        catch (Exception ex)
        {
            if (!coordinator.ExitRequested) coordinator.ReportError("Не удалось подготовить данные", ex);
        }
        finally
        {
            setActivity?.Invoke(false);
            preparationCancellation = null;
            preparationCompletion = null;
            coordinator.IsPreparingData = false;
            PreparationMessage = "";
            preparationProgress = null;
            preparationStage = "";
            preparationDetail = "";
            NotifyPreparationChanged();
            completion.TrySetResult();
        }
    }

    private void NotifyPreparationChanged()
    {
        OnPropertyChanged(nameof(PreparingData));
        OnPropertyChanged(nameof(CanFeatureAction));
        OnPropertyChanged(nameof(CanStartUpdateAction));
        OnPropertyChanged(nameof(CanApplyHosts));
        NotifyPreparationProgressChanged();
    }

    private void NotifyPreparationProgressChanged()
    {
        OnPropertyChanged(nameof(PreparationProgress));
        OnPropertyChanged(nameof(PreparationIndeterminate));
        OnPropertyChanged(nameof(PreparationStage));
        OnPropertyChanged(nameof(PreparationDetail));
        OnPropertyChanged(nameof(PreparationProgressValue));
        OnPropertyChanged(nameof(PreparationProgressStageText));
        OnPropertyChanged(nameof(PreparationProgressPercentText));
        OnPropertyChanged(nameof(HasPreparationProgressPercent));
    }

    private void NotifyUpdatePresentation()
    {
        OnPropertyChanged(nameof(HasAvailableUpdates));
        OnPropertyChanged(nameof(UpdateNoticeTitle));
        OnPropertyChanged(nameof(UpdateNoticeDetails));
        OnPropertyChanged(nameof(HasWhatsNew));
        OnPropertyChanged(nameof(WhatsNewLabel));
        OnPropertyChanged(nameof(WhatsNewTip));
        OnPropertyChanged(nameof(UpstreamStatusText));
        OnPropertyChanged(nameof(DesktopStatusText));
        OnPropertyChanged(nameof(UpstreamStatusTone));
        OnPropertyChanged(nameof(DesktopStatusTone));
        OnPropertyChanged(nameof(ShowUpstreamReleaseNotes));
        OnPropertyChanged(nameof(ShowDesktopReleaseNotes));
        OnPropertyChanged(nameof(ShowUpstreamUpdateButton));
        OnPropertyChanged(nameof(ShowDesktopUpdateButton));
        OnPropertyChanged(nameof(ShowDesktopOutcomeUpstreamHint));
        OnPropertyChanged(nameof(DesktopOutcomeUpstreamHint));
    }

    private void NotifyCommandStates()
    {
        OnPropertyChanged(nameof(CanFeatureAction));
        OnPropertyChanged(nameof(CanStartUpdateAction));
        OnPropertyChanged(nameof(CanApplyHosts));
    }

    private static string? PreparedPlanId<T>(T result) => result switch
    {
        ManagedUpdatePlan update => update.Id,
        IpSetUpdatePlan ipset => ipset.Id,
        HostsUpdatePreview hosts => hosts.Id,
        _ => null
    };

    private async Task DiscardPreparedPlanAsync(string? id)
    {
        if (id is null || managedUpdates is null) return;
        try { await managedUpdates.DiscardPreparedAsync(id); }
        catch (Exception ex)
        {
            coordinator.Log("WARN", "Не удалось очистить временные данные подготовки " + id + ": " + ex.Message);
            if (!coordinator.ExitRequested)
                coordinator.AppendMessage(" Не удалось удалить прежние временные данные; подробности в журнале.");
        }
    }

    private async Task BackupBeforeChangeAsync(string reason)
    {
        if (backups is null) return;
        await backups.CreateAutomaticAsync(reason);
        coordinator.NotifyBackupsChanged();
    }

    private void MarkDistributionInstalled(string version)
    {
        if (UpstreamUpdate is null)
        {
            UpstreamUpdate = new UpdateInfo("zapret", version, version, "", false);
            return;
        }
        UpstreamUpdate = UpstreamUpdate with
        {
            LocalVersion = version,
            Available = !string.Equals(version, UpstreamUpdate.LatestVersion, StringComparison.OrdinalIgnoreCase)
        };
    }

    private static string DisplayProduct(string product) =>
        product.Equals("Desktop", StringComparison.OrdinalIgnoreCase) ? "Zapret Desktop" : product;

    private string FormatUpdateStatus(UpdateInfo? update) => update is null
        ? CheckingUpdates ? "Проверка…" : UpdateError ?? "Проверка ещё не выполнена"
        : update.Available
            ? $"Установлена {update.LocalVersion} → доступна {update.LatestVersion}"
            : $"Установлена {update.LocalVersion} · актуальная версия";

    private static string FormatProgressDetail(ManagedUpdateProgress progress)
    {
        if (progress.BytesReceived <= 0) return "";
        var received = FormatBytes(progress.BytesReceived);
        return progress.TotalBytes is > 0 ? $"{received} из {FormatBytes(progress.TotalBytes.Value)}" : received;
    }

    private static string FormatBytes(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024d * 1024):F1} МБ"
        : $"{Math.Max(1, bytes / 1024)} КБ";

    private static T Required<T>(T? instance) where T : class =>
        instance ?? throw new InvalidOperationException("Компонент недоступен в этой конфигурации приложения.");
}
