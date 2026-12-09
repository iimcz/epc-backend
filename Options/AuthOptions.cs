using System.ComponentModel.DataAnnotations;

namespace emulation_station.Options;

/// <summary>Authentication mode for the station's HTTP API.</summary>
public enum AuthMode
{
    /// <summary>No authentication — all games are offered to anyone. For offline deployments.</summary>
    None,

    /// <summary>Validate JWTs issued by tms-backend (RSA public key via JWKS). Roles in the
    /// token gate which games are visible and playable.</summary>
    Jwt,
}

/// <summary>Authentication settings for the HTTP API (bound to "Auth").</summary>
public sealed class AuthOptions
{
    /// <summary>Configuration section path.</summary>
    public const string SectionName = "Auth";

    /// <summary>Feature flag toggling between loginless and JWT-based auth.</summary>
    public AuthMode Mode { get; set; } = AuthMode.None;

    /// <summary>JWT validation settings. Required when <see cref="Mode"/> is <see cref="AuthMode.Jwt"/>.</summary>
    public JwtValidationOptions? Jwt { get; set; }
}

public sealed class JwtValidationOptions
{
    /// <summary>Expected JWT issuer — must match tms-backend's Jwt:Issuer.</summary>
    [Required]
    public string Issuer { get; set; } = string.Empty;

    /// <summary>Expected JWT audience — must match tms-backend's Jwt:Audience.</summary>
    [Required]
    public string Audience { get; set; } = string.Empty;

    /// <summary>
    /// URL of tms-backend's JWKS endpoint (public keys only, no secrets). The station fetches
    /// this on startup, caches it locally, and refreshes periodically. Cached keys keep token
    /// verification working when tms-backend is temporarily unreachable.
    /// </summary>
    [Required]
    [Url]
    public string JwksUrl { get; set; } = string.Empty;
}
