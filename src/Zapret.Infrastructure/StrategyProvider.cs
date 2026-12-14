using System.Text;
using System.Text.RegularExpressions;
using Zapret.Core;

namespace Zapret.Infrastructure;

public sealed class BatStrategyProvider : IStrategyProvider
{
    private readonly IZapretDistribution distribution;
    private readonly Func<CancellationToken, Task<GameFilterSettings>> readGameFilter;
    private readonly Func<CancellationToken, Task<YoutubeWsMode>> readYoutubeWsMode;
    private readonly List<string> errors = [];

    public BatStrategyProvider(IZapretDistribution distribution)
        : this(distribution,
            ct => new FilterService(distribution).GetGameFilterAsync(ct),
            ct => ReadYoutubeWsModeFromDiskAsync(distribution.Root, ct))
    {
    }

    internal BatStrategyProvider(IZapretDistribution distribution,
        Func<CancellationToken, Task<GameFilterSettings>> readGameFilter,
        Func<CancellationToken, Task<YoutubeWsMode>>? readYoutubeWsMode = null)
    {
        this.distribution = distribution ?? throw new ArgumentNullException(nameof(distribution));
        this.readGameFilter = readGameFilter ?? throw new ArgumentNullException(nameof(readGameFilter));
        this.readYoutubeWsMode = readYoutubeWsMode ?? (ct => ReadYoutubeWsModeFromDiskAsync(distribution.Root, ct));
    }

    public IReadOnlyList<string> Errors => errors;
    public async Task<IReadOnlyList<ZapretStrategy>> GetStrategiesAsync(CancellationToken cancellationToken = default)
    {
        errors.Clear();
        if (!Directory.Exists(distribution.Root))
        {
            errors.Add("Каталог дистрибутива zapret не найден: " + distribution.Root);
            return [];
        }
        var files = Directory.EnumerateFiles(distribution.Root, "general*.bat", SearchOption.TopDirectoryOnly)
            .OrderBy(x => NaturalKey(Path.GetFileName(x)), StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return [];
        var gameFilter = await ReadGameFilterAsync(cancellationToken);
        YoutubeWsMode? cachedYoutubeWs = null;
        Exception? youtubeWsError = null;
        var youtubeWsLoaded = false;
        var strategies = new List<ZapretStrategy>(files.Length);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SafePaths.RequireDirectFile(distribution.Root, file);
                var source = await File.ReadAllTextAsync(file, cancellationToken);
                var name = Path.GetFileNameWithoutExtension(file);
                if (!youtubeWsLoaded && BatStrategyParser.UsesYoutubeWsVariables(source))
                {
                    youtubeWsLoaded = true;
                    try { cachedYoutubeWs = await readYoutubeWsMode(cancellationToken); }
                    catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException) { youtubeWsError = ex; }
                }
                if (BatStrategyParser.UsesYoutubeWsVariables(source) && youtubeWsError is not null)
                    throw youtubeWsError;
                var args = BatStrategyParser.Parse(source, distribution.Root, file, gameFilter, cachedYoutubeWs);
                strategies.Add(new(name.ToLowerInvariant(), name, name.Replace("general", "General", StringComparison.OrdinalIgnoreCase),
                    file, args, $"{args.Count} {ParameterWord(args.Count)} winws", name.Contains("EXP", StringComparison.OrdinalIgnoreCase),
                    name.Contains("FAKE TLS", StringComparison.OrdinalIgnoreCase), name.Contains("SIMPLE FAKE", StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException)
            {
                errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }
        return strategies;
    }
    private Task<GameFilterSettings> ReadGameFilterAsync(CancellationToken ct) => readGameFilter(ct);
    private static Task<YoutubeWsMode> ReadYoutubeWsModeFromDiskAsync(string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(BatStrategyParser.ReadYoutubeWsMode(root));
    }
    private static string NaturalKey(string name) => Regex.Replace(name, @"\d+", m => m.Value.PadLeft(8, '0'));
    private static string ParameterWord(int count)
    {
        if (count % 100 is >= 11 and <= 14) return "параметров";
        return (count % 10) switch
        {
            1 => "параметр",
            >= 2 and <= 4 => "параметра",
            _ => "параметров"
        };
    }
}

public static class BatStrategyParser
{
    public static IReadOnlyList<string> Parse(string source, string root, string sourceFile, GameFilterSettings game) =>
        Parse(source, root, sourceFile, game, youtubeWsMode: null);

    public static IReadOnlyList<string> Parse(string source, string root, string sourceFile, GameFilterSettings game,
        YoutubeWsMode? youtubeWsMode)
    {
        SafePaths.RequireDirectFile(root, sourceFile);
        var lines = source.Replace("\r", "").Split('\n');
        // Support both winws.exe (zapret 1.x) and winws2.exe (zapret 2.x)
        var start = Array.FindIndex(lines, x => x.TrimStart().StartsWith("start ", StringComparison.OrdinalIgnoreCase) && 
            (x.Contains("winws.exe", StringComparison.OrdinalIgnoreCase) || x.Contains("winws2.exe", StringComparison.OrdinalIgnoreCase)));
        if (start < 0) throw new FormatException("No winws invocation found.");
        var command = new StringBuilder();
        for (var i = start; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            // zapret 2.x BAT files use visual blank lines inside the continued start command.
            // Ignore them so Desktop can pass the complete argument list to the engine directly.
            if (line.Length == 0) continue;
            var continues = line.EndsWith('^');
            command.Append(continues ? line[..^1] : line).Append(' ');
            if (!continues) break;
            if (i == lines.Length - 1) throw new FormatException("Unfinished batch continuation.");
        }
        var raw = command.ToString();
        // Find the end of either winws.exe or winws2.exe
        int exeEnd = -1;
        var exe2Index = raw.IndexOf("winws2.exe\"", StringComparison.OrdinalIgnoreCase);
        var exeIndex = raw.IndexOf("winws.exe\"", StringComparison.OrdinalIgnoreCase);
        
        if (exe2Index >= 0 && (exeIndex < 0 || exe2Index < exeIndex))
            exeEnd = exe2Index + "winws2.exe\"".Length;
        else if (exeIndex >= 0)
            exeEnd = exeIndex + "winws.exe\"".Length;
            
        if (exeEnd < 0) throw new FormatException("Unsupported winws invocation.");
        raw = raw[exeEnd..];
        raw = raw.Replace("^!", "!");
        var hasYoutubeWsVariables = UsesYoutubeWsVariables(raw);
        (string Options, string Profile) youtubeWs = hasYoutubeWsVariables
            ? BuildYoutubeWsArguments(youtubeWsMode ?? ReadYoutubeWsMode(root)) : (string.Empty, string.Empty);
        var knownVariables = new[] { "%BIN%", "%LISTS%", "%LUA%", "%GameFilterTCP%", "%GameFilterUDP%",
            "%YoutubeWSOptions%", "%YoutubeWSProfile%" };
        raw = raw.Replace("%YoutubeWSOptions%", youtubeWs.Options, StringComparison.OrdinalIgnoreCase)
            .Replace("%YoutubeWSProfile%", youtubeWs.Profile, StringComparison.OrdinalIgnoreCase);
        var syntax = raw;
        foreach (var variable in knownVariables) syntax = syntax.Replace(variable, "", StringComparison.OrdinalIgnoreCase);
        if (syntax.IndexOfAny(['%', '^', '&', '|', '>', '<']) >= 0)
            throw new FormatException("Unsupported batch expansion or shell operator in strategy.");
        // Parse the BAT template before inserting paths; inserted characters are argument data.
        var bin = Path.Combine(root, "bin") + Path.DirectorySeparatorChar;
        var lists = Path.Combine(root, "lists") + Path.DirectorySeparatorChar;
        var lua = Path.Combine(root, "lua") + Path.DirectorySeparatorChar;
        var tokens = Tokenize(raw).Select(token => token.Replace("%BIN%", bin, StringComparison.OrdinalIgnoreCase)
            .Replace("%LISTS%", lists, StringComparison.OrdinalIgnoreCase)
            .Replace("%LUA%", lua, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterTCP%", game.Mode is GameFilterMode.All or GameFilterMode.Tcp ? game.TcpPorts : "12", StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterUDP%", game.Mode is GameFilterMode.All or GameFilterMode.Udp ? game.UdpPorts : "12", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (tokens.Length == 0 || tokens.Any(x => !x.StartsWith("--", StringComparison.Ordinal)))
            throw new FormatException("Unsupported winws argument form.");
        foreach (var arg in tokens)
        {
            var value = arg[(arg.IndexOf('=') + 1)..];
            // Strip leading '@' used by winws2 for file-sourced arguments (e.g. --lua-init=@"path")
            var filePath = value.TrimStart('@');
            if (Path.IsPathFullyQualified(filePath)) SafePaths.RequireDirectFile(root, filePath);
        }
        return tokens;
    }

    internal static bool UsesYoutubeWsVariables(string text) =>
        text.Contains("%YoutubeWSOptions%", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("%YoutubeWSProfile%", StringComparison.OrdinalIgnoreCase);

    internal static YoutubeWsMode ReadYoutubeWsMode(string root)
    {
        var settingsFile = Path.Combine(root, "utils", "youtube_ws.enabled");
        if (!File.Exists(settingsFile)) return YoutubeWsMode.WsDisorder;
        SafePaths.RequireDirectFile(root, settingsFile);
        var raw = File.ReadLines(settingsFile)
            .Select(line => line.Trim().TrimStart('\uFEFF'))
            .FirstOrDefault(line => line.StartsWith("mode=", StringComparison.OrdinalIgnoreCase))?[5..].Trim();
        if (string.IsNullOrEmpty(raw)) return YoutubeWsMode.WsDisorder;
        if (!FilterService.TryParseYoutubeWsMode(raw, out var mode))
            throw new FormatException("Unsupported YouTube WS mode in youtube_ws.enabled.");
        return mode;
    }

    private static (string Options, string Profile) BuildYoutubeWsArguments(YoutubeWsMode mode)
    {
        var actions = mode switch
        {
            YoutubeWsMode.Disabled => null,
            YoutubeWsMode.WsFake => "--lua-desync=fake:blob=gz:tcp_seq=-10000:tcp_ack=-66000:ip_id=zero:repeats=5 --lua-desync=multidisorder:pos=1,midsld:ip_id=zero",
            YoutubeWsMode.WsDisorder => "--lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero",
            YoutubeWsMode.WsDisorder2 => "--lua-desync=multidisorder:pos=1,sld+2,midsld+2,endhost-3:ip_id=zero",
            _ => throw new FormatException("Unsupported YouTube WS mode in youtube_ws.enabled.")
        };
        if (actions is null) return (string.Empty, string.Empty);

        var options = "--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@\"%LUA%wssize-compensate.lua\" --lua-init=@\"%LUA%wssize-retry.lua\"";
        if (mode == YoutubeWsMode.WsFake) options += " --blob=gz:0x00000000";
        var profile = "--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all " +
            "--in-range=-s1 --lua-desync=wssize_first_retry --lua-desync=wssize_compensate " +
            "--in-range=x --lua-desync=wssize:wsize=1:scale=1 --payload=tls_client_hello " + actions + " --new";
        return (options, profile);
    }

    public static IReadOnlyList<string> Tokenize(string command)
    {
        var output = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in command)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0) { output.Add(current.ToString()); current.Clear(); }
            }
            else current.Append(c);
        }
        if (quoted) throw new FormatException("Unclosed quote in strategy.");
        if (current.Length > 0) output.Add(current.ToString());
        return output;
    }
}
