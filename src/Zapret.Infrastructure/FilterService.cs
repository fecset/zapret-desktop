using Zapret.Core;

namespace Zapret.Infrastructure;

public sealed class FilterService : IFilterService
{
    private readonly IZapretDistribution distribution;
    private readonly Func<string, CancellationToken, Task<string>> readText;
    private readonly SemaphoreSlim ipSetCacheLock = new(1, 1);
    private (IpSetFileStamp Stamp, IpSetMode Mode)? cachedIpSet;

    private readonly record struct IpSetFileStamp(bool Exists, long Length, long LastWriteTimeUtcTicks);

    public FilterService(IZapretDistribution distribution)
        : this(distribution, File.ReadAllTextAsync)
    {
    }

    internal FilterService(IZapretDistribution distribution, Func<string, CancellationToken, Task<string>> readText)
    {
        this.distribution = distribution ?? throw new ArgumentNullException(nameof(distribution));
        this.readText = readText ?? throw new ArgumentNullException(nameof(readText));
    }

    private string GameFile => Path.Combine(distribution.Root, "utils", "game_filter.enabled");
    private string YoutubeWsFile => Path.Combine(distribution.Root, "utils", "youtube_ws.enabled");
    private string IpSetFile => Path.Combine(distribution.ListsDirectory, "ipset-all.txt");
    private string BackupFile => IpSetFile + ".backup";

    public async Task<GameFilterSettings> GetGameFilterAsync(CancellationToken cancellationToken = default)
    {
        var mode = GameFilterMode.Disabled;
        var tcp = "1024-65535";
        var udp = "1024-65535";
        if (!File.Exists(GameFile)) return new(mode, tcp, udp);
        foreach (var line in await File.ReadAllLinesAsync(GameFile, cancellationToken))
        {
            var parts = line.Split('=', 2);
            if (parts.Length == 1)
            {
                if (Enum.TryParse<GameFilterMode>(parts[0], true, out var legacy)) mode = legacy;
                continue;
            }
            switch (parts[0].ToLowerInvariant())
            {
                case "mode": if (Enum.TryParse<GameFilterMode>(parts[1], true, out var parsed)) mode = parsed; break;
                case "tcp": if (ValidPorts(parts[1])) tcp = parts[1]; break;
                case "udp": if (ValidPorts(parts[1])) udp = parts[1]; break;
            }
        }
        return new(mode, tcp, udp);
    }
    public Task SetGameFilterAsync(GameFilterSettings value, CancellationToken cancellationToken = default)
    {
        if (!ValidPorts(value.TcpPorts) || !ValidPorts(value.UdpPorts)) throw new ArgumentException("Invalid port range.");
        return AtomicFiles.WriteTextAsync(GameFile,
            $"mode={value.Mode.ToString().ToLowerInvariant()}\ntcp={value.TcpPorts}\nudp={value.UdpPorts}\n", cancellationToken);
    }
    public static bool ValidPorts(string value) => FilterRules.ValidPorts(value);

    public Task SetFiltersAsync(GameFilterSettings game, IpSetMode mode, CancellationToken cancellationToken = default) =>
        SetFiltersCoreAsync(game, mode, youtubeWs: null, cancellationToken);

    public Task SetFiltersAsync(GameFilterSettings game, IpSetMode mode, YoutubeWsMode youtubeWs, CancellationToken cancellationToken = default) =>
        SetFiltersCoreAsync(game, mode, youtubeWs, cancellationToken);

    private async Task SetFiltersCoreAsync(GameFilterSettings game, IpSetMode mode, YoutubeWsMode? youtubeWs, CancellationToken cancellationToken)
    {
        FilterRules.Validate(game, mode);
        var files = youtubeWs.HasValue
            ? new[] { GameFile, IpSetFile, BackupFile, YoutubeWsFile }
            : new[] { GameFile, IpSetFile, BackupFile };
        var before = new Dictionary<string, byte[]?>();
        foreach (var file in files)
        {
            DataProtectionPaths.RequireSafe(distribution.Root, file);
            before[file] = File.Exists(file) ? await File.ReadAllBytesAsync(file, cancellationToken) : null;
        }
        try
        {
            await SetIpSetModeAsync(mode, cancellationToken);
            await SetGameFilterAsync(game, cancellationToken);
            if (youtubeWs.HasValue) await SetYoutubeWsModeAsync(youtubeWs.Value, cancellationToken);
        }
        catch (Exception failure)
        {
            var failures = new List<Exception> { failure };
            foreach (var (file, bytes) in before)
            {
                try
                {
                    DataProtectionPaths.RequireSafe(distribution.Root, file);
                    if (bytes is null) { if (File.Exists(file)) File.Delete(file); }
                    else if (!File.Exists(file) || !(await File.ReadAllBytesAsync(file)).AsSpan().SequenceEqual(bytes))
                        await AtomicFiles.WriteBytesAsync(file, bytes);
                }
                catch (Exception rollback) { failures.Add(rollback); }
            }
            InvalidateIpSetCache();
            if (failures.Count > 1) throw new AggregateException("Не удалось полностью вернуть прежние фильтры. Используйте резервную копию.", failures);
            throw;
        }
    }

    public async Task<YoutubeWsMode> GetYoutubeWsModeAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(YoutubeWsFile)) return YoutubeWsMode.WsDisorder;
        foreach (var line in await File.ReadAllLinesAsync(YoutubeWsFile, cancellationToken))
        {
            var trimmed = line.Trim().TrimStart('\uFEFF');
            if (!trimmed.StartsWith("mode=", StringComparison.OrdinalIgnoreCase)) continue;
            var raw = trimmed[5..].Trim();
            if (string.IsNullOrEmpty(raw)) return YoutubeWsMode.WsDisorder;
            return TryParseYoutubeWsMode(raw, out var parsed) ? parsed : YoutubeWsMode.WsDisorder;
        }
        return YoutubeWsMode.WsDisorder;
    }

    public Task SetYoutubeWsModeAsync(YoutubeWsMode mode, CancellationToken cancellationToken = default) =>
        AtomicFiles.WriteTextAsync(YoutubeWsFile, $"mode={FormatYoutubeWsMode(mode)}\n", cancellationToken);

    public static bool TryParseYoutubeWsMode(string? value, out YoutubeWsMode mode)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "disabled": mode = YoutubeWsMode.Disabled; return true;
            case "ws-disorder": mode = YoutubeWsMode.WsDisorder; return true;
            case "ws-disorder2": mode = YoutubeWsMode.WsDisorder2; return true;
            case "ws-fake": mode = YoutubeWsMode.WsFake; return true;
            default: mode = YoutubeWsMode.WsDisorder; return false;
        }
    }

    public static string FormatYoutubeWsMode(YoutubeWsMode mode) => mode switch
    {
        YoutubeWsMode.Disabled => "disabled",
        YoutubeWsMode.WsDisorder => "ws-disorder",
        YoutubeWsMode.WsDisorder2 => "ws-disorder2",
        YoutubeWsMode.WsFake => "ws-fake",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported YouTube WS mode.")
    };
    public async Task<IpSetMode> GetIpSetModeAsync(CancellationToken cancellationToken = default)
    {
        await ipSetCacheLock.WaitAsync(cancellationToken);
        try
        {
            var stamp = GetIpSetFileStamp();
            if (cachedIpSet is { } entry && entry.Stamp == stamp)
                return entry.Mode;

            var mode = stamp.Exists
                ? ParseIpSetMode(await readText(IpSetFile, cancellationToken))
                : IpSetMode.None;
            cachedIpSet = (stamp, mode);
            return mode;
        }
        finally
        {
            ipSetCacheLock.Release();
        }
    }
    public async Task SetIpSetModeAsync(IpSetMode mode, CancellationToken cancellationToken = default)
    {
        var current = await GetIpSetModeAsync(cancellationToken);
        if (current == mode) return;
        if (current == IpSetMode.Loaded)
        {
            var original = await File.ReadAllTextAsync(IpSetFile, cancellationToken);
            await AtomicFiles.WriteTextAsync(BackupFile, original, cancellationToken);
        }
        string nextText;
        if (mode == IpSetMode.Loaded)
        {
            if (!File.Exists(BackupFile)) throw new InvalidOperationException("IPSet backup is missing; update the upstream list first.");
            nextText = await File.ReadAllTextAsync(BackupFile, cancellationToken);
        }
        else
        {
            nextText = mode == IpSetMode.None ? "203.0.113.113/32\n" : "";
        }
        await AtomicFiles.WriteTextAsync(IpSetFile, nextText, cancellationToken);
        await ipSetCacheLock.WaitAsync(CancellationToken.None);
        try
        {
            cachedIpSet = (GetIpSetFileStamp(), ParseIpSetMode(nextText));
        }
        finally
        {
            ipSetCacheLock.Release();
        }
    }

    private IpSetFileStamp GetIpSetFileStamp()
    {
        var info = new FileInfo(IpSetFile);
        return info.Exists
            ? new IpSetFileStamp(true, info.Length, info.LastWriteTimeUtc.Ticks)
            : new IpSetFileStamp(false, 0, 0);
    }

    private void InvalidateIpSetCache()
    {
        ipSetCacheLock.Wait();
        try { cachedIpSet = null; }
        finally { ipSetCacheLock.Release(); }
    }

    private static IpSetMode ParseIpSetMode(string text)
    {
        using var reader = new StringReader(text);
        var placeholder = false;
        while (reader.ReadLine() is { } line)
        {
            var comment = line.IndexOf('#');
            var entry = (comment < 0 ? line : line[..comment]).Trim().TrimStart('\uFEFF');
            if (entry.Length == 0) continue;
            if (placeholder || entry != "203.0.113.113/32") return IpSetMode.Loaded;
            placeholder = true;
        }
        return placeholder ? IpSetMode.None : IpSetMode.Any;
    }
}
