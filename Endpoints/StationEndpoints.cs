using Microsoft.Extensions.Options;
using emulation_station.Auth;
using emulation_station.Options;
using emulation_station.Services;
using emulation_station.Storage;

namespace emulation_station.Endpoints;

/// <summary>
/// Station-level info: device ID, health, and configuration overview. Used by the UI
/// to display connection status and adapt to the configured auth mode.
/// The health endpoint is always anonymous (monitoring); info requires auth in JWT mode.
/// </summary>
public static class StationEndpoints
{
    /// <summary>Maps GET /api/station/health (anonymous) and GET /api/station/info.</summary>
    public static IEndpointRouteBuilder MapStationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/station").WithTags("Station");

        group.MapGet("/health", HealthAsync).AllowAnonymous();
        group.MapGet("/info", InfoAsync);

        return app;
    }

    /// <summary>Response of /api/station/health.</summary>
    public sealed record HealthDto(string Status, DateTimeOffset Timestamp);

    /// <summary>Response of /api/station/info.</summary>
    public sealed record StationInfoDto(
        string DeviceId,
        string DataDirectory,
        int PackageCount,
        int KioskCount,
        bool EmulationSupported,
        string OsDescription,
        string AuthMode,
        IReadOnlyList<string>? UserRoles);

    private static IResult HealthAsync() =>
        Results.Ok(new HealthDto("ok", DateTimeOffset.UtcNow));

    private static async Task<IResult> InfoAsync(
        HttpContext httpContext,
        LocalPackageStore store,
        IEmulationBackend backend,
        IOptions<StationOptions> stationOptions,
        IOptions<AuthOptions> authOptions,
        CancellationToken ct)
    {
        var deviceId = await store.GetOrCreateDeviceIdAsync(stationOptions.Value.DeviceId, ct);

        // In JWT mode, report the user's roles so the UI can adapt. In None mode, null.
        IReadOnlyList<string>? userRoles = authOptions.Value.Mode == AuthMode.Jwt
            ? UserAccess.GetRoles(httpContext.User)
            : null;

        return Results.Ok(new StationInfoDto(
            DeviceId: deviceId,
            DataDirectory: store.DataDirectory,
            PackageCount: store.ListPackages().Count,
            KioskCount: store.ListKiosks().Count,
            EmulationSupported: backend.IsSupported,
            OsDescription: System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            AuthMode: authOptions.Value.Mode.ToString(),
            UserRoles: userRoles));
    }
}
