using emulation_station.Options;

namespace emulation_station.Extensions;

/// <summary>DI registration for the station's services, options, backends, and the gRPC agent.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the station backend pair selected by Station:Backend: the package store
    /// (file management) and the emulation backend. "Local" (default) runs everything on
    /// this machine; an unknown value fails fast at startup.
    /// </summary>
    public static IServiceCollection AddStationBackend(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptionsWithValidateOnStart<LocalEmulationOptions>()
            .Bind(configuration.GetSection(LocalEmulationOptions.SectionName))
            .ValidateDataAnnotations();

        var backend = configuration.GetSection(StationOptions.SectionName).Get<StationOptions>()?.Backend
            ?? "Local";

        switch (backend.Trim().ToLowerInvariant())
        {
            case "local":
                services.AddOptionsWithValidateOnStart<QemuOptions>()
                    .Bind(configuration.GetSection(QemuOptions.SectionName))
                    .ValidateDataAnnotations();
                services.AddHttpClient();
                // Client for the Sunshine REST API inside session VMs: HTTPS with Sunshine's
                // self-signed cert, and a generous timeout — POST /api/pin blocks while
                // Sunshine waits for the Moonlight client to complete the pairing handshake.
                services.AddHttpClient(Services.LocalEmulationBackend.SunshineHttpClientName, client =>
                    {
                        client.Timeout = TimeSpan.FromSeconds(60);
                    })
                    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                    {
                        ServerCertificateCustomValidationCallback =
                            HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
                    });
                services.AddSingleton<Storage.LocalPackageStore>();
                services.AddSingleton<Storage.IPackageStore>(sp => sp.GetRequiredService<Storage.LocalPackageStore>());
                services.AddSingleton<Services.Qemu.QemuLauncher>();
                services.AddSingleton<Services.Qemu.QemuImageService>();
                services.AddSingleton<Services.Qemu.HostPortPool>();
                services.AddSingleton<Services.LocalEmulationBackend>();
                services.AddSingleton<Services.IEmulationBackend>(sp => sp.GetRequiredService<Services.LocalEmulationBackend>());
                break;
            // case "ovirt": … Phase 4 (PLAN.md)
            default:
                throw new InvalidOperationException(
                    $"Unknown {StationOptions.SectionName}:{nameof(StationOptions.Backend)} value '{backend}'. Expected \"Local\".");
        }

        return services;
    }

    /// <summary>
    /// Registers the gRPC server services (TmsAgent) and validates gRPC options.
    /// </summary>
    public static IServiceCollection AddGrpcAgentServer(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptionsWithValidateOnStart<GrpcServerOptions>()
            .Bind(configuration.GetSection(GrpcServerOptions.SectionName))
            .ValidateDataAnnotations();

        services.AddGrpc();
        return services;
    }

    /// <summary>
    /// Registers tms-backend registration options and the registration hosted service.
    /// </summary>
    public static IServiceCollection AddTmsRegistration(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptionsWithValidateOnStart<TmsBackendOptions>()
            .Bind(configuration.GetSection(TmsBackendOptions.SectionName))
            .ValidateDataAnnotations();

        services.AddHttpClient();
        services.AddHostedService<Services.RegistrationService>();
        return services;
    }

    /// <summary>
    /// Registers the core, backend-agnostic package management services.
    /// </summary>
    public static IServiceCollection AddPackageServices(this IServiceCollection services)
    {
        services.AddSingleton<Services.PackageManager>();
        return services;
    }
}
