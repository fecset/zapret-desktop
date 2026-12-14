namespace Zapret.Core;

public sealed record ZapretStrategy(string Id, string Name, string DisplayName,
    string SourceFile, IReadOnlyList<string> Arguments, string Description,
    bool IsExperimental, bool IsFakeTls, bool IsSimpleFake);

public enum ZapretRunState { Stopped, Running, External, ServiceRunning }
public sealed record ZapretServiceStatus(string State, int? ProcessId);
public sealed record ZapretStatus(ZapretRunState State, int? ProcessId, DateTimeOffset? StartedAt,
    string? StrategyId, string DriverStatus, string ServiceStatus)
{
    public bool DriverRunning => DriverStatus == "Running";
    public bool CanStart => State == ZapretRunState.Stopped && ServiceStatus is "Stopped" or "NotInstalled";
}
public enum GameFilterMode { Disabled, All, Tcp, Udp }
public sealed record GameFilterSettings(GameFilterMode Mode, string TcpPorts, string UdpPorts);
public enum IpSetMode { None, Loaded, Any }
public enum YoutubeWsMode { Disabled, WsDisorder, WsDisorder2, WsFake }
public sealed class DesktopSettings
{
    public string? SelectedStrategyId { get; set; }
    public bool StartWithWindows { get; set; }
    public bool StartInTray { get; set; }
    public bool StartZapretOnLaunch { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool CheckUpdates { get; set; } = true;
    public bool CheckConnectionAfterStart { get; set; } = true;
    public string Theme { get; set; } = "System";
    public string LogLevel { get; set; } = "Information";
}

public interface IZapretDistribution
{
    string Root { get; }
    string BinDirectory { get; }
    string ListsDirectory { get; }
    string? Version { get; }
    /// <summary>
    /// Returns the full path to the engine executable (winws2.exe or winws.exe),
    /// preferring winws2.exe for compatibility with zapret 2.x.
    /// Returns null if neither is found.
    /// </summary>
    string? FindEngineExecutable();
    IReadOnlyList<string> Validate();
}
public interface IStrategyProvider
{
    IReadOnlyList<string> Errors { get; }
    Task<IReadOnlyList<ZapretStrategy>> GetStrategiesAsync(CancellationToken cancellationToken = default);
}
public interface IZapretProcessManager
{
    Task<ZapretStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<ZapretStatus> StartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default);
    Task<ZapretStatus> StopAsync(CancellationToken cancellationToken = default);
    Task<bool> StopOwnedAsync(CancellationToken cancellationToken = default);
    Task<ZapretStatus> RestartAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default);
    event Action<string, string>? OutputReceived;
}
public interface IPrivilegeService
{
    bool IsAdministrator { get; }
    void RestartElevated();
}
public interface ISettingsStore
{
    Task<DesktopSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(DesktopSettings settings, CancellationToken cancellationToken = default);
}
public interface IFilterService
{
    Task SetFiltersAsync(GameFilterSettings game, IpSetMode mode, CancellationToken cancellationToken = default);
    Task<GameFilterSettings> GetGameFilterAsync(CancellationToken cancellationToken = default);
    Task SetGameFilterAsync(GameFilterSettings value, CancellationToken cancellationToken = default);
    Task<IpSetMode> GetIpSetModeAsync(CancellationToken cancellationToken = default);
    Task SetIpSetModeAsync(IpSetMode mode, CancellationToken cancellationToken = default);
    Task<YoutubeWsMode> GetYoutubeWsModeAsync(CancellationToken cancellationToken = default) => Task.FromResult(YoutubeWsMode.WsDisorder);
    Task SetYoutubeWsModeAsync(YoutubeWsMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
    async Task SetFiltersAsync(GameFilterSettings game, IpSetMode mode, YoutubeWsMode youtubeWs, CancellationToken cancellationToken = default)
    {
        await SetFiltersAsync(game, mode, cancellationToken);
        await SetYoutubeWsModeAsync(youtubeWs, cancellationToken);
    }
}
public interface IServiceManager
{
    Task<string> GetStatusAsync(CancellationToken cancellationToken = default);
    async Task<ZapretServiceStatus> GetRuntimeStatusAsync(CancellationToken cancellationToken = default) =>
        new(await GetStatusAsync(cancellationToken), null);
    Task<bool> GetAutoStartAsync(CancellationToken cancellationToken = default);
    Task InstallAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default);
    Task UpdateStrategyAsync(ZapretStrategy strategy, CancellationToken cancellationToken = default);
    Task RemoveAsync(CancellationToken cancellationToken = default);
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    Task RestartAsync(CancellationToken cancellationToken = default);
    Task SetAutoStartAsync(bool enabled, CancellationToken cancellationToken = default);
}
public sealed record DiagnosticItem(string Name, bool Passed, string Detail, string Solution);
public interface IDiagnosticService
{
    Task<IReadOnlyList<DiagnosticItem>> RunAsync(CancellationToken cancellationToken = default);
}
public interface IListService
{
    IReadOnlyList<string> AvailableFiles { get; }
    Task<IReadOnlyList<string>> SearchAsync(string fileName, string query, int limit = 500, CancellationToken cancellationToken = default);
    Task<bool> WouldChangeAsync(string fileName, string entry, bool remove, CancellationToken cancellationToken = default) => Task.FromResult(true);
    Task AddEntryAsync(string fileName, string entry, CancellationToken cancellationToken = default);
    Task RemoveEntryAsync(string fileName, string entry, CancellationToken cancellationToken = default);
    void OpenFolder();
}
public sealed record UpdateInfo(string Product, string LocalVersion, string LatestVersion, string ReleaseUrl, bool Available);
public interface IUpdateService
{
    Task<UpdateInfo> CheckUpstreamAsync(CancellationToken cancellationToken = default);
    Task<UpdateInfo> CheckDesktopAsync(string localVersion, CancellationToken cancellationToken = default);
}
public sealed record StrategyTestResult(string? BestStrategy, string ResultFile, bool Cancelled = false);
public enum StrategyCheckState { Running, Completed, Failed, Cancelled }
public sealed record StrategyCheckProgress(string FileName, StrategyCheckState State,
    int HttpOk = 0, int HttpFailed = 0, int Unsupported = 0, int PingOk = 0, int PingFailed = 0);
public interface IStrategyTester
{
    Task RecoverInterruptedTestAsync(CancellationToken cancellationToken = default);
    Task ConfirmRestoredIpSetAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Восстановление IPSet недоступно.");
    Task<StrategyTestResult> RunAsync(IProgress<string> progress, IProgress<StrategyCheckProgress> strategyProgress,
        CancellationToken cancellationToken = default);
}
public interface IStartupService
{
    bool IsEnabled();
    void SetEnabled(bool enabled);
    bool MigrateLegacyRegistration();
}
public interface IFakePayloadService
{
    IReadOnlyList<string> GetAvailablePayloads();
    Task ReplaceAsync(string targetName, string sourceName, CancellationToken cancellationToken = default);
}
