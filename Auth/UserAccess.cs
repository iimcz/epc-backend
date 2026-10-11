using System.Security.Claims;
using emulation_station.Storage;

namespace emulation_station.Auth;

/// <summary>
/// Role-based access checks for the HTTP API. In JWT mode the user's roles come from the
/// validated token; in None mode there is no user and everything is accessible.
/// </summary>
public static class UserAccess
{
    /// <summary>Extracts the role claims from a ClaimsPrincipal (empty if unauthenticated).</summary>
    public static IReadOnlyList<string> GetRoles(ClaimsPrincipal user) =>
        user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();

    /// <summary>
    /// Whether the user may see and play a game package. Administrators see everything;
    /// other roles must appear in the package's AllowedRoles.
    /// </summary>
    public static bool CanAccessGame(ClaimsPrincipal user, PackageRecord game)
    {
        var roles = GetRoles(user);

        // Administrator override: the station manager sees all packages.
        if (roles.Contains(AppRoles.Administrator, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return game.AllowedRoles.Any(r =>
            roles.Contains(r, StringComparer.OrdinalIgnoreCase));
    }
}
