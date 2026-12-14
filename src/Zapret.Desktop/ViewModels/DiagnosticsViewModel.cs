using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed class DiagnosticsViewModel : ObservableObject
{
    private readonly IDiagnosticService diagnostics;
    private readonly IZapretDistribution distribution;
    private readonly ILogger<DiagnosticsViewModel> logger;
    private readonly OperationCoordinator coordinator;

    private string logLevelFilter = "ALL";
    private bool isDiagnosing;

    public DiagnosticsViewModel(
        IDiagnosticService diagnostics,
        IZapretDistribution distribution,
        ILogger<DiagnosticsViewModel> logger,
        OperationCoordinator coordinator)
    {
        this.diagnostics = diagnostics;
        this.distribution = distribution;
        this.logger = logger;
        this.coordinator = coordinator;

        coordinator.LogRequested += Log;
        coordinator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OperationCoordinator.IsTestingStrategies))
            {
                OnPropertyChanged(nameof(IsRestricted));
                OnPropertyChanged(nameof(CanDiagnose));
                OnPropertyChanged(nameof(EmptyStateText));
            }
        };
    }

    public ObservableCollection<DiagnosticItem> Diagnostics { get; } = [];
    public ObservableCollection<string> Logs { get; } = [];
    public ObservableCollection<string> FilteredLogs { get; } = [];
    public IReadOnlyList<string> LogLevels { get; } = ["ALL", "INFO", "WARN", "ERROR"];

    public string UpstreamVersion => distribution?.Version ?? "неизвестна";
    public string DesktopVersion => typeof(DiagnosticsViewModel).Assembly.GetName().Version?.ToString(3) ?? "неизвестна";

    public string LogLevelFilter
    {
        get => logLevelFilter;
        set
        {
            if (!SetProperty(ref logLevelFilter, value)) return;
            FilteredLogs.Clear();
            foreach (var line in Logs.Reverse().Where(x => value == "ALL" || x.Contains($"[{value}]", StringComparison.Ordinal)))
                FilteredLogs.Add(line);
        }
    }

    public bool HasDiagnostics => Diagnostics.Count > 0;
    public bool AllDiagnosticsPassed => Diagnostics.Count > 0 && Diagnostics.All(x => x.Passed);
    public string PassedTone => AllDiagnosticsPassed ? "good" : "warn";

    public string PassedSummaryText
    {
        get
        {
            var good = Diagnostics.Count(x => x.Passed);
            return $"{good} ИЗ {Diagnostics.Count} ПРОВЕРОК ПРОЙДЕНО";
        }
    }

    public bool IsRestricted => coordinator.IsTestingStrategies;
    public bool CanDiagnose => !IsRestricted;

    public string EmptyStateText => IsRestricted
        ? "Диагностику можно будет запустить после завершения или отмены автоподбора."
        : "Нажмите «Проверить систему», чтобы увидеть состояние файлов, драйвера и службы.";

    public string StrategyTestRestriction => OperationCoordinator.StrategyTestRestriction;

    public bool IsDiagnosing
    {
        get => isDiagnosing;
        private set => SetProperty(ref isDiagnosing, value);
    }

    public Task DiagnoseAsync() => coordinator.RunAsync(async () =>
    {
        await RefreshDiagnosticsCoreAsync();
        coordinator.Log("INFO", $"Диагностика: {Diagnostics.Count} проверок");
        coordinator.SetMessage("Диагностика завершена");
    }, setActivity: active => IsDiagnosing = active);

    public async Task RefreshDiagnosticsCoreAsync()
    {
        var results = await diagnostics.RunAsync();
        Diagnostics.Clear();
        foreach (var item in results) Diagnostics.Add(item);
        OnPropertyChanged(nameof(Diagnostics));
        OnPropertyChanged(nameof(HasDiagnostics));
        OnPropertyChanged(nameof(AllDiagnosticsPassed));
        OnPropertyChanged(nameof(PassedTone));
        OnPropertyChanged(nameof(PassedSummaryText));
    }

    public string BuildDiagnosticReport() =>
        "Zapret Desktop " + DesktopVersion + " | upstream " + UpstreamVersion + Environment.NewLine +
        string.Join(Environment.NewLine, Diagnostics.Select(x => $"{(x.Passed ? "OK" : "FAIL")} {x.Name}: {x.Detail}" +
            (x.Passed || string.IsNullOrWhiteSpace(x.Solution) ? "" : " — " + x.Solution)));

    public void ClearLogs()
    {
        Logs.Clear();
        FilteredLogs.Clear();
    }

    public async Task SaveLogsAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var snapshot = Logs.ToArray();
        await using var writer = new StreamWriter(stream, leaveOpen: true);
        foreach (var line in snapshot) await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
        await writer.FlushAsync(cancellationToken);
    }

    public void Log(string level, string line)
    {
        if (Logs.Count >= 3000)
        {
            var oldest = Logs[0];
            Logs.RemoveAt(0);
            for (var i = FilteredLogs.Count - 1; i >= 0; i--)
            {
                if (FilteredLogs[i] == oldest)
                {
                    FilteredLogs.RemoveAt(i);
                    break;
                }
            }
        }
        Logs.Add($"{DateTime.Now:HH:mm:ss} [{level}] {line}");
        if (LogLevelFilter == "ALL" || LogLevelFilter == level) FilteredLogs.Insert(0, Logs[^1]);
        logger.LogInformation("{Level}: {Line}", level, line);
    }
}
