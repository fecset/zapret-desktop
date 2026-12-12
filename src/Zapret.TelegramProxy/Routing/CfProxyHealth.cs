namespace Zapret.TelegramProxy.Routing;

// Mirrors the CF health tracking added in Flowseal/tg-ws-proxy v1.12.0:
// a timeout quarantines only the failed (host, TLS/plain) mode, while a
// successful plaintext connection becomes the preferred mode for new attempts.
internal sealed class CfProxyHealth
{
    private readonly object sync = new();
    private readonly Dictionary<(string Host, bool Secure), DateTimeOffset> cooldown = new();
    private readonly TimeSpan cooldownPeriod;
    private int tlsSuccesses, plainSuccesses;

    internal CfProxyHealth(TimeSpan? cooldownPeriod = null) =>
        this.cooldownPeriod = cooldownPeriod ?? TimeSpan.FromSeconds(30);

    internal bool PrefersTls { get { lock (sync) return tlsSuccesses >= plainSuccesses; } }
    internal int TlsSuccesses { get { lock (sync) return tlsSuccesses; } }
    internal int PlainSuccesses { get { lock (sync) return plainSuccesses; } }

    internal bool IsCoolingDown(string host, bool secure, DateTimeOffset now)
    {
        lock (sync)
        {
            if (!cooldown.TryGetValue((host, secure), out var until)) return false;
            if (now < until) return true;
            cooldown.Remove((host, secure));
            return false;
        }
    }

    internal void MarkTimeout(string host, bool secure, DateTimeOffset now)
    {
        lock (sync)
        {
            foreach (var key in cooldown.Where(x => x.Value + cooldownPeriod <= now).Select(x => x.Key).ToArray())
                cooldown.Remove(key);
            cooldown[(host, secure)] = now + cooldownPeriod;
        }
    }

    internal void MarkSuccess(string host, bool secure)
    {
        lock (sync)
        {
            if (secure) tlsSuccesses++; else plainSuccesses++;
            cooldown.Remove((host, secure));
        }
    }

    internal void Reset()
    {
        lock (sync) { cooldown.Clear(); tlsSuccesses = 0; plainSuccesses = 0; }
    }
}
