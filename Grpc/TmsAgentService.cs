using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using emulation_station.Services;
using emulation_station.Storage;

namespace emulation_station.Grpc;

/// <summary>
/// gRPC server implementing the TmsAgent contract (see Protos/tms_agent.proto and TMS_AGENT.md).
/// tms-backend is always the caller; this machine never calls back into TMS.
///
/// Method names are snake_case because the proto defines them that way — the C# generator
/// keeps valid identifiers as-is, so the generated base class methods are e.g. import_game
/// (not ImportGame).
///
/// State is read from <see cref="IPackageStore"/> so list_meta_* reflects what's on disk,
/// including packages downloaded before a restart.
/// </summary>
public sealed class TmsAgentService(
    IPackageStore store,
    PackageManager packageManager,
    ILogger<TmsAgentService> logger) : TmsAgent.TmsAgentBase
{
    /// <summary>Health check — always succeeds.</summary>
    public override Task<Empty> ping(Empty request, ServerCallContext context)
    {
        return Task.FromResult(new Empty());
    }

    /// <summary>Imports (or updates) a game package; the download runs in the background.</summary>
    public override async Task<ImportResponse> import_game(
        ImportGameRequest request,
        ServerCallContext context)
    {
        logger.LogInformation(
            "Import game: url={Url}, roles={Roles}",
            request.PackageUrl,
            string.Join(", ", request.AllowedRoles));

        var outcome = await packageManager.ImportGameAsync(
            request.GameJson,
            request.PackageUrl,
            request.AllowedRoles,
            context.CancellationToken);

        // The machine is the only validity check for the presigned URL. A download failure
        // is detected asynchronously (background download), so import_game returns OK once
        // the intent is recorded; a stale URL surfaces later via list_meta_game as
        // WAITING_FOR_DEPENDENCIES. If we can detect an obviously bad request synchronously
        // (unparseable JSON), we reject it immediately.
        if (outcome == PackageManager.ImportOutcome.InvalidRequest)
        {
            return new ImportResponse { Code = ImportErrorCode.ImportUrlNotValid };
        }

        return new ImportResponse { Code = ImportErrorCode.ImportOk };
    }

    /// <summary>Imports (or updates) a kiosk; the download runs in the background.</summary>
    public override async Task<ImportResponse> import_kiosk(
        ImportKioskRequest request,
        ServerCallContext context)
    {
        logger.LogInformation("Import kiosk: id={Id}, url={Url}", request.Kiosk.Id, request.KioskUrl);

        var outcome = await packageManager.ImportKioskAsync(
            request.Kiosk.Id,
            request.KioskUrl,
            context.CancellationToken);

        if (outcome == PackageManager.ImportOutcome.InvalidRequest)
        {
            return new ImportResponse { Code = ImportErrorCode.ImportUrlNotValid };
        }

        return new ImportResponse { Code = ImportErrorCode.ImportOk };
    }

    /// <summary>Deletes a game package (matched by the id field of the supplied game JSON).</summary>
    public override async Task<DeleteResponse> delete_game(
        DeleteGameRequest request,
        ServerCallContext context)
    {
        // The backend sends the full JSON; we match by the id field.
        var id = ExtractId(request.GameJson);
        if (id is null)
        {
            return new DeleteResponse { Code = DeleteErrorCode.DeleteNotFound };
        }

        var deleted = await packageManager.DeleteGameAsync(id, context.CancellationToken);
        logger.LogInformation("Delete game {Id}: {Result}", id, deleted ? "deleted" : "not found");

        return new DeleteResponse
        {
            Code = deleted ? DeleteErrorCode.DeleteOk : DeleteErrorCode.DeleteNotFound,
        };
    }

    /// <summary>Deletes a kiosk by id.</summary>
    public override async Task<DeleteResponse> delete_kiosk(
        DeleteKioskRequest request,
        ServerCallContext context)
    {
        var deleted = await packageManager.DeleteKioskAsync(request.Kiosk.Id, context.CancellationToken);
        logger.LogInformation("Delete kiosk {Id}: {Result}", request.Kiosk.Id, deleted ? "deleted" : "not found");

        return new DeleteResponse
        {
            Code = deleted ? DeleteErrorCode.DeleteOk : DeleteErrorCode.DeleteNotFound,
        };
    }

    /// <summary>Lists all game packages with their state and download progress.</summary>
    public override Task<ListMetaGameResponse> list_meta_game(
        Empty request,
        ServerCallContext context)
    {
        var response = new ListMetaGameResponse();
        foreach (var record in store.ListPackages())
        {
            response.Entries.Add(new MetaGameEntry
            {
                GameJson = record.GameJson, // verbatim, per TMS_AGENT.md
                State = new PackageState
                {
                    Kind = record.State switch
                    {
                        PackageStateKind.Downloading => PackageState.Types.Kind.Downloading,
                        PackageStateKind.WaitingForDependencies => PackageState.Types.Kind.WaitingForDependencies,
                        PackageStateKind.Ready => PackageState.Types.Kind.Ready,
                        _ => PackageState.Types.Kind.Ready,
                    },
                    ProgressPercent = record.ProgressPercent ?? 0,
                },
            });
        }
        return Task.FromResult(response);
    }

    /// <summary>Lists all kiosks with their state and download progress.</summary>
    public override Task<ListMetaKioskResponse> list_meta_kiosk(
        Empty request,
        ServerCallContext context)
    {
        var response = new ListMetaKioskResponse();
        foreach (var record in store.ListKiosks())
        {
            response.Entries.Add(new MetaKioskEntry
            {
                Kiosk = new Kiosk { Id = record.Id },
                State = new KioskState
                {
                    Kind = record.State == KioskStateKind.Ready
                        ? KioskState.Types.Kind.Ready
                        : KioskState.Types.Kind.Downloading,
                    ProgressPercent = record.ProgressPercent ?? 0,
                },
            });
        }
        return Task.FromResult(response);
    }

    /// <summary>Tolerantly extracts the "id" field from a game JSON string.</summary>
    private static string? ExtractId(string gameJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(gameJson);
            if (doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return id.GetString();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Fall through
        }
        return null;
    }
}
