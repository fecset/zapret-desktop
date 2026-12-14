using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Zapret.Core;

namespace Zapret.Desktop;

public sealed partial class TelegramProxyView : UserControl
{
    private readonly MainWindow owner;
    private readonly MainViewModel rootVm;
    private bool formDirty;
    private bool suppressingDirty;

    public TelegramProxyView()
    {
        owner = null!;
        rootVm = null!;
        InitializeComponent();
    }

    public TelegramProxyView(MainWindow owner, MainViewModel rootVm)
    {
        this.owner = owner;
        this.rootVm = rootVm;
        InitializeComponent();
        DataContext = rootVm;

        LoadDraftIntoControls();
        HookDirtyTracking();
        RefreshFromProxy();

        if (rootVm.TelegramProxy is { } proxy)
        {
            proxy.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TelegramProxyViewModel.Draft) && !formDirty)
                    LoadDraftIntoControls();
            };
        }
    }

    internal void RefreshFromProxy()
    {
        if (rootVm.TelegramProxy is not { } proxy) return;
        var s = proxy.Snapshot;
        var colorToken = s.State switch
        {
            TelegramProxyState.Running => "Engineering.good",
            TelegramProxyState.Error => "Engineering.bad",
            TelegramProxyState.Starting or TelegramProxyState.Stopping => "Engineering.info",
            _ => "Engineering.secondary"
        };
        var bgToken = s.State switch
        {
            TelegramProxyState.Running => "Engineering.goodBg",
            TelegramProxyState.Error => "Engineering.badBg",
            TelegramProxyState.Starting or TelegramProxyState.Stopping => "Engineering.infoBg",
            _ => "Engineering.active"
        };

        TelegramStatusText.Text = proxy.StatusText.ToUpperInvariant();
        TelegramStatusText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(colorToken);
        TelegramStatusDot[!Border.BackgroundProperty] = new DynamicResourceExtension(colorToken);
        TelegramStatusPill[!Border.BackgroundProperty] = new DynamicResourceExtension(bgToken);

        TelegramEndpointText.Text = proxy.Address + (s.StartedAt is { } at ? " · запущен " + at.ToLocalTime().ToString("g") : "");
        TelegramTrafficText.Text = proxy.TrafficStatus;

        var stopping = proxy.CanConnect || proxy.Stopping;
        TelegramToggleButton.Content = proxy.Stopping ? "Останавливается…"
            : proxy.Starting ? "Запускается…"
            : stopping ? "Остановить прокси" : "Запустить прокси";
        TelegramToggleButton.IsEnabled = proxy.CanStart || proxy.CanStop;
        TelegramToggleButton.IsBusy = proxy.ChangingRunState;
        TelegramToggleButton.Classes.Remove("primary");
        TelegramToggleButton.Classes.Remove("danger");
        TelegramToggleButton.Classes.Add(stopping ? "danger" : "primary");

        TelegramProgressBar.IsVisible = proxy.Busy || s.State is TelegramProxyState.Starting or TelegramProxyState.Stopping;

        var error = proxy.Error ?? s.LastError ?? "";
        TelegramErrorText.Text = error;
        TelegramErrorText.IsVisible = error.Length > 0;

        TelegramAddressText.Text = "Сервер: 127.0.0.1 · порт: " + (proxy.CanConnect ? s.Port : proxy.Draft.Port);
        TelegramKeyBox.Text = proxy.DisplayKey;
        TelegramOpenButton.IsEnabled = proxy.CanConnect;

        TelegramStatisticsText.Text =
            $"Соединения: {s.ActiveConnections} · всего: {s.TotalConnections}\n" +
            $"Передано: {ByteCountConverter.Format(s.BytesSent)} · получено: {ByteCountConverter.Format(s.BytesReceived)}\n" +
            $"Маршрут: {(string.IsNullOrEmpty(s.Routes) ? "—" : s.Routes)}\n" +
            $"Сбои соединений: {s.ConnectionErrors} · отклонено клиентов: {s.RejectedConnections}";

        TelegramLastIssueText.IsVisible = s.LastConnectionError is not null;
        TelegramLastIssueText.Text = s.LastConnectionError is null
            ? ""
            : $"Последняя проблема соединения ({s.LastConnectionErrorAt?.ToLocalTime():HH:mm:ss}):\n{s.LastConnectionError}";

        TelegramSaveButton.IsEnabled = TelegramRegenerateButton.IsEnabled = !proxy.Busy && (proxy.CanStart || proxy.CanStop);
    }

    private void LoadDraftIntoControls()
    {
        if (rootVm.TelegramProxy is not { } proxy) return;
        suppressingDirty = true;
        try
        {
            PortBox.Text = proxy.Draft.Port.ToString();
            AutoStartCheck.IsChecked = proxy.Draft.AutoStart;
            VerboseCheck.IsChecked = proxy.Draft.VerboseLogging;
            CfProxyCheck.IsChecked = proxy.Draft.CfProxy;
            Http2MediaCheck.IsChecked = proxy.Draft.Http2Media;
            DirectTcpCheck.IsChecked = proxy.Draft.DirectTcp;
            DcOverridesBox.Text = string.Join(Environment.NewLine, proxy.Draft.DcOverrides.Select(x => $"{x.Key}:{x.Value}"));
            CfDomainsBox.Text = string.Join(", ", proxy.Draft.CfDomains);
            WorkerDomainsBox.Text = string.Join(", ", proxy.Draft.WorkerDomains);
        }
        finally
        {
            suppressingDirty = false;
        }
    }

    private void HookDirtyTracking()
    {
        void MarkDirty() { if (!suppressingDirty) formDirty = true; }
        PortBox.TextChanged += (_, _) => MarkDirty();
        DcOverridesBox.TextChanged += (_, _) => MarkDirty();
        CfDomainsBox.TextChanged += (_, _) => MarkDirty();
        WorkerDomainsBox.TextChanged += (_, _) => MarkDirty();
        AutoStartCheck.IsCheckedChanged += (_, _) => MarkDirty();
        VerboseCheck.IsCheckedChanged += (_, _) => MarkDirty();
        CfProxyCheck.IsCheckedChanged += (_, _) => MarkDirty();
        Http2MediaCheck.IsCheckedChanged += (_, _) => MarkDirty();
        DirectTcpCheck.IsCheckedChanged += (_, _) => MarkDirty();
    }

    private async void OnToggleClick(object? sender, RoutedEventArgs e)
    {
        if (rootVm.TelegramProxy is not { } proxy) return;
        if (proxy.CanStop) await proxy.StopAsync();
        else await proxy.StartAsync();
    }

    private async void OnRegenerateKeyClick(object? sender, RoutedEventArgs e)
    {
        if (rootVm.TelegramProxy is not { } proxy) return;
        TelegramRegenerateButton.IsBusy = true;
        try
        {
            await proxy.RegenerateSecretAsync();
            TelegramKeyNoticeText.Text = proxy.Error is null ? "Ключ обновлён. Подключите Telegram заново." : "";
            TelegramKeyNoticeText.IsVisible = proxy.Error is null;
        }
        finally
        {
            TelegramRegenerateButton.IsBusy = false;
            RefreshFromProxy();
        }
    }

    private void OnOpenInTelegramClick(object? sender, RoutedEventArgs e)
    {
        if (rootVm.TelegramProxy is not { } proxy) return;
        proxy.OpenInTelegram(uri => owner.OpenExternalUri(uri, "Не удалось открыть Telegram"));
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (rootVm.TelegramProxy is not { } proxy) return;
        try
        {
            if (!int.TryParse(PortBox.Text, out var number))
                throw new ArgumentException("Введите целое число для порта.");
            var overrides = new Dictionary<int, string>();
            foreach (var item in (DcOverridesBox.Text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var pair = item.Split(':');
                if (pair.Length != 2 || !int.TryParse(pair[0], out var id))
                    throw new ArgumentException("Укажите номер датацентра и IPv4: номер:IP.");
                if (!overrides.TryAdd(id, pair[1].Trim()))
                    throw new ArgumentException("Укажите один адрес для каждого датацентра.");
            }
            TelegramSaveButton.IsBusy = true;
            await proxy.SaveAsync(proxy.Draft with
            {
                Port = number,
                AutoStart = AutoStartCheck.IsChecked == true,
                VerboseLogging = VerboseCheck.IsChecked == true,
                CfProxy = CfProxyCheck.IsChecked == true,
                Http2Media = Http2MediaCheck.IsChecked == true,
                DirectTcp = DirectTcpCheck.IsChecked == true,
                DcOverrides = overrides,
                CfDomains = Split(CfDomainsBox.Text),
                WorkerDomains = Split(WorkerDomainsBox.Text)
            });
            formDirty = false;
            TelegramLocalErrorText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(
                proxy.Error is null ? "Engineering.secondary" : "Engineering.bad");
            TelegramLocalErrorText.Text = proxy.Error ?? (proxy.CanConnect
                ? "Сохранено. Перезапустите прокси, чтобы применить настройки."
                : "Настройки сохранены.");
        }
        catch (ArgumentException ex)
        {
            TelegramLocalErrorText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Engineering.bad");
            TelegramLocalErrorText.Text = ex.Message;
        }
        finally
        {
            TelegramSaveButton.IsBusy = false;
            RefreshFromProxy();
        }
    }

    private static string[] Split(string? value) =>
        (value ?? "").Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
