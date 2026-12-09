using Microsoft.Extensions.Options;
using emulation_station.Auth;
using emulation_station.Options;

namespace emulation_station.Endpoints;

/// <summary>
/// Auth introspection for emulation-station-ui. There is no login endpoint here — in JWT
/// mode the UI obtains tokens from tms-backend directly (SvelteKit server-side) and sends
/// them as Bearer tokens. In None mode everything is anonymous. This endpoint just tells
/// the UI who the current user is (or that auth is off) and which roles they hold.
/// </summary>
public static class AuthEndpoints
{
    /// <summary>Maps GET /api/auth/me — the current auth mode and the caller's roles.</summary>
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth").WithTags("Auth");
        group.MapGet("/me", MeAsync).AllowAnonymous();
        return app;
    }

    /// <summary>Response of /api/auth/me.</summary>
    public sealed record MeDto(string AuthMode, IReadOnlyList<string> Roles);

    private static IResult MeAsync(HttpContext httpContext, IOptions<AuthOptions> authOptions)
    {
        if (authOptions.Value.Mode == AuthMode.None)
        {
            // Loginless: report all roles so the UI can show everything.
            return Results.Ok(new MeDto("None", AppRoles.All));
        }

        // JWT mode: the fallback policy guarantees an authenticated user here.
        var roles = UserAccess.GetRoles(httpContext.User);
        return Results.Ok(new MeDto("Jwt", roles));
    }
}
