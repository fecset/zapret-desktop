using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed partial class ConnectionTargetViewModel : ObservableObject
{
    public string Name { get; }
    [ObservableProperty] private bool isExpanded;
    [ObservableProperty] private string statusText = "Не проверялось";
    [ObservableProperty] private string durationText = "—";
    [ObservableProperty] private string detailText = "Запустите проверку соединения.";
    [ObservableProperty] private string tone = "muted";

    public ConnectionTargetViewModel(string name) => Name = name;

    public string AutomationDetailsId => "ConnectionDetails:" + Name;
    public string AutomationDisclosureId => "ConnectionDisclosure:" + Name;
    public string DisclosureName => "Подробности " + Name;
    public string DisclosureHelpText => IsExpanded ? "Подробности раскрыты" : "Подробности свёрнуты";

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(DisclosureHelpText));

    public void ToggleExpanded() => IsExpanded = !IsExpanded;
}

public sealed class EngineViewModel : ObservableObject
{
    private readonly IZapretDistribution distribution;
    private readonly IStrategyProvider strategies;
    private readonly IZapretProcessManager process;
    private readonly IServiceManager service;
    private readonly IFilterService filters;
    private readonly ISettingsStore settingsStore;
    private readonly IPrivilegeService privilege;
    private readonly IStrategyTester tester;
    private readonly OperationCoordinator coordinator;
    private readonly IConnectionHealthService? connection;
    private readonly SemaphoreSlim statusRefreshGate = new(1, 1);

    private DesktopSettings settings = new();
    private ZapretStrategy? selectedStrategy;
    private ZapretStatus? status;
    private bool serviceAutoStart;
    private ConnectionHealthResult? connectionHealth;
    private string? connectionError;
    private CancellationTokenSource? connectionCancellation;
    private long connectionVersion;
    private bool outputSubscribed;
    private string? activeStartStrategyId;
    private string? activeSelectStrategyId;
    private bool isStopping;
    private bool isApplyingAndRestarting;
    private bool isUnloadingDriver;
    private bool startupRecoverySucceeded = true;

    public EngineViewModel(
        IZapretDistribution distribution,
        IStrategyProvider strategies,
        IZapretProcessManager process,
        IServiceManager service,
        IFilterService filters,
        ISettingsStore settingsStore,
        IPrivilegeService privilege,
        IStrategyTester tester,
        OperationCoordinator coordinator,
        IConnectionHealthService? connection = null)
    {
        this.distribution = distribution;
        this.strategies = strategies;
        this.process = process;
        this.service = service;
        this.filters = filters;
        this.settingsStore = settingsStore;
        this.privilege = privilege;
        this.tester = tester;
        this.coordinator = coordinator;
        this.connection = connection;

        ConnectionTargets.Add(new ConnectionTargetViewModel("YouTube"));
        ConnectionTargets.Add(new ConnectionTargetViewModel("Discord"));
        UpdateConnectionTargets();

        coordinator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OperationCoordinator.Busy))
            {
                NotifyEngineCommandStates();
            }
            else if (e.PropertyName == nameof(OperationCoordinator.FiltersNeedRestart))
            {
                OnPropertyChanged(nameof(FiltersNeedRestart));
                OnPropertyChanged(nameof(FilterRestartNotice));
                OnPropertyChanged(nameof(IsRestartPending));
                OnPropertyChanged(nameof(RestartNoticeText));
                OnPropertyChanged(nameof(ShowRestartNotice));
                OnPropertyChanged(nameof(CanApplyAndRestart));
            }
            else if (e.PropertyName == nameof(OperationCoordinator.RecoveryRequired))
            {
                OnPropertyChanged(nameof(RecoveryRequired));
            }
            else if (e.PropertyName == nameof(OperationCoordinator.IsTestingStrategies))
            {
                NotifyEngineCommandStates();
            }
        };
    }

    public ObservableCollection<ZapretStrategy> Strategies { get; } = [];
    public ObservableCollection<ConnectionTargetViewModel> ConnectionTargets { get; } = [];

    public IReadOnlyList<string> DistributionProblems => distribution?.Validate() ?? [];
    public string UpstreamVersion => distribution?.Version ?? "неизвестна";
    public string DesktopVersion => typeof(EngineViewModel).Assembly.GetName().Version?.ToString(3) ?? "неизвестна";
    public string DistributionPath => distribution?.Root ?? "";
    public bool IsAdministrator => privilege?.IsAdministrator ?? false;

    public DesktopSettings Settings
    {
        get => settings;
        internal set => SetProperty(ref settings, value);
    }

    public ZapretStrategy? SelectedStrategy
    {
        get => selectedStrategy;
        set
        {
            if (!SetProperty(ref selectedStrategy, value)) return;
            OnPropertyChanged(nameof(SelectedStrategyName));
            NotifyRestartAndActionStates();
        }
    }

    public string SelectedStrategyName => SelectedStrategy?.DisplayName ?? "Не выбрана";

    public string RunningStrategyName => Status?.StrategyId is { } id
        ? Strategies.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? id
        : "Не определена";

    public ZapretStatus? Status
    {
        get => status;
        internal set
        {
            if (!SetProperty(ref status, value)) return;
            NotifyStatusComputedProperties();
        }
    }

    public string StatusText => Status?.State switch
    {
        ZapretRunState.Running => "Активен",
        ZapretRunState.External => "Запущен вне приложения",
        ZapretRunState.ServiceRunning => "Служба активна",
        _ => Status?.ServiceStatus switch
        {
            "StartPending" => "Служба запускается",
            "StopPending" => "Служба останавливается",
            "AccessDenied" or "Unknown" => "Состояние службы не подтверждено",
            _ => "Остановлен"
        }
    };

    public bool ServiceAutoStart
    {
        get => serviceAutoStart;
        internal set => SetProperty(ref serviceAutoStart, value);
    }

    public ConnectionHealthResult? ConnectionHealth
    {
        get => connectionHealth;
        private set
        {
            if (!SetProperty(ref connectionHealth, value)) return;
            OnPropertyChanged(nameof(ConnectionTimeText));
            UpdateConnectionTargets();
        }
    }

    public string? ConnectionError
    {
        get => connectionError;
        private set
        {
            if (!SetProperty(ref connectionError, value)) return;
            OnPropertyChanged(nameof(ConnectionTimeText));
            UpdateConnectionTargets();
        }
    }

    public bool CheckingConnection => connectionCancellation is not null;

    public bool FiltersNeedRestart => coordinator.FiltersNeedRestart;
    public bool RecoveryRequired => coordinator.RecoveryRequired;
    public string? FilterRestartNotice => coordinator.FiltersNeedRestart
        ? "Фильтры сохранены. Перезапустите работающий Zapret, чтобы применить изменения."
        : null;

    public string? ActiveStartStrategyId
    {
        get => activeStartStrategyId;
        private set
        {
            if (!SetProperty(ref activeStartStrategyId, value)) return;
            OnPropertyChanged(nameof(MainActionIsBusy));
        }
    }

    public string? ActiveSelectStrategyId
    {
        get => activeSelectStrategyId;
        private set => SetProperty(ref activeSelectStrategyId, value);
    }

    public bool IsStopping
    {
        get => isStopping;
        private set
        {
            if (!SetProperty(ref isStopping, value)) return;
            OnPropertyChanged(nameof(MainActionIsBusy));
        }
    }

    public bool IsApplyingAndRestarting
    {
        get => isApplyingAndRestarting;
        private set => SetProperty(ref isApplyingAndRestarting, value);
    }

    public bool IsUnloadingDriver
    {
        get => isUnloadingDriver;
        private set => SetProperty(ref isUnloadingDriver, value);
    }

    // Computed UI presentation properties
    public bool IsRunning => Status?.State is ZapretRunState.Running or ZapretRunState.ServiceRunning;
    public bool IsUncertain => Status is null || Status.ServiceStatus is "Unknown" or "AccessDenied";

    public string StatusTone => IsRunning ? "good"
        : Status?.State == ZapretRunState.External || IsUncertain ? "warn" : "muted";

    public string StatusBgTone => IsRunning ? "goodBg"
        : Status?.State == ZapretRunState.External ? "warnBg" : "active";

    public string SidebarStatusText => Status?.State switch
    {
        ZapretRunState.Running or ZapretRunState.ServiceRunning => "Zapret активен",
        ZapretRunState.External => "Внешний запуск",
        _ => IsUncertain ? "Не подтверждено" : "Остановлен"
    };

    public string HeroPillText => IsRunning ? "ZAPRET АКТИВЕН"
        : Status?.State == ZapretRunState.External ? "ВНЕШНИЙ ЗАПУСК"
        : IsUncertain ? "СТАТУС НЕ ПОДТВЕРЖДЁН" : "ZAPRET ОСТАНОВЛЕН";

    public string HeroHeadlineText => IsRunning ? "Zapret запущен"
        : Status?.State == ZapretRunState.External ? "Обнаружен внешний winws"
        : IsUncertain ? "Состояние не подтверждено" : "Zapret остановлен";

    public string HeroActiveText => IsRunning
        ? Status?.State == ZapretRunState.ServiceRunning
            ? "Активные параметры службы: фактическая команда показана в диагностике"
            : "Запущена стратегия: " + RunningStrategyName
        : Status?.State == ZapretRunState.External
            ? "Остановите внешний процесс в приложении, которое его запустило."
            : IsUncertain
                ? "Проверьте состояние службы в разделе «Диагностика»."
                : "Выберите стратегию для следующего запуска.";

    public string MainActionLabel => IsRunning ? "Остановить Zapret" : "Запустить Zapret";

    public bool CanMainAction => !coordinator.Busy && !coordinator.IsTestingStrategies &&
        (IsRunning || (Status?.CanStart == true && SelectedStrategy is not null));

    public bool MainActionIsBusy => IsRunning
        ? IsStopping
        : ActiveStartStrategyId is not null && ActiveStartStrategyId == SelectedStrategy?.Id;

    public string EngineMetricValue => Status?.State switch
    {
        ZapretRunState.Running or ZapretRunState.ServiceRunning => "Работает",
        ZapretRunState.External => "Внешний процесс",
        _ => IsUncertain ? "Не подтверждено" : "Остановлен"
    };

    public string EngineMetricDetail => Status?.ProcessId is { } pid ? $"winws · PID {pid}" : "winws";

    public string DriverMetricValue => Status?.DriverStatus switch
    {
        "Running" when Status?.State == ZapretRunState.Stopped => "Остался загружен",
        "Running" => "Загружен",
        "Stopped" => "Остановлен",
        "NotInstalled" => "Не загружен",
        "AccessDenied" => "Нет доступа",
        "StartPending" => "Загружается",
        "StopPending" => "Выгружается",
        _ => "Не удалось проверить"
    };

    public string DriverMetricTone => Status?.DriverStatus == "Running" && IsRunning ? "good"
        : Status?.DriverStatus is null or "Unknown" or "AccessDenied" or "StartPending" or "StopPending" ||
          (Status?.DriverStatus == "Running" && !IsRunning)
            ? "warn" : "muted";

    public string ServiceMetricValue => FormatServiceLabel(Status?.ServiceStatus);

    public string ServiceMetricTone => Status?.ServiceStatus == "Running" ? "good"
        : Status?.ServiceStatus is null or "Unknown" or "AccessDenied" ? "warn" : "muted";

    public string? UnloadDriverPrompt =>
        Status?.State == ZapretRunState.Stopped &&
        Status?.DriverStatus is "Running" or "StartPending" or "StopPending"
            ? "WinDivert ещё загружен. Выгрузите драйвер, чтобы освободить файлы для обновления."
            : null;

    public bool ShowUnloadDriverNotice => UnloadDriverPrompt is not null;

    public bool CanUnloadDriver => !coordinator.Busy && !coordinator.IsTestingStrategies;

    public bool IsRestartPending
    {
        get
        {
            var different = IsRunning && (Status?.StrategyId is not { } active ||
                !string.Equals(active, SelectedStrategy?.Id, StringComparison.OrdinalIgnoreCase));
            return different || coordinator.FiltersNeedRestart;
        }
    }

    public string? RestartNoticeText => IsRestartPending
        ? coordinator.FiltersNeedRestart
            ? "Изменения применятся после перезапуска."
            : "Применится после перезапуска. Сейчас: " + RunningStrategyName
        : null;

    public bool ShowRestartNotice => RestartNoticeText is not null;

    public bool CanApplyAndRestart => !coordinator.Busy && !coordinator.IsTestingStrategies &&
        SelectedStrategy is not null && Status?.State != ZapretRunState.External;

    public string FooterSummaryText
    {
        get
        {
            var started = Status?.StartedAt?.ToLocalTime().ToString("g") ??
                (IsRunning ? "Время запуска не определено"
                    : Status?.State == ZapretRunState.External ? "Внешний процесс" : "Не запущен");
            return $"Zapret {UpstreamVersion} · Zapret Desktop {DesktopVersion} · {started}";
        }
    }

    public string ConnectionTimeText => CheckingConnection
        ? "Проверка выполняется…"
        : ConnectionError is not null
            ? "Последняя попытка завершилась ошибкой"
            : ConnectionHealth is { } health
                ? "Последняя проверка: " + health.CheckedAt.ToLocalTime().ToString("g")
                : "Соединение ещё не проверялось";

    public event Action<GameFilterSettings, IpSetMode, YoutubeWsMode>? FiltersRefreshed;

    public void EnsureProcessOutputSubscribed()
    {
        if (outputSubscribed) return;
        outputSubscribed = true;
        process.OutputReceived += (level, line) => Dispatcher.UIThread.Post(() => coordinator.Log(level, line));
    }

    public async Task InitializeAsync()
    {
        await InitializeWithoutAutoStartAsync();
        await AutoStartIfEnabledAsync();
    }

    internal async Task InitializeWithoutAutoStartAsync()
    {
        EnsureProcessOutputSubscribed();
        Settings = await settingsStore.LoadAsync();
        if (settingsStore is ISettingsHealth { LastWarning: { } warning })
        {
            if (!coordinator.StartupWarnings.Contains(warning))
            {
                coordinator.StartupWarnings.Add(warning);
                coordinator.Log("WARN", warning);
            }
        }
        foreach (var problem in distribution.Validate())
        {
            var entry = "Отсутствует компонент zapret: " + problem;
            if (!coordinator.StartupWarnings.Contains(entry))
                coordinator.StartupWarnings.Add(entry);
        }

        startupRecoverySucceeded = await RecoverStartupAsync();
        await LoadStrategiesAsync();
        await RefreshAsync();
    }

    internal async Task AutoStartIfEnabledAsync()
    {
        if (startupRecoverySucceeded && Settings.StartZapretOnLaunch && SelectedStrategy is not null && Status?.State == ZapretRunState.Stopped)
            await StartAsync();
    }

    internal async Task<bool> RecoverStartupAsync()
    {
        try
        {
            await tester.RecoverInterruptedTestAsync();
            return true;
        }
        catch (Exception ex)
        {
            if (ex is InterruptedTestRecoveryException) coordinator.RecoveryRequired = true;
            coordinator.SetMessage("Не удалось восстановить IPSet после теста: " + ex.Message);
            if (!coordinator.StartupWarnings.Contains(coordinator.Message))
                coordinator.StartupWarnings.Add(coordinator.Message);
            coordinator.Log("ERROR", ex.ToString());
            return false;
        }
    }

    internal async Task LoadStrategiesAsync()
    {
        Strategies.Clear();
        foreach (var strategy in await strategies.GetStrategiesAsync()) Strategies.Add(strategy);
        SelectedStrategy = Strategies.FirstOrDefault(x => x.Id == Settings.SelectedStrategyId) ?? Strategies.FirstOrDefault();
    }

    internal async Task ReloadStrategiesAsync()
    {
        var selected = Settings.SelectedStrategyId ?? SelectedStrategy?.Id;
        Strategies.Clear();
        foreach (var strategy in await strategies.GetStrategiesAsync()) Strategies.Add(strategy);
        SelectedStrategy = Strategies.FirstOrDefault(item => item.Id == selected) ?? Strategies.FirstOrDefault();
        foreach (var warning in coordinator.StartupWarnings
            .Where(item => item.StartsWith("Отсутствует компонент zapret: ", StringComparison.Ordinal)).ToArray())
            coordinator.StartupWarnings.Remove(warning);
        foreach (var problem in distribution.Validate())
            coordinator.StartupWarnings.Add("Отсутствует компонент zapret: " + problem);
        OnPropertyChanged(nameof(DistributionProblems));
        OnPropertyChanged(nameof(UpstreamVersion));
        OnPropertyChanged(nameof(FooterSummaryText));
    }

    public Task RefreshAsync() => coordinator.Busy || coordinator.IsPreparingData
        ? Task.CompletedTask
        : coordinator.RunAsync(async () =>
        {
            coordinator.IncrementStatusGeneration();
            var nextStatus = await process.GetStatusAsync();
            var nextAutoStart = await service.GetAutoStartAsync();
            var nextGame = await filters.GetGameFilterAsync();
            var nextIpSet = await filters.GetIpSetModeAsync();
            var nextYoutubeWs = await filters.GetYoutubeWsModeAsync();
            Status = nextStatus;
            ServiceAutoStart = nextAutoStart;
            if (nextStatus.State == ZapretRunState.Stopped) coordinator.FiltersNeedRestart = false;
            FiltersRefreshed?.Invoke(nextGame, nextIpSet, nextYoutubeWs);
            coordinator.IncrementStatusGeneration();
        });

    public async Task RefreshStatusAsync()
    {
        if (coordinator.ExitRequested || !await statusRefreshGate.WaitAsync(0)) return;
        try
        {
            var generation = coordinator.StatusGeneration;
            var (nextStatus, nextAutoStart) = await Task.Run(async () =>
            {
                var statusTask = process.GetStatusAsync();
                var autoStartTask = service.GetAutoStartAsync();
                await Task.WhenAll(statusTask, autoStartTask).ConfigureAwait(false);
                return (statusTask.Result, autoStartTask.Result);
            }).ConfigureAwait(false);

            if (generation != coordinator.StatusGeneration || coordinator.ExitRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != coordinator.StatusGeneration || coordinator.ExitRequested) return;
                ApplyPolledStatus(nextStatus, nextAutoStart);
            });
        }
        catch (Exception ex)
        {
            var warning = "Не удалось обновить статус в фоне: " + ex.Message;
            if (Dispatcher.UIThread.CheckAccess()) coordinator.Log("WARN", warning);
            else Dispatcher.UIThread.Post(() => coordinator.Log("WARN", warning));
        }
        finally
        {
            statusRefreshGate.Release();
        }
    }

    private void ApplyPolledStatus(ZapretStatus nextStatus, bool nextAutoStart)
    {
        if (!Equals(Status, nextStatus)) Status = nextStatus;
        if (ServiceAutoStart != nextAutoStart) ServiceAutoStart = nextAutoStart;
        if (nextStatus.State == ZapretRunState.Stopped && coordinator.FiltersNeedRestart)
            coordinator.FiltersNeedRestart = false;
    }

    public Task StartAsync()
    {
        var strategyId = SelectedStrategy?.Id;
        return RunEngineActionAsync(StartEngineCoreAsync,
            setActivity: active => ActiveStartStrategyId = active ? strategyId : null);
    }

    public async Task StartStrategyAsync(ZapretStrategy item)
    {
        if (await SelectAsync(item))
            await StartAsync();
    }

    internal async Task StartEngineCoreAsync()
    {
        coordinator.IncrementStatusGeneration();
        await tester.RecoverInterruptedTestAsync();
        if (SelectedStrategy is null) throw new InvalidOperationException("Выберите стратегию.");
        var fresh = (await strategies.GetStrategiesAsync()).First(x => x.Id == SelectedStrategy.Id);
        Status = await process.StartAsync(fresh);
        coordinator.FiltersNeedRestart = false;
        coordinator.IncrementStatusGeneration();
        coordinator.Log("INFO", $"Запущена стратегия {SelectedStrategy.Name}; PID {Status.ProcessId}");
        coordinator.SetMessage("Стратегия запущена");
    }

    public Task StopAsync() => RunEngineActionAsync(async () =>
    {
        coordinator.IncrementStatusGeneration();
        try
        {
            await process.StopAsync();
            coordinator.Log("INFO", "Zapret остановлен, WinDivert выгружен");
            coordinator.SetMessage("Zapret остановлен, драйвер выгружен. Файлы можно обновлять.");
        }
        finally
        {
            Status = await process.GetStatusAsync();
            if (Status.State == ZapretRunState.Stopped)
            {
                ConnectionHealth = null;
                coordinator.FiltersNeedRestart = false;
            }
            coordinator.IncrementStatusGeneration();
        }
    }, checkConnection: false, setActivity: active => IsStopping = active);

    public Task UnloadDriverAsync() => RunEngineActionAsync(async () =>
    {
        coordinator.IncrementStatusGeneration();
        try
        {
            await process.StopAsync();
            coordinator.Log("INFO", "Zapret остановлен, WinDivert выгружен");
            coordinator.SetMessage("Zapret остановлен, драйвер выгружен. Файлы можно обновлять.");
        }
        finally
        {
            Status = await process.GetStatusAsync();
            if (Status.State == ZapretRunState.Stopped)
            {
                ConnectionHealth = null;
                coordinator.FiltersNeedRestart = false;
            }
            coordinator.IncrementStatusGeneration();
        }
    }, checkConnection: false, setActivity: active => IsUnloadingDriver = active);

    public Task<bool> SelectAsync(ZapretStrategy? strategy)
    {
        var strategyId = strategy?.Id;
        return coordinator.RunAsync(async () =>
        {
            SelectedStrategy = strategy;
            Settings.SelectedStrategyId = strategy?.Id;
            await settingsStore.SaveAsync(Settings);
            coordinator.SetMessage("Стратегия по умолчанию сохранена");
        }, allowDuringPreparation: true, setActivity: active => ActiveSelectStrategyId = active ? strategyId : null);
    }

    public Task ApplyAndRestartAsync() => RunEngineActionAsync(ApplyAndRestartCoreAsync,
        setActivity: active => IsApplyingAndRestarting = active);

    internal async Task ApplyAndRestartCoreAsync()
    {
        coordinator.IncrementStatusGeneration();
        await tester.RecoverInterruptedTestAsync();
        if (SelectedStrategy is null) throw new InvalidOperationException("Выберите стратегию.");
        var fresh = (await strategies.GetStrategiesAsync()).First(item => item.Id == SelectedStrategy.Id);
        Status = await process.GetStatusAsync();
        if (Status.State == ZapretRunState.External)
            throw new InvalidOperationException("Остановите внешний экземпляр winws в приложении, которое его запустило.");
        if (Status.State == ZapretRunState.ServiceRunning)
        {
            await service.UpdateStrategyAsync(fresh);
            await service.RestartAsync();
            Status = await process.GetStatusAsync();
        }
        else
        {
            Status = await process.RestartAsync(fresh);
        }
        coordinator.FiltersNeedRestart = false;
        coordinator.IncrementStatusGeneration();
        coordinator.SetMessage("Выбранная стратегия и текущие фильтры применены");
    }

    public Task ServiceAsync(string action) => RunEngineActionAsync(async () =>
    {
        coordinator.IncrementStatusGeneration();
        switch (action)
        {
            case "install" or "start" or "restart":
                await tester.RecoverInterruptedTestAsync();
                Status = await process.GetStatusAsync();
                if (Status.State is ZapretRunState.Running or ZapretRunState.External)
                    throw new InvalidOperationException("Перед запуском службы остановите работающий winws. Внешний экземпляр остановите в приложении, которое его запустило.");
                if (SelectedStrategy is null) throw new InvalidOperationException("Выберите стратегию.");
                var fresh = (await strategies.GetStrategiesAsync()).First(x => x.Id == SelectedStrategy.Id);
                if (action == "install") await service.InstallAsync(fresh);
                else
                {
                    await service.UpdateStrategyAsync(fresh);
                    if (action == "restart") await service.RestartAsync();
                    else await service.StartAsync();
                }
                break;
            case "remove":
                try { await service.RemoveAsync(); }
                finally { Status = await process.GetStatusAsync(); }
                break;
            case "stop":
                try { await service.StopAsync(); }
                finally { Status = await process.GetStatusAsync(); }
                break;
            case "auto":
                await service.SetAutoStartAsync(true);
                break;
            case "manual":
                await service.SetAutoStartAsync(false);
                break;
        }
        Status = await process.GetStatusAsync();
        ServiceAutoStart = await service.GetAutoStartAsync();
        if (action is "install" or "start" or "restart" || Status.State == ZapretRunState.Stopped)
            coordinator.FiltersNeedRestart = false;
        coordinator.IncrementStatusGeneration();
        coordinator.Log("INFO", $"Служба: {action}");
        coordinator.SetMessage(action switch
        {
            "install" => "Служба установлена и запущена.",
            "remove" => "Служба удалена.",
            "start" => "Служба запущена.",
            "stop" => "Служба остановлена.",
            "restart" => "Служба перезапущена.",
            "auto" => "Автозапуск службы включён.",
            "manual" => "Автозапуск службы выключен.",
            _ => "Состояние службы обновлено."
        });
    }, checkConnection: action is "install" or "start" or "restart");

    public async Task CheckConnectionAsync()
    {
        if (coordinator.Busy || coordinator.ExitRequested) return;
        if (await CheckConnectionCoreAsync()) coordinator.SetMessage("Проверка HTTP/TLS доступности завершена");
    }

    public void CancelConnectionCheck()
    {
        connectionVersion++;
        var previous = connectionCancellation;
        connectionCancellation = null;
        OnPropertyChanged(nameof(CheckingConnection));
        OnPropertyChanged(nameof(ConnectionTimeText));
        UpdateConnectionTargets();
        previous?.Cancel();
    }

    private async Task<bool> CheckConnectionCoreAsync()
    {
        CancelConnectionCheck();
        if (connection is null || coordinator.ExitRequested) return false;
        using var cancellation = new CancellationTokenSource();
        connectionCancellation = cancellation;
        ConnectionError = null;
        OnPropertyChanged(nameof(CheckingConnection));
        OnPropertyChanged(nameof(ConnectionTimeText));
        UpdateConnectionTargets();
        try
        {
            var result = await connection.CheckAsync(cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(10), cancellation.Token);
            if (cancellation.IsCancellationRequested || coordinator.ExitRequested || connectionCancellation != cancellation)
                return false;
            ConnectionHealth = result;
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (connectionCancellation == cancellation && !cancellation.IsCancellationRequested)
                ConnectionError = ex.Message;
            coordinator.Log("WARN", "Не удалось проверить доступность сервисов: " + ex.Message);
        }
        finally
        {
            if (connectionCancellation == cancellation)
            {
                connectionCancellation = null;
                OnPropertyChanged(nameof(CheckingConnection));
                OnPropertyChanged(nameof(ConnectionTimeText));
                UpdateConnectionTargets();
            }
        }
        return false;
    }

    internal async Task RunEngineActionAsync(Func<Task> action, bool checkConnection = true, Action<bool>? setActivity = null)
    {
        long? completedVersion = null;
        await coordinator.RunAsync(async () =>
        {
            CancelConnectionCheck();
            ConnectionHealth = null;
            ConnectionError = null;
            await action();
            completedVersion = connectionVersion;
        }, skipIfBusy: true, allowDuringPreparation: true, setActivity: setActivity);

        if (checkConnection && Settings.CheckConnectionAfterStart && completedVersion == connectionVersion && !coordinator.ExitRequested)
            await CheckConnectionCoreAsync();
    }

    public void RequestElevation() => privilege.RestartElevated();

    public bool CollapseAllConnectionDetails()
    {
        var anyExpanded = false;
        foreach (var target in ConnectionTargets)
        {
            if (!target.IsExpanded) continue;
            target.IsExpanded = false;
            anyExpanded = true;
        }
        return anyExpanded;
    }

    internal async Task MarkChangedFiltersAsync()
    {
        coordinator.IncrementStatusGeneration();
        Status = await process.GetStatusAsync();
        coordinator.FiltersNeedRestart = Status.State is ZapretRunState.Running or ZapretRunState.ServiceRunning or ZapretRunState.External;
        coordinator.IncrementStatusGeneration();
    }

    internal async Task RequireStoppedForFilesAsync(bool unloadDriver = false, bool allowRecovery = false)
    {
        coordinator.IncrementStatusGeneration();
        try { await tester.RecoverInterruptedTestAsync(); }
        catch (InterruptedTestRecoveryException) when (allowRecovery) { coordinator.RecoveryRequired = true; }
        Status = await process.GetStatusAsync();
        var serviceState = await service.GetStatusAsync();
        if (Status.State != ZapretRunState.Stopped || serviceState is not ("Stopped" or "NotInstalled"))
            throw new InvalidOperationException("Остановите Zapret и службу перед изменением файлов или восстановлением данных.");
        if (unloadDriver) Status = await process.StopAsync();
        coordinator.IncrementStatusGeneration();
    }

    internal async Task ConfirmRecoveryAsync()
    {
        if (!coordinator.RecoveryRequired) return;
        await tester.ConfirmRestoredIpSetAsync();
        coordinator.RecoveryRequired = false;
        foreach (var warning in coordinator.StartupWarnings
            .Where(w => w.StartsWith("Не удалось восстановить IPSet после теста:", StringComparison.Ordinal)).ToArray())
            coordinator.StartupWarnings.Remove(warning);
    }

    internal async Task<(bool Process, bool Service)> StopForUpdateAsync()
    {
        coordinator.IncrementStatusGeneration();
        await tester.RecoverInterruptedTestAsync();
        Status = await process.GetStatusAsync();
        if (Status.State == ZapretRunState.External)
            throw new InvalidOperationException("Остановите внешний экземпляр winws в приложении, которое его запустило.");
        var wasProcess = Status.State == ZapretRunState.Running;
        var wasService = Status.State == ZapretRunState.ServiceRunning;
        Status = await process.StopAsync();
        coordinator.IncrementStatusGeneration();
        if (Status.State != ZapretRunState.Stopped)
            throw new InvalidOperationException("Не удалось остановить Zapret и службу перед обновлением. Остановите их вручную и повторите.");
        return (wasProcess, wasService);
    }

    internal async Task RestartAfterUpdateAsync(bool wasProcess, bool wasService)
    {
        coordinator.IncrementStatusGeneration();
        if (wasService)
        {
            await RefreshServiceStrategyAsync();
            await service.StartAsync();
            Status = await process.GetStatusAsync();
            coordinator.IncrementStatusGeneration();
            coordinator.Log("INFO", "Служба Zapret запущена после обновления.");
            return;
        }
        if (wasProcess) await StartEngineCoreAsync();
    }

    internal async Task RefreshServiceStrategyIfInstalledAsync()
    {
        if (await service.GetStatusAsync() != "NotInstalled")
            await RefreshServiceStrategyAsync();
    }

    internal async Task RefreshServiceStrategyAsync()
    {
        var selected = SelectedStrategy ?? throw new InvalidOperationException("Выберите стратегию для службы после обновления.");
        var fresh = (await strategies.GetStrategiesAsync()).FirstOrDefault(item => item.Id == selected.Id)
            ?? throw new InvalidOperationException("Стратегия службы отсутствует в обновлённом zapret.");
        await service.UpdateStrategyAsync(fresh);
    }

    internal async Task<bool> StopOwnedProcessForExitAsync()
    {
        coordinator.IncrementStatusGeneration();
        try { await tester.RecoverInterruptedTestAsync(); }
        catch (InterruptedTestRecoveryException ex)
        {
            coordinator.Log("WARN", "IPSet требует восстановления при следующем запуске: " + ex.Message);
        }
        var stopped = await process.StopOwnedAsync();
        coordinator.IncrementStatusGeneration();
        return stopped;
    }

    internal async Task EnsureStoppedForDesktopUpdateAsync()
    {
        coordinator.IncrementStatusGeneration();
        var state = await process.GetStatusAsync();
        var serviceState = await service.GetStatusAsync();
        if (state.State != ZapretRunState.Stopped || serviceState is not ("Stopped" or "NotInstalled"))
            throw new InvalidOperationException("Остановите службу и внешний winws перед обновлением Desktop.");
        Status = await process.StopAsync();
        coordinator.IncrementStatusGeneration();
    }

    private void UpdateConnectionTargets()
    {
        var targets = ConnectionHealth?.Targets;
        var names = new[] { "YouTube", "Discord" }
            .Concat(targets?.Select(t => t.Name) ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        for (var i = ConnectionTargets.Count - 1; i >= 0; i--)
        {
            if (!names.Contains(ConnectionTargets[i].Name, StringComparer.OrdinalIgnoreCase))
                ConnectionTargets.RemoveAt(i);
        }

        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            var vm = ConnectionTargets.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (vm is null)
            {
                vm = new ConnectionTargetViewModel(name);
                ConnectionTargets.Insert(i, vm);
            }
            else
            {
                var currentIndex = ConnectionTargets.IndexOf(vm);
                if (currentIndex != i) ConnectionTargets.Move(currentIndex, i);
            }

            var target = targets?.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            var checkedResult = target is not null && !CheckingConnection && ConnectionError is null;
            vm.Tone = CheckingConnection ? "info" : ConnectionError is not null ? "bad"
                : checkedResult ? (target!.Passed ? "good" : "bad") : "muted";
            vm.StatusText = CheckingConnection ? "Проверяется…"
                : ConnectionError is not null ? "Ошибка проверки"
                : checkedResult ? (target!.Passed ? "HTTPS доступен" : "HTTPS недоступен") : "Не проверялось";
            vm.DurationText = checkedResult ? $"{target!.Duration.TotalMilliseconds:F0} мс" : "—";
            vm.DetailText = CheckingConnection
                ? "Выполняется новая проверка. Предыдущие результаты будут заменены после её завершения."
                : ConnectionError ?? (target is null
                    ? "Запустите проверку соединения."
                    : $"{target.Url}\n{(target.HttpStatusCode is { } httpStatus ? $"HTTP {httpStatus} · " : "")}{target.Detail}");
        }
    }

    private void NotifyStatusComputedProperties()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(RunningStrategyName));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsUncertain));
        OnPropertyChanged(nameof(StatusTone));
        OnPropertyChanged(nameof(StatusBgTone));
        OnPropertyChanged(nameof(SidebarStatusText));
        OnPropertyChanged(nameof(HeroPillText));
        OnPropertyChanged(nameof(HeroHeadlineText));
        OnPropertyChanged(nameof(HeroActiveText));
        OnPropertyChanged(nameof(MainActionLabel));
        OnPropertyChanged(nameof(EngineMetricValue));
        OnPropertyChanged(nameof(EngineMetricDetail));
        OnPropertyChanged(nameof(DriverMetricValue));
        OnPropertyChanged(nameof(DriverMetricTone));
        OnPropertyChanged(nameof(ServiceMetricValue));
        OnPropertyChanged(nameof(ServiceMetricTone));
        OnPropertyChanged(nameof(UnloadDriverPrompt));
        OnPropertyChanged(nameof(ShowUnloadDriverNotice));
        OnPropertyChanged(nameof(FooterSummaryText));
        NotifyRestartAndActionStates();
    }

    private void NotifyRestartAndActionStates()
    {
        OnPropertyChanged(nameof(IsRestartPending));
        OnPropertyChanged(nameof(RestartNoticeText));
        OnPropertyChanged(nameof(ShowRestartNotice));
        NotifyEngineCommandStates();
    }

    private void NotifyEngineCommandStates()
    {
        OnPropertyChanged(nameof(CanMainAction));
        OnPropertyChanged(nameof(MainActionIsBusy));
        OnPropertyChanged(nameof(CanUnloadDriver));
        OnPropertyChanged(nameof(CanApplyAndRestart));
    }

    internal static string FormatServiceLabel(string? state) => state switch
    {
        "Running" => "Запущена",
        "Stopped" => "Остановлена",
        "NotInstalled" => "Не установлена",
        "StartPending" => "Запускается",
        "StopPending" => "Останавливается",
        "AccessDenied" => "Нет доступа",
        "Unknown" => "Не удалось проверить",
        _ => state ?? "—"
    };
}
