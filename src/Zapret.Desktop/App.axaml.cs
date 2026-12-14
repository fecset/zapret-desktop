using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Zapret.Core;
using Zapret.Infrastructure;

namespace Zapret.Desktop;

public sealed class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        EngineeringTheme.Install(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IZapretDistribution>(new ZapretDistribution(FindDistribution()));
            services.AddSingleton<IPrivilegeService, WindowsPrivilegeService>();
            services.AddSingleton<IServiceManager, ScServiceManager>();
            services.AddSingleton<IFilterService, FilterService>();
            services.AddSingleton<IStrategyProvider, BatStrategyProvider>();
            services.AddSingleton<IZapretProcessManager, ZapretProcessManager>();
            services.AddSingleton<IDiagnosticService, DiagnosticService>();
            services.AddSingleton<IListService, ListService>();
            services.AddSingleton<IStartupService, WindowsStartupService>();
            services.AddSingleton<IFakePayloadService, FakePayloadService>();
            services.AddSingleton<IUserDataBackupService>(provider => new UserDataBackupService(
                provider.GetRequiredService<IZapretDistribution>(), provider.GetRequiredService<ISettingsStore>()));
            services.AddSingleton<IPayloadRecoveryService>(provider => new PayloadRecoveryService(
                provider.GetRequiredService<IZapretDistribution>()));
            services.AddSingleton<IConnectionHealthService>(_ => new ConnectionHealthService());
            services.AddSingleton<IStrategyHistoryService>(provider => new StrategyHistoryService(
                provider.GetRequiredService<IZapretDistribution>()));
            services.AddSingleton(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                { Timeout = TimeSpan.FromMinutes(5) });
            services.AddSingleton<IUpdateService, GitHubUpdateService>();
            services.AddSingleton<IManagedUpdateService>(provider => new ManagedUpdateService(
                provider.GetRequiredService<IZapretDistribution>(), provider.GetRequiredService<HttpClient>()));
            services.AddSingleton<IStrategyTester, NativeStrategyTester>();
            services.AddSingleton<ISettingsStore>(new JsonSettingsStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZapretDesktop", "settings.json")));
            services.AddSingleton<ITelegramProxy, Zapret.TelegramProxy.TelegramProxyServer>();
            services.AddSingleton<ITelegramProxySettingsStore>(new TelegramProxySettingsStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZapretDesktop", "telegram-proxy.json")));

            services.AddSingleton<OperationCoordinator>();
            services.AddSingleton<EngineViewModel>();
            services.AddSingleton<StrategiesViewModel>();
            services.AddSingleton<ListsViewModel>();
            services.AddSingleton<DiagnosticsViewModel>();
            services.AddSingleton<SettingsViewModel>();
            services.AddSingleton<UpdatesViewModel>();
            services.AddSingleton<TelegramProxyViewModel>();
            services.AddSingleton<MainViewModel>();

            var provider = services.BuildServiceProvider();
            var vm = provider.GetRequiredService<MainViewModel>();
            var window = new MainWindow(vm);
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.ShutdownRequested += (_, e) => { if (!window.ExitReady) { e.Cancel = true; _ = window.ExitAsync(); } };
            ConfigureTray(desktop, window, vm);
            // Leave MainWindow unset until the lifetime's automatic Show has passed.
            // Hidden autostart still initializes the engine, status timer and tray.
            Dispatcher.UIThread.Post(async () =>
            {
                desktop.MainWindow = window;
                try
                {
                    var settings = await provider.GetRequiredService<ISettingsStore>().LoadAsync();
                    await WindowStartup.StartAsync(window, settings, desktop.Args ?? []);
                }
                catch (Exception ex)
                {
                    window.Show();
                    vm.ReportError("Не удалось выполнить автозапуск", ex);
                }
            });
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void ConfigureTray(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window, MainViewModel vm)
    {
        var tray = new TrayIcon { Icon = BrandMark.CreateWindowIcon(), ToolTipText = "Zapret Desktop" };
        var menu = new NativeMenu();
        var status = new NativeMenuItem { Header = "🔴 Статус: Остановлен", IsEnabled = false };
        var strategy = new NativeMenuItem { Header = "Выбрана: —", IsEnabled = false };
        menu.Items.Add(status);
        menu.Items.Add(strategy);
        menu.Items.Add(new NativeMenuItemSeparator());
        var start = new NativeMenuItem { Header = "Запустить" };
        start.Click += async (_, _) => await vm.StartAsync();
        var stop = new NativeMenuItem { Header = "Остановить" };
        stop.Click += async (_, _) => await vm.StopAsync();
        menu.Items.Add(start);
        menu.Items.Add(stop);
        var removeService = new NativeMenuItem { Header = "Удалить службу zapret" };
        removeService.Click += async (_, _) =>
        {
            await vm.ServiceAsync("remove");
            if (!vm.Message.StartsWith("Ошибка:", StringComparison.Ordinal)) return;
            window.Show();
            window.Activate();
        };
        menu.Items.Add(removeService);
        var choose = new NativeMenuItem { Header = "Сменить стратегию" };
        var choices = new NativeMenu();
        var strategyChoices = new List<(ZapretStrategy Strategy, NativeMenuItem Item)>();
        choose.Menu = choices;
        menu.Items.Add(choose);
        menu.Items.Add(new NativeMenuItemSeparator());
        var open = new NativeMenuItem { Header = "Открыть" };
        open.Click += (_, _) => { window.Show(); window.Activate(); };
        menu.Items.Add(open);
        var exit = new NativeMenuItem { Header = "Выход из приложения" };
        exit.Click += async (_, _) => await window.ExitAsync();
        menu.Items.Add(exit);
        TelegramProxyTrayMenu? proxyMenu = null;
        if (vm.TelegramProxy is { } proxy)
        {
            proxyMenu = new TelegramProxyTrayMenu(proxy, window.OpenTelegramProxy,
                uri => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }));
            menu.Items.Insert(menu.Items.Count - 1, new NativeMenuItem { Header = "Telegram прокси", Menu = proxyMenu.Menu });
        }
        tray.Menu = menu;
        tray.Clicked += (_, _) => { window.Show(); window.Activate(); };
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        desktop.Exit += (_, _) =>
        {
            proxyMenu?.Dispose();
            tray.IsVisible = false;
            tray.Dispose();
        };

        void UpdateTray()
        {
            var state = vm.Status?.State ?? ZapretRunState.Stopped;
            var indicator = state switch
            {
                ZapretRunState.Running or ZapretRunState.ServiceRunning => "🟢",
                ZapretRunState.External => "🟠",
                _ => "🔴"
            };
            status.Header = $"{indicator} Статус: {vm.StatusText}";
            strategy.Header = "Выбрана: " + vm.SelectedStrategyName;
            choose.Header = "Сменить стратегию: " + vm.SelectedStrategyName;
            tray.ToolTipText = $"{indicator} Zapret Desktop · {vm.StatusText}";
            start.IsEnabled = !vm.Busy && vm.Status?.CanStart == true && vm.SelectedStrategy is not null;
            stop.IsEnabled = !vm.Busy && (state is ZapretRunState.Running or ZapretRunState.ServiceRunning);
            removeService.IsEnabled = !vm.Busy && vm.Status?.ServiceStatus is not null and not "NotInstalled";
            foreach (var (item, choice) in strategyChoices)
                choice.IsChecked = item.Id == vm.SelectedStrategy?.Id;
        }

        vm.PropertyChanged += (_, _) => Dispatcher.UIThread.Post(UpdateTray);

        void AddStrategyChoice(ZapretStrategy item)
        {
            if (strategyChoices.Any(x => x.Strategy.Id == item.Id)) return;
            var choice = new NativeMenuItem
            {
                Header = item.DisplayName,
                ToggleType = MenuItemToggleType.Radio
            };
            choice.Click += async (_, _) => await vm.SelectAsync(item);
            choices.Items.Add(choice);
            strategyChoices.Add((item, choice));
        }

        foreach (var item in vm.Strategies) AddStrategyChoice(item);
        vm.Strategies.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                choices = new NativeMenu();
                choose.Menu = choices;
                strategyChoices.Clear();
                foreach (var item in vm.Strategies) AddStrategyChoice(item);
            }
            else
            {
                if (e.OldItems is not null)
                {
                    foreach (ZapretStrategy item in e.OldItems)
                    {
                        var existing = strategyChoices.FirstOrDefault(x => x.Strategy.Id == item.Id);
                        if (existing.Item is null) continue;
                        choices.Items.Remove(existing.Item);
                        strategyChoices.Remove(existing);
                    }
                }
                if (e.NewItems is not null)
                    foreach (ZapretStrategy item in e.NewItems) AddStrategyChoice(item);
            }
            UpdateTray();
        };
        UpdateTray();
    }

    private static string FindDistribution()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "zapret");
            if (File.Exists(Path.Combine(candidate, "service.bat"))) return candidate;
            dir = dir.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "zapret");
    }
}
