using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed class MainViewModel : ObservableObject
{
    public const string StrategyTestRestriction = OperationCoordinator.StrategyTestRestriction;

    private readonly ILogger<MainViewModel> logger;
    private bool telegramEventsConnected;
    private string currentPage = "Главная";
    private bool compact;
    private bool homeCardsSideBySide = true;

    public MainViewModel(
        OperationCoordinator coordinator,
        EngineViewModel engine,
        StrategiesViewModel strategies,
        ListsViewModel lists,
        DiagnosticsViewModel diagnostics,
        SettingsViewModel settings,
        UpdatesViewModel updates,
        ILogger<MainViewModel> logger,
        TelegramProxyViewModel? telegramProxy = null)
    {
        Coordinator = coordinator;
        Engine = engine;
        StrategiesVm = strategies;
        Lists = lists;
        DiagnosticsVm = diagnostics;
        SettingsVm = settings;
        Updates = updates;
        this.logger = logger;
        TelegramProxy = telegramProxy;

        Updates.StopForExitAsync = StopOwnedForExitAsync;
        SettingsVm.UserDataReloaded += () => Lists.RefreshListFiles();
        Coordinator.StartupWarnings.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasStartupWarnings));

        Coordinator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OperationCoordinator.Busy)
                or nameof(OperationCoordinator.Message)
                or nameof(OperationCoordinator.FeedbackVersion)
                or nameof(OperationCoordinator.MessageIsError)
                or nameof(OperationCoordinator.FiltersNeedRestart)
                or nameof(OperationCoordinator.RecoveryRequired))
            {
                OnPropertyChanged(e.PropertyName);
                if (e.PropertyName == nameof(OperationCoordinator.Message))
                    OnPropertyChanged(nameof(ShowFeedback));
            }
        };
        Engine.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(EngineViewModel.SelectedStrategy)
                or nameof(EngineViewModel.SelectedStrategyName)
                or nameof(EngineViewModel.RunningStrategyName)
                or nameof(EngineViewModel.Status)
                or nameof(EngineViewModel.StatusText)
                or nameof(EngineViewModel.ServiceAutoStart)
                or nameof(EngineViewModel.DistributionProblems)
                or nameof(EngineViewModel.UpstreamVersion)
                or nameof(EngineViewModel.ConnectionHealth)
                or nameof(EngineViewModel.ConnectionError)
                or nameof(EngineViewModel.CheckingConnection)
                or nameof(EngineViewModel.Settings))
                OnPropertyChanged(e.PropertyName);
        };
        StrategiesVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(StrategiesViewModel.TestingStrategies)
                or nameof(StrategiesViewModel.BestTestStrategy)
                or nameof(StrategiesViewModel.StrategyTestSummary)
                or nameof(StrategiesViewModel.StrategyChecks)
                or nameof(StrategiesViewModel.HistoryDetails))
                OnPropertyChanged(e.PropertyName);
        };
        DiagnosticsVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DiagnosticsViewModel.Diagnostics)
                or nameof(DiagnosticsViewModel.LogLevelFilter))
                OnPropertyChanged(e.PropertyName);
        };
        SettingsVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SettingsViewModel.Settings)
                or nameof(SettingsViewModel.Game)
                or nameof(SettingsViewModel.IpSet)
                or nameof(SettingsViewModel.YoutubeWs)
                or nameof(SettingsViewModel.FakePayloads)
                or nameof(SettingsViewModel.PayloadStates))
                OnPropertyChanged(e.PropertyName);
        };
        Updates.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(UpdatesViewModel.UpstreamUpdate)
                or nameof(UpdatesViewModel.DesktopUpdate)
                or nameof(UpdatesViewModel.CheckingUpdates)
                or nameof(UpdatesViewModel.UpdateError)
                or nameof(UpdatesViewModel.DistributionUpdatePlan)
                or nameof(UpdatesViewModel.DesktopUpdatePlan)
                or nameof(UpdatesViewModel.LastDistributionUpdate)
                or nameof(UpdatesViewModel.IpSetUpdatePlan)
                or nameof(UpdatesViewModel.HostsPreview)
                or nameof(UpdatesViewModel.HostsUpdateResult)
                or nameof(UpdatesViewModel.DesktopUpdateOutcome)
                or nameof(UpdatesViewModel.PreparingData)
                or nameof(UpdatesViewModel.PreparationMessage)
                or nameof(UpdatesViewModel.PreparationProgress)
                or nameof(UpdatesViewModel.PreparationIndeterminate)
                or nameof(UpdatesViewModel.PreparationStage)
                or nameof(UpdatesViewModel.PreparationDetail))
                OnPropertyChanged(e.PropertyName);
        };
    }

    public OperationCoordinator Coordinator { get; }
    public EngineViewModel Engine { get; }
    public StrategiesViewModel StrategiesVm { get; }
    public ListsViewModel Lists { get; }
    public DiagnosticsViewModel DiagnosticsVm { get; }
    public SettingsViewModel SettingsVm { get; }
    public UpdatesViewModel Updates { get; }
    public TelegramProxyViewModel? TelegramProxy { get; }

    public string CurrentPage
    {
        get => currentPage;
        private set
        {
            if (!SetProperty(ref currentPage, value)) return;
            OnPropertyChanged(nameof(IsFillPage));
            Lists.SetPageActive(value == "Списки");
        }
    }

    public bool IsFillPage => CurrentPage is "Списки" or "Логи";
    public bool HasTelegramProxy => TelegramProxy is not null;
    public bool ShowFeedback => !string.IsNullOrWhiteSpace(Message);
    public bool HasStartupWarnings => Coordinator.StartupWarnings.Count > 0;

    public bool Compact
    {
        get => compact;
        private set
        {
            if (!SetProperty(ref compact, value)) return;
            OnPropertyChanged(nameof(SidebarWidth));
            OnPropertyChanged(nameof(PagePadding));
            OnPropertyChanged(nameof(PageSpacing));
            OnPropertyChanged(nameof(HeadingSpacing));
            OnPropertyChanged(nameof(HeadingMargin));
            OnPropertyChanged(nameof(HeroSummarySpacing));
            OnPropertyChanged(nameof(HeroHeadlineFontSize));
            OnPropertyChanged(nameof(HeroHeadlineMinHeight));
            OnPropertyChanged(nameof(MetricSpacing));
            OnPropertyChanged(nameof(MetricValueFontSize));
            OnPropertyChanged(nameof(MetricValueLineHeight));
            OnPropertyChanged(nameof(ConnectionTimeMargin));
            OnPropertyChanged(nameof(ConnectionScopeMargin));
            OnPropertyChanged(nameof(ConnectionRowMinHeight));
            OnPropertyChanged(nameof(ConnectionDisclosureHeight));
            OnPropertyChanged(nameof(ConnectionRowColumns));
            OnPropertyChanged(nameof(ActionWidth));
        }
    }

    public bool HomeCardsSideBySide
    {
        get => homeCardsSideBySide;
        private set => SetProperty(ref homeCardsSideBySide, value);
    }

    public double SidebarWidth => Compact ? EngineeringTheme.CompactSidebarWidth : EngineeringTheme.SidebarWidth;
    public Thickness PagePadding => new(
        Compact ? EngineeringTheme.CompactGutter : EngineeringTheme.Gutter,
        (Compact ? 32 : 40) - EngineeringTheme.TitleBarHeight,
        Compact ? EngineeringTheme.CompactGutter : EngineeringTheme.Gutter,
        28);
    public double PageSpacing => Compact ? EngineeringTheme.CompactSectionGap : EngineeringTheme.SectionGap;
    public double HeadingSpacing => Compact ? 6 : 8;
    public Thickness HeadingMargin => new(0, 0, 0, Compact ? 2 : 8);
    public double HeroSummarySpacing => Compact ? 6 : 8;
    public double HeroHeadlineFontSize => Compact ? 22 : 24;
    public double HeroHeadlineMinHeight => Compact ? 32 : 36;
    public Thickness MetricSpacing => new(EngineeringTheme.SectionPadding);
    public double MetricStackSpacing => Compact ? 6 : 10;
    public double MetricValueFontSize => Compact ? 16 : 18;
    public double MetricValueLineHeight => Compact ? 24 : 27;
    public Thickness ConnectionTimeMargin => new(0, Compact ? 0 : 2, 0, Compact ? 0 : 8);
    public Thickness ConnectionScopeMargin => new(0, Compact ? 0 : 10, 0, 0);
    public double ConnectionRowMinHeight => HasTelegramProxy || Compact ? 36 : 44;
    public double ConnectionDisclosureHeight => Compact ? 36 : 44;
    public double ConnectionDisclosureWidth => HasTelegramProxy ? 32 : 40;
    public double ConnectionHeadingSpacing => HasTelegramProxy ? 12 : 0;
    public double ConnectionButtonWidth => HasTelegramProxy ? double.NaN : ActionWidth;
    public GridLength ConnectionDetailsColumnWidth => HasTelegramProxy ? new GridLength(0) : GridLength.Star;
    public string ConnectionRowColumns => HasTelegramProxy
        ? "*,1.5*,65,0,32"
        : Compact ? "130,250,100,*,40" : "160,288,108,*,40";
    public string ConnectionScopeText => HasTelegramProxy
        ? "Проверяется доступ к сайтам, без видео и звонков."
        : "HTTPS-проверка не подтверждает воспроизведение видео YouTube и голосовую связь Discord.";
    public double ActionWidth => Compact ? EngineeringTheme.CompactActionWidth : EngineeringTheme.ActionWidth;

    public void UpdateViewportMetrics(double width)
    {
        var nextCompact = width < EngineeringTheme.CompactBreakpoint;
        var nextCards = width >= 1100;
        Compact = nextCompact;
        HomeCardsSideBySide = nextCards;
        OnPropertyChanged(nameof(MetricStackSpacing));
    }

    public void Navigate(string page) => CurrentPage = page;

    // Delegating properties for tray & existing consumers
    public ObservableCollection<ZapretStrategy> Strategies => Engine.Strategies;
    public ObservableCollection<DiagnosticItem> Diagnostics => DiagnosticsVm.Diagnostics;
    public ObservableCollection<string> Logs => DiagnosticsVm.Logs;
    public ObservableCollection<string> FilteredLogs => DiagnosticsVm.FilteredLogs;
    public ObservableCollection<string> ListLines => Lists.ListLines;
    public ObservableCollection<string> StartupWarnings => Coordinator.StartupWarnings;
    public ObservableCollection<UserDataBackupInfo> Backups => SettingsVm.Backups;
    public ObservableCollection<StrategyHistoryEntry> TestHistory => StrategiesVm.TestHistory;

    public IReadOnlyList<string> DistributionProblems => Engine.DistributionProblems;
    public IReadOnlyList<string> ListFiles => Lists.ListFiles;
    public IReadOnlyList<string> FakePayloads => SettingsVm.FakePayloads;
    public string UpstreamVersion => Engine.UpstreamVersion;
    public string DesktopVersion => Engine.DesktopVersion;
    public string DistributionPath => Engine.DistributionPath;
    public bool IsAdministrator => Engine.IsAdministrator;
    public DesktopSettings Settings => SettingsVm.Settings;
    public SettingsDraft Draft => SettingsVm.Draft;
    public ZapretStrategy? SelectedStrategy { get => Engine.SelectedStrategy; set => Engine.SelectedStrategy = value; }
    public string SelectedStrategyName => Engine.SelectedStrategyName;
    public string RunningStrategyName => Engine.RunningStrategyName;
    public ZapretStatus? Status => Engine.Status;
    public string StatusText => Engine.StatusText;
    public GameFilterSettings Game => SettingsVm.Game;
    public IpSetMode IpSet => SettingsVm.IpSet;
    public YoutubeWsMode YoutubeWs => SettingsVm.YoutubeWs;
    public string Message => Coordinator.Message;
    public long FeedbackVersion => Coordinator.FeedbackVersion;
    public bool MessageIsError => Coordinator.MessageIsError;
    public bool Busy => Coordinator.Busy;
    public bool ServiceAutoStart => Engine.ServiceAutoStart;
    public bool FiltersNeedRestart => Coordinator.FiltersNeedRestart;
    public bool RecoveryRequired => Coordinator.RecoveryRequired;
    public string LogLevelFilter { get => DiagnosticsVm.LogLevelFilter; set => DiagnosticsVm.LogLevelFilter = value; }

    public ConnectionHealthResult? ConnectionHealth => Engine.ConnectionHealth;
    public string? ConnectionError => Engine.ConnectionError;
    public bool CheckingConnection => Engine.CheckingConnection;

    public UpdateInfo? UpstreamUpdate => Updates.UpstreamUpdate;
    public UpdateInfo? DesktopUpdate => Updates.DesktopUpdate;
    public bool CheckingUpdates => Updates.CheckingUpdates;
    public string? UpdateError => Updates.UpdateError;
    public ManagedUpdatePlan? DistributionUpdatePlan => Updates.DistributionUpdatePlan;
    public ManagedUpdatePlan? DesktopUpdatePlan => Updates.DesktopUpdatePlan;
    public ManagedUpdateResult? LastDistributionUpdate => Updates.LastDistributionUpdate;
    public IpSetUpdatePlan? IpSetUpdatePlan => Updates.IpSetUpdatePlan;
    public HostsUpdatePreview? HostsPreview => Updates.HostsPreview;
    public DataUpdateResult? HostsUpdateResult => Updates.HostsUpdateResult;
    public DesktopUpdateOutcome? DesktopUpdateOutcome => Updates.DesktopUpdateOutcome;
    public bool PreparingData => Updates.PreparingData;
    public string PreparationMessage => Updates.PreparationMessage;
    public double? PreparationProgress => Updates.PreparationProgress;
    public bool PreparationIndeterminate => Updates.PreparationIndeterminate;
    public string PreparationStage => Updates.PreparationStage;
    public string PreparationDetail => Updates.PreparationDetail;

    public string? BestTestStrategy => StrategiesVm.BestTestStrategy;
    public string? StrategyTestSummary => StrategiesVm.StrategyTestSummary;
    public IReadOnlyDictionary<string, StrategyCheckProgress> StrategyChecks => StrategiesVm.StrategyChecks;
    public bool TestingStrategies => StrategiesVm.TestingStrategies;
    public StrategyHistoryDetails? HistoryDetails => StrategiesVm.HistoryDetails;
    public IReadOnlyDictionary<string, PayloadInspection> PayloadStates => SettingsVm.PayloadStates;

    public async Task InitializeAsync()
    {
        Engine.EnsureProcessOutputSubscribed();
        if (TelegramProxy is not null)
        {
            if (!telegramEventsConnected)
            {
                TelegramProxy.LogReceived += (level, line) => Coordinator.Log(level, line);
                TelegramProxy.FeedbackReceived += (text, failed) => Coordinator.SetMessage(failed ? "Ошибка: " + text : text);
                telegramEventsConnected = true;
            }
            await TelegramProxy.InitializeAsync();
        }

        await Engine.InitializeWithoutAutoStartAsync();
        SettingsVm.SyncStartupRegistration();
        SettingsVm.LoadDraftFromCurrent();
        await SettingsVm.LoadFeatureDataAsync();
        await StrategiesVm.LoadHistoryAsync();
        await Engine.AutoStartIfEnabledAsync();
        await Updates.ReadDesktopUpdateOutcomeAsync();
    }

    public async Task<bool> StopOwnedForExitAsync(bool preserveDesktopUpdate = false)
    {
        Coordinator.ExitRequested = true;
        StrategiesVm.CancelStrategyTest();
        Engine.CancelConnectionCheck();
        Updates.CancelPreparation();
        await Updates.WaitForPendingPreparationAsync();
        await Coordinator.WaitGateAsync();
        try
        {
            if (await Engine.StopOwnedProcessForExitAsync())
                Coordinator.Log("INFO", "Запущенный приложением Zapret остановлен при выходе.");
            await Updates.DiscardPendingPreparationsAsync(preserveDesktopUpdate);
            return true;
        }
        catch (Exception ex)
        {
            Coordinator.ExitRequested = false;
            Coordinator.SetMessage("Не удалось безопасно завершить работу Zapret: " + ex.Message);
            Coordinator.Log("ERROR", ex.ToString());
            return false;
        }
        finally
        {
            Coordinator.ReleaseGate();
        }
    }

    internal void ResumeAfterFailedExit(Exception error)
    {
        Coordinator.ExitRequested = false;
        Coordinator.ReportError("Не удалось завершить работу приложения", error);
    }

    // Delegating methods
    public Task RefreshAsync() => Engine.RefreshAsync();
    public Task RefreshStatusAsync() => Engine.RefreshStatusAsync();
    public Task StartAsync() => Engine.StartAsync();
    public Task StopAsync() => Engine.StopAsync();
    public Task<bool> SelectAsync(ZapretStrategy? strategy) => Engine.SelectAsync(strategy);
    public Task ApplyAndRestartAsync() => Engine.ApplyAndRestartAsync();
    public Task ServiceAsync(string action) => Engine.ServiceAsync(action);
    public Task CheckConnectionAsync() => Engine.CheckConnectionAsync();
    public void RequestElevation() => Engine.RequestElevation();

    public Task SetGameAsync(GameFilterMode mode, string tcp, string udp) => SettingsVm.SetGameAsync(mode, tcp, udp);
    public Task SetIpSetAsync(IpSetMode mode) => SettingsVm.SetIpSetAsync(mode);
    public Task SetYoutubeWsAsync(YoutubeWsMode mode) => SettingsVm.SetYoutubeWsAsync(mode);
    public Task ApplyFilterDraftAsync(bool restart = false) => SettingsVm.ApplyFilterDraftAsync(restart);
    public Task SaveSettingsAsync() => SettingsVm.SaveSettingsAsync();
    public Task ReplaceFakeAsync(string target, string source) => SettingsVm.ReplaceFakeAsync(target, source);
    public Task RestorePayloadAsync(string target) => SettingsVm.RestorePayloadAsync(target);
    public Task CreateBackupAsync() => SettingsVm.CreateBackupAsync();
    public Task ExportUserDataAsync(Stream destination) => SettingsVm.ExportUserDataAsync(destination);
    public Task ImportUserDataAsync(Stream source) => SettingsVm.ImportUserDataAsync(source);
    public Task RestoreBackupAsync(string id) => SettingsVm.RestoreBackupAsync(id);
    public Task RefreshFeatureDataAsync() => SettingsVm.RefreshFeatureDataAsync();

    public Task DiagnoseAsync() => DiagnosticsVm.DiagnoseAsync();
    public string BuildDiagnosticReport() => DiagnosticsVm.BuildDiagnosticReport();
    public void ClearLogs() => DiagnosticsVm.ClearLogs();
    public Task SaveLogsAsync(Stream stream, CancellationToken cancellationToken = default) => DiagnosticsVm.SaveLogsAsync(stream, cancellationToken);
    public void Log(string level, string line) => Coordinator.Log(level, line);

    public Task SearchListAsync(string file, string query) => Lists.SearchListAsync(file, query);
    public Task<bool> AddListEntryAsync(string file, string entry) => Lists.AddListEntryAsync(file, entry);
    public Task<bool> RemoveListEntryAsync(string file, string entry) => Lists.RemoveListEntryAsync(file, entry);
    public void OpenListsFolder() => Lists.OpenListsFolder();

    public Task TestStrategiesAsync() => StrategiesVm.TestStrategiesAsync();
    public void CancelStrategyTest() => StrategiesVm.CancelStrategyTest();
    public Task ApplyRecommendationAsync(string? recommended = null) => StrategiesVm.ApplyRecommendationAsync(recommended);
    public Task ShowHistoryAsync(string id) => StrategiesVm.ShowHistoryAsync(id);
    public void CloseHistory() => StrategiesVm.CloseHistory();

    public Task CheckUpdatesAsync() => Updates.CheckUpdatesAsync();
    public Task PrepareDistributionUpdateAsync() => Updates.PrepareDistributionUpdateAsync();
    public Task UpdateDistributionAsync() => Updates.UpdateDistributionAsync();
    public Task ApplyDistributionUpdateAsync() => Updates.ApplyDistributionUpdateAsync();
    public Task RollbackDistributionUpdateAsync() => Updates.RollbackDistributionUpdateAsync();
    public Task PrepareDesktopUpdateAsync() => Updates.PrepareDesktopUpdateAsync();
    public Task<bool> InstallDesktopUpdateForExitAsync() => Updates.InstallDesktopUpdateForExitAsync();
    public Task<bool> UpdateDesktopAsync() => Updates.UpdateDesktopAsync();
    public Task PrepareIpSetUpdateAsync() => Updates.PrepareIpSetUpdateAsync();
    public Task ApplyIpSetUpdateAsync() => Updates.ApplyIpSetUpdateAsync();
    public Task PreviewHostsAsync() => Updates.PreviewHostsAsync();
    public Task ApplyHostsAsync() => Updates.ApplyHostsAsync();
    public void CancelPreparation() => Updates.CancelPreparation();

    public void ReportError(string context, Exception exception) => Coordinator.ReportError(context, exception);
}
