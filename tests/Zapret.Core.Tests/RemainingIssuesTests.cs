using Zapret.Core;
using Zapret.Infrastructure;

namespace Zapret.Core.Tests;

public sealed class RemainingIssuesTests
{
    [Theory]
    [InlineData("Zapret & Desktop")]
    [InlineData("Zapret % Desktop")]
    [InlineData("Zapret ^ Desktop")]
    public async Task SubstitutedPathsPreserveSpecialCharactersAndArgumentBoundaries(string directory)
    {
        var root = Path.Combine(Path.GetTempPath(), directory + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "lists"));
        var bat = Path.Combine(root, "general.bat");
        var list = Path.Combine(root, "lists", "list-general.txt");
        try
        {
            await File.WriteAllTextAsync(list, "example.com");
            await File.WriteAllTextAsync(bat, "start \"test\" /min \"%BIN%winws.exe\" --wf-tcp=80 --hostlist=\"%LISTS%list-general.txt\"");
            var strategies = await new BatStrategyProvider(new ZapretDistribution(root)).GetStrategiesAsync();
            var strategy = Assert.Single(strategies);
            Assert.Equal(["--wf-tcp=80", "--hostlist=" + list], strategy.Arguments);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("--wf-tcp=80 & echo bad")]
    [InlineData("--wf-tcp=%UNKNOWN%")]
    [InlineData("--wf-tcp=80 | echo bad")]
    public async Task UnsupportedBatchCommandsAreStillRejected(string arguments)
    {
        var root = Path.Combine(Path.GetTempPath(), "ZapretParser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var bat = Path.Combine(root, "general.bat");
        try
        {
            await File.WriteAllTextAsync(bat, "start \"test\" /min \"%BIN%winws.exe\" " + arguments);
            Assert.Throws<FormatException>(() => BatStrategyParser.Parse(File.ReadAllText(bat), root, bat,
                new(GameFilterMode.Disabled, "1024-65535", "1024-65535")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task MissingDistributionIsReportedWithoutThrowing()
    {
        var distribution = new ZapretDistribution(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.Contains("general*.bat", distribution.Validate());
        var provider = new BatStrategyProvider(distribution);
        Assert.Empty(await provider.GetStrategiesAsync());
        Assert.NotEmpty(provider.Errors);
    }

    [Fact]
    public async Task BatStrategyProviderReadsGameFilterOncePerGetStrategiesCall()
    {
        var root = Path.Combine(Path.GetTempPath(), "ZapretStrategySingleRead-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "lists"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "lists", "list-general.txt"), "example.com");
            for (var i = 1; i <= 4; i++)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(root, $"general (ALT{i}).bat"),
                    "start \"test\" /min \"%BIN%winws.exe\" --wf-tcp=80,%GameFilterTCP% --wf-udp=%GameFilterUDP% --hostlist=\"%LISTS%list-general.txt\"");
            }

            var gameFilterReads = 0;
            var provider = new BatStrategyProvider(new ZapretDistribution(root), _ =>
            {
                gameFilterReads++;
                return Task.FromResult(new GameFilterSettings(GameFilterMode.All, "4000-4010", "5000-5010"));
            });

            var strategies = await provider.GetStrategiesAsync();
            Assert.Equal(4, strategies.Count);
            Assert.Equal(1, gameFilterReads);
            Assert.All(strategies, s => Assert.Contains("--wf-tcp=80,4000-4010", s.Arguments));
            Assert.All(strategies, s => Assert.Contains("--wf-udp=5000-5010", s.Arguments));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task BatStrategyProviderReadsYoutubeWsOncePerGetStrategiesCall()
    {
        var root = Path.Combine(Path.GetTempPath(), "ZapretYtwsSingleRead-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "lua"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "lua", "wssize-compensate.lua"), string.Empty);
            await File.WriteAllTextAsync(Path.Combine(root, "lua", "wssize-retry.lua"), string.Empty);
            for (var i = 1; i <= 4; i++)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(root, $"general (ALT{i}).bat"),
                    "start \"test\" /min \"%BIN%winws2.exe\" --wf-tcp-out=443 %YoutubeWSOptions% %YoutubeWSProfile% --name=TLS --filter-tcp=443");
            }

            var youtubeWsReads = 0;
            var provider = new BatStrategyProvider(
                new ZapretDistribution(root),
                _ => Task.FromResult(new GameFilterSettings(GameFilterMode.Disabled, "1024-65535", "1024-65535")),
                _ =>
                {
                    youtubeWsReads++;
                    return Task.FromResult(YoutubeWsMode.WsDisorder2);
                });

            var strategies = await provider.GetStrategiesAsync();
            Assert.Equal(4, strategies.Count);
            Assert.Equal(1, youtubeWsReads);
            Assert.All(strategies, s => Assert.Contains(s.Arguments, a => a.Contains("sld+2,midsld+2,endhost-3", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ZapretDistributionRequiresLuaScriptsOnlyForWinws2()
    {
        var root = Path.Combine(Path.GetTempPath(), "ZapretLuaValidation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        Directory.CreateDirectory(Path.Combine(root, "lists"));
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(root, "bin", "cygwin1.dll"), [1]);
            await File.WriteAllBytesAsync(Path.Combine(root, "bin", "WinDivert.dll"), [1]);
            await File.WriteAllBytesAsync(Path.Combine(root, "bin", "WinDivert64.sys"), [1]);
            await File.WriteAllTextAsync(Path.Combine(root, "service.bat"), "set LOCAL_VERSION=1.10.4\n");
            await File.WriteAllTextAsync(Path.Combine(root, "general.bat"), "start \"test\" \"%BIN%winws.exe\" --wf-tcp=443\n");
            await File.WriteAllTextAsync(Path.Combine(root, "lists", "list-general.txt"), "example.com\n");

            var winws1Path = Path.Combine(root, "bin", "winws.exe");
            await File.WriteAllBytesAsync(winws1Path, [1]);
            var distribution = new ZapretDistribution(root);
            Assert.Empty(distribution.Validate());

            File.Delete(winws1Path);
            await File.WriteAllBytesAsync(Path.Combine(root, "bin", "winws2.exe"), [1]);
            Assert.Contains("lua/", distribution.Validate());

            Directory.CreateDirectory(Path.Combine(root, "lua"));
            var missingScripts = distribution.Validate();
            Assert.Contains("lua/blobs.lua", missingScripts);
            Assert.Contains("lua/wssize-compensate.lua", missingScripts);
            Assert.Contains("lua/wssize-retry.lua", missingScripts);

            foreach (var script in new[] { "blobs.lua", "zapret-lib.lua", "zapret-antidpi.lua", "wssize-compensate.lua", "wssize-retry.lua" })
                await File.WriteAllTextAsync(Path.Combine(root, "lua", script), string.Empty);
            Assert.Empty(distribution.Validate());
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
