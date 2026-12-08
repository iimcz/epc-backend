using System.Net;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using emulation_station.Auth;
using emulation_station.Endpoints;
using emulation_station.Extensions;
using emulation_station.Grpc;
using emulation_station.Options;
using emulation_station.Services;
using emulation_station.Storage;

const string AgentAuthorizationPolicy = "TmsAgent";
var builder = WebApplication.CreateBuilder(args);

// ── Options ──────────────────────────────────────────────────────────────
builder.Services.AddOptionsWithValidateOnStart<StationOptions>()
    .Bind(builder.Configuration.GetSection(StationOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services.AddOptionsWithValidateOnStart<GrpcServerOptions>()
    .Bind(builder.Configuration.GetSection(GrpcServerOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services.AddOptionsWithValidateOnStart<TmsBackendOptions>()
    .Bind(builder.Configuration.GetSection(TmsBackendOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services.AddOptions<AuthOptions>()
    .Bind(builder.Configuration.GetSection(AuthOptions.SectionName));

// Validate auth options at startup: JWT mode requires the Jwt section.
var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>()
    ?? throw new InvalidOperationException($"Missing the '{AuthOptions.SectionName}' configuration section.");
if (authOptions.Mode == AuthMode.Jwt && authOptions.Jwt is null)
{
    throw new InvalidOperationException(
        $"The '{AuthOptions.SectionName}:Jwt' section (Issuer, Audience, JwksUrl) is required when Mode is 'Jwt'.");
}

// ── Core services ────────────────────────────────────────────────────────
builder.Services.AddStationBackend(builder.Configuration);
builder.Services.AddPackageServices();
builder.Services.AddGrpcAgentServer(builder.Configuration);
builder.Services.AddTmsRegistration(builder.Configuration);
builder.Services.AddHostedService<SessionExpiryService>();

// ── Authentication (conditional on mode) ─────────────────────────────────
// None mode: no auth middleware, all endpoints anonymous, all games visible.
// JWT mode: bearer tokens validated with tms-backend's public key (via JWKS),
//          fallback policy requires authentication, games filtered by roles.
JwksCacheService? jwksCache = null;

if (authOptions.Mode == AuthMode.Jwt)
{
    builder.Services.AddSingleton<JwksCacheService>();
    builder.Services.AddHostedService(sp =>
    {
        // Capture the singleton so the JWT bearer resolver below can reach it.
        // The factory runs during host startup, before the server accepts requests.
        jwksCache = sp.GetRequiredService<JwksCacheService>();
        return jwksCache;
    });

    var jwt = authOptions.Jwt!;

    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = jwt.Issuer,
                ValidateAudience = true,
                ValidAudience = jwt.Audience,
                ValidateIssuerSigningKey = true,
                // Resolved per-request so key rotation and background JWKS refreshes
                // take effect immediately. The kid header in the JWT selects the key.
                IssuerSigningKeyResolver = (_, _, _, _) =>
                    jwksCache?.GetSigningKeys() ?? Enumerable.Empty<SecurityKey>(),
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30),
                // tms-backend emits ClaimTypes.Role claims; map them back on inbound tokens.
                RoleClaimType = ClaimTypes.Role,
            };
        });

    builder.Services.AddAuthorization(options =>
    {
        // Endpoints without an explicit policy require an authenticated user.
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();

        options.AddPolicy(AgentAuthorizationPolicy, policy => policy.RequireAssertion(context =>
            context.User.Identities.Any(identity => identity.IsAuthenticated) ||
            (context.Resource is HttpContext httpContext &&
             IsLoopback(httpContext.Connection.LocalIpAddress) &&
             IsLoopback(httpContext.Connection.RemoteIpAddress))));
    });
}

// ── HTTP API ─────────────────────────────────────────────────────────────
builder.Services.AddProblemDetails();
builder.Services.AddCors(options =>
{
    // The UI runs locally on the same machine (different port during development).
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins("http://localhost:5173", "http://localhost:4173", "http://localhost:3000")
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials());
});

// Serialize enums as strings in API payloads.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

// ── Load persisted state ─────────────────────────────────────────────────
// The package store must load before the gRPC service starts serving requests,
// and the emulation backend initializes after it (it may re-sync sessions).
var store = app.Services.GetRequiredService<IPackageStore>();
await store.LoadAsync();
var emulation = app.Services.GetRequiredService<IEmulationBackend>();
await emulation.InitializeAsync();

// ── Middleware ───────────────────────────────────────────────────────────
app.UseExceptionHandler();
app.UseCors();
// Enables WebSocket upgrade handling for the per-session stream proxy
// (/api/stream/{sessionId}/ws/{outputId}).
app.UseWebSockets();

// Auth middleware is only added in JWT mode. In None mode there are no schemes or
// policies, so skipping these avoids "no authentication scheme" errors.
if (authOptions.Mode == AuthMode.Jwt)
{
    app.UseAuthentication();
    app.UseAuthorization();
}

// ── gRPC service (TmsAgent) ──────────────────────────────────────────────
// tms-backend dials this on the configured agent port (default 6001).
var agent = app.MapGrpcService<TmsAgentService>();
if (authOptions.Mode == AuthMode.Jwt)
{
    agent.RequireAuthorization(AgentAuthorizationPolicy);
}

// ── HTTP API (for emulation-station-ui) ──────────────────────────────────
app.MapAuthEndpoints();
app.MapGameEndpoints();
app.MapStreamEndpoints();
app.MapStationEndpoints();

app.Run();

static bool IsLoopback(IPAddress? address) =>
    address is not null && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
