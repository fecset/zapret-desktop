using System.Diagnostics;
using System.Net.Security;
using Zapret.Core;

namespace Zapret.Infrastructure;

public sealed class ConnectionHealthService : IConnectionHealthService
{
    private readonly HttpClient? injectedClient;
    private readonly Func<HttpClient>? clientFactory;
    private readonly TimeSpan timeout;
    internal static readonly string[] Hosts = ["www.youtube.com", "discord.com"];

    public ConnectionHealthService() : this((TimeSpan?)null) { }

    private ConnectionHealthService(TimeSpan? timeout)
    {
        this.timeout = ValidateTimeout(timeout);
        clientFactory = () => CreateDefaultClient(this.timeout);
    }

    public ConnectionHealthService(HttpClient client, TimeSpan? timeout = null)
    {
        injectedClient = client ?? throw new ArgumentNullException(nameof(client));
        this.timeout = ValidateTimeout(timeout);
    }

    internal ConnectionHealthService(Func<HttpClient> clientFactory, TimeSpan? timeout = null)
    {
        this.clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        this.timeout = ValidateTimeout(timeout);
    }

    private static TimeSpan ValidateTimeout(TimeSpan? timeout)
    {
        var value = timeout ?? TimeSpan.FromSeconds(8);
        if (value <= TimeSpan.Zero || value > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        return value;
    }

    internal static SocketsHttpHandler CreateDefaultHandler(TimeSpan timeout) => new()
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectTimeout = timeout,
        UseCookies = false,
        SslOptions = new SslClientAuthenticationOptions
        {
            AllowTlsResume = false
        }
    };

    private static HttpClient CreateDefaultClient(TimeSpan timeout) =>
        new(CreateDefaultHandler(timeout), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

    public async Task<ConnectionHealthResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var checkedAt = DateTimeOffset.UtcNow;
        HttpClient? ownedClient = null;
        var activeClient = injectedClient ?? (ownedClient = clientFactory!());
        try
        {
            var results = await Task.WhenAll(
                CheckTargetAsync(activeClient, "YouTube", "https://www.youtube.com/", cancellationToken),
                CheckTargetAsync(activeClient, "Discord", "https://discord.com/api/v10/gateway", cancellationToken));
            return new(checkedAt, results);
        }
        finally
        {
            ownedClient?.Dispose();
        }
    }

    private async Task<ConnectionTargetResult> CheckTargetAsync(HttpClient client, string name, string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("ZapretDesktop-Connectivity/1.0");
        request.Headers.ConnectionClose = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var code = (int)response.StatusCode;
            return new(name, url, response.IsSuccessStatusCode, code, timer.Elapsed,
                response.IsSuccessStatusCode ? $"HTTPS: HTTP {code}, сертификат TLS проверен." : $"HTTPS ответил HTTP {code} ({response.ReasonPhrase}).");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(name, url, false, null, timer.Elapsed, "Превышено время ожидания HTTP/TLS.");
        }
        catch (HttpRequestException ex)
        {
            return new(name, url, false, null, timer.Elapsed, "Ошибка HTTP/TLS: " + ex.Message);
        }
    }
}
