using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed partial class StrategyItemViewModel : ObservableObject
{
    public ZapretStrategy Strategy { get; }
    public string FileName { get; }
    public string DisplayName => Strategy.DisplayName;
    public string SummaryLine => $"{FileName}  ·  {Strategy.Description}";
    public bool IsExperimental => Strategy.IsExperimental;
    public bool ShowFakeTls => !Strategy.IsExperimental && Strategy.IsFakeTls;
    public bool ShowSimpleFake => !Strategy.IsExperimental && !Strategy.IsFakeTls && Strategy.IsSimpleFake;

    [ObservableProperty] private bool isSelected;
    [ObservableProperty] private string selectLabel = "Выбрать";
    [ObservableProperty] private bool canSelect;
    [ObservableProperty] private bool canStart;
    [ObservableProperty] private bool isSelecting;
    [ObservableProperty] private bool isStarting;
    [ObservableProperty] private string resultText = "Ожидает проверки";
    [ObservableProperty] private string resultTone = "muted";

    public StrategyItemViewModel(ZapretStrategy strategy)
    {
        Strategy = strategy;
        FileName = Path.GetFileName(strategy.SourceFile);
    }
}

public sealed record StrategyHistoryCheckDisplay(string Line);

public sealed class StrategiesViewModel : ObservableObject
{
    private readonly IStrategyTester tester;
    private readonly ISettingsStore settingsStore;
    private readonly EngineViewModel engine;
    private readonly OperationCoordinator coordinator;
    private readonly IStrategyHistoryService? history;
    private readonly ConcurrentDictionary<string, StrategyCheckProgress> strategyChecks = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? testCancellation;
    private string? bestTestStrategy;
    private string? strategyTestSummary;
    private StrategyHistoryEntry? selectedHistoryEntry;
    private StrategyHistoryDetails? historyDetails;
    private bool isOpeningHistory;
    private bool isApplyingHistoryRecommendation;
    private bool isApplyingRecommendation;

    public StrategiesViewModel(
        IStrategyTester tester,
        ISettingsStore settingsStore,
        EngineViewModel engine,
        OperationCoordinator coordinator,
        IStrategyHistoryService? history = null)
    {
        this.tester = tester;
        this.settingsStore = settingsStore;
        this.engine = engine;
        this.coordinator = coordinator;
        this.history = history;

        SyncStrategyItems();
        engine.Strategies.CollectionChanged += (_, _) =>
        {
            SyncStrategyItems();
            OnPropertyChanged(nameof(AvailableCountText));
            OnPropertyChanged(nameof(ProgressMaximum));
            OnPropertyChanged(nameof(CanStartTest));
            UpdateProgressProperties();
        };
        engine.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(EngineViewModel.SelectedStrategy) or nameof(EngineViewModel.Status)
                or nameof(EngineViewModel.ActiveStartStrategyId) or nameof(EngineViewModel.ActiveSelectStrategyId))
                RefreshStrategyItemStates();
        };
        coordinator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OperationCoordinator.Busy) or nameof(OperationCoordinator.IsPreparingData)
                or nameof(OperationCoordinator.IsTestingStrategies))
            {
                RefreshStrategyItemStates();
                NotifyCommandStates();
            }
        };
    }

    public ObservableCollection<StrategyItemViewModel> StrategyItems { get; } = [];
    public ObservableCollection<StrategyHistoryEntry> TestHistory { get; } = [];
    public ObservableCollection<StrategyHistoryCheckDisplay> HistoryCheckLines { get; } = [];

    public IReadOnlyDictionary<string, StrategyCheckProgress> StrategyChecks => strategyChecks;
    public bool TestingStrategies => testCancellation is not null;

    public string? BestTestStrategy
    {
        get => bestTestStrategy;
        private set
        {
            if (!SetProperty(ref bestTestStrategy, value)) return;
            OnPropertyChanged(nameof(CanApplyRecommendation));
            OnPropertyChanged(nameof(SummaryText));
            OnPropertyChanged(nameof(SummaryTone));
            RefreshStrategyItemResults();
        }
    }

    public string? StrategyTestSummary
    {
        get => strategyTestSummary;
        private set
        {
            if (!SetProperty(ref strategyTestSummary, value)) return;
            OnPropertyChanged(nameof(ShowSummary));
            OnPropertyChanged(nameof(SummaryText));
        }
    }

    public StrategyHistoryEntry? SelectedHistoryEntry
    {
        get => selectedHistoryEntry;
        set => SetProperty(ref selectedHistoryEntry, value);
    }

    public StrategyHistoryDetails? HistoryDetails
    {
        get => historyDetails;
        private set
        {
            if (!SetProperty(ref historyDetails, value)) return;
            HistoryCheckLines.Clear();
            if (value is not null)
            {
                foreach (var check in value.Entry.Checks)
                {
                    var state = check.State switch
                    {
                        StrategyCheckState.Completed => "завершён",
                        StrategyCheckState.Failed => "ошибка запуска",
                        StrategyCheckState.Cancelled => "прерван",
                        StrategyCheckState.Running => "проверяется",
                        _ => "ожидает проверки"
                    };
                    HistoryCheckLines.Add(new StrategyHistoryCheckDisplay(
                        $"{check.FileName}: {state} · HTTP/TLS: {check.HttpOk} успешно, {check.HttpFailed} ошибок · Ping: {check.PingOk} ответов, {check.PingFailed} без ответа"));
                }
            }
            OnPropertyChanged(nameof(ShowHistoryDetails));
            OnPropertyChanged(nameof(HistoryReportStatus));
            OnPropertyChanged(nameof(HistoryReportText));
        }
    }

    public string AvailableCountText => $"Доступные стратегии: {engine.Strategies.Count}";
    public int ProgressMaximum => Math.Max(1, engine.Strategies.Count);
    public int DoneCount => strategyChecks.Values.Count(x => x.State is StrategyCheckState.Completed or StrategyCheckState.Failed);

    public string ProgressText
    {
        get
        {
            var running = strategyChecks.Values.FirstOrDefault(x => x.State == StrategyCheckState.Running);
            return $"Проверено {DoneCount} из {engine.Strategies.Count}" +
                (running is null ? "" : $" · Сейчас: {Path.GetFileNameWithoutExtension(running.FileName)}");
        }
    }

    public bool ShowSummary => StrategyTestSummary is not null;
    public string SummaryText => (StrategyTestSummary ?? "") +
        (BestTestStrategy is null ? "" : " Нажмите «Применить рекомендацию», чтобы сохранить выбор.");
    public string SummaryTone => BestTestStrategy is null ? "muted" : "good";

    public bool CanStartTest => !coordinator.Busy && engine.Strategies.Count > 0;
    public bool CanCancelTest => TestingStrategies;
    public bool CanApplyRecommendation => BestTestStrategy is not null && !coordinator.Busy;
    public bool CanFeatureAction => !coordinator.Busy && !coordinator.IsPreparingData && !TestingStrategies;

    public bool ShowHistoryDetails => HistoryDetails is not null;
    public string HistoryReportStatus => HistoryDetails?.Entry.ReportStatus ?? "";
    public string HistoryReportText => HistoryDetails?.ReportText ?? "";

    public bool IsOpeningHistory
    {
        get => isOpeningHistory;
        private set => SetProperty(ref isOpeningHistory, value);
    }

    public bool IsApplyingHistoryRecommendation
    {
        get => isApplyingHistoryRecommendation;
        private set => SetProperty(ref isApplyingHistoryRecommendation, value);
    }

    public bool IsApplyingRecommendation
    {
        get => isApplyingRecommendation;
        private set => SetProperty(ref isApplyingRecommendation, value);
    }

    public async Task LoadHistoryAsync()
    {
        if (history is null) return;
        TestHistory.Clear();
        foreach (var item in await history.GetHistoryAsync()) TestHistory.Add(item);
        if (SelectedHistoryEntry is null || !TestHistory.Contains(SelectedHistoryEntry))
            SelectedHistoryEntry = TestHistory.FirstOrDefault();
    }

    public Task TestStrategiesAsync() => TestingStrategies
        ? Task.CompletedTask
        : coordinator.RunAsync(async () =>
        {
            await tester.RecoverInterruptedTestAsync();
            if (coordinator.ExitRequested) return;

            testCancellation = new CancellationTokenSource();
            coordinator.IsTestingStrategies = true;
            OnPropertyChanged(nameof(TestingStrategies));
            NotifyCommandStates();

            BestTestStrategy = null;
            strategyChecks.Clear();
            OnPropertyChanged(nameof(StrategyChecks));
            UpdateProgressProperties();
            RefreshStrategyItemResults();
            StrategyTestSummary = "Идёт проверка стратегий. Результат появится здесь.";

            var testFinished = 0;
            var progressGate = new object();
            var progress = new Progress<string>(line =>
            {
                if (Volatile.Read(ref testFinished) != 0 || testCancellation?.IsCancellationRequested != false) return;
                if (line.Contains("Starting config", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Best config", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("[ERROR]", StringComparison.Ordinal))
                    coordinator.Log("INFO", line);
                coordinator.SetMessage(line);
            });
            var strategyProgress = new ImmediateProgress<StrategyCheckProgress>(result =>
            {
                lock (progressGate)
                {
                    if (testFinished != 0) return;
                    strategyChecks[result.FileName] = result;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    OnPropertyChanged(nameof(StrategyChecks));
                    UpdateProgressProperties();
                    RefreshStrategyItemResults();
                });
            });

            try
            {
                var result = await tester.RunAsync(progress, strategyProgress, testCancellation.Token);
                lock (progressGate) Volatile.Write(ref testFinished, 1);
                if (result.Cancelled) CancelRunningStrategyChecks();
                BestTestStrategy = result.BestStrategy;
                StrategyTestSummary = result.Cancelled
                    ? result.BestStrategy is null
                        ? "Тест остановлен. Завершённых проверок пока нет."
                        : $"Тест остановлен. Лучшая из проверенных стратегий: {result.BestStrategy}."
                    : result.BestStrategy is null
                        ? "Тест завершён без рекомендации."
                        : $"Рекомендована стратегия: {result.BestStrategy}.";
                coordinator.SetMessage(StrategyTestSummary);
                await SaveTestHistoryAsync(result);
            }
            catch (OperationCanceledException) when (testCancellation.IsCancellationRequested)
            {
                lock (progressGate) Volatile.Write(ref testFinished, 1);
                CancelRunningStrategyChecks();
                StrategyTestSummary = "Тест остановлен до завершения первой проверки.";
                coordinator.SetMessage(StrategyTestSummary);
                await SaveTestHistoryAsync(new(null, "", Cancelled: true));
            }
            catch (Exception ex)
            {
                CancelRunningStrategyChecks();
                StrategyTestSummary = "Автоподбор не выполнен: " + ex.Message;
                throw;
            }
            finally
            {
                lock (progressGate) Volatile.Write(ref testFinished, 1);
                testCancellation.Dispose();
                testCancellation = null;
                coordinator.IsTestingStrategies = false;
                OnPropertyChanged(nameof(TestingStrategies));
                UpdateProgressProperties();
                RefreshStrategyItemResults();
                NotifyCommandStates();
            }
        });

    public void CancelStrategyTest()
    {
        if (testCancellation is null) return;
        coordinator.SetMessage("Останавливаем тест и сохраняем результат завершённых проверок...");
        testCancellation.Cancel();
    }

    public Task ApplyRecommendationAsync(string? recommended = null) => coordinator.RunAsync(async () =>
    {
        var file = recommended ?? BestTestStrategy;
        var strategy = engine.Strategies.FirstOrDefault(item =>
            Path.GetFileName(item.SourceFile).Equals(file, StringComparison.OrdinalIgnoreCase));
        if (strategy is null)
            throw new InvalidOperationException("Рекомендованная стратегия отсутствует в текущей поставке.");
        engine.SelectedStrategy = strategy;
        engine.Settings.SelectedStrategyId = strategy.Id;
        await settingsStore.SaveAsync(engine.Settings);
        coordinator.SetMessage("Рекомендация сохранена для следующего запуска");
    }, setActivity: active => IsApplyingRecommendation = active);

    public Task ShowHistoryAsync(string id) => coordinator.RunAsync(async () =>
        HistoryDetails = await (history ?? throw new InvalidOperationException("Компонент недоступен в этой конфигурации приложения.")).GetDetailsAsync(id),
        setActivity: active => IsOpeningHistory = active);

    public Task ShowSelectedHistoryAsync() => SelectedHistoryEntry is { } entry
        ? ShowHistoryAsync(entry.Id)
        : Task.CompletedTask;

    public Task ApplySelectedHistoryRecommendationAsync()
    {
        if (SelectedHistoryEntry is not { BestStrategy: { } recommended }) return Task.CompletedTask;
        return coordinator.RunAsync(async () =>
        {
            var strategy = engine.Strategies.FirstOrDefault(item =>
                Path.GetFileName(item.SourceFile).Equals(recommended, StringComparison.OrdinalIgnoreCase));
            if (strategy is null)
                throw new InvalidOperationException("Рекомендованная стратегия отсутствует в текущей поставке.");
            engine.SelectedStrategy = strategy;
            engine.Settings.SelectedStrategyId = strategy.Id;
            await settingsStore.SaveAsync(engine.Settings);
            coordinator.SetMessage("Рекомендация сохранена для следующего запуска");
        }, setActivity: active => IsApplyingHistoryRecommendation = active);
    }

    public void CloseHistory() => HistoryDetails = null;

    public Task SelectStrategyAsync(ZapretStrategy strategy) => engine.SelectAsync(strategy);
    public Task StartStrategyAsync(ZapretStrategy strategy) => engine.StartStrategyAsync(strategy);

    private async Task SaveTestHistoryAsync(StrategyTestResult result)
    {
        if (history is null) return;
        try
        {
            var entry = await history.SaveAsync(result, strategyChecks.Values.ToArray());
            TestHistory.Insert(0, entry);
            SelectedHistoryEntry ??= entry;
        }
        catch (Exception ex)
        {
            coordinator.Log("WARN", "Не удалось сохранить историю автоподбора: " + ex.Message);
        }
    }

    private void CancelRunningStrategyChecks()
    {
        foreach (var (key, result) in strategyChecks.ToArray())
        {
            if (result.State == StrategyCheckState.Running)
                strategyChecks[key] = result with { State = StrategyCheckState.Cancelled };
        }
        OnPropertyChanged(nameof(StrategyChecks));
        UpdateProgressProperties();
        RefreshStrategyItemResults();
    }

    private void SyncStrategyItems()
    {
        StrategyItems.Clear();
        foreach (var strategy in engine.Strategies)
            StrategyItems.Add(new StrategyItemViewModel(strategy));
        RefreshStrategyItemStates();
        RefreshStrategyItemResults();
    }

    private void RefreshStrategyItemStates()
    {
        foreach (var item in StrategyItems)
        {
            var selected = item.Strategy.Id == engine.SelectedStrategy?.Id;
            item.IsSelected = selected;
            item.SelectLabel = selected ? "Выбрана" : "Выбрать";
            item.CanSelect = !coordinator.Busy && !selected;
            item.CanStart = !coordinator.Busy && engine.Status?.CanStart == true;
            item.IsSelecting = engine.ActiveSelectStrategyId == item.Strategy.Id;
            item.IsStarting = engine.ActiveStartStrategyId == item.Strategy.Id;
        }
    }

    private void RefreshStrategyItemResults()
    {
        foreach (var item in StrategyItems)
        {
            if (!strategyChecks.TryGetValue(item.FileName, out var result))
            {
                item.ResultText = "Ожидает проверки";
                item.ResultTone = "muted";
                continue;
            }
            var text = result.State switch
            {
                StrategyCheckState.Running => "Проверяется…",
                StrategyCheckState.Failed => "Не удалось запустить стратегию",
                StrategyCheckState.Cancelled => "Проверка прервана",
                _ => $"HTTP/TLS: {result.HttpOk} успешно, {result.HttpFailed} ошибок, {result.Unsupported} не поддерживается · " +
                     $"Ping: {result.PingOk} ответов, {result.PingFailed} без ответа"
            };
            if (string.Equals(item.FileName, BestTestStrategy, StringComparison.OrdinalIgnoreCase))
                text = "★ Рекомендуется · " + text;
            item.ResultText = text;
            item.ResultTone = result.State switch
            {
                StrategyCheckState.Completed when result.HttpOk > 0 && result.HttpFailed == 0 => "good",
                StrategyCheckState.Completed when result.HttpOk == 0 => "bad",
                StrategyCheckState.Failed => "bad",
                StrategyCheckState.Running => "primary",
                _ => "warn"
            };
        }
    }

    private void UpdateProgressProperties()
    {
        OnPropertyChanged(nameof(DoneCount));
        OnPropertyChanged(nameof(ProgressText));
    }

    private void NotifyCommandStates()
    {
        OnPropertyChanged(nameof(CanStartTest));
        OnPropertyChanged(nameof(CanCancelTest));
        OnPropertyChanged(nameof(CanApplyRecommendation));
        OnPropertyChanged(nameof(CanFeatureAction));
    }

    private sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
