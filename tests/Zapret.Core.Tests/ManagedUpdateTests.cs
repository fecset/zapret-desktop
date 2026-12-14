using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Zapret.Core;
using Zapret.Infrastructure;

namespace Zapret.Core.Tests;

public sealed class ManagedUpdateTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "ZapretUpdateTests", Guid.NewGuid().ToString("N"));
    private string DistributionRoot => Path.Combine(root, "zapret");
    private string HostsPath => Path.Combine(root, "hosts");

    [Fact]
    public async Task DesktopOutcomeIsConsumedOnceWithoutReadingAnArbitraryLogPath()
    {
        using var client = TextClient("");
        var path = Path.Combine(root, "application.update-result.json");
        var outcome = new DesktopUpdateOutcome(false, "0.3.0", "Failed installation");
        File.WriteAllText(path, JsonSerializer.Serialize(outcome));
        var service = Service(client);
        Assert.Equal(outcome, await service.ReadDesktopUpdateOutcomeAsync());
        Assert.Null(await service.ReadDesktopUpdateOutcomeAsync());
    }

    public ManagedUpdateTests()
    {
        Directory.CreateDirectory(DistributionRoot);
        Directory.CreateDirectory(Path.Combine(DistributionRoot, "lists"));
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt"), "8.8.8.8/32\n");
        File.WriteAllText(HostsPath, "127.0.0.1 localhost\n192.0.2.1 my.local\n");
    }

    [Fact]
    public async Task DistributionPlanDoesNotApplyUntilRequestedAndRollbackPreservesUserFiles()
    {
        Directory.CreateDirectory(Path.Combine(DistributionRoot, "bin"));
        Directory.CreateDirectory(Path.Combine(DistributionRoot, "utils"));
        File.WriteAllBytes(Path.Combine(DistributionRoot, "bin", "winws.exe"), Pe());
        File.WriteAllText(Path.Combine(DistributionRoot, "general-1x.bat"), "old 1x strategy\n");
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "list-general.txt"), "old-general.example\n");
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "list-google.txt"), "old-google.example\n");
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "list-exclude.txt"), "old-exclude.example\n");
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "ipset-exclude.txt"), "198.51.100.1/32\n");
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "list-general-user.txt"), "user.example\n");
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "list-custom.txt"), "custom-list.example\n");
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "ipset-custom.txt"), "203.0.113.10/32\n");
        File.WriteAllText(Path.Combine(DistributionRoot, "utils", "game_filter.enabled"), "1\n");

        var archiveFiles = DistributionFiles()
            .Where(x => x.Item1 != "bin/winws.exe" && x.Item1 != "lists/list-general.txt")
            .Concat([
                ("bin/winws2.exe", Pe()),
                ("lua/blobs.lua", Encoding.UTF8.GetBytes("-- blobs\n")),
                ("lua/zapret-lib.lua", Encoding.UTF8.GetBytes("-- lib\n")),
                ("lua/zapret-antidpi.lua", Encoding.UTF8.GetBytes("-- antidpi\n")),
                ("lua/wssize-compensate.lua", Encoding.UTF8.GetBytes("-- compensate\n")),
                ("lua/wssize-retry.lua", Encoding.UTF8.GetBytes("-- retry\n")),
                ("lists/list-general.txt", Encoding.UTF8.GetBytes("new-general.example\n")),
                ("lists/list-google.txt", Encoding.UTF8.GetBytes("new-google.example\n")),
                ("lists/list-exclude.txt", Encoding.UTF8.GetBytes("new-exclude.example\n")),
                ("lists/ipset-exclude.txt", Encoding.UTF8.GetBytes("192.0.2.0/24\n"))
            ]);
        var archive = Zip(archiveFiles);
        using var client = Client(archive);
        var service = Service(client);
        var plan = await service.PrepareDistributionAsync();
        Assert.Equal("1.11.0", plan.Version);
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "service.bat")));

        var result = await service.ApplyDistributionAsync(plan);
        Assert.True(File.Exists(Path.Combine(DistributionRoot, "bin", "winws2.exe")));
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "bin", "winws.exe")));
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "general-1x.bat")));
        Assert.Equal("new-general.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-general.txt")));
        Assert.Equal("new-google.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-google.txt")));
        Assert.Equal("new-exclude.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-exclude.txt")));
        Assert.Equal("192.0.2.0/24\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-exclude.txt")));
        Assert.Equal("user.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-general-user.txt")));
        Assert.Equal("custom-list.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-custom.txt")));
        Assert.Equal("203.0.113.10/32\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-custom.txt")));
        Assert.Equal("8.8.8.8/32\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt")));
        Assert.Equal("1\n", File.ReadAllText(Path.Combine(DistributionRoot, "utils", "game_filter.enabled")));

        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "list-general-user.txt"), "changed-user.example\n");
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "list-custom.txt"), "changed-custom.example\n");
        await service.RollbackDistributionAsync(result);
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "service.bat")));
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "bin", "winws2.exe")));
        Assert.True(File.Exists(Path.Combine(DistributionRoot, "bin", "winws.exe")));
        Assert.True(File.Exists(Path.Combine(DistributionRoot, "general-1x.bat")));
        Assert.Equal("old-general.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-general.txt")));
        Assert.Equal("old-google.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-google.txt")));
        Assert.Equal("old-exclude.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-exclude.txt")));
        Assert.Equal("198.51.100.1/32\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-exclude.txt")));
        Assert.Equal("changed-user.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-general-user.txt")));
        Assert.Equal("changed-custom.example\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "list-custom.txt")));
        Assert.Equal("203.0.113.10/32\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-custom.txt")));
        Assert.Equal("8.8.8.8/32\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt")));
        Assert.Equal("1\n", File.ReadAllText(Path.Combine(DistributionRoot, "utils", "game_filter.enabled")));
    }

    [Fact]
    public async Task ManagedUpdateRequestsUseCurrentDesktopUserAgent()
    {
        var userAgents = new List<string>();
        var archive = Zip(DistributionFiles());
        var metadata = JsonSerializer.Serialize(new
        {
            tag_name = "1.11.0",
            html_url = "https://github.com/Flowseal/zapret-discord-youtube/releases/tag/1.11.0",
            assets = new[]
            {
                new
                {
                    name = "zapret-discord-youtube-1.11.0.zip",
                    size = archive.Length,
                    digest = "sha256:" + Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant(),
                    browser_download_url = "https://github.com/Flowseal/zapret-discord-youtube/releases/download/1.11.0/zapret-discord-youtube-1.11.0.zip"
                }
            }
        });
        using var client = new HttpClient(new Handler(request =>
        {
            userAgents.Add(request.Headers.UserAgent.ToString());
            if (request.RequestUri!.Host == "raw.githubusercontent.com")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("1.1.1.0/24\n") };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri.Host == "api.github.com" ? new StringContent(metadata) : new ByteArrayContent(archive)
            };
        }));
        var service = Service(client);

        await service.PrepareDistributionAsync();
        await service.PrepareIpSetAsync();

        Assert.Equal(3, userAgents.Count);
        Assert.All(userAgents, ua =>
        {
            Assert.Contains("ZapretDesktop/", ua);
            Assert.DoesNotContain("ZapretDesktop/0.1", ua);
            Assert.DoesNotContain("ZapretDesktop/0.2", ua);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DistributionUpdateRemovesOnlyItsWorkspaceAndKeepsRollback(bool nestedPackage)
    {
        var files = DistributionFiles();
        if (nestedPackage) files = files.Select(x => ("release/" + x.Item1, x.Item2));
        using var client = Client(Zip(files));
        var service = Service(client);
        var plan = await service.PrepareDistributionAsync();
        var workspace = Path.Combine(root, "stage", plan.Id);
        var otherPlan = await service.PrepareDistributionAsync();

        var result = await service.ApplyDistributionAsync(plan);

        Assert.False(Directory.Exists(workspace));
        Assert.True(Directory.Exists(otherPlan.PreparedDirectory));
        Assert.True(Directory.Exists(result.BackupDirectory));
        await service.RollbackDistributionAsync(result);
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "service.bat")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardRemovesOnlyTheKnownPendingWorkspace(bool nestedPackage)
    {
        var files = DistributionFiles();
        if (nestedPackage) files = files.Select(x => ("release/" + x.Item1, x.Item2));
        using var client = Client(Zip(files));
        var service = Service(client);
        var first = await service.PrepareDistributionAsync();
        var second = await service.PrepareDistributionAsync();
        var unknownId = Guid.NewGuid().ToString("N");
        var unknownWorkspace = Path.Combine(root, "stage", unknownId);
        Directory.CreateDirectory(unknownWorkspace);
        File.WriteAllText(Path.Combine(unknownWorkspace, "keep.txt"), "not owned by this service");

        await service.DiscardPreparedAsync(first.Id);
        await service.DiscardPreparedAsync(first.Id);
        await service.DiscardPreparedAsync(unknownId);

        Assert.False(Directory.Exists(Path.Combine(root, "stage", first.Id)));
        Assert.True(Directory.Exists(second.PreparedDirectory));
        Assert.Equal("not owned by this service", File.ReadAllText(Path.Combine(unknownWorkspace, "keep.txt")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyDistributionAsync(first));
        var result = await service.ApplyDistributionAsync(second);
        await service.DiscardPreparedAsync(second.Id);
        Assert.True(Directory.Exists(result.InstalledDirectory));
        Assert.True(Directory.Exists(result.BackupDirectory));
        await service.RollbackDistributionAsync(result);
    }

    [Fact]
    public async Task FailedDiscardCanRetryAfterTheWorkspaceFileIsUnlocked()
    {
        using var client = Client(Zip(DistributionFiles()));
        var service = Service(client);
        var plan = await service.PrepareDistributionAsync();
        using (var locked = new FileStream(Path.Combine(plan.PreparedDirectory, "service.bat"), FileMode.Open,
            FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => service.DiscardPreparedAsync(plan.Id));
            Assert.True(Directory.Exists(plan.PreparedDirectory));
        }

        await service.DiscardPreparedAsync(plan.Id);

        Assert.False(Directory.Exists(Path.Combine(root, "stage", plan.Id)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyDistributionAsync(plan));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardConsumesOnlyTheSelectedDataPreview(bool hosts)
    {
        using var client = TextClient(hosts ? "203.0.113.5 video.example\n" : "1.2.3.0/24\n");
        var service = Service(client);
        if (hosts)
        {
            var first = await service.PreviewHostsAsync();
            var second = await service.PreviewHostsAsync();
            await service.DiscardPreparedAsync(first.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyHostsAsync(first));
            Assert.Equal("127.0.0.1 localhost\n192.0.2.1 my.local\n", File.ReadAllText(HostsPath));
            await service.ApplyHostsAsync(second);
            Assert.Contains("video.example", File.ReadAllText(HostsPath));
        }
        else
        {
            var first = await service.PrepareIpSetAsync();
            var second = await service.PrepareIpSetAsync();
            await service.DiscardPreparedAsync(first.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyIpSetAsync(first));
            Assert.Equal("8.8.8.8/32\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt")));
            await service.ApplyIpSetAsync(second);
            Assert.Equal("1.2.3.0/24\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt")));
        }
    }

    [Fact]
    public async Task CancelledFileOperationsKeepPreparedUpdatesAndRollbackUsable()
    {
        using var client = Client(Zip(DistributionFiles()));
        var service = Service(client);
        var plan = await service.PrepareDistributionAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DiscardPreparedAsync(plan.Id, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ApplyDistributionAsync(plan, cancellation.Token));
        Assert.True(Directory.Exists(plan.PreparedDirectory));
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "service.bat")));
        var result = await service.ApplyDistributionAsync(plan);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RollbackDistributionAsync(result, cancellation.Token));
        Assert.True(File.Exists(Path.Combine(DistributionRoot, "service.bat")));
        Assert.True(Directory.Exists(result.BackupDirectory));
        await service.RollbackDistributionAsync(result);
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "service.bat")));
    }

    [Fact]
    public async Task DistributionApplyDoesNotUseTheCallersSynchronizationContextForFileWork()
    {
        using var client = Client(Zip(DistributionFiles()));
        var context = new ForwardingSynchronizationContext();
        SynchronizationContext? fileContext = context;
        var distribution = new ObservedDistribution(new ZapretDistribution(DistributionRoot),
            () => fileContext = SynchronizationContext.Current);
        var service = new ManagedUpdateService(distribution, client,
            Path.Combine(root, "application"), Path.Combine(root, "stage"), HostsPath);
        var plan = await service.PrepareDistributionAsync();
        var previous = SynchronizationContext.Current;
        Task<ManagedUpdateResult> apply;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            apply = service.ApplyDistributionAsync(plan);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }

        await apply;
        Assert.Null(fileContext);
    }

    [Fact]
    public async Task DistributionCleanupFailureReportsWarningWithoutUndoingUpdateOrRollback()
    {
        using var client = Client(Zip(DistributionFiles()));
        var service = Service(client);
        var plan = await service.PrepareDistributionAsync();
        using var locked = new FileStream(Path.Combine(plan.PreparedDirectory, "service.bat"), FileMode.Open,
            FileAccess.Read, FileShare.Read);

        var result = await service.ApplyDistributionAsync(plan);

        Assert.Contains("Не удалось удалить временные файлы", result.Summary);
        Assert.True(File.Exists(Path.Combine(DistributionRoot, "service.bat")));
        Assert.True(Directory.Exists(result.BackupDirectory));
        await service.RollbackDistributionAsync(result);
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "service.bat")));
    }

    [Fact]
    public async Task PrepareReportsDownloadExtractionAndCompletionProgress()
    {
        using var client = Client(Zip(DistributionFiles()));
        var service = Service(client);
        var reports = new List<ManagedUpdateProgress>();
        var plan = await service.PrepareDistributionAsync(new InlineProgress<ManagedUpdateProgress>(reports.Add));
        Assert.Equal("1.11.0", plan.Version);
        Assert.Contains(reports, x => x.Stage == "Загрузка обновления" && x.BytesReceived > 0);
        Assert.Contains(reports, x => x.Stage == "Распаковка");
        Assert.Equal(1.0, reports[^1].Fraction);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("bin/../escape.txt")]
    [InlineData("C:/escape.txt")]
    [InlineData("bin/file.txt:stream")]
    [InlineData("bin/CON.txt")]
    [InlineData("bin/file.txt.")]
    public async Task RejectsUnsafeArchivePaths(string name)
    {
        using var client = Client(Zip(DistributionFiles().Append((name, Encoding.UTF8.GetBytes("bad")))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(client).PrepareDistributionAsync());
        Assert.False(File.Exists(Path.Combine(root, "escape.txt")));
    }

    [Fact]
    public async Task RejectsCaseInsensitiveDuplicatesAndArchiveSymlinks()
    {
        using var duplicates = Client(Zip(DistributionFiles().Append(("BIN/WINWS.EXE", Pe()))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(duplicates).PrepareDistributionAsync());
        using var linked = Client(Zip(DistributionFiles().Append(("bin/link", Encoding.UTF8.GetBytes("winws.exe"))), "bin/link"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(linked).PrepareDistributionAsync());
    }

    [Fact]
    public async Task RejectsTamperedDownloadAndPreparedFiles()
    {
        using var bad = Client(Zip(DistributionFiles()), digest: new string('0', 64));
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(bad).PrepareDistributionAsync());
        using var client = Client(Zip(DistributionFiles()));
        var service = Service(client);
        var plan = await service.PrepareDistributionAsync();
        File.AppendAllText(Path.Combine(plan.PreparedDirectory, "service.bat"), "tampered");
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ApplyDistributionAsync(plan));
        Assert.False(File.Exists(Path.Combine(DistributionRoot, "service.bat")));
    }

    [Theory]
    [InlineData("http://github.com/Flowseal/zapret-discord-youtube/releases/download/1.11.0/zapret-discord-youtube-1.11.0.zip")]
    [InlineData("https://github.com/evil/repo/releases/download/1.11.0/zapret-discord-youtube-1.11.0.zip")]
    [InlineData("https://example.com/archive.zip")]
    public async Task RejectsUntrustedReleaseAssetUrls(string url)
    {
        using var client = Client(Zip(DistributionFiles()), assetUrl: url);
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(client).PrepareDistributionAsync());
    }

    [Fact]
    public async Task FollowsTrustedAssetRedirectAndRejectsOffHostHopWithoutRequestingIt()
    {
        using var trusted = Client(Zip(DistributionFiles()), redirect: "https://release-assets.githubusercontent.com/example/archive.zip?signature=fake");
        Assert.Equal("1.11.0", (await Service(trusted).PrepareDistributionAsync()).Version);
        using var untrusted = Client(Zip(DistributionFiles()), redirect: "https://example.com/archive.zip");
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(untrusted).PrepareDistributionAsync());
        using var downgraded = Client(Zip(DistributionFiles()), redirect: "http://release-assets.githubusercontent.com/archive.zip");
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(downgraded).PrepareDistributionAsync());
    }

    [Fact]
    public async Task RejectsRedirectsForFixedRawSource()
    {
        using var client = new HttpClient(new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://example.com/ipset.txt");
            return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(client).PrepareIpSetAsync());
    }

    [Fact]
    public async Task RejectsMissingBinaryButAcceptsUnknownStrategySyntax()
    {
        using var missing = Client(Zip(DistributionFiles().Where(x => x.Item1 != "bin/winws.exe")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(missing).PrepareDistributionAsync());
        using var strategy = Client(Zip(DistributionFiles().Where(x => x.Item1 != "general.bat")
            .Append(("general.bat", Encoding.UTF8.GetBytes("start \"zapret\" \"%BIN%winws.exe\" --bad=%EVIL%")))));
        var plan = await Service(strategy).PrepareDistributionAsync();
        Assert.Equal("1.11.0", plan.Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsMissingOrInvalidCygwinDependency(bool invalid)
    {
        var files = invalid
            ? DistributionFiles().Select(file => file.Item1 == "bin/cygwin1.dll"
                ? (file.Item1, Encoding.UTF8.GetBytes("not a PE library")) : file)
            : DistributionFiles().Where(file => file.Item1 != "bin/cygwin1.dll");
        using var client = Client(Zip(files));

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Service(client).PrepareDistributionAsync());

        Assert.Contains("cygwin1.dll", failure.Message);
        Assert.Empty(Directory.GetDirectories(Path.Combine(root, "stage")));
        Assert.Contains("bin/cygwin1.dll", new ZapretDistribution(DistributionRoot).Validate());
    }

    [Fact]
    public async Task IpSetUsesFixedSourceValidatesEntriesAndPreservesDisabledMode()
    {
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt"), "203.0.113.113/32\n");
        using var client = TextClient("# source\n1.1.1.0/24\n2001:db8::/32\n");
        var service = Service(client);
        var plan = await service.PrepareIpSetAsync();
        Assert.Equal(2, plan.EntryCount);
        Assert.Equal("203.0.113.113/32\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt")));
        await service.ApplyIpSetAsync(plan);
        Assert.Equal("203.0.113.113/32\n", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt")));
        Assert.Contains("1.1.1.0/24", File.ReadAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt.backup")));
    }

    [Theory]
    [InlineData("999.1.1.1/32")]
    [InlineData("1.1.1.1/33")]
    [InlineData("example.com")]
    [InlineData("")]
    public async Task RejectsInvalidIpSet(string text)
    {
        using var client = TextClient(text);
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(client).PrepareIpSetAsync());
    }

    [Fact]
    public async Task HostsPreviewRejectsMarkerPrefixAndPreservesUnrelatedUserBlock()
    {
        var original = "# BEGIN Zapret Desktop managed hosts extra-comment\n127.0.0.1 important.local\n# END Zapret Desktop managed hosts\n";
        File.WriteAllText(HostsPath, original);
        using var client = TextClient("203.0.113.5 youtube.com\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(client).PreviewHostsAsync());
        Assert.Equal(original, File.ReadAllText(HostsPath));
    }

    [Fact]
    public void DesktopHelperPolicyExcludesUnelevatedUserAndProtectsOwner()
    {
        var policy = DesktopUpdateHelper.JobSecurity();
        Assert.True(policy.AreAccessRulesProtected);
        Assert.Equal("S-1-5-32-544", policy.GetOwner(typeof(System.Security.Principal.SecurityIdentifier))?.Value);
        var rules = policy.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>().ToArray();
        Assert.Equal(2, rules.Length);
        Assert.All(rules, rule => Assert.Contains(rule.IdentityReference.Value, new[] { "S-1-5-18", "S-1-5-32-544" }));
    }

    [Fact]
    public void InstalledDesktopCanBeReadBeforeElevationWithoutGrantingUserWriteAccess()
    {
        var policy = DesktopUpdateHelper.InstallationSecurity();
        var user = Assert.Single(policy.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>(), rule => rule.IdentityReference.Value == "S-1-5-32-545");
        Assert.Equal(System.Security.AccessControl.FileSystemRights.ReadAndExecute, user.FileSystemRights & System.Security.AccessControl.FileSystemRights.ReadAndExecute);
        Assert.Equal(0, (int)(user.FileSystemRights & (System.Security.AccessControl.FileSystemRights.Write |
            System.Security.AccessControl.FileSystemRights.Delete | System.Security.AccessControl.FileSystemRights.ChangePermissions |
            System.Security.AccessControl.FileSystemRights.TakeOwnership)));
    }

    [Fact]
    public async Task NativePowerShellHelperCreatesTheSameInstallationPermissionsAsDotNet()
    {
        var script = DesktopUpdateHelper.Script;
        var start = script.IndexOf("function Get-InstallSecurity", StringComparison.Ordinal);
        var end = script.IndexOf("function Copy-SafeTree", start, StringComparison.Ordinal);
        var probe = "$ErrorActionPreference='Stop'\n" + script[start..end] + "\n(Get-InstallSecurity).GetSecurityDescriptorSddlForm('All')";
        var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(probe)) })
            info.ArgumentList.Add(argument);
        using var child = Process.Start(info)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(child.ExitCode == 0, await error);
        Assert.Equal(DesktopUpdateHelper.InstallationSecurity().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.All),
            (await output).Trim());
    }

    [Fact]
    public void IsProtectedSystemDirectoryIdentifiesSystemRootsWithoutFalseMatchingSiblingFolders()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        Assert.True(DesktopUpdateHelper.IsProtectedSystemDirectory(programFiles));
        Assert.True(DesktopUpdateHelper.IsProtectedSystemDirectory(Path.Combine(programFiles, "Zapret Desktop")));
        Assert.True(DesktopUpdateHelper.IsProtectedSystemDirectory(Path.Combine(programFiles, "Zapret Desktop") + Path.DirectorySeparatorChar));
        Assert.True(DesktopUpdateHelper.IsProtectedSystemDirectory(Path.Combine(programFiles, "Zapret Desktop").Replace('\\', '/')));
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            Assert.True(DesktopUpdateHelper.IsProtectedSystemDirectory(programFilesX86));
            Assert.True(DesktopUpdateHelper.IsProtectedSystemDirectory(Path.Combine(programFilesX86, "Zapret Desktop")));
        }
        Assert.True(DesktopUpdateHelper.IsProtectedSystemDirectory(windows));
        Assert.True(DesktopUpdateHelper.IsProtectedSystemDirectory(Path.Combine(windows, "Temp")));

        var driveRoot = Path.GetPathRoot(programFiles)!;
        Assert.False(DesktopUpdateHelper.IsProtectedSystemDirectory(""));
        Assert.False(DesktopUpdateHelper.IsProtectedSystemDirectory("   "));
        Assert.False(DesktopUpdateHelper.IsProtectedSystemDirectory(Path.Combine(driveRoot, "Program Files Portable", "Zapret")));
        Assert.False(DesktopUpdateHelper.IsProtectedSystemDirectory(Path.Combine(driveRoot, "WindowsPortable", "Zapret")));
        Assert.False(DesktopUpdateHelper.IsProtectedSystemDirectory(Path.Combine(root, "portable", "Zapret")));
    }

    [Fact]
    public void GetJobRootParentPlacesHelperDirectoryOutsideProgramFiles()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var windowsTemp = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"));
        var protectedApp = Path.Combine(programFiles, "Zapret Desktop");
        var portableApp = Path.Combine(root, "portable", "Zapret Desktop");

        var protectedParentElevated = Path.GetFullPath(DesktopUpdateHelper.GetJobRootParent(protectedApp, isAdministrator: true));
        var protectedParentUnelevated = Path.GetFullPath(DesktopUpdateHelper.GetJobRootParent(protectedApp, isAdministrator: false));
        var portableParentElevated = Path.GetFullPath(DesktopUpdateHelper.GetJobRootParent(portableApp, isAdministrator: true));
        var portableParentUnelevated = Path.GetFullPath(DesktopUpdateHelper.GetJobRootParent(portableApp, isAdministrator: false));

        Assert.Equal(windowsTemp, protectedParentElevated, ignoreCase: true);
        Assert.Equal(windowsTemp, protectedParentUnelevated, ignoreCase: true);
        Assert.Equal(windowsTemp, portableParentElevated, ignoreCase: true);
        Assert.Equal(Path.GetFullPath(Path.GetTempPath()), portableParentUnelevated, ignoreCase: true);

        foreach (var parent in new[] { protectedParentElevated, protectedParentUnelevated, portableParentElevated, portableParentUnelevated })
        {
            var jobRoot = Path.Combine(parent, "ZapretDesktop-update-" + Guid.NewGuid().ToString("N"));
            var pfPrefix = Path.GetFullPath(programFiles).TrimEnd('\\') + '\\';
            Assert.False(jobRoot.StartsWith(pfPrefix, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(programFilesX86))
            {
                var pf86Prefix = Path.GetFullPath(programFilesX86).TrimEnd('\\') + '\\';
                Assert.False(jobRoot.StartsWith(pf86Prefix, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void CopyTreePreservesInheritedPermissionsForPortableInstallations()
    {
        if (!OperatingSystem.IsWindows()) return;
        var portableParent = Path.Combine(root, "portable-parent");
        Directory.CreateDirectory(portableParent);
        var currentUser = WindowsIdentity.GetCurrent().User!;
        var parentSecurity = new DirectoryInfo(portableParent).GetAccessControl();
        parentSecurity.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(portableParent).SetAccessControl(parentSecurity);

        var source = Path.Combine(root, "copy-source");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "sub", "app.txt"), "hello");
        var destination = Path.Combine(portableParent, "ZapretDesktop");

        UpdateFiles.CopyTree(source, destination, CancellationToken.None, isAdministrator: true);

        Assert.Equal("hello", File.ReadAllText(Path.Combine(destination, "sub", "app.txt")));
        var destinationSecurity = new DirectoryInfo(destination).GetAccessControl();
        Assert.False(destinationSecurity.AreAccessRulesProtected);
        var inheritedRules = destinationSecurity.GetAccessRules(includeExplicit: false, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToArray();
        Assert.Contains(inheritedRules, rule =>
            rule.IdentityReference == currentUser &&
            (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify &&
            rule.AccessControlType == AccessControlType.Allow);
    }

    [Fact]
    public async Task PowerShellHelperTestProtectedSystemPathAndCopySafeTreePreservePortablePermissions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var portableParent = Path.Combine(root, "ps-portable-parent");
        Directory.CreateDirectory(portableParent);
        var currentUser = WindowsIdentity.GetCurrent().User!;
        var parentSecurity = new DirectoryInfo(portableParent).GetAccessControl();
        parentSecurity.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(portableParent).SetAccessControl(parentSecurity);

        var source = Path.Combine(root, "ps-copy-source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "Zapret.Desktop.exe"), "payload");
        var portableTarget = Path.Combine(portableParent, "ZapretDesktop");

        var script = DesktopUpdateHelper.Script;
        var start = script.IndexOf("function Assert-NoLinks", StringComparison.Ordinal);
        var copyStart = script.IndexOf("function Copy-SafeTree", start, StringComparison.Ordinal);
        var end = script.IndexOf("try {", copyStart, StringComparison.Ordinal);
        var copyBody = script[copyStart..end];
        Assert.Contains("Test-ProtectedSystemPath", copyBody);
        Assert.Contains("-and $isAdmin -and (Test-ProtectedSystemPath $target)", copyBody);

        var sibling = Path.Combine(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))!, "Program Files Portable", "Zapret");
        var probe = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version Latest
            {{script[start..end]}}
            if (-not (Test-ProtectedSystemPath (Join-Path $env:ProgramFiles 'Zapret'))) { throw 'Expected ProgramFiles to be protected' }
            if (-not (Test-ProtectedSystemPath (Join-Path $env:SystemRoot 'Temp'))) { throw 'Expected SystemRoot to be protected' }
            if (Test-ProtectedSystemPath '{{sibling.Replace("'", "''")}}') { throw 'Sibling path must not be treated as protected' }
            if (Test-ProtectedSystemPath '{{portableTarget.Replace("'", "''")}}') { throw 'Portable path must not be treated as protected' }
            Copy-SafeTree '{{source.Replace("'", "''")}}' '{{portableTarget.Replace("'", "''")}}' $false
            """;

        var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(probe)) })
            info.ArgumentList.Add(argument);
        using var child = Process.Start(info)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(child.ExitCode == 0, await output + await error);

        Assert.Equal("payload", File.ReadAllText(Path.Combine(portableTarget, "Zapret.Desktop.exe")));
        var destinationSecurity = new DirectoryInfo(portableTarget).GetAccessControl();
        Assert.False(destinationSecurity.AreAccessRulesProtected);
        var inheritedRules = destinationSecurity.GetAccessRules(includeExplicit: false, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToArray();
        Assert.Contains(inheritedRules, rule =>
            rule.IdentityReference == currentUser &&
            (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify &&
            rule.AccessControlType == AccessControlType.Allow);
    }

    [Fact]
    public async Task HostsPreviewIsExplicitPreservesCustomEntriesAndRejectsStalePreview()
    {
        using var client = TextClient("# upstream\n203.0.113.5 youtube.com www.youtube.com\n");
        var service = Service(client);
        var original = File.ReadAllText(HostsPath);
        var preview = await service.PreviewHostsAsync();
        Assert.Equal(original, File.ReadAllText(HostsPath));
        Assert.Contains("my.local", preview.ProposedContent);
        var result = await service.ApplyHostsAsync(preview);
        Assert.Equal(original, File.ReadAllText(result.BackupPath!));
        Assert.Contains("youtube.com", File.ReadAllText(HostsPath));
        var second = await service.PreviewHostsAsync();
        File.AppendAllText(HostsPath, "127.0.0.1 added.local\n");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyHostsAsync(second));
    }

    [Fact]
    public async Task HostsApplyingTheSameUpdateTwiceDoesNotRewriteOrCreateAnotherBackup()
    {
        using var client = TextClient("203.0.113.5 youtube.com www.youtube.com\n");
        var service = Service(client);
        var first = await service.ApplyHostsAsync(await service.PreviewHostsAsync());
        Assert.NotNull(first.BackupPath);
        var originalBytes = File.ReadAllBytes(HostsPath);
        File.SetLastWriteTimeUtc(HostsPath, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var originalWriteTime = File.GetLastWriteTimeUtc(HostsPath);
        var originalBackups = Directory.GetFiles(root, "hosts.zapret-backup-*").Order().ToArray();

        var result = await service.ApplyHostsAsync(await service.PreviewHostsAsync());

        Assert.Null(result.BackupPath);
        Assert.False(result.Changed);
        Assert.Equal(originalBytes, File.ReadAllBytes(HostsPath));
        Assert.Equal(originalWriteTime, File.GetLastWriteTimeUtc(HostsPath));
        Assert.Equal(originalBackups, Directory.GetFiles(root, "hosts.zapret-backup-*").Order().ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostsEquivalentLfBlockKeepsItsPositionAndDoesNotRewriteBytes(bool withBom)
    {
        const string prefix = "# custom before\n127.0.0.1 before.local\n\n";
        const string suffix = "# custom after\n192.0.2.1 after.local";
        const string original = prefix + "# BEGIN Zapret Desktop managed hosts\n" +
            "# upstream\n203.0.113.5 youtube.com www.youtube.com\n" +
            "# END Zapret Desktop managed hosts\n" + suffix;
        File.WriteAllText(HostsPath, original, new UTF8Encoding(withBom));
        var originalBytes = File.ReadAllBytes(HostsPath);
        File.SetLastWriteTimeUtc(HostsPath, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var originalWriteTime = File.GetLastWriteTimeUtc(HostsPath);
        using var client = TextClient("# upstream\r\n203.0.113.5 youtube.com www.youtube.com\r\n");
        var service = Service(client);

        var preview = await service.PreviewHostsAsync();

        Assert.False(preview.HasChanges);
        Assert.Equal(0, preview.AddedCount);
        Assert.Equal(0, preview.RemovedCount);
        Assert.StartsWith((withBom ? "\uFEFF" : "") + prefix + "# BEGIN Zapret Desktop managed hosts", preview.ProposedContent);
        Assert.EndsWith(suffix, preview.ProposedContent);
        var result = await service.ApplyHostsAsync(preview);
        Assert.Null(result.BackupPath);
        Assert.False(result.Changed);
        Assert.Equal(originalBytes, File.ReadAllBytes(HostsPath));
        Assert.Equal(originalWriteTime, File.GetLastWriteTimeUtc(HostsPath));
        Assert.Empty(Directory.GetFiles(root, "hosts.zapret-backup-*"));
    }

    [Fact]
    public async Task HostsChangedBlockKeepsExactOutsideTextAndPosition()
    {
        const string prefix = "\uFEFF# custom before\r\n127.0.0.1 before.local\n\n";
        const string suffix = "\n# custom after\r\n192.0.2.1 after.local";
        File.WriteAllText(HostsPath, prefix + "# BEGIN Zapret Desktop managed hosts\n" +
            "203.0.113.1 old.example\n# END Zapret Desktop managed hosts" + suffix,
            new UTF8Encoding(false));
        using var client = TextClient("203.0.113.5 youtube.com\n");
        var service = Service(client);

        var preview = await service.PreviewHostsAsync();

        Assert.True(preview.HasChanges);
        Assert.Equal(1, preview.AddedCount);
        Assert.Equal(1, preview.RemovedCount);
        Assert.Equal(prefix + "# BEGIN Zapret Desktop managed hosts\r\n" +
            "203.0.113.5 youtube.com\r\n# END Zapret Desktop managed hosts" + suffix,
            preview.ProposedContent);
        var result = await service.ApplyHostsAsync(preview);
        Assert.True(result.Changed);
        Assert.Equal(preview.ProposedContent, new UTF8Encoding(false, true).GetString(File.ReadAllBytes(HostsPath)));
    }

    [Fact]
    public void HostsPreviewCountsUniqueMappingsRatherThanLinesAliasesOrComments()
    {
        var preview = new HostsUpdatePreview("id", "source", "target",
            "# current comment\n203.0.113.1 Same.Example removed.example\n" +
            "203.0.113.1 same.example\n2001:0db8::1 ipv6.example\n127.0.0.1 custom.local\n",
            "# revised comment\n203.0.113.1 same.example added.example added.example # aliases\n" +
            "2001:db8:0:0::1 IPV6.EXAMPLE\n127.0.0.1 custom.local\n\n", 6, "summary");

        Assert.True(preview.HasChanges);
        Assert.Equal(1, preview.AddedCount);
        Assert.Equal(1, preview.RemovedCount);
    }

    [Theory]
    [InlineData("\uFEFF127.0.0.1 localhost\r\n", "127.0.0.1 localhost\n")]
    [InlineData("127.0.0.1 localhost", "127.0.0.1 localhost\r\n")]
    public void HostsPreviewIgnoresOnlyBomLineEndingsAndFinalNewlines(string current, string proposed)
    {
        var preview = new HostsUpdatePreview("id", "source", "target", current, proposed, 1, "summary");

        Assert.False(preview.HasChanges);
        Assert.Equal(0, preview.AddedCount);
        Assert.Equal(0, preview.RemovedCount);
        Assert.True((preview with { ProposedContent = proposed + "# changed comment\n" }).HasChanges);
    }

    [Fact]
    public async Task HostsUnchangedApplyStillRequiresAnUnmodifiedKnownPreviewAndConsumesIt()
    {
        File.WriteAllText(HostsPath, "# BEGIN Zapret Desktop managed hosts\n" +
            "203.0.113.5 youtube.com\n# END Zapret Desktop managed hosts", new UTF8Encoding(true));
        using var client = TextClient("203.0.113.5 youtube.com\n");
        var service = Service(client);
        var preview = await service.PreviewHostsAsync();
        Assert.False(preview.HasChanges);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyHostsAsync(preview with { Id = "unknown" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyHostsAsync(preview with { Summary = "modified" }));
        Assert.False((await service.ApplyHostsAsync(preview)).Changed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyHostsAsync(preview));
        Assert.Empty(Directory.GetFiles(root, "hosts.zapret-backup-*"));
    }

    [Fact]
    public async Task HostsUnchangedPreviewStillRejectsExternalEdits()
    {
        const string original = "# BEGIN Zapret Desktop managed hosts\r\n" +
            "203.0.113.5 youtube.com\r\n# END Zapret Desktop managed hosts\r\n";
        File.WriteAllText(HostsPath, original);
        using var client = TextClient("203.0.113.5 youtube.com\n");
        var service = Service(client);
        var preview = await service.PreviewHostsAsync();
        File.AppendAllText(HostsPath, "127.0.0.1 added.local\n");
        var editedBytes = File.ReadAllBytes(HostsPath);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyHostsAsync(preview));

        Assert.Equal(editedBytes, File.ReadAllBytes(HostsPath));
        Assert.Empty(Directory.GetFiles(root, "hosts.zapret-backup-*"));
    }

    [Fact]
    public async Task RejectsOversizedAndChangedIpSetPlans()
    {
        using var client = TextClient("1.1.1.1\n");
        var service = Service(client);
        var plan = await service.PrepareIpSetAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyIpSetAsync(plan with { Content = "9.9.9.9\n" }));
        File.WriteAllText(Path.Combine(DistributionRoot, "lists", "ipset-all.txt"), "8.8.4.4\n");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyIpSetAsync(plan));
        using var large = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[16 * 1024 * 1024 + 1])
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(large).PrepareIpSetAsync());
    }

    [Fact]
    public async Task DesktopPlanValidatesPackageWithoutReplacingInstalledExecutable()
    {
        var app = Path.Combine(root, "application");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "Zapret.Desktop.exe"), "installed");
        var files = DistributionFiles().Select(x => ("zapret/" + x.Item1, x.Item2))
            .Append(("Zapret.Desktop.exe", Pe()))
            .Concat(new[] { "LICENSE", "THIRD_PARTY_NOTICES.md", "licenses/Zapret-LICENSE.txt", "licenses/WinDivert-LICENSE.txt" }
                .Select(x => (x, Encoding.UTF8.GetBytes("license"))));
        using var client = Client(Zip(files), desktop: true);
        var service = Service(client);
        var plan = await service.PrepareDesktopAsync("0.1.3");
        Assert.Equal(ManagedUpdateProduct.Desktop, plan.Product);
        Assert.Equal("0.2.0", plan.Version);
        Assert.Equal("installed", File.ReadAllText(Path.Combine(app, "Zapret.Desktop.exe")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ScheduleDesktopUpdateAsync(plan, int.MaxValue));
        Assert.Equal("installed", File.ReadAllText(Path.Combine(app, "Zapret.Desktop.exe")));
        await service.DiscardPreparedAsync(plan.Id);
        Assert.False(Directory.Exists(Path.Combine(root, "stage", plan.Id)));
        Assert.Equal("installed", File.ReadAllText(Path.Combine(app, "Zapret.Desktop.exe")));
    }

    [Theory]
    [InlineData("success", "1.20.0", "1.10.0")]
    [InlineData("success", "1.10.0", "1.20.0")]
    [InlineData("tampered", "1.20.0", "1.10.0")]
    [InlineData("changed-after-ready", "1.20.0", "1.10.0")]
    [InlineData("success-log-failure", "1.20.0", "1.10.0")]
    [InlineData("unsafe-backup", "1.20.0", "1.10.0")]
    [InlineData("unsafe-workspace", "1.20.0", "1.10.0")]
    [InlineData("cleanup-failure", "1.20.0", "1.10.0")]
    [InlineData("backup-cleanup-failure", "1.20.0", "1.10.0")]
    [InlineData("success-flat-package", "1.20.0", "1.10.0")]
    public async Task DesktopHelperWaitsForOwnerExitThenSwapsOnlyTemporaryFixtureAndPreservesUserData(
        string scenario, string installedVersion, string bundledVersion)
    {
        if (!OperatingSystem.IsWindows()) return;
        var tampered = scenario == "tampered";
        var failAfterExit = scenario == "changed-after-ready";
        var failSuccessLog = scenario == "success-log-failure";
        var unsafeBackup = scenario == "unsafe-backup";
        var unsafeWorkspace = scenario == "unsafe-workspace";
        var cleanupFailure = scenario == "cleanup-failure";
        var backupCleanupFailure = scenario == "backup-cleanup-failure";
        var workspace = Path.Combine(root, "stage", Guid.NewGuid().ToString("N"));
        var source = scenario == "success-flat-package" ? workspace : Path.Combine(workspace, "release");
        var unrelated = Path.Combine(root, "stage", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(unrelated);
        var unrelatedFile = Path.Combine(unrelated, "keep.txt");
        File.WriteAllText(unrelatedFile, "other update");
        var target = Path.Combine(root, "helper-target");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(source, "Zapret.Desktop.exe"), "new-version");
        File.WriteAllText(Path.Combine(source, "settings.json"), "default-settings");
        File.WriteAllText(Path.Combine(target, "Zapret.Desktop.exe"), "old-version");
        File.WriteAllText(Path.Combine(target, "settings.json"), "user-settings");
        File.WriteAllText(Path.Combine(target, "custom.txt"), "user-data");
        Directory.CreateDirectory(Path.Combine(source, "zapret", "lists"));
        Directory.CreateDirectory(Path.Combine(target, "zapret", "lists"));
        File.WriteAllText(Path.Combine(source, "zapret", "lists", "list-general.txt"), "upstream.example\n");
        File.WriteAllText(Path.Combine(target, "zapret", "lists", "list-general.txt"), "custom.example\n");
        File.WriteAllText(Path.Combine(source, "zapret", "service.bat"), "set LOCAL_VERSION=" + bundledVersion);
        File.WriteAllText(Path.Combine(target, "zapret", "service.bat"), "set LOCAL_VERSION=" + installedVersion);
        File.WriteAllText(Path.Combine(source, "zapret", "general-new.bat"), "bundled-only");
        File.WriteAllText(Path.Combine(target, "zapret", "general-installed.bat"), "installed-only");
        var helperType = typeof(ManagedUpdateService).Assembly.GetType("Zapret.Infrastructure.DesktopUpdateHelper")!;
        var script = (string)helperType.GetField("Script", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;
        if (backupCleanupFailure)
            // Inject the failure after the swap. Locking an installed file would block
            // Directory.Move first and test an installation failure instead of cleanup.
            script = script.Replace("Remove-Item -LiteralPath $backupFull -Recurse -Force",
                "throw 'Simulated backup cleanup failure'", StringComparison.Ordinal);
        var jobRoot = Path.Combine(root, "Задания обновления", "ZapretDesktop-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobRoot);
        var helperPath = Path.Combine(jobRoot, "apply-update.ps1");
        File.WriteAllText(helperPath, script, new UTF8Encoding(true));
        var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var ownerStart = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30" }) ownerStart.ArgumentList.Add(argument);
        using var owner = Process.Start(ownerStart)!;
        var jobPath = Path.Combine(jobRoot, "update.json");
        var backup = unsafeBackup ? Path.Combine(root, "unrelated") : target + ".backup-" + Guid.NewGuid().ToString("N");
        var ready = Path.Combine(jobRoot, "ready");
        var log = Path.Combine(jobRoot, "result.log");
        File.WriteAllText(jobPath, JsonSerializer.Serialize(new
        {
            ProcessId = owner.Id, ProcessStartTicks = owner.StartTime.ToUniversalTime().Ticks.ToString(),
            Source = source, Workspace = unsafeWorkspace ? unrelated : workspace,
            Target = target, Replacement = target + ".update", Backup = backup, Log = log, Ready = ready, Version = "0.3.0",
            Hashes = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(x => Path.GetRelativePath(source, x), x => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(x))).ToLowerInvariant())
        }));
        if (tampered) File.AppendAllText(Path.Combine(source, "Zapret.Desktop.exe"), "modified");
        // Match ScheduleAsync: the native working directory must not hold the job open.
        var start = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(jobRoot)! };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", helperPath, "-ManifestPath", jobPath }) start.ArgumentList.Add(argument);
        using var locked = cleanupFailure
            ? new FileStream(Path.Combine(workspace, "locked.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.Read)
            : null;
        using var updater = Process.Start(start)!;
        try
        {
            var timeout = DateTime.UtcNow.AddSeconds(10);
            while (!File.Exists(ready) && !updater.HasExited && DateTime.UtcNow < timeout) await Task.Delay(50);
            if (tampered || unsafeBackup || unsafeWorkspace)
            {
                using var failureTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await updater.WaitForExitAsync(failureTimeout.Token);
                Assert.Equal(1, updater.ExitCode);
                Assert.False(File.Exists(ready));
                Assert.False(Directory.Exists(backup));
                Assert.Equal("old-version", File.ReadAllText(Path.Combine(target, "Zapret.Desktop.exe")));
                Assert.Contains(unsafeBackup ? "Unexpected Desktop rollback directory" :
                    unsafeWorkspace ? "Unexpected Desktop staging directory" : "hash mismatch", File.ReadAllText(log));
                Assert.True(Directory.Exists(jobRoot));
                Assert.True(Directory.Exists(source));
                Assert.Equal("other update", File.ReadAllText(unrelatedFile));
                return;
            }
            Assert.True(File.Exists(ready), File.Exists(log) ? File.ReadAllText(log) : "Helper never initialized.");
            Assert.True(Directory.Exists(source));
            Assert.False(owner.HasExited);
            Assert.Equal("old-version", File.ReadAllText(Path.Combine(target, "Zapret.Desktop.exe")));
            if (failAfterExit) File.AppendAllText(Path.Combine(source, "Zapret.Desktop.exe"), "changed after ready");
            if (failSuccessLog) Directory.CreateDirectory(log);
            owner.Kill();
            await owner.WaitForExitAsync();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await updater.WaitForExitAsync(cancellation.Token);
            if (failAfterExit || failSuccessLog)
            {
                Assert.Equal(1, updater.ExitCode);
                Assert.Equal("old-version", File.ReadAllText(Path.Combine(target, "Zapret.Desktop.exe")));
                var failure = JsonSerializer.Deserialize<DesktopUpdateOutcome>(File.ReadAllText(target + ".update-result.json"))!;
                Assert.False(failure.Success);
                Assert.Equal("user-settings", File.ReadAllText(Path.Combine(target, "settings.json")));
                Assert.Equal("custom.example\n", File.ReadAllText(Path.Combine(target, "zapret", "lists", "list-general.txt")));
                if (failAfterExit) Assert.Contains("hash mismatch", failure.Detail);
                else Assert.Contains("Cannot write installation log", failure.Detail);
                Assert.True(Directory.Exists(jobRoot));
                Assert.True(Directory.Exists(source));
                return;
            }
            Assert.Equal(0, updater.ExitCode);
            Assert.Equal("new-version", File.ReadAllText(Path.Combine(target, "Zapret.Desktop.exe")));
            Assert.Equal(backupCleanupFailure, Directory.Exists(backup));
            Assert.Equal("user-settings", File.ReadAllText(Path.Combine(target, "settings.json")));
            Assert.Equal("user-data", File.ReadAllText(Path.Combine(target, "custom.txt")));
            Assert.Equal("custom.example\n", File.ReadAllText(Path.Combine(target, "zapret", "lists", "list-general.txt")));
            Assert.Equal(cleanupFailure || backupCleanupFailure, Directory.Exists(jobRoot));
            Assert.Equal(cleanupFailure, Directory.Exists(workspace));
            Assert.Equal("other update", File.ReadAllText(unrelatedFile));
            Assert.Equal("set LOCAL_VERSION=" + installedVersion, File.ReadAllText(Path.Combine(target, "zapret", "service.bat")));
            Assert.True(File.Exists(Path.Combine(target, "zapret", "general-installed.bat")));
            Assert.False(File.Exists(Path.Combine(target, "zapret", "general-new.bat")));
            var outcome = JsonSerializer.Deserialize<DesktopUpdateOutcome>(File.ReadAllText(target + ".update-result.json"))!;
            Assert.True(outcome.Success);
            Assert.Equal("0.3.0", outcome.Version);
            if (cleanupFailure)
            {
                Assert.Contains("временные файлы обновления не удалось удалить", outcome.Detail);
                Assert.Contains("Cannot remove temporary update files", File.ReadAllText(log));
            }
            if (backupCleanupFailure)
            {
                Assert.Contains("временную папку предыдущей версии не удалось удалить", outcome.Detail);
                Assert.Contains("Cannot remove temporary rollback directory", File.ReadAllText(log));
            }
        }
        finally
        {
            if (!owner.HasExited) owner.Kill();
            if (!updater.HasExited) updater.Kill();
        }
    }

    private ManagedUpdateService Service(HttpClient client) => new(new ZapretDistribution(DistributionRoot), client,
        Path.Combine(root, "application"), Path.Combine(root, "stage"), HostsPath);

    private static IEnumerable<(string, byte[])> DistributionFiles()
    {
        yield return ("bin/winws.exe", Pe());
        yield return ("bin/cygwin1.dll", Pe());
        yield return ("bin/WinDivert.dll", Pe());
        yield return ("bin/WinDivert64.sys", Pe());
        yield return ("service.bat", Encoding.UTF8.GetBytes("set LOCAL_VERSION=1.11.0\n"));
        yield return ("general.bat", Encoding.UTF8.GetBytes("start \"zapret\" \"%BIN%winws.exe\" --wf-tcp=443\n"));
        yield return ("lists/list-general.txt", Encoding.UTF8.GetBytes("example.com\n"));
        yield return ("lists/ipset-all.txt", Encoding.UTF8.GetBytes("1.1.1.1\n"));
    }

    private static byte[] Pe()
    {
        var bytes = new byte[128];
        bytes[0] = (byte)'M'; bytes[1] = (byte)'Z'; bytes[60] = 64;
        bytes[64] = (byte)'P'; bytes[65] = (byte)'E'; bytes[68] = 0x64; bytes[69] = 0x86;
        return bytes;
    }

    private static byte[] Zip(IEnumerable<(string, byte[])> files, string? symlink = null)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var (name, content) in files)
            {
                var entry = zip.CreateEntry(name);
                if (name == symlink) entry.ExternalAttributes = unchecked((int)0xA1FF0000);
                using var output = entry.Open();
                output.Write(content);
            }
        return stream.ToArray();
    }

    private static HttpClient Client(byte[] archive, string? digest = null, string? assetUrl = null, bool desktop = false, string? redirect = null)
    {
        var repository = desktop ? "fecset/zapret-desktop" : "Flowseal/zapret-discord-youtube";
        var tag = desktop ? "v0.2.0" : "1.11.0";
        var name = desktop ? "ZapretDesktop-v0.2.0-win-x64.zip" : "zapret-discord-youtube-1.11.0.zip";
        var metadata = JsonSerializer.Serialize(new
        {
            tag_name = tag, html_url = $"https://github.com/{repository}/releases/tag/{tag}",
            assets = new[] { new { name, size = archive.Length, digest = "sha256:" + (digest ?? Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant()),
                browser_download_url = assetUrl ?? $"https://github.com/{repository}/releases/download/{tag}/{name}" } }
        });
        return new(new Handler(request =>
        {
            if (redirect is not null && request.RequestUri!.Host == "github.com")
            {
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri(redirect);
                return response;
            }
            Assert.DoesNotContain("example.com", request.RequestUri!.Host);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.Host == "api.github.com" ? new StringContent(metadata) : new ByteArrayContent(archive)
            };
        }));
    }

    private static HttpClient TextClient(string content) => new(new Handler(request =>
    {
        Assert.Equal("raw.githubusercontent.com", request.RequestUri!.Host);
        Assert.Contains("/Flowseal/zapret-discord-youtube/refs/heads/main/.service/", request.RequestUri.AbsolutePath);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) };
    }));

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class ObservedDistribution(IZapretDistribution inner, Action onRootRead) : IZapretDistribution
    {
        public string Root { get { onRootRead(); return inner.Root; } }
        public string BinDirectory => inner.BinDirectory;
        public string ListsDirectory => inner.ListsDirectory;
        public string? Version => inner.Version;
        public string? FindEngineExecutable() => inner.FindEngineExecutable();
        public IReadOnlyList<string> Validate() => inner.Validate();
    }

    private sealed class ForwardingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => ThreadPool.QueueUserWorkItem(_ =>
        {
            var previous = Current;
            try { SetSynchronizationContext(this); callback(state); }
            finally { SetSynchronizationContext(previous); }
        });
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
