using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Zapret.Core;
using Zapret.Infrastructure;

namespace Zapret.Desktop.Tests;

public sealed class ViewModelDecompositionTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), "ZapretDesktop-vm-tests-" + Guid.NewGuid().ToString("N"));

    public ViewModelDecompositionTests()
    {
        Directory.CreateDirectory(Path.Combine(workspace, "zapret", "lists"));
        Directory.CreateDirectory(Path.Combine(workspace, "zapret", "utils"));
        File.WriteAllText(Path.Combine(workspace, "zapret", "lists", "ipset-all.txt"), "1.2.3.0/24\n");
        File.WriteAllText(Path.Combine(workspace, "zapret", "lists", "list-general.txt"), "example.com\n");
        File.WriteAllText(Path.Combine(workspace, "zapret", "general.bat"), "start \"test\" /min \"%BIN%winws.exe\" --wf-tcp=80");
        File.WriteAllText(Path.Combine(workspace, "zapret", "general (ALT).bat"), "start \"test\" /min \"%BIN%winws.exe\" --wf-tcp=443");
    }

    public void Dispose()
    {
        if (Directory.Exists(workspace))
            Directory.Delete(workspace, recursive: true);
    }

    [Theory]
    [InlineData(typeof(OperationCoordinator))]
    [InlineData(typeof(EngineViewModel))]
    [InlineData(typeof(StrategiesViewModel))]
    [InlineData(typeof(ListsViewModel))]
    [InlineData(typeof(DiagnosticsViewModel))]
    [InlineData(typeof(SettingsViewModel))]
    [InlineData(typeof(UpdatesViewModel))]
    [InlineData(typeof(MainViewModel))]
    public void ChildViewModelsHaveBoundedConstructorDependencies(Type viewModelType)
    {
        var ctor = Assert.Single(viewModelType.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        var parameters = ctor.GetParameters();
        var required = parameters.Count(p => !p.HasDefaultValue);
        Assert.True(required <= 9, $"{viewModelType.Name} has {required} required constructor parameters (> 9).");
        Assert.True(parameters.Length <= 10, $"{viewModelType.Name} has {parameters.Length} total constructor parameters (> 10).");
    }

    [Fact]
    public async Task EngineViewModelWorksIndependently()
    {
        var distribution = new ZapretDistribution(Path.Combine(workspace, "zapret"));
        var strategies = new BatStrategyProvider(distribution);
        var service = new TestServiceManager();
        var process = new TestProcessManager(service, distribution);
        var filters = new FilterService(distribution);
        var settings = new JsonSettingsStore(Path.Combine(workspace, "data", "settings.json"));
        var coordinator = new OperationCoordinator();
        var tester = new TestStrategyTester();

        var engine = new EngineViewModel(
            distribution, strategies, process, service, filters,
            settings, new TestPrivilegeService(), tester, coordinator);

        await engine.InitializeAsync();
        Assert.Equal(2, engine.Strategies.Count);
        Assert.NotNull(engine.SelectedStrategy);

        await engine.StartAsync();
        Assert.Equal(ZapretRunState.Running, engine.Status?.State);
        Assert.Equal("Zapret запущен", engine.HeroHeadlineText);

        await engine.StopAsync();
        Assert.Equal(ZapretRunState.Stopped, engine.Status?.State);
    }

    [Fact]
    public async Task StrategiesViewModelWorksIndependentlyWithEngine()
    {
        var distribution = new ZapretDistribution(Path.Combine(workspace, "zapret"));
        var strategies = new BatStrategyProvider(distribution);
        var service = new TestServiceManager();
        var process = new TestProcessManager(service, distribution);
        var filters = new FilterService(distribution);
        var settings = new JsonSettingsStore(Path.Combine(workspace, "data", "settings.json"));
        var coordinator = new OperationCoordinator();
        var tester = new TestStrategyTester { Result = new("general (ALT).bat", "", false) };
        tester.Cleanup.TrySetResult();

        var engine = new EngineViewModel(
            distribution, strategies, process, service, filters,
            settings, new TestPrivilegeService(), tester, coordinator);
        await engine.InitializeAsync();

        var strategiesVm = new StrategiesViewModel(tester, settings, engine, coordinator);
        await strategiesVm.TestStrategiesAsync();

        Assert.Equal("general (ALT).bat", strategiesVm.BestTestStrategy);
        await strategiesVm.ApplyRecommendationAsync();
        Assert.Equal("general (alt)", engine.SelectedStrategy?.Id);
    }

    [Fact]
    public async Task ListsViewModelWorksIndependently()
    {
        var distribution = new ZapretDistribution(Path.Combine(workspace, "zapret"));
        var lists = new ListService(distribution);
        var coordinator = new OperationCoordinator();
        var listsVm = new ListsViewModel(lists, coordinator);

        await listsVm.SearchListAsync("list-general.txt", "");
        Assert.Contains("example.com", listsVm.ListLines);

        Assert.True(await listsVm.AddListEntryAsync("list-general.txt", "sub.example.org"));
        await listsVm.SearchListAsync("list-general.txt", "");
        Assert.Contains("sub.example.org", listsVm.ListLines);

        Assert.True(await listsVm.RemoveListEntryAsync("list-general.txt", "sub.example.org"));
        await listsVm.SearchListAsync("list-general.txt", "");
        Assert.DoesNotContain("sub.example.org", listsVm.ListLines);
    }

    [Fact]
    public async Task DiagnosticsViewModelWorksIndependently()
    {
        var distribution = new ZapretDistribution(Path.Combine(workspace, "zapret"));
        var coordinator = new OperationCoordinator();
        var diagVm = new DiagnosticsViewModel(
            new FakeDiagnostic(), distribution, NullLogger<DiagnosticsViewModel>.Instance, coordinator);

        await diagVm.DiagnoseAsync();
        Assert.Single(diagVm.Diagnostics);
        Assert.True(diagVm.AllDiagnosticsPassed);
        Assert.Equal("1 ИЗ 1 ПРОВЕРОК ПРОЙДЕНО", diagVm.PassedSummaryText);

        diagVm.Log("INFO", "standalone-log");
        Assert.Contains("standalone-log", diagVm.FilteredLogs[0]);
        diagVm.ClearLogs();
        Assert.Empty(diagVm.Logs);
    }

    [Fact]
    public async Task SettingsAndUpdatesViewModelsWorkIndependently()
    {
        var distribution = new ZapretDistribution(Path.Combine(workspace, "zapret"));
        var strategies = new BatStrategyProvider(distribution);
        var service = new TestServiceManager();
        var process = new TestProcessManager(service, distribution);
        var filters = new FilterService(distribution);
        var settingsStore = new JsonSettingsStore(Path.Combine(workspace, "data", "settings.json"));
        var coordinator = new OperationCoordinator();
        var tester = new TestStrategyTester();
        var engine = new EngineViewModel(
            distribution, strategies, process, service, filters,
            settingsStore, new TestPrivilegeService(), tester, coordinator);
        var settingsVm = new SettingsViewModel(
            filters, settingsStore, new TestStartupService(),
            new FakePayloadService(distribution, Path.Combine(workspace, "data")),
            engine, coordinator);

        settingsVm.Draft.Theme = "Light";
        await settingsVm.SaveSettingsAsync();
        Assert.Equal("Light", (await settingsStore.LoadAsync(TestContext.Current.CancellationToken)).Theme);

        var diagVm = new DiagnosticsViewModel(
            new FakeDiagnostic(), distribution, NullLogger<DiagnosticsViewModel>.Instance, coordinator);
        var updatesVm = new UpdatesViewModel(new FakeUpdates(), engine, settingsVm, diagVm, coordinator);
        await updatesVm.CheckUpdatesAsync();

        Assert.True(updatesVm.UpstreamUpdate?.Available);
        Assert.False(updatesVm.DesktopUpdate?.Available);
        Assert.True(updatesVm.HasAvailableUpdates);
    }

    private sealed class FakeDiagnostic : IDiagnosticService
    {
        public Task<IReadOnlyList<DiagnosticItem>> RunAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiagnosticItem>>([new("WinDivert", true, "OK", "")]);
    }

    private sealed class FakeUpdates : IUpdateService
    {
        public Task<UpdateInfo> CheckUpstreamAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new UpdateInfo("zapret", "1.0", "1.1", "https://github.com/Flowseal/zapret-discord-youtube/releases/tag/1.1", true));

        public Task<UpdateInfo> CheckDesktopAsync(string localVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UpdateInfo("Desktop", localVersion, localVersion, "https://github.com/fecset/zapret-desktop/releases/tag/v" + localVersion, false));
    }
}
