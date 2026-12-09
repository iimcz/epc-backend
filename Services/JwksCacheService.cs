using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using emulation_station.Options;

namespace emulation_station.Services;

/// <summary>
/// Fetches and caches the JWKS (public keys) from tms-backend for JWT verification.
/// The station never holds the private key — it only verifies token signatures.
///
/// Resilience: on startup the service tries to fetch fresh keys from tms-backend. If that
/// fails (offline, network down), it falls back to a locally cached copy in the data
/// directory. A background timer refreshes the cache periodically so key rotation is
/// picked up automatically. Cached keys keep token verification working while tms-backend
/// is unreachable — access tokens remain valid until their natural expiry (15 min).
/// </summary>
public sealed class JwksCacheService : IHostedService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(1);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AuthOptions _authOptions;
    private readonly string _cacheFilePath;
    private readonly ILogger<JwksCacheService> _logger;

    // Volatile so the JWT bearer resolver (called per-request on another thread) sees updates.
    private volatile JsonWebKeySet? _currentJwks;
    private Timer? _refreshTimer;

    public JwksCacheService(
        IHttpClientFactory httpClientFactory,
        IOptions<AuthOptions> authOptions,
        IOptions<StationOptions> stationOptions,
        ILogger<JwksCacheService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _authOptions = authOptions.Value;
        _logger = logger;

        var dataDir = Path.GetFullPath(stationOptions.Value.DataDirectory);
        _cacheFilePath = Path.Combine(dataDir, "jwks-cache.json");
    }

    /// <summary>Current signing keys for JWT validation. Empty if no JWKS is available yet.</summary>
    public IEnumerable<SecurityKey> GetSigningKeys() =>
        _currentJwks?.GetSigningKeys() ?? Enumerable.Empty<SecurityKey>();

    /// <summary>Fetches JWKS once, then refreshes it on a background timer.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await RefreshAsync(cancellationToken);

        _refreshTimer = new Timer(
            _ => _ = RefreshSafelyAsync(),
            null,
            RefreshInterval,
            RefreshInterval);
    }

    /// <summary>Stops the background refresh timer.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _refreshTimer?.Dispose();
        return Task.CompletedTask;
    }

    private async Task RefreshSafelyAsync()
    {
        try
        {
            await RefreshAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // RefreshAsync already handles expected failures internally; this is a safety net.
            _logger.LogError(ex, "Unexpected error during background JWKS refresh");
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        var jwksUrl = _authOptions.Jwt?.JwksUrl
            ?? throw new InvalidOperationException("Auth:Jwt:JwksUrl is not configured.");

        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);

            var json = await client.GetStringAsync(jwksUrl, ct);
            var jwks = new JsonWebKeySet(json);

            _currentJwks = jwks;

            // Persist to the data directory so we can bootstrap offline on next start.
            var cacheDir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(cacheDir))
            {
                Directory.CreateDirectory(cacheDir);
            }
            await File.WriteAllTextAsync(_cacheFilePath, json, ct);

            _logger.LogInformation(
                "JWKS refreshed from {Url} ({KeyCount} key(s))",
                jwksUrl, jwks.Keys.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to fetch JWKS from {Url}; falling back to local cache",
                jwksUrl);

            await LoadFromCacheAsync(ct);
        }
    }

    private async Task LoadFromCacheAsync(CancellationToken ct)
    {
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                _logger.LogError(
                    "No JWKS available: fetch failed and no local cache exists at {Path}. " +
                    "JWT authentication will reject all tokens until tms-backend is reachable.",
                    _cacheFilePath);
                return;
            }

            var json = await File.ReadAllTextAsync(_cacheFilePath, ct);
            _currentJwks = new JsonWebKeySet(json);

            _logger.LogInformation(
                "Loaded JWKS from local cache {Path} ({KeyCount} key(s))",
                _cacheFilePath, _currentJwks.Keys.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load JWKS from local cache {Path}", _cacheFilePath);
        }
    }
}
