using System.Text.Json;
using Microsoft.Extensions.Options;
using emulation_station.Auth;
using emulation_station.Options;
using emulation_station.Storage;

namespace emulation_station.Endpoints;

/// <summary>
/// Game library API consumed by emulation-station-ui. Lists packages that have been
/// imported onto this machine (via tms-backend's import fan-out) and are ready to play.
/// In JWT mode, results are filtered by the user's roles against each package's AllowedRoles.
/// </summary>
public static class GameEndpoints
{
    /// <summary>Maps the game library routes: GET /api/games and GET /api/games/{id}.</summary>
    public static IEndpointRouteBuilder MapGameEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/games").WithTags("Games");

        group.MapGet("/", ListGamesAsync);
        group.MapGet("/{id}", GetGameAsync);

        return app;
    }

    /// <summary>API view of a package record.</summary>
    public sealed record GameDto(
        string Id,
        string Name,
        string GameJson,
        string State,
        int? ProgressPercent,
        IReadOnlyList<string> AllowedRoles,
        DateTimeOffset ImportedAt,
        DateTimeOffset UpdatedAt);

    private static IResult ListGamesAsync(
        HttpContext httpContext,
        IPackageStore store,
        IOptions<AuthOptions> authOptions)
    {
        var packages = store.ListPackages();

        // In JWT mode, filter by the user's roles. In None mode, show everything.
        if (authOptions.Value.Mode == AuthMode.Jwt)
        {
            packages = packages
                .Where(p => UserAccess.CanAccessGame(httpContext.User, p))
                .ToList();
        }

        return Results.Ok(packages.Select(ToDto));
    }

    private static IResult GetGameAsync(
        string id,
        HttpContext httpContext,
        IPackageStore store,
        IOptions<AuthOptions> authOptions)
    {
        var record = store.GetPackage(id);
        if (record is null)
        {
            return Results.NotFound(new { message = $"Game '{id}' not found." });
        }

        // In JWT mode, deny access without revealing whether the game exists (404, not 403).
        if (authOptions.Value.Mode == AuthMode.Jwt &&
            !UserAccess.CanAccessGame(httpContext.User, record))
        {
            return Results.NotFound(new { message = $"Game '{id}' not found." });
        }

        return Results.Ok(ToDto(record));
    }

    private static GameDto ToDto(PackageRecord record) =>
        new(
            Id: record.Id,
            Name: ReadJsonField(record.GameJson, "name") ?? record.Id,
            GameJson: record.GameJson,
            State: record.State.ToString(),
            ProgressPercent: record.ProgressPercent,
            AllowedRoles: record.AllowedRoles,
            ImportedAt: record.ImportedAt,
            UpdatedAt: record.UpdatedAt);

    private static string? ReadJsonField(string json, string propertyName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(propertyName, out var value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
