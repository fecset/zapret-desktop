using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using Zapret.Core;

namespace Zapret.Infrastructure;

public sealed class NativeStrategyTester : IStrategyTester
{
    internal static readonly IReadOnlyList<StrategyTarget> DefaultTargets =
    [
        new("Discord Main", "https://discord.com", "discord.com"),
        new("Discord Gateway", "https://gateway.discord.gg", "gateway.discord.gg"),
        new("Discord CDN", "https://cdn.discordapp.com", "cdn.discordapp.com"),
        new("Discord Updates", "https://updates.discord.com", "updates.discord.com"),
        new("YouTube Web", "https://www.youtube.com", "www.youtube.com"),
        new("YouTube Short", "https://youtu.be", "youtu.be"),
        new("YouTube Image", "https://i.ytimg.com", "i.ytimg.com"),
        new("YouTube Video Redirect", "https://redirector.googlevideo.com", "redirector.googlevideo.com"),
        new("Google Main", "https://www.google.com", "www.google.com"),
        new("Google Gstatic", "https://www.gstatic.com", "www.gstatic.com"),
        new("Cloudflare Web", "https://www.cloudflare.com", "www.cloudflare.com"),
        new("Cloudflare CDN", "https://cdnjs.cloudflare.com", "cdnjs.cloudflare.com"),
        new("Cloudflare DNS 1.1.1.1", null, "1.1.1.1"),
        new("Cloudflare DNS 1.0.0.1", null, "1.0.0.1"),
        new("Google DNS 8.8.8.8", null, "8.8.8.8"),
        new("Google DNS 8.8.4.4", null, "8.8.4.4"),
        new("Quad9 DNS 9.9.9.9", null, "9.9.9.9")
    ];

    private static readonly Regex TargetLinePattern = new(@"^\s*(\w+)\s*=\s*""(.+)""\s*$", RegexOptions.Compiled);

    private readonly IZapretDistribution distribution;
    private readonly IServiceManager service;
    private readonly IZapretProcessManager process;
    private readonly IPrivilegeService privilege;
    private readonly IStrategyProvider strategies;
    private readonly IStrategyTargetProbe probe;
    private int activeRun;

    public NativeStrategyTester(IZapretDistribution distribution, IServiceManager service,
        IZapretProcessManager process, IPrivilegeService privilege, IStrategyProvider strategies)
        : this(distribution, service, process, privilege, strategies, new NativeStrategyTargetProbe()) { }

    internal NativeStrategyTester(IZapretDistribution distribution, IServiceManager service,
        IZapretProcessManager process, IPrivilegeService privilege, IStrategyProvider strategies,
        IStrategyTargetProbe probe)
    {
        this.distribution = distribution ?? throw new ArgumentNullException(nameof(distribution));
        this.service = service ?? throw new ArgumentNullException(nameof(service));
        this.process = process ?? throw new ArgumentNullException(nameof(process));
        this.privilege = privilege ?? throw new ArgumentNullException(nameof(privilege));
        this.strategies = strategies ?? throw new ArgumentNullException(nameof(strategies));
        this.probe = probe ?? throw new ArgumentNullException(nameof(probe));
    }

    public async Task<StrategyTestResult> RunAsync(IProgress<string> progress,
        IProgress<StrategyCheckProgress> strategyProgress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(strategyProgress);

        if (Interlocked.CompareExchange(ref activeRun, 1, 0) != 0)
            throw new InvalidOperationException("Предыдущий тест стратегий ещё не завершён. Дождитесь его остановки.");

        var completed = new List<StrategyCheckProgress>();
        var completedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reports = new List<(string Config, IReadOnlyList<TargetProbeResult> Targets)>();
        string? resultFile = null;
        string? runningFile = null;

        string? BestCompleted() => completed
            .Where(check => check.HttpOk > 0 || check.PingOk > 0)
            .OrderByDescending(check => check.HttpOk)
            .ThenByDescending(check => check.PingOk)
            .FirstOrDefault()?.FileName;

        try
        {
            await RecoverInterruptedTestAsync(cancellationToken);

            if (!privilege.IsAdministrator)
                throw new UnauthorizedAccessException("Для автоподбора нужны права администратора.");
            if (await service.GetStatusAsync(cancellationToken) != "NotInstalled")
                throw new InvalidOperationException("Перед автоподбором удалите службу zapret на странице настроек.");
            if ((await process.GetStatusAsync(cancellationToken)).State != ZapretRunState.Stopped)
                throw new InvalidOperationException("Перед автоподбором остановите Zapret.");

            var available = await strategies.GetStrategiesAsync(cancellationToken);
            if (available.Count == 0)
                throw new InvalidOperationException("Не найдены стратегии general*.bat для автоподбора.");

            var targets = await LoadTargetsAsync(progress, cancellationToken);
            var maxNameLen = Math.Max(10, targets.Max(t => t.Name.Length));
            var maxParallel = Math.Clamp(Environment.ProcessorCount * 2, 8, 16);

            for (var i = 0; i < available.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var strategy = available[i];
                var fileName = Path.GetFileName(strategy.SourceFile);

                progress.Report($"  [{i + 1}/{available.Count}] {fileName}");

                await StopOwnedSafelyAsync(progress);

                progress.Report($"  > Starting config {fileName}...");
                runningFile = fileName;
                strategyProgress.Report(new(fileName, StrategyCheckState.Running));

                try
                {
                    await process.StartAsync(strategy, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    runningFile = null;
                    strategyProgress.Report(new(fileName, StrategyCheckState.Failed));
                    progress.Report("[ERROR] " + ex.Message);
                    continue;
                }

                try
                {
                    progress.Report("  > Running tests...");
                    var targetResults = await probe.ProbeAllAsync(strategy, targets, maxParallel, cancellationToken);

                    foreach (var targetResult in targetResults)
                        progress.Report(FormatTargetLine(targetResult, maxNameLen));

                    var summary = Summarize(fileName, targetResults);
                    runningFile = null;
                    reports.Add((fileName, targetResults));
                    if (completedNames.Add(fileName))
                    {
                        completed.Add(summary);
                        strategyProgress.Report(summary);
                    }
                }
                finally
                {
                    await StopOwnedSafelyAsync(progress);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            progress.Report("All tests finished.");
            progress.Report("=== ANALYTICS ===");
            var maxConfigLen = completed.Count > 0 ? completed.Max(x => x.FileName.Length) : 10;
            foreach (var check in completed)
                progress.Report(FormatAnalyticsLine(check, maxConfigLen));

            var best = BestCompleted();
            progress.Report($"Best config: {best ?? "none"}");

            resultFile = await SaveReportAsync(reports, completed, best, maxConfigLen, cancellationToken);
            progress.Report($"Results saved to {resultFile}");

            return new StrategyTestResult(best, resultFile);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (runningFile is not null)
            {
                strategyProgress.Report(new(runningFile, StrategyCheckState.Cancelled));
                runningFile = null;
            }
            return new StrategyTestResult(BestCompleted(), resultFile ?? "", Cancelled: true);
        }
        finally
        {
            await StopOwnedSafelyAsync(progress);
            try
            {
                await RecoverInterruptedTestAsync(CancellationToken.None);
            }
            finally
            {
                Interlocked.Exchange(ref activeRun, 0);
            }
        }
    }

    public async Task RecoverInterruptedTestAsync(CancellationToken cancellationToken = default)
    {
        var flag = Path.Combine(distribution.Root, "ipset_switched.flag");
        if (!File.Exists(flag)) return;

        var backup = Path.Combine(distribution.ListsDirectory, "ipset-all.test-backup.txt");
        var target = Path.Combine(distribution.ListsDirectory, "ipset-all.txt");
        if (!File.Exists(backup))
            throw new InterruptedTestRecoveryException("Тестовая копия IPSet отсутствует. Откройте «Настройки → Резервные копии» и восстановите выбранную копию перед запуском Zapret.");

        SafePaths.RequireDirectFile(distribution.Root, backup);
        await AtomicFiles.WriteBytesAsync(target, await File.ReadAllBytesAsync(backup, cancellationToken), cancellationToken);
        File.Delete(flag);
        File.Delete(backup);
    }

    public async Task ConfirmRestoredIpSetAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref activeRun) != 0)
            throw new InvalidOperationException("Сначала завершите тест стратегий.");

        var flag = Path.Combine(distribution.Root, "ipset_switched.flag");
        if (!File.Exists(flag)) return;
        SafePaths.RequireDirectFile(distribution.Root, flag);

        if (File.Exists(Path.Combine(distribution.ListsDirectory, "ipset-all.test-backup.txt")))
            throw new InvalidOperationException("Тестовая копия снова доступна. Повторите автоматическое восстановление.");

        var file = SafePaths.RequireDirectFile(distribution.Root, Path.Combine(distribution.ListsDirectory, "ipset-all.txt"));
        if (new FileInfo(file).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("Восстановленный IPSet слишком большой.");

        var text = await File.ReadAllTextAsync(file, cancellationToken);
        foreach (var line in text.Split('\n'))
        {
            var entry = line.Split('#', 2)[0].Trim().TrimStart('\uFEFF');
            if (entry.Length == 0) continue;
            var parts = entry.Split('/');
            if (parts.Length > 2 || parts[0].Any(c => !(char.IsAsciiHexDigit(c) || c is '.' or ':')) ||
                !IPAddress.TryParse(parts[0], out var address) ||
                parts.Length == 2 && (!int.TryParse(parts[1], out var prefix) || prefix < 0 || prefix >
                    (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128)))
                throw new InvalidDataException("В выбранной копии некорректный IPSet. Выберите другую резервную копию.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        SafePaths.RequireDirectFile(distribution.Root, flag);
        File.Delete(flag);
    }

    internal async Task<IReadOnlyList<StrategyTarget>> LoadTargetsAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        var targetsFile = Path.Combine(distribution.Root, "utils", "targets.txt");
        if (File.Exists(targetsFile))
        {
            SafePaths.RequireDirectFile(distribution.Root, targetsFile);
            var lines = await File.ReadAllLinesAsync(targetsFile, cancellationToken);
            var parsed = ParseTargets(lines);
            if (parsed.Count > 0)
            {
                progress.Report($"[INFO] Loaded targets from targets.txt ({parsed.Count})");
                return parsed;
            }
        }

        progress.Report("[INFO] targets.txt missing or empty. Using defaults.");
        return DefaultTargets;
    }

    internal static IReadOnlyList<StrategyTarget> ParseTargets(IEnumerable<string> lines)
    {
        var ordered = new OrderedDictionary<string, StrategyTarget>(StringComparer.Ordinal);
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            var match = TargetLinePattern.Match(rawLine);
            if (!match.Success) continue;

            var name = match.Groups[1].Value;
            var value = match.Groups[2].Value.Trim();
            if (value.Length == 0) continue;

            ordered[name] = ConvertTarget(name, value);
        }
        return [.. ordered.Values];
    }

    private static StrategyTarget ConvertTarget(string name, string value)
    {
        if (value.StartsWith("PING:", StringComparison.OrdinalIgnoreCase))
        {
            var pingTarget = value[5..].Trim();
            return new StrategyTarget(name, null, pingTarget);
        }

        var host = Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host
            : Regex.Replace(Regex.Replace(value, @"^https?://", "", RegexOptions.IgnoreCase), @"/.*$", "");

        return new StrategyTarget(name, value, host);
    }

    private async Task StopOwnedSafelyAsync(IProgress<string> progress)
    {
        try
        {
            await process.StopOwnedAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            progress.Report("[ERROR] Не удалось остановить winws: " + ex.Message);
        }
    }

    private static StrategyCheckProgress Summarize(string fileName, IReadOnlyList<TargetProbeResult> targetResults)
    {
        int httpOk = 0, httpFailed = 0, unsupported = 0, pingOk = 0, pingFailed = 0;
        foreach (var result in targetResults)
        {
            foreach (var token in result.HttpTokens)
            {
                switch (token.Status)
                {
                    case TargetCheckStatus.Ok:
                        httpOk++;
                        break;
                    case TargetCheckStatus.Ssl:
                    case TargetCheckStatus.Error:
                        httpFailed++;
                        break;
                    case TargetCheckStatus.Unsupported:
                        unsupported++;
                        break;
                }
            }

            if (result.HasPing)
            {
                if (result.PingOk) pingOk++;
                else pingFailed++;
            }
        }

        return new StrategyCheckProgress(fileName, StrategyCheckState.Completed,
            httpOk, httpFailed, unsupported, pingOk, pingFailed);
    }

    private static string FormatToken(TargetCheckToken token) => token.Status switch
    {
        TargetCheckStatus.Ok => $"{token.Label}:OK   ",
        TargetCheckStatus.Ssl => $"{token.Label}:SSL  ",
        TargetCheckStatus.Unsupported => $"{token.Label}:UNSUP",
        _ => $"{token.Label}:ERROR"
    };

    private static string FormatTargetLine(TargetProbeResult result, int maxNameLen)
    {
        var padded = result.Name.PadRight(maxNameLen);
        if (result.HasUrl && result.HttpTokens.Count > 0)
        {
            var tokens = string.Join(' ', result.HttpTokens.Select(FormatToken));
            return $"  {padded}     {tokens} | Ping: {result.PingResult}";
        }
        return $"  {padded}     Ping: {result.PingResult}";
    }

    private static string FormatAnalyticsLine(StrategyCheckProgress check, int maxConfigLen)
    {
        var padded = check.FileName.PadRight(maxConfigLen);
        return string.Create(CultureInfo.InvariantCulture,
            $"{padded} : HTTP OK: {check.HttpOk,3}, ERR: {check.HttpFailed,3}, UNSUP: {check.Unsupported,3}, Ping OK: {check.PingOk,3}, Fail: {check.PingFailed,3}");
    }

    private async Task<string> SaveReportAsync(
        IReadOnlyList<(string Config, IReadOnlyList<TargetProbeResult> Targets)> reports,
        IReadOnlyList<StrategyCheckProgress> completed,
        string? best,
        int maxConfigLen,
        CancellationToken cancellationToken)
    {
        var resultsDir = Path.Combine(distribution.Root, "utils", "test results");
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var resultFile = Path.Combine(resultsDir, $"test_results_{timestamp}.txt");

        DataProtectionPaths.RequireSafe(distribution.Root, resultFile);
        Directory.CreateDirectory(resultsDir);
        DataProtectionPaths.RequireSafe(distribution.Root, resultFile);

        var sb = new StringBuilder();
        foreach (var (config, targetResults) in reports)
        {
            sb.AppendLine($"Config: {config} (Type: standard)");
            foreach (var target in targetResults)
            {
                var http = string.Join(' ', target.HttpTokens.Select(FormatToken));
                sb.AppendLine($"  {target.Name} : {http} | Ping: {target.PingResult}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("=== ANALYTICS ===");
        foreach (var check in completed)
            sb.AppendLine(FormatAnalyticsLine(check, maxConfigLen));
        sb.AppendLine($"Best strategy: {best}");

        await AtomicFiles.WriteTextAsync(resultFile, sb.ToString(), cancellationToken);
        return resultFile;
    }
}

internal enum TargetCheckStatus
{
    Ok,
    Ssl,
    Unsupported,
    Error
}

internal sealed record StrategyTarget(string Name, string? Url, string PingTarget);

internal sealed record TargetCheckToken(string Label, TargetCheckStatus Status);

internal sealed record TargetProbeResult(
    string Name,
    bool HasUrl,
    IReadOnlyList<TargetCheckToken> HttpTokens,
    string PingResult,
    bool PingOk,
    bool HasPing);

internal interface IStrategyTargetProbe
{
    Task<IReadOnlyList<TargetProbeResult>> ProbeAllAsync(
        ZapretStrategy strategy,
        IReadOnlyList<StrategyTarget> targets,
        int maxParallel,
        CancellationToken cancellationToken);
}

internal sealed class NativeStrategyTargetProbe : IStrategyTargetProbe
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);
    private const int PingTimeoutMs = 1000;

    public async Task<IReadOnlyList<TargetProbeResult>> ProbeAllAsync(
        ZapretStrategy strategy,
        IReadOnlyList<StrategyTarget> targets,
        int maxParallel,
        CancellationToken cancellationToken)
    {
        using var httpDefaultClient = CreateHttpClient(SslProtocols.None);
        using var tls12Client = CreateHttpClient(SslProtocols.Tls12);
        using var tls13Client = CreateHttpClient(SslProtocols.Tls13);

        var results = new TargetProbeResult[targets.Count];
        using var gate = new SemaphoreSlim(Math.Max(1, maxParallel));

        var tasks = new Task[targets.Count];
        for (var i = 0; i < targets.Count; i++)
        {
            var index = i;
            var target = targets[i];
            tasks[i] = Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    results[index] = await ProbeSingleTargetAsync(
                        target, httpDefaultClient, tls12Client, tls13Client, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    internal static HttpClient CreateHttpClient(SslProtocols sslProtocols)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = ConnectTimeout,
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                AllowTlsResume = false,
                EnabledSslProtocols = sslProtocols
            }
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    internal static async Task<TargetProbeResult> ProbeSingleTargetAsync(
        StrategyTarget target,
        HttpClient httpDefaultClient,
        HttpClient tls12Client,
        HttpClient tls13Client,
        CancellationToken cancellationToken)
    {
        var tokens = new List<TargetCheckToken>();
        var hasUrl = !string.IsNullOrWhiteSpace(target.Url);
        if (hasUrl)
        {
            tokens.Add(new("HTTP", await ProbeHttpAsync(httpDefaultClient, target.Url!, HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, cancellationToken).ConfigureAwait(false)));
            tokens.Add(new("TLS1.2", await ProbeHttpAsync(tls12Client, target.Url!, HttpVersion.Version11, HttpVersionPolicy.RequestVersionOrLower, cancellationToken).ConfigureAwait(false)));
            tokens.Add(new("TLS1.3", await ProbeHttpAsync(tls13Client, target.Url!, HttpVersion.Version11, HttpVersionPolicy.RequestVersionOrLower, cancellationToken).ConfigureAwait(false)));
        }

        var hasPing = !string.IsNullOrWhiteSpace(target.PingTarget);
        var pingOk = false;
        var pingResult = "n/a";
        if (hasPing)
        {
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(target.PingTarget, PingTimeoutMs).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    pingOk = true;
                    pingResult = string.Create(CultureInfo.InvariantCulture, $"{reply.RoundtripTime} ms");
                }
                else
                {
                    pingResult = "Timeout";
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                pingResult = "Timeout";
            }
        }

        return new TargetProbeResult(target.Name, hasUrl, tokens, pingResult, pingOk, hasPing);
    }

    internal static async Task<TargetCheckStatus> ProbeHttpAsync(
        HttpClient client,
        string url,
        Version httpVersion,
        HttpVersionPolicy versionPolicy,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return TargetCheckStatus.Error;

            using var request = new HttpRequestMessage(HttpMethod.Head, uri)
            {
                Version = httpVersion,
                VersionPolicy = versionPolicy
            };
            request.Headers.ConnectionClose = true;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(RequestTimeout);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            // Any HTTP status code received (including 301/302/403/404) proves DPI did not block the connection.
            _ = response.StatusCode;
            return TargetCheckStatus.Ok;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return TargetCheckStatus.Error;
        }
        catch (Exception ex)
        {
            return ClassifyException(ex);
        }
    }

    internal static TargetCheckStatus ClassifyException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is NotSupportedException or PlatformNotSupportedException)
                return TargetCheckStatus.Unsupported;

            if (current is Win32Exception win32 && IsUnsupportedSChannelCode(win32.NativeErrorCode))
                return TargetCheckStatus.Unsupported;

            if (current.Message.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("unsupported protocol", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("does not support", StringComparison.OrdinalIgnoreCase))
                return TargetCheckStatus.Unsupported;
        }

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
                return TargetCheckStatus.Ssl;

            if (current is HttpRequestException httpEx &&
                httpEx.HttpRequestError is HttpRequestError.SecureConnectionError or HttpRequestError.NameResolutionError)
                return TargetCheckStatus.Ssl;
        }

        return TargetCheckStatus.Error;
    }

    private static bool IsUnsupportedSChannelCode(int nativeErrorCode) =>
        nativeErrorCode == unchecked((int)0x80090302) || // SEC_E_UNSUPPORTED_FUNCTION
        nativeErrorCode == unchecked((int)0x80090331);   // SEC_E_ALGORITHM_MISMATCH
}

internal sealed record ProcessOutputResult(int ExitCode, string StandardOutput, string StandardError);

internal static class ProcessOutputReader
{
    public static async Task<ProcessOutputResult> ReadToEndAsync(Process process, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(process);

        var stdoutTask = process.StartInfo.RedirectStandardOutput
            ? process.StandardOutput.ReadToEndAsync(cancellationToken)
            : Task.FromResult(string.Empty);
        var stderrTask = process.StartInfo.RedirectStandardError
            ? process.StandardError.ReadToEndAsync(cancellationToken)
            : Task.FromResult(string.Empty);

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        return new ProcessOutputResult(
            process.ExitCode,
            await stdoutTask.ConfigureAwait(false),
            await stderrTask.ConfigureAwait(false));
    }
}
