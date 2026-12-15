using System.Diagnostics;
using System.Text.RegularExpressions;
using PhoneRemote.Tools;

namespace PhoneRemote.Tunnel;

/// <summary>Starting: asking Cloudflare for an address. Publishing: address given, not reachable yet.
/// Ready: checked from the outside, the link works. Error: down, a new attempt is scheduled.</summary>
public enum TunnelState { Starting, Publishing, Ready, Error }

/// <summary>
/// Runs a free Cloudflare "quick tunnel" (no account) that exposes the local server at a
/// random https://*.trycloudflare.com address. A new address is created on every start.
/// The address is only shown (Ready) once it answers from the outside: Cloudflare may take minutes to
/// publish its DNS record. While Ready, it is checked every minute and replaced if it stopped working.
/// If the tunnel stops or never comes up, it is restarted on its own after 5 s, 15 s, then every 60 s,
/// and right away when the PC wakes up from sleep with the tunnel down.
/// </summary>
public sealed partial class CloudflareTunnel : IDisposable
{
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];
    /// <summary>Longest wait for Cloudflare to publish an address before asking for a new one.</summary>
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan HealthEvery = TimeSpan.FromSeconds(60);
    private const int HealthFailuresBeforeRestart = 3;

    private readonly int _port;
    private readonly object _gate = new();
    private Process? _process;
    private volatile bool _disposed;
    private int _generation;
    private int _failures;

    public TunnelState State { get; private set; } = TunnelState.Starting;
    /// <summary>The working public address, only while Ready.</summary>
    public string? PublicUrl { get; private set; }
    /// <summary>The address Cloudflare gave, while it is being published.</summary>
    public string? PendingUrl { get; private set; }
    public DateTime? PublishingSince { get; private set; }
    public string? Error { get; private set; }
    private CancellationTokenSource? _watch;
    private int _errLines;

    public event Action? Changed;

    public CloudflareTunnel(int port)
    {
        _port = port;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume || _disposed) return;
        // A running tunnel reconnects by itself (and keeps its address; the health check replaces it if not);
        // only a dead one is restarted.
        if (State == TunnelState.Error)
        {
            Log.Write("Sortie de veille : tunnel relancé");
            _failures = 0;
            Task.Run(Start);
        }
    }

    [GeneratedRegex(@"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    public static string? FindExecutable() => PhoneRemote.Tools.BundledTools.Find("cloudflared.exe", Path.Combine("tools", "cloudflared.exe"));

    public void Start()
    {
        lock (_gate) StartLocked();
    }

    private void StartLocked()
    {
        if (_disposed) return;
        Stop();
        int generation = ++_generation;
        _errLines = 0;
        Set(TunnelState.Starting, null, null);
        Log.Write("Tunnel : démarrage");

        var exe = FindExecutable();
        if (exe == null)
        {
            Fail("cloudflared.exe est introuvable.", retry: false);
            return;
        }

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var arg in new[] { "tunnel", "--no-autoupdate", "--url", $"http://127.0.0.1:{_port}" })
            psi.ArgumentList.Add(arg);

        try
        {
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => OnLine(generation, e.Data);
            p.ErrorDataReceived += (_, e) => OnLine(generation, e.Data);
            p.Exited += (_, _) => OnExited(generation);
            p.Start();
            PhoneRemote.Tools.ChildProcessJob.Attach(p);
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();
            _process = p;
            _ = TimeoutAsync(generation);
        }
        catch (Exception ex)
        {
            Fail("Impossible de lancer cloudflared : " + ex.Message, retry: true);
        }
    }

    /// <summary>Shows the error and, unless it can't help, schedules a new attempt.</summary>
    private void Fail(string error, bool retry)
    {
        Log.Write("Tunnel : " + error);
        if (!retry || _disposed)
        {
            Set(TunnelState.Error, null, error);
            return;
        }
        var delay = RetryDelays[Math.Min(_failures, RetryDelays.Length - 1)];
        _failures++;
        int generation = _generation;
        Set(TunnelState.Error, null, $"{error} Nouvel essai dans {delay.TotalSeconds:0} s…");
        _ = Task.Run(async () =>
        {
            await Task.Delay(delay);
            lock (_gate)
            {
                // nothing else happened meanwhile (manual retry, stop, closing)
                if (!_disposed && generation == _generation && State == TunnelState.Error) StartLocked();
            }
        });
    }

    private async Task TimeoutAsync(int generation)
    {
        await Task.Delay(TimeSpan.FromSeconds(40));
        lock (_gate)
        {
            if (generation == _generation && State == TunnelState.Starting)
            {
                Stop();
                Fail("Cloudflare ne répond pas. Vérifie ta connexion Internet.", retry: true);
            }
        }
    }

    private void OnLine(int generation, string? line)
    {
        if (line == null || generation != _generation) return;
        if ((line.Contains(" ERR ") || line.Contains("failed")) && Interlocked.Increment(ref _errLines) <= 20)
            Log.Write("cloudflared : " + (line.Length > 240 ? line[..240] : line));
        if (line.Contains("status 429"))
        {
            lock (_gate)
            {
                if (generation != _generation) return;
                _failures = Math.Max(_failures, RetryDelays.Length - 1); // wait the longest delay
                Stop();
                Fail("Cloudflare limite la création de liens pour le moment.", retry: true);
            }
            return;
        }
        if (State != TunnelState.Starting) return;
        var m = UrlRegex().Match(line);
        if (m.Success && !m.Value.StartsWith("https://api.", StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate)
            {
                if (generation != _generation || State != TunnelState.Starting) return;
                Log.Write("Tunnel : adresse reçue, publication en cours");
                PendingUrl = m.Value;
                PublishingSince = DateTime.Now;
                Set(TunnelState.Publishing, null, null);
                var cts = new CancellationTokenSource();
                _watch = cts;
                _ = Task.Run(() => WatchAsync(generation, m.Value, cts.Token));
            }
        }
    }

    /// <summary>Waits until the address answers from the outside, then keeps checking it.</summary>
    private async Task WatchAsync(int generation, string url, CancellationToken ct)
    {
        var host = new Uri(url).Host;
        var started = DateTime.UtcNow;
        try
        {
            // 1. publication: every 3 s, then every 6 s after the first minute
            while (true)
            {
                var r = await TunnelProbe.CheckAsync(host, ct);
                if (r == TunnelProbe.Result.Reachable) break;
                if (DateTime.UtcNow - started > PublishTimeout)
                {
                    lock (_gate)
                    {
                        if (generation != _generation) return;
                        Stop();
                        Fail("Cloudflare n'a pas publié le lien à temps.", retry: true);
                    }
                    return;
                }
                await Task.Delay(DateTime.UtcNow - started < TimeSpan.FromMinutes(1) ? 3000 : 6000, ct);
            }
            lock (_gate)
            {
                if (generation != _generation) return;
                _failures = 0;
                Log.Write($"Tunnel prêt (joignable après {(DateTime.UtcNow - started).TotalSeconds:0} s)");
                PendingUrl = null;
                Set(TunnelState.Ready, url, null);
            }

            // 2. health: an address that stops answering is replaced by a new one
            int misses = 0;
            while (true)
            {
                await Task.Delay(HealthEvery, ct);
                var r = await TunnelProbe.CheckAsync(host, ct);
                if (r == TunnelProbe.Result.Reachable) { misses = 0; continue; }
                if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()) continue;
                if (++misses < HealthFailuresBeforeRestart) continue;
                lock (_gate)
                {
                    if (generation != _generation) return;
                    Log.Write("Tunnel : l'adresse ne répond plus, nouveau lien");
                    _failures = 0;
                    StartLocked();
                }
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error("Tunnel (vérification)", ex); }
    }

    private void OnExited(int generation)
    {
        lock (_gate)
        {
            if (_disposed || generation != _generation) return;
            _watch?.Cancel();
            _watch = null;
            Fail("Le tunnel s'est arrêté.", retry: true);
        }
    }

    private void Set(TunnelState state, string? url, string? error)
    {
        if (state != TunnelState.Publishing) { PendingUrl = null; PublishingSince = null; }
        State = state;
        PublicUrl = url;
        Error = error;
        Changed?.Invoke();
    }

    public void Stop()
    {
        _watch?.Cancel();
        _watch = null;
        var p = _process;
        _process = null;
        _generation++;
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        p.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        lock (_gate) Stop();
    }
}
