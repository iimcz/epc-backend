namespace emulation_station.Auth;

/// <summary>
/// Well-known role names. Must match tms-backend's AppRoles — they travel as role claims
/// inside the JWT and as AllowedRoles on imported game packages.
/// </summary>
public static class AppRoles
{
    /// <summary>Full access: sees and plays every package.</summary>
    public const string Administrator = "Administrator";
    /// <summary>Plays packages whose AllowedRoles include this role.</summary>
    public const string Researcher = "Researcher";
    /// <summary>Guest role; access is granted per package via AllowedRoles.</summary>
    public const string Guest = "Guest";

    /// <summary>All known roles.</summary>
    public static readonly string[] All = [Administrator, Researcher, Guest];
}
