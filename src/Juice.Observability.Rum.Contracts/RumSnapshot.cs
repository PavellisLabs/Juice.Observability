namespace Juice.Observability.Rum.Contracts;

/// <summary>The registrations the Gateway admits, written by the API alone (atomic rename) and read by the Gateway. Missing or unreadable: everything is refused.</summary>
public sealed record RumSnapshot(int Version, DateTimeOffset GeneratedAt, IReadOnlyList<RumSnapshotRegistration> Registrations);

/// <summary>One registration: <see cref="AppKeys"/> are the active keys only; <see cref="Routes"/> is the route catalog.</summary>
public sealed record RumSnapshotRegistration(Guid SourceId, string ServiceNamespace, string ServiceName, string Environment, string Profile,
    IReadOnlyList<string> AppKeys, IReadOnlyList<string> AllowedOrigins, IReadOnlyList<string> QueryAllowlist,
    double SampleRate, int RetentionDays, int RatePerKeyPerSecond, int RatePerClientPerMinute, IReadOnlyList<string> Routes);
