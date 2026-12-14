using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed class OperationCoordinator(ILogger<OperationCoordinator>? logger = null) : ObservableObject
{
    public const string StrategyTestRestriction =
        "Дождитесь завершения автоподбора или отмените его на странице «Стратегии». Диагностика и работа со списками временно недоступны.";

    private readonly SemaphoreSlim operationGate = new(1, 1);
    private bool busy;
    private bool exitRequested;
    private bool recoveryRequired;
    private bool filtersNeedRestart;
    private bool isTestingStrategies;
    private bool isPreparingData;
    private string message = "";
    private long feedbackVersion;
    private long statusGeneration;

    public ObservableCollection<string> StartupWarnings { get; } = [];

    public bool Busy
    {
        get => busy;
        private set => SetProperty(ref busy, value);
    }

    public bool ExitRequested
    {
        get => exitRequested;
        internal set => SetProperty(ref exitRequested, value);
    }

    public bool RecoveryRequired
    {
        get => recoveryRequired;
        internal set => SetProperty(ref recoveryRequired, value);
    }

    public bool FiltersNeedRestart
    {
        get => filtersNeedRestart;
        internal set => SetProperty(ref filtersNeedRestart, value);
    }

    public bool IsTestingStrategies
    {
        get => isTestingStrategies;
        internal set => SetProperty(ref isTestingStrategies, value);
    }

    public bool IsPreparingData
    {
        get => isPreparingData;
        internal set => SetProperty(ref isPreparingData, value);
    }

    public string Message
    {
        get => message;
        private set
        {
            SetProperty(ref message, value);
            feedbackVersion++;
            OnPropertyChanged(nameof(FeedbackVersion));
            OnPropertyChanged(nameof(MessageIsError));
        }
    }

    public long FeedbackVersion => feedbackVersion;

    public bool MessageIsError =>
        Message.StartsWith("Ошибка:", StringComparison.Ordinal) ||
        Message.StartsWith("Не удалось", StringComparison.Ordinal);

    public long StatusGeneration => Volatile.Read(ref statusGeneration);

    public event Action<string, string>? LogRequested;
    public event Action? BackupsChanged;

    public long IncrementStatusGeneration() => Interlocked.Increment(ref statusGeneration);

    public void SetMessage(string value) => Message = value;

    public void AppendMessage(string suffix) => Message += suffix;

    public void NotifyBackupsChanged() => BackupsChanged?.Invoke();

    public void Log(string level, string line)
    {
        LogRequested?.Invoke(level, line);
        logger?.LogInformation("{Level}: {Line}", level, line);
    }

    public void ReportError(string context, Exception exception)
    {
        Message = "Ошибка: " + context + ": " + exception.Message;
        Log("ERROR", context + ": " + exception);
    }

    public Task WaitGateAsync(CancellationToken cancellationToken = default) => operationGate.WaitAsync(cancellationToken);

    public void ReleaseGate() => operationGate.Release();

    public async Task<bool> RunAsync(Func<Task> action, bool skipIfBusy = false, bool allowDuringPreparation = false,
        Action<bool>? setActivity = null)
    {
        if (IsTestingStrategies)
        {
            Message = StrategyTestRestriction;
            return false;
        }
        if (IsPreparingData && !allowDuringPreparation)
        {
            Message = "Дождитесь завершения подготовки или отмените её перед изменением файлов.";
            return false;
        }

        if (skipIfBusy)
        {
            if (!await operationGate.WaitAsync(0)) return false;
        }
        else
        {
            await operationGate.WaitAsync();
        }

        try
        {
            if (ExitRequested) return false;
            if (IsTestingStrategies)
            {
                Message = StrategyTestRestriction;
                return false;
            }
            if (IsPreparingData && !allowDuringPreparation) return false;

            Busy = true;
            setActivity?.Invoke(true);
            await action();
            return true;
        }
        catch (Exception ex)
        {
            if (ex is InterruptedTestRecoveryException) RecoveryRequired = true;
            Message = "Ошибка: " + (ex.Message.Contains("No process is associated with this object", StringComparison.OrdinalIgnoreCase)
                ? "Не удалось получить состояние движка zapret. Повторите действие и проверьте журнал."
                : ex is Win32Exception { NativeErrorCode: 5 }
                    ? "Для этого действия нужны права администратора. Перезапустите приложение с повышенными правами."
                    : ex.Message);
            Log("ERROR", ex.ToString());
            logger?.LogError(ex, "Operation failed");
            return false;
        }
        finally
        {
            setActivity?.Invoke(false);
            Busy = false;
            operationGate.Release();
        }
    }
}
