using System.ComponentModel.DataAnnotations;

namespace emulation_station.Options;

/// <summary>gRPC server settings for the TmsAgent contract (bound to "Grpc").</summary>
public sealed class GrpcServerOptions
{
    /// <summary>Configuration section path.</summary>
    public const string SectionName = "Grpc";

    /// <summary>
    /// Port the TmsAgent gRPC server listens on. Must match the port tms-backend dials
    /// (its Grpc:AgentPort, default 6001).
    /// </summary>
    [Range(1, 65535)]
    public int AgentPort { get; set; } = 6001;
}
