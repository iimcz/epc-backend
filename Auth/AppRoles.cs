namespace emulation_station.Auth;

/// <summary>
/// Well-known role names. Must match tms-backend's AppRoles — they travel as role claims
/// inside the JWT and as AllowedRoles on imported game packages.
/// </summary>
public static class AppRoles
{
    public const string Administrator = "Administrator";
    public const string Researcher = "Researcher";
    public const string Guest = "Guest";

    public static readonly string[] All = [Administrator, Researcher, Guest];
}
