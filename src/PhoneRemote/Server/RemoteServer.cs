using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using PhoneRemote.Tools;

namespace PhoneRemote.Server;

/// <summary>
/// Local web server (127.0.0.1 only) that the Cloudflare tunnel forwards to.
/// Serves the viewer page (iPhone or PC) under the secret token and runs the control WebSocket.
/// </summary>
public sealed class RemoteServer : IAsyncDisposable
{
    private const string CookieName = "vision_session";

    private readonly SessionManager _session;
    private readonly HostServices _host;
    private readonly IFileProvider _phoneFiles;
    private WebApplication? _app;
    private ViewerConnection? _current;

    public int Port { get; private set; }

    /// <summary>The viewer driving the PC right now, if any.</summary>
    public ViewerConnection? Current => _current;

    public RemoteServer(SessionManager session, HostServices host)
    {
        _session = session;
        _host = host;
        _phoneFiles = new ManifestEmbeddedFileProvider(typeof(RemoteServer).Assembly, "wwwroot/client");
        _session.SessionRevoked += () => _current?.Close(4001, "revoked");
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Log.Write("Écrans modifiés : capture relancée");
        _current?.DisplayChanged();
    }

    /// <summary>Releases every key and button the viewer may still hold (crash, viewer gone).</summary>
    public void ReleaseInput() => _host.ReleaseInput();

    /// <param name="preferredPort">Port to listen on (0 = any). Taken by someone else → any free port.</param>
    public async Task StartAsync(int preferredPort = 0)
    {
        if (preferredPort > 0)
        {
            try { await StartOnAsync(preferredPort); return; }
            catch (IOException) { Log.Write($"Port {preferredPort} occupé : autre port"); }
            catch (Microsoft.AspNetCore.Connections.AddressInUseException) { Log.Write($"Port {preferredPort} occupé : autre port"); }
        }
        await StartOnAsync(0);
    }

    private async Task StartOnAsync(int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, port));
        builder.Logging.ClearProviders();
        var app = builder.Build();

        // Pings answered by the browser itself: a connection whose phone vanished is cut after 15 s even if
        // the page stopped talking (the page's own pings are watched in PhoneConnection, 10 s).
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(5), KeepAliveTimeout = TimeSpan.FromSeconds(15) });
        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h["X-Frame-Options"] = "DENY";
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            // the viewer page only ever talks to this server: its own scripts, styles and fonts, its WebSocket,
            // blob/data URLs for the pictures it builds, and the WebRTC link (no CSP directive governs that)
            h["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self'; img-src 'self' data: blob:; media-src 'self' blob: mediastream:; connect-src 'self' ws: wss:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            await next();
        });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = _phoneFiles, RequestPath = "/client" });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = _phoneFiles, RequestPath = "/phone" }); // 1.4 bookmarks
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new ManifestEmbeddedFileProvider(typeof(RemoteServer).Assembly, "wwwroot/ds"),
            RequestPath = "/ds",
        });

        // Answered through the tunnel to prove the public address really reaches this PC (see TunnelProbe).
        app.MapGet(Tunnel.TunnelProbe.PingPath, (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Text(Tunnel.TunnelProbe.Secret);
        });

        app.MapGet("/s/{token}", (HttpContext ctx, string token) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!_session.IsToken(token)) return ServeFile(ctx, "expired.html", StatusCodes.Status404NotFound);
            return ServeFile(ctx, "index.html", StatusCodes.Status200OK);
        });

        app.MapGet("/s/{token}/me", (HttpContext ctx, string token) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!_session.IsToken(token)) return Results.NotFound();
            return Results.Json(new MeResponse(_session.IsSession(ctx.Request.Cookies[CookieName])), AppJson.Default.MeResponse);
        });

        app.MapPost("/s/{token}/pin", async (HttpContext ctx, string token) =>
        {
            if (!_session.IsToken(token)) return Results.NotFound();
            PinRequest? req = null;
            try { req = await JsonSerializer.DeserializeAsync(ctx.Request.Body, AppJson.Default.PinRequest); }
            catch (JsonException) { }
            return await Open(ctx, token, _session.TryPin(req?.Pin ?? "", out var sessionId), sessionId);
        });

        // QR code : la clé à usage unique du QR remplace le code (connexion sans rien taper)
        app.MapPost("/s/{token}/qr", async (HttpContext ctx, string token) =>
        {
            if (!_session.IsToken(token)) return Results.NotFound();
            QrRequest? req = null;
            try { req = await JsonSerializer.DeserializeAsync(ctx.Request.Body, AppJson.Default.QrRequest); }
            catch (JsonException) { }
            return await Open(ctx, token, _session.TryQrKey(req?.Key ?? "", out var sessionId), sessionId);
        });

        app.Map("/s/{token}/ws", async (HttpContext ctx, string token) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || !_session.IsToken(token) ||
                !_session.IsSession(ctx.Request.Cookies[CookieName]) || !SameOrigin(ctx.Request))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await RunConnection(ws, ctx.Request.Headers.UserAgent.ToString(), ctx.RequestAborted);
        });

        app.MapFallback((HttpContext ctx) => ServeFile(ctx, "expired.html", StatusCodes.Status404NotFound));

        await app.StartAsync();
        _app = app;
        Port = new Uri(app.Urls.First()).Port;
    }

    /// <summary>After a PIN or a QR key: sets the session cookie when it is right, otherwise slows down guessing.</summary>
    private async Task<IResult> Open(HttpContext ctx, string token, PinResult result, string? sessionId)
    {
        if (result == PinResult.Ok)
        {
            ctx.Response.Cookies.Append(CookieName, sessionId!, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = ctx.Request.Headers["X-Forwarded-Proto"] == "https",
                Path = "/s/" + token,
                IsEssential = true,
            });
        }
        else
        {
            await Task.Delay(600); // slow down guessing
        }
        int left = Math.Max(0, SessionManager.MaxAttempts - _session.FailedAttempts);
        return Results.Json(new PinResponse(result.ToString().ToLowerInvariant(), left), AppJson.Default.PinResponse);
    }

    private IResult ServeFile(HttpContext ctx, string name, int status)
    {
        var file = _phoneFiles.GetFileInfo(name);
        using var stream = file.CreateReadStream();
        using var reader = new StreamReader(stream);
        return Results.Content(reader.ReadToEnd(), "text/html; charset=utf-8", Encoding.UTF8, status);
    }

    /// <summary>Rejects WebSocket connections opened by another site (cross-site WebSocket hijacking).</summary>
    private static bool SameOrigin(HttpRequest req)
    {
        var origin = req.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return false;
        return Uri.TryCreate(origin, UriKind.Absolute, out var o) &&
               string.Equals(o.Authority, req.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    private async Task RunConnection(WebSocket ws, string userAgent, CancellationToken aborted)
    {
        var conn = new ViewerConnection(ws, _host, DeviceName(userAgent));
        var previous = Interlocked.Exchange(ref _current, conn);
        if (previous != null)
        {
            // the old connection stops driving the PC right away; whatever it held is let go
            previous.Close(4002, "replaced");
            ReleaseInput();
        }
        _session.SetConnected(true, DeviceName(userAgent));
        Log.Write($"Téléphone connecté ({DeviceName(userAgent)})");
        try
        {
            await conn.RunAsync(aborted);
        }
        catch (Exception ex)
        {
            Log.Error("connexion", ex);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _current, null, conn) == conn)
            {
                ReleaseInput();
                if (_session.PhoneConnected) _session.SetConnected(false);
                Log.Write("Téléphone déconnecté");
            }
        }
    }

    private static string DeviceName(string ua) =>
        ua.Contains("iPhone") ? "iPhone" :
        ua.Contains("iPad") ? "iPad" :
        ua.Contains("Android") ? "Android" : "Navigateur";

    public async ValueTask DisposeAsync()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _current?.Close(1001, "closing");
        if (_app != null)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _app.StopAsync(cts.Token);
            await _app.DisposeAsync();
        }
    }
}

public sealed record PinRequest(string? Pin);
public sealed record QrRequest(string? Key);
public sealed record PinResponse(string Result, int AttemptsLeft);
public sealed record MeResponse(bool Authed);

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(PinRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(QrRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(PinResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(MeResponse))]
internal partial class AppJson : System.Text.Json.Serialization.JsonSerializerContext;
