using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using PhoneRemote.Tools;

namespace PhoneRemote.Tunnel;

/// <summary>Starting: asking Cloudflare for an address. Publishing: address given, not reachable yet.
/// Ready: checked from the outside, the link works. Error: down, a new attempt is scheduled.</summary>
public enum TunnelState { Starting, Publishing, Ready, Error }

/// <summary>
/// Runs a free Cloudflare "quick tunnel" (no account) that exposes the local server at a
/// random https://*.trycloudflare.com address.
/// Cloudflare takes minutes to publish a new address, so the tunnel is kept between launches:
/// when the app closes, cloudflared keeps running (pointing at the closed local port, so nothing answers)
/// and a hidden timer stops it after <see cref="KeepFor"/>. The next launch adopts it, listens on the
/// same port again, and the link is ready in a second.
/// The address is only shown (Ready) once it answers from the outside. While Ready, it is checked every
/// minute and replaced if it stopped working. A tunnel that stops or never comes up is restarted after
/// 5 s, 15 s, then every 60 s, and right away when the PC wakes up from sleep with the tunnel down.
/// </summary>
public sealed partial class CloudflareTunnel : IDisposable
{
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];
    /// <summary>Longest wait for Cloudflare to publish an address before asking for a new one.</summary>
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan HealthEvery = TimeSpan.FromSeconds(60);
    private const int HealthFailuresBeforeRestart = 3;
    /// <summary>How long a kept tunnel waits for the app to come back.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(4);

    private static string StateFile => Path.Combine(AppInfo.DataDir, "tunnel.json");
    private static string LogFile => Path.Combine(AppInfo.DataDir, "cloudflared.log");

    private readonly int _port;
    private readonly Func<bool> _keepOnClose;
    private readonly object _gate = new();
    private Process? _process;
    private int _metricsPort;
    private DateTime _processStartUtc;
    private volatile bool _disposed;
    private int _generation;
    private int _failures;
    private bool _triedAdopt;
    private CancellationTokenSource? _watch;

    public TunnelState State { get; private set; } = TunnelState.Starting;
    /// <summary>The working public address, only while Ready.</summary>
    public string? PublicUrl { get; private set; }
    /// <summary>The address Cloudflare gave, while it is being published.</summary>
    public string? PendingUrl { get; private set; }
    public DateTime? PublishingSince { get; private set; }
    public string? Error { get; private set; }
    /// <summary>True when this run reused the tunnel kept from the previous launch.</summary>
    public bool Reused { get; private set; }

    public event Action? Changed;

    public CloudflareTunnel(int port, Func<bool>? keepOnClose = null)
    {
        _port = port;
        _keepOnClose = keepOnClose ?? (() => false);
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

    [GeneratedRegex(@"^[a-z0-9-]+\.trycloudflare\.com$", RegexOptions.IgnoreCase)]
    private static partial Regex HostRegex();

    public static string? FindExecutable() => PhoneRemote.Tools.BundledTools.Find("cloudflared.exe", Path.Combine("tools", "cloudflared.exe"));

    public void Start()
    {
        lock (_gate)
        {
            if (!_triedAdopt)
            {
                _triedAdopt = true;
                if (TryAdoptLocked()) return;
            }
            StartLocked();
        }
    }

    // ---------- Kept tunnel (between launches) ----------

    private sealed record Kept(int Pid, long StartTicks, int Port, int MetricsPort, string Url, int ReaperPid, long ReaperStartTicks);

    private static Kept? ReadKept()
    {
        try { return File.Exists(StateFile) ? JsonSerializer.Deserialize<Kept>(File.ReadAllText(StateFile)) : null; }
        catch { return null; }
    }

    private static void DeleteKept() { try { File.Delete(StateFile); } catch { } }

    /// <summary>The process with this id, only if it is still the very one that was started then.</summary>
    private static Process? Same(int pid, long startTicks, string name)
    {
        if (pid <= 0) return null;
        try
        {
            var p = Process.GetProcessById(pid);
            if (string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(p.StartTime.ToUniversalTime().Ticks - startTicks) < TimeSpan.TicksPerSecond * 2)
                return p;
            p.Dispose();
        }
        catch { }
        return null;
    }

    /// <summary>Stops a tunnel kept by an earlier launch, and its timer. Used when it can't be reused and on uninstall.</summary>
    public static void StopKept()
    {
        var k = ReadKept();
        if (k == null) return;
        foreach (var (pid, ticks, name) in new[] { (k.ReaperPid, k.ReaperStartTicks, "cmd"), (k.Pid, k.StartTicks, "cloudflared") })
        {
            using var p = Same(pid, ticks, name);
            try { p?.Kill(entireProcessTree: true); } catch { }
        }
        DeleteKept();
    }

    private bool TryAdoptLocked()
    {
        var k = ReadKept();
        if (k == null) return false;
        // the hidden timer has no job any more once we are back
        using (var reaper = Same(k.ReaperPid, k.ReaperStartTicks, "cmd"))
            try { reaper?.Kill(entireProcessTree: true); } catch { }

        var p = Same(k.Pid, k.StartTicks, "cloudflared");
        var host = Uri.TryCreate(k.Url, UriKind.Absolute, out var u) ? u.Host : null;
        if (p == null || k.Port != _port || host == null || QuickTunnelHost(k.MetricsPort) != host)
        {
            Log.Write("Tunnel gardé : inutilisable, nouveau tunnel");
            p?.Dispose();
            StopKept();
            return false;
        }

        int generation = ++_generation;
        _process = p;
        _metricsPort = k.MetricsPort;
        _processStartUtc = new DateTime(k.StartTicks, DateTimeKind.Utc);
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => Task.Run(() => OnExited(generation));
        Reused = true;
        Log.Write("Tunnel gardé : réutilisé, même adresse");
        BeginPublishing(generation, k.Url);
        return true;
    }

    /// <summary>The address the cloudflared behind this metrics port serves, or null.</summary>
    private static string? QuickTunnelHost(int metricsPort)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var json = http.GetStringAsync($"http://127.0.0.1:{metricsPort}/quicktunnel").GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            var h = doc.RootElement.TryGetProperty("hostname", out var v) ? v.GetString() : null;
            return h != null && HostRegex().IsMatch(h) ? h : null;
        }
        catch { return null; }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    // ---------- New tunnel ----------

    private void StartLocked()
    {
        if (_disposed) return;
        Stop();
        int generation = ++_generation;
        Reused = false;
        Set(TunnelState.Starting, null, null);
        Log.Write("Tunnel : démarrage");

        var exe = FindExecutable();
        if (exe == null)
        {
            Fail("cloudflared.exe est introuvable.", retry: false);
            return;
        }

        // No pipes: cloudflared must be able to outlive the app (kept tunnel). The address is read from its
        // metrics endpoint, errors from its log file.
        _metricsPort = FreePort();
        try { File.Delete(LogFile); } catch { }
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "tunnel", "--no-autoupdate", "--metrics", $"127.0.0.1:{_metricsPort}",
                                     "--logfile", LogFile, "--url", $"http://127.0.0.1:{_port}" })
            psi.ArgumentList.Add(arg);

        try
        {
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.Exited += (_, _) => Task.Run(() => OnExited(generation));
            p.Start();
            _process = p;
            _processStartUtc = p.StartTime.ToUniversalTime();
            _ = WaitForAddressAsync(generation, _metricsPort);
        }
        catch (Exception ex)
        {
            Fail("Impossible de lancer cloudflared : " + ex.Message, retry: true);
        }
    }

    /// <summary>Polls the metrics endpoint until Cloudflare has handed out the address (40 s at most).</summary>
    private async Task WaitForAddressAsync(int generation, int metricsPort)
    {
        var until = DateTime.UtcNow.AddSeconds(40);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(500);
            if (generation != _generation || _disposed) return;
            var host = await Task.Run(() => QuickTunnelHost(metricsPort));
            if (host == null) continue;
            lock (_gate)
            {
                if (generation != _generation || State != TunnelState.Starting) return;
                Log.Write("Tunnel : adresse reçue, publication en cours");
                BeginPublishing(generation, "https://" + host);
            }
            return;
        }
        lock (_gate)
        {
            if (generation == _generation && State == TunnelState.Starting)
            {
                Stop();
                Fail("Cloudflare ne répond pas. Vérifie ta connexion Internet.", retry: true);
            }
        }
    }

    private void BeginPublishing(int generation, string url)
    {
        // Written right away: if the app crashes, the next launch finds this cloudflared (to reuse or stop it).
        WriteKept(url, null);
        PendingUrl = url;
        // counted from the tunnel's creation: a kept tunnel that was never published doesn't get a fresh 12 min
        PublishingSince = _processStartUtc.ToLocalTime();
        Set(TunnelState.Publishing, null, null);
        var cts = new CancellationTokenSource();
        _watch = cts;
        _ = Task.Run(() => WatchAsync(generation, url, cts.Token));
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

    /// <summary>Waits until the address answers from the outside, then keeps checking it.</summary>
    private async Task WatchAsync(int generation, string url, CancellationToken ct)
    {
        var host = new Uri(url).Host;
        var started = _processStartUtc;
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

    /// <summary>Always called on another thread than Process.Exited: .NET raises that event while holding a lock
    /// on the Process, which Stop() needs (Dispose) while it holds _gate. Waiting for _gate there would deadlock.</summary>
    private void OnExited(int generation)
    {
        lock (_gate)
        {
            if (_disposed || generation != _generation) return;
            _watch?.Cancel();
            _watch = null;
            var tail = ReadLogTail();
            if (tail.Contains("status 429"))
            {
                _failures = Math.Max(_failures, RetryDelays.Length - 1); // wait the longest delay
                Fail("Cloudflare limite la création de liens pour le moment.", retry: true);
                return;
            }
            foreach (var line in tail.Split('\n').Where(l => l.Contains(" ERR ") || l.Contains("failed")).TakeLast(3))
                Log.Write("cloudflared : " + (line.Length > 240 ? line[..240] : line).Trim());
            Fail("Le tunnel s'est arrêté.", retry: true);
        }
    }

    private static string ReadLogTail()
    {
        try
        {
            using var fs = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(Math.Max(0, fs.Length - 4000), SeekOrigin.Begin);
            return new StreamReader(fs).ReadToEnd();
        }
        catch { return ""; }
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
        DeleteKept();
    }

    private void WriteKept(string url, Process? reaper)
    {
        var p = _process;
        if (p == null) return;
        try
        {
            var kept = new Kept(p.Id, _processStartUtc.Ticks, _port, _metricsPort, url,
                reaper?.Id ?? 0, reaper?.StartTime.ToUniversalTime().Ticks ?? 0);
            Directory.CreateDirectory(AppInfo.DataDir);
            File.WriteAllText(StateFile, JsonSerializer.Serialize(kept));
        }
        catch (Exception ex) { Log.Error("Tunnel (état)", ex); }
    }

    /// <summary>Closing the app: keeps a working tunnel for the next launch (stopped by a timer), else stops it.</summary>
    public void Dispose()
    {
        _disposed = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        lock (_gate)
        {
            var p = _process;
            var url = PublicUrl ?? PendingUrl;
            bool keep = false;
            try { keep = _keepOnClose() && p != null && !p.HasExited && url != null; } catch { }
            if (!keep) { Stop(); return; }

            _watch?.Cancel();
            _watch = null;
            try
            {
                // Hidden timer: stops this very cloudflared (name and id must both match) after KeepFor.
                var secs = (int)KeepFor.TotalSeconds;
                var reaper = Process.Start(new ProcessStartInfo("cmd.exe",
                    $"/d /c ping -n {secs + 1} 127.0.0.1 >nul & taskkill /F /FI \"PID eq {p!.Id}\" /IM cloudflared.exe >nul")
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory });
                WriteKept(url!, reaper);
                reaper?.Dispose();
                p.Dispose();
                _process = null;
                Log.Write($"Tunnel gardé {KeepFor.TotalHours:0} h pour la prochaine ouverture");
            }
            catch (Exception ex)
            {
                Log.Error("Tunnel (garder)", ex);
                Stop();
                DeleteKept();
            }
        }
    }
}
