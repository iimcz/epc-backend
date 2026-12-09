using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using emulation_station.Options;
using emulation_station.Storage;

namespace emulation_station.Services;

/// <summary>
/// Registers this machine with tms-backend on startup (and retries until successful).
/// Registration is fail-fast on the backend side: a 409 (duplicate device ID) means the
/// admin must resolve it on the TMS side - we log it prominently and stop retrying.
///
/// See TMS_AGENT.md for the registration protocol:
///   POST {tms}/api/pcs/register with X-Registration-Secret header and { "deviceId": "..." }.
/// </summary>
public sealed class RegistrationService(
    IHttpClientFactory httpClientFactory,
    LocalPackageStore store,
    IOptions<StationOptions> stationOptions,
    IOptions<TmsBackendOptions> tmsOptions,
    ILogger<RegistrationService> logger) : IHostedService
{
    private CancellationTokenSource? _cts;

    /// <summary>Starts the background registration retry loop (unless AutoRegister is off).</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!tmsOptions.Value.AutoRegister)
        {
            logger.LogInformation("Auto-registration with tms-backend is disabled");
            return;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = RegisterLoopAsync(_cts.Token);
    }

    /// <summary>Cancels the registration retry loop.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        return Task.CompletedTask;
    }

    private async Task RegisterLoopAsync(CancellationToken ct)
    {
        var deviceId = await store.GetOrCreateDeviceIdAsync(stationOptions.Value.DeviceId, ct);
        var options = tmsOptions.Value;
        var retryDelay = TimeSpan.FromSeconds(options.RegisterRetrySeconds);

        logger.LogInformation("Registering as device '{DeviceId}' with {BaseUrl}", deviceId, options.BaseUrl);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var success = await TryRegisterAsync(deviceId, options, ct);
                if (success)
                {
                    logger.LogInformation("Registered with tms-backend as '{DeviceId}'", deviceId);
                    return;
                }
                // 409 conflict: hard-fail per TMS_AGENT.md - do not retry.
                logger.LogError(
                    "Device ID '{DeviceId}' is already registered on tms-backend. " +
                    "Ask the admin to delete the existing registration, or change Station:DeviceId.",
                    deviceId);
                return;
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(
                    "tms-backend at {BaseUrl} is unreachable ({Message}). Retrying in {Seconds}s.",
                    options.BaseUrl, ex.Message, retryDelay.TotalSeconds);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Registration request timed out. Retrying in {Seconds}s.", retryDelay.TotalSeconds);
            }

            try
            {
                await Task.Delay(retryDelay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Returns true on 201 (registered), false on 409 (conflict - stop retrying).</summary>
    /// <exception cref="HttpRequestException">Backend unreachable.</exception>
    private async Task<bool> TryRegisterAsync(string deviceId, TmsBackendOptions options, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(options.BaseUrl);
        client.DefaultRequestHeaders.Add("X-Registration-Secret", options.RegistrationSecret);

        var payload = JsonSerializer.Serialize(new { deviceId });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/pcs/register", content, ct);

        return response.StatusCode switch
        {
            HttpStatusCode.Created => true,
            HttpStatusCode.Conflict => false,
            HttpStatusCode.Unauthorized => throw new InvalidOperationException(
                "Registration rejected: wrong X-Registration-Secret. " +
                "Check that TmsBackend:RegistrationSecret matches PcRegistration:Secret on tms-backend."),
            _ => throw new HttpRequestException(
                $"Unexpected registration response: {(int)response.StatusCode} {response.ReasonPhrase}"),
        };
    }
}
