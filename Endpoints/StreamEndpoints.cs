using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.Extensions.Options;
using emulation_station.Auth;
using emulation_station.Options;
using emulation_station.Services;
using emulation_station.Storage;

namespace emulation_station.Endpoints;

/// <summary>
/// Stream session control for emulation-station-ui: start/stop sessions, list and poll
/// them, send session commands (e.g. Sunshine pairing PINs), and keep sessions alive
/// (ping). Sessions are keyed by session id — a game may have several sessions.
/// In JWT mode, a user may only control sessions for games they can access.
/// </summary>
public static class StreamEndpoints
{
    /// <summary>Maps the /api/stream routes: start/stop/list/get sessions, commands, ping, and the WebSocket proxy.</summary>
    public static IEndpointRouteBuilder MapStreamEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/stream").WithTags("Stream");

        group.MapPost("/", StartAsync);
        group.MapGet("/", ListAsync);
        group.MapGet("/{sessionId}", GetAsync);
        group.MapPost("/{sessionId}/stop", StopAsync);
        group.MapPost("/{sessionId}/command", CommandAsync);
        group.MapPost("/{sessionId}/ping", PingAsync);
        // AllowAnonymous: browsers can't send a bearer header on a WebSocket upgrade, so
        // the handler does the per-session access check itself (404 on failure).
        group.MapGet("/{sessionId}/ws/{outputId}", WebSocketProxyAsync).AllowAnonymous();

        return app;
    }

    /// <summary>Request body of POST /api/stream.</summary>
    public sealed record StartStreamRequest(string GameId);

    /// <summary>API view of a <see cref="StreamOutput"/>.</summary>
    public sealed record StreamOutputDto(
        string Id,
        string DisplayName,
        IReadOnlyDictionary<string, string> ConnectionInfo,
        bool RequiresPinPairing);

    /// <summary>API view of a <see cref="StreamSession"/>.</summary>
    public sealed record StreamStatusDto(
        string Id,
        string GameId,
        string GameName,
        string Status,
        DateTimeOffset StartedAt,
        IReadOnlyList<StreamOutputDto> Outputs,
        bool EmulationSupported);

    private static async Task<IResult> StartAsync(
        StartStreamRequest request,
        HttpContext httpContext,
        IEmulationBackend backend,
        IPackageStore store,
        IOptions<AuthOptions> authOptions,
        CancellationToken ct)
    {
        var package = store.GetPackage(request.GameId);
        if (package is null || !CanAccess(authOptions.Value, httpContext.User, package))
        {
            return Results.NotFound(new { message = $"Game '{request.GameId}' not found." });
        }

        if (!backend.IsSupported)
        {
            return Results.Json(
                new { message = "Emulation is not supported on this station." },
                statusCode: StatusCodes.Status501NotImplemented);
        }

        var session = await backend.StartSessionAsync(request.GameId, package, ct);
        if (session is null)
        {
            return Results.Json(
                new { message = $"Cannot start session: package state is '{package.State}'." },
                statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(ToDto(session, backend.IsSupported));
    }

    private static IResult ListAsync(
        string? gameId,
        HttpContext httpContext,
        IEmulationBackend backend,
        IPackageStore store,
        IOptions<AuthOptions> authOptions)
    {
        var sessions = backend.ListSessions();
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            sessions = sessions.Where(s => s.GameId == gameId).ToList();
        }

        var dtos = new List<StreamStatusDto>();
        foreach (var session in sessions)
        {
            // Don't reveal sessions for games the user can't access.
            if (!CanAccessSession(authOptions.Value, httpContext.User, store, session))
            {
                continue;
            }

            dtos.Add(ToDto(session, backend.IsSupported));
        }

        return Results.Ok(dtos);
    }

    private static IResult GetAsync(
        string sessionId,
        HttpContext httpContext,
        IEmulationBackend backend,
        IPackageStore store,
        IOptions<AuthOptions> authOptions)
    {
        var session = backend.GetSession(sessionId);
        if (session is null || !CanAccessSession(authOptions.Value, httpContext.User, store, session))
        {
            return Results.NotFound(new { message = $"Session '{sessionId}' not found." });
        }

        return Results.Ok(ToDto(session, backend.IsSupported));
    }

    private static async Task<IResult> StopAsync(
        string sessionId,
        HttpContext httpContext,
        IEmulationBackend backend,
        IPackageStore store,
        IOptions<AuthOptions> authOptions,
        CancellationToken ct)
    {
        var session = backend.GetSession(sessionId);
        if (session is null || !CanAccessSession(authOptions.Value, httpContext.User, store, session))
        {
            return Results.NotFound(new { message = $"Session '{sessionId}' not found." });
        }

        var stopped = await backend.StopSessionAsync(sessionId, ct);
        if (!stopped)
        {
            return Results.NotFound(new { message = $"Session '{sessionId}' not found." });
        }

        return Results.Ok(new { message = "Session stopped." });
    }

    private static async Task<IResult> CommandAsync(
        string sessionId,
        HttpContext httpContext,
        IEmulationBackend backend,
        IPackageStore store,
        IOptions<AuthOptions> authOptions,
        CancellationToken ct)
    {
        var session = backend.GetSession(sessionId);
        if (session is null || !CanAccessSession(authOptions.Value, httpContext.User, store, session))
        {
            return Results.NotFound(new { message = $"Session '{sessionId}' not found." });
        }

        // The command is opaque JSON: read raw and forwarded verbatim.
        using var reader = new StreamReader(httpContext.Request.Body);
        var command = await reader.ReadToEndAsync(ct);

        var response = await backend.SendSessionCommandAsync(sessionId, command, ct);
        if (response is null)
        {
            return Results.NotFound(new { message = $"Session '{sessionId}' not found." });
        }

        // Results.Content (not Results.Json): the body must reach the client verbatim.
        return Results.Content(response, "application/json");
    }

    private static IResult PingAsync(
        string sessionId,
        HttpContext httpContext,
        IEmulationBackend backend,
        IPackageStore store,
        IOptions<AuthOptions> authOptions)
    {
        var session = backend.GetSession(sessionId);
        if (session is null || !CanAccessSession(authOptions.Value, httpContext.User, store, session))
        {
            // The 404 is the browser's "session ended" signal — its ping loop stops.
            return Results.NotFound(new { message = $"Session '{sessionId}' not found." });
        }

        session.LastSeenAt = DateTimeOffset.UtcNow;
        return Results.Ok(ToDto(session, backend.IsSupported));
    }

    /// <summary>
    /// WebSocket proxy for stream outputs the backend declares as WebSocket-proxied
    /// (e.g. RDP — see LocalEmulationBackend's WebSocketProxiedOutputs): bridges the
    /// browser's WebSocket to the session's raw TCP port on loopback, so browser clients
    /// can reach raw-TCP services (RDP) that they couldn't open directly. VNC needs no
    /// such bridge — QEMU serves its WebSocket listener natively. Same trust model as the
    /// native VNC WebSocket listener: the session id is an unguessable GUID, LAN trusted.
    /// </summary>
    private static async Task WebSocketProxyAsync(
        string sessionId,
        string outputId,
        HttpContext httpContext,
        IEmulationBackend backend,
        IPackageStore store,
        IOptions<AuthOptions> authOptions,
        CancellationToken ct)
    {
        if (!httpContext.WebSockets.IsWebSocketRequest)
        {
            httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var session = backend.GetSession(sessionId);
        if (session is null
            || !CanAccessSession(authOptions.Value, httpContext.User, store, session)
            || !backend.TryGetWebSocketProxyTarget(sessionId, outputId, out var host, out var port))
        {
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var webSocket = await httpContext.WebSockets.AcceptWebSocketAsync();
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, ct);
        }
        catch (Exception)
        {
            await CloseQuietlyAsync(webSocket);
            return;
        }

        var tcpStream = tcp.GetStream();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var wsToTcp = PumpWebSocketToStreamAsync(webSocket, tcpStream, cts.Token);
        var tcpToWs = PumpStreamToWebSocketAsync(tcpStream, webSocket, cts.Token);
        await Task.WhenAny(wsToTcp, tcpToWs);
        cts.Cancel();
        await Task.WhenAll(wsToTcp, tcpToWs); // pumps swallow their own end-of-stream errors
        await CloseQuietlyAsync(webSocket);
    }

    /// <summary>Browser → session: forward WebSocket frames to the raw TCP stream.</summary>
    private static async Task PumpWebSocketToStreamAsync(WebSocket webSocket, Stream stream, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (webSocket.State == WebSocketState.Open)
            {
                var result = await webSocket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                await stream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
                await stream.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
    }

    /// <summary>Session → browser: forward raw TCP bytes as binary WebSocket frames.</summary>
    private static async Task PumpStreamToWebSocketAsync(Stream stream, WebSocket webSocket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (webSocket.State == WebSocketState.Open)
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read == 0)
                {
                    break; // TCP closed
                }

                await webSocket.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Binary, endOfMessage: true, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
    }

    private static async Task CloseQuietlyAsync(WebSocket webSocket)
    {
        try
        {
            if (webSocket.State == WebSocketState.Open)
            {
                await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Session ended.", CancellationToken.None);
            }
        }
        catch (WebSocketException) { }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Access check shared by all session routes: resolves the session's game and checks
    /// the user's roles against it. Unknown sessions and inaccessible games both fail —
    /// don't reveal which sessions or games exist.
    /// </summary>
    private static bool CanAccessSession(
        AuthOptions auth,
        System.Security.Claims.ClaimsPrincipal user,
        IPackageStore store,
        StreamSession session)
    {
        if (auth.Mode != AuthMode.Jwt)
        {
            return true;
        }

        var package = store.GetPackage(session.GameId);
        return package is not null && UserAccess.CanAccessGame(user, package);
    }

    /// <summary>Access check for a game package (start route). 404, not 403 — don't reveal which games exist.</summary>
    private static bool CanAccess(AuthOptions auth, System.Security.Claims.ClaimsPrincipal user, PackageRecord package) =>
        auth.Mode != AuthMode.Jwt || UserAccess.CanAccessGame(user, package);

    private static StreamStatusDto ToDto(StreamSession session, bool emulationSupported) =>
        new(
            Id: session.Id,
            GameId: session.GameId,
            GameName: session.GameName,
            Status: session.Status.ToString(),
            StartedAt: session.StartedAt,
            Outputs: session.Outputs
                .Select(o => new StreamOutputDto(o.Id, o.DisplayName, o.ConnectionInfo, o.RequiresPinPairing))
                .ToList(),
            EmulationSupported: emulationSupported);
}
