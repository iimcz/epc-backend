using Microsoft.Extensions.Options;
using emulation_station.Auth;
using emulation_station.Options;
using emulation_station.Services;
using emulation_station.Storage;

namespace emulation_station.Endpoints;

/// <summary>
/// Streaming session control for emulation-station-ui. Starts/stops emulator sessions
/// and reports their status. The actual emulation is Linux-only.
/// In JWT mode, a user may only control sessions for games they can access.
/// </summary>
public static class StreamEndpoints
{
    public static IEndpointRouteBuilder MapStreamEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/stream").WithTags("Stream");

        group.MapGet("/{id}", GetStatusAsync);
        group.MapPost("/{id}/start", StartAsync);
        group.MapPost("/{id}/stop", StopAsync);

        return app;
    }

    public sealed record StreamStatusDto(
        string GameId,
        string GameName,
        string Status,
        DateTimeOffset? StartedAt,
        bool EmulationSupported);

    private static IResult GetStatusAsync(
        string id,
        HttpContext httpContext,
        StreamService streamService,
        LocalPackageStore store,
        IOptions<AuthOptions> authOptions)
    {
        var package = store.GetPackage(id);
        if (package is null || !CanAccess(authOptions.Value, httpContext.User, package))
        {
            return Results.NotFound(new { message = $"Game '{id}' not found." });
        }

        var session = streamService.GetSession(id);
        return Results.Ok(new StreamStatusDto(
            GameId: id,
            GameName: ReadName(package.GameJson) ?? id,
            Status: session?.Status.ToString() ?? "NotStarted",
            StartedAt: session?.StartedAt,
            EmulationSupported: streamService.IsEmulationSupported));
    }

    private static IResult StartAsync(
        string id,
        HttpContext httpContext,
        StreamService streamService,
        LocalPackageStore store,
        IOptions<AuthOptions> authOptions)
    {
        var package = store.GetPackage(id);
        if (package is null || !CanAccess(authOptions.Value, httpContext.User, package))
        {
            return Results.NotFound(new { message = $"Game '{id}' not found." });
        }

        if (!streamService.IsEmulationSupported)
        {
            return Results.Json(
                new { message = "Emulation is only supported on Linux." },
                statusCode: StatusCodes.Status501NotImplemented);
        }

        var session = streamService.StartSession(id, package);
        if (session is null)
        {
            return Results.Json(
                new { message = $"Cannot start session: package state is '{package.State}'." },
                statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new StreamStatusDto(
            GameId: session.GameId,
            GameName: session.GameName,
            Status: session.Status.ToString(),
            StartedAt: session.StartedAt,
            EmulationSupported: true));
    }

    private static IResult StopAsync(
        string id,
        HttpContext httpContext,
        StreamService streamService,
        LocalPackageStore store,
        IOptions<AuthOptions> authOptions)
    {
        var package = store.GetPackage(id);
        if (package is null || !CanAccess(authOptions.Value, httpContext.User, package))
        {
            return Results.NotFound(new { message = $"Game '{id}' not found." });
        }

        var stopped = streamService.StopSession(id);
        if (!stopped)
        {
            return Results.NotFound(new { message = $"No active session for '{id}'." });
        }
        return Results.Ok(new { message = "Session stopped." });
    }

    /// <summary>
    /// Access check shared by all stream endpoints. In None mode everything is allowed;
    /// in JWT mode the user's roles must match the package's AllowedRoles. Returns 404
    /// (not 403) to avoid revealing which games exist.
    /// </summary>
    private static bool CanAccess(AuthOptions auth, System.Security.Claims.ClaimsPrincipal user, PackageRecord package) =>
        auth.Mode != AuthMode.Jwt || UserAccess.CanAccessGame(user, package);

    private static string? ReadName(string gameJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(gameJson);
            if (doc.RootElement.TryGetProperty("name", out var name) &&
                name.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return name.GetString();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Fall through
        }
        return null;
    }
}
