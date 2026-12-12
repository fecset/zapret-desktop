using System.Diagnostics;
using System.Text;
using Zapret.Infrastructure;

namespace Zapret.Core.Tests;

public sealed class LegacyScriptSafetyTests
{
    [Theory]
    [InlineData("backup-failure")]
    [InlineData("marker-order")]
    [InlineData("restore-marker-failure")]
    public async Task IpSetHelpersKeepRecoveryDataWhenAMutationFails(string scenario)
    {
        using var fixture = new Fixture();
        var source = await ReadDesktopStrategyScriptAsync();
        var helpers = Between(source, "function Get-IpsetStatus", "# Pause that tolerates");
        var probe = FixtureVariables + helpers + "\n" + """
            if ($env:LEGACY_TEST_SCENARIO -eq 'backup-failure') {
                function Copy-Item {
                    [CmdletBinding()]
                    param([string]$LiteralPath, [string]$Destination, [switch]$Force)
                    throw 'Fixture backup failure'
                }
                try { Set-IpsetMode 'any'; throw 'Expected the backup to fail' }
                catch { if ($_.Exception.Message -ne 'Fixture backup failure') { throw } }
            } elseif ($env:LEGACY_TEST_SCENARIO -eq 'marker-order') {
                function Out-File {
                    [CmdletBinding()]
                    param([string]$LiteralPath, [string]$Encoding,
                        [Parameter(ValueFromPipeline=$true)]$InputObject)
                    if (-not (Test-Path -LiteralPath $flag) -or -not (Test-Path -LiteralPath $backup)) {
                        throw 'IPSet was about to change without recovery data'
                    }
                    throw 'Fixture interruption before clearing'
                }
                try { Set-IpsetMode 'any'; throw 'Expected interruption' }
                catch { if ($_.Exception.Message -ne 'Fixture interruption before clearing') { throw } }
            } else {
                Set-IpsetMode 'any'
                function Remove-Item {
                    [CmdletBinding()]
                    param([string]$LiteralPath, [switch]$Force)
                    throw 'Fixture marker removal failure'
                }
                try { Set-IpsetMode 'restore'; throw 'Expected marker failure' }
                catch { if ($_.Exception.Message -ne 'Fixture marker removal failure') { throw } }
            }
            Write-Host 'EXPECTED_FAILURE_HANDLED'
            """;

        var result = await fixture.RunAsync(probe, scenario);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("EXPECTED_FAILURE_HANDLED", result.Output);
        Assert.Equal(fixture.OriginalIpSet, await File.ReadAllBytesAsync(fixture.IpSet));
        Assert.Equal(scenario != "backup-failure", File.Exists(fixture.Flag));
        Assert.Equal(scenario != "backup-failure", File.Exists(fixture.Backup));
        if (File.Exists(fixture.Backup)) Assert.Equal(fixture.OriginalIpSet, await File.ReadAllBytesAsync(fixture.Backup));
    }

    [Fact]
    public async Task StartupRecoveryFailsWithoutDeletingTheMarkerWhenBackupIsMissing()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.IpSet, "");
        await File.WriteAllTextAsync(fixture.Flag, "");
        var source = await ReadDesktopStrategyScriptAsync();
        var helpers = Between(source, "function Get-IpsetStatus", "function New-OrderedDict");
        var startup = Between(source, "# Check for leftover ipset flag", "# Get original ipset status early");
        var result = await fixture.RunAsync(FixtureVariables + helpers + "\nfunction Wait-AnyKey {}\n" + startup);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("backup is missing", result.Output);
        Assert.True(File.Exists(fixture.Flag));
        Assert.Empty(await File.ReadAllBytesAsync(fixture.IpSet));
    }

    [Theory]
    [InlineData("203.0.113.113/32\n1.2.3.0/24\n", "loaded")]
    [InlineData("# 203.0.113.113/32\n", "any")]
    [InlineData("203.0.113.113/32 # placeholder\n", "none")]
    public async Task DesktopStrategyScriptInfersIpSetModeFromEffectiveEntries(string content, string expected)
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.IpSet, content);
        var source = await ReadDesktopStrategyScriptAsync();
        var probe = FixtureVariables + Between(source, "function Get-IpsetStatus", "function Wait-WinwsReady") +
            "\nWrite-Host ('MODE=' + (Get-IpsetStatus))";

        var result = await fixture.RunAsync(probe);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("MODE=" + expected, result.Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalFailureRestoresFilesBeforeRestartAndNeverRestartsAfterFailedCleanup(bool stopFails)
    {
        using var fixture = new Fixture();
        var source = await ReadDesktopStrategyScriptAsync();
        var reporting = Between(source, "function Report-TestFailure", "trap {");
        var tail = source[source.LastIndexOf("} catch {\n    Report-TestFailure $_", StringComparison.Ordinal)..];
        var probe = FixtureVariables + reporting + "\n" + """
            $script:TestExitCode = 0
            $originalWinws = @()
            $ipsetFlagFile = $flag
            [IO.File]::WriteAllText($flag, '')
            function Stop-Zapret {
                Write-Host 'STOP_ATTEMPTED'
                if ($env:LEGACY_TEST_SCENARIO -eq 'stop-fails') { throw 'Fixture stop failure' }
            }
            function Restore-WinwsSnapshot { param($snapshot) Write-Host 'SNAPSHOT_ATTEMPTED' }
            function Set-IpsetMode { param($mode) Write-Host 'IPSET_ATTEMPTED' }
            function Wait-AnyKey {}
            while ($true) {
                try { throw 'Fixture terminal failure'
            """ + "\n" + tail;

        var result = await fixture.RunAsync(probe, stopFails ? "stop-fails" : "");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Fixture terminal failure", result.Error);
        Assert.Contains("STOP_ATTEMPTED", result.Output);
        Assert.Contains("IPSET_ATTEMPTED", result.Output);
        if (stopFails)
        {
            Assert.Contains("Fixture stop failure", result.Error);
            Assert.DoesNotContain("SNAPSHOT_ATTEMPTED", result.Output);
        }
        else
        {
            Assert.Contains("SNAPSHOT_ATTEMPTED", result.Output);
            Assert.True(result.Output.IndexOf("IPSET_ATTEMPTED", StringComparison.Ordinal) <
                result.Output.IndexOf("SNAPSHOT_ATTEMPTED", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("not-a-number")]
    [InlineData("65")]
    public async Task InvalidParallelismIsRejectedBeforeAnyNetworkOrProcessWork(string value)
    {
        using var fixture = new Fixture();
        var source = await ReadDesktopStrategyScriptAsync();
        var configuration = Between(source, "# DPI checker defaults", "function Get-DpiSuite");
        var result = await fixture.RunAsync(configuration, parallelism: value);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("TEST_MAX_PARALLEL must be an integer", result.Error);
    }

    private const string FixtureVariables = """
        $ErrorActionPreference = 'Stop'
        $rootDir = $env:LEGACY_TEST_ROOT
        $listsDir = Join-Path $rootDir 'lists'
        $flag = Join-Path $rootDir 'ipset_switched.flag'
        $backup = Join-Path $listsDir 'ipset-all.test-backup.txt'

        """;

    private static async Task<string> ReadDesktopStrategyScriptAsync() =>
        Normalize(await DesktopStrategyScript.ReadSourceAsync(CancellationToken.None));

    private static string Between(string source, string start, string end)
    {
        var first = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, "Missing source section: " + start);
        var last = source.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last >= 0, "Missing source section: " + end);
        return source[first..last];
    }

    private static string Normalize(string source) => source.Replace("\r\n", "\n", StringComparison.Ordinal);

    private sealed record ProcessResult(int ExitCode, string Output, string Error);

    private sealed class Fixture : IDisposable
    {
        public string Base { get; } = Path.Combine(Path.GetTempPath(), "Zapret-legacy-script-tests-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(Base, "distribution");
        public string IpSet => Path.Combine(Root, "lists", "ipset-all.txt");
        public string Flag => Path.Combine(Root, "ipset_switched.flag");
        public string Backup => Path.Combine(Root, "lists", "ipset-all.test-backup.txt");
        public byte[] OriginalIpSet { get; } = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("1.2.3.0/24\r\n")];

        public Fixture()
        {
            Directory.CreateDirectory(Path.Combine(Root, "lists"));
            Directory.CreateDirectory(Path.Combine(Root, "bin"));
            File.WriteAllBytes(IpSet, OriginalIpSet);
        }

        public async Task<ProcessResult> RunAsync(string probe, string scenario = "", string? parallelism = null)
        {
            var script = Path.Combine(Base, "probe.ps1");
            await File.WriteAllTextAsync(script, probe, new UTF8Encoding(true));
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                WorkingDirectory = Base, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
                start.ArgumentList.Add(argument);
            foreach (var name in new[] { "MONITOR_TIMEOUT", "MONITOR_RANGE", "MONITOR_MAX_PARALLEL", "TEST_CURL_TIMEOUT", "TEST_MAX_PARALLEL" })
                start.Environment.Remove(name);
            start.Environment["LEGACY_TEST_ROOT"] = Root;
            start.Environment["LEGACY_TEST_SCENARIO"] = scenario;
            if (parallelism is not null) start.Environment["TEST_MAX_PARALLEL"] = parallelism;
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
            return new(process.ExitCode, await output, await error);
        }

        public void Dispose() => Directory.Delete(Base, recursive: true);
    }
}
