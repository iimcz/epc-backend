using emulation_station.Options;

namespace emulation_station.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the local file-based package store and loads persisted state from disk.
    /// The data directory is created if it doesn't exist.
    /// </summary>
    public static IServiceCollection AddLocalStorage(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptionsWithValidateOnStart<StationOptions>()
            .Bind(configuration.GetSection(StationOptions.SectionName))
            .ValidateDataAnnotations();

        services.AddSingleton<Storage.LocalPackageStore>();
        services.AddSingleton<Storage.IPackageStore>(sp => sp.GetRequiredService<Storage.LocalPackageStore>());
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
    /// Registers the package management services. Content download/extract lives in the
    /// local package store (IPackageStore.ProvisionPackageAsync).
    /// </summary>
    public static IServiceCollection AddPackageServices(this IServiceCollection services)
    {
        services.AddHttpClient();
        services.AddSingleton<Services.PackageManager>();
        services.AddSingleton<Services.StreamService>();
        return services;
    }
}
