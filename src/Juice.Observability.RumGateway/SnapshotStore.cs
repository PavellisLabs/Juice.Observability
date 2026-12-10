using System.Text.Json;
using Juice.Observability.Rum.Contracts;
using Microsoft.Extensions.Options;

namespace Juice.Observability.RumGateway;

/// <summary>One registration as the Gateway checks it: its allowed origins in canonical form.</summary>
internal sealed record Registration(RumSnapshotRegistration Source, IReadOnlySet<string> Origins, IReadOnlySet<string> Query)
{
    /// <summary>The <c>juice.source.id</c> stamp and metric label: 32 hex digits.</summary>
    public string SourceId { get; } = Source.SourceId.ToString("N");
}

/// <summary>
/// The snapshot file, polled every <see cref="GatewayOptions.PollInterval"/>. A request reads <see cref="Current"/> once, so a swap mid-request
/// never mixes two versions. Missing, unreadable, invalid or another version: <see cref="Current"/> is null and every request is refused (W-84).
/// </summary>
internal sealed class SnapshotStore(IOptions<GatewayOptions> options, ILogger<SnapshotStore> log) : BackgroundService
{
    private volatile IReadOnlyDictionary<string, Registration>? _current;
    private string? _problem = "not read yet";
    private readonly Lock _sync = new();

    /// <summary>App key → its registration (active keys only), or null: refuse everything.</summary>
    public IReadOnlyDictionary<string, Registration>? Current => _current;

    /// <summary>Reads the file again, whole: it is small, and a revoke that keeps the file's size and second must not be missed.</summary>
    public void Refresh()
    {
        lock (_sync)
        {
            try
            {
                var snapshot = JsonSerializer.Deserialize<RumSnapshot>(File.ReadAllBytes(options.Value.SnapshotPath), JsonSerializerOptions.Web);
                _current = Admit(snapshot);
                if (_problem is not null) log.LogInformation("RUM Gateway snapshot loaded");
                _problem = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
            {
                // The type only: the file holds app keys.
                Fail(ex is FileNotFoundException or DirectoryNotFoundException ? "no snapshot file" : $"snapshot unusable ({ex.GetType().Name})");
            }
        }
    }

    private static Dictionary<string, Registration> Admit(RumSnapshot? snapshot)
    {
        if (snapshot is not { Version: 1, Registrations: not null }) throw new InvalidDataException();
        // ToDictionary throws on a key listed twice: the file is then refused as a whole.
        return snapshot.Registrations.SelectMany(r =>
        {
            if (r is not { AppKeys: not null, AllowedOrigins: not null, QueryAllowlist: not null, ServiceName: not null, ServiceNamespace: not null, Environment: not null }
                || r.AppKeys.Any(k => k is null || !RumAppKey.Format().IsMatch(k)) || r.RatePerKeyPerSecond < 1 || r.RatePerClientPerMinute < 1
                || r.SampleRate is not (>= 0 and <= 1) || r.RetentionDays is not (>= 1 and <= 90))
            {
                throw new InvalidDataException();
            }
            var registration = new Registration(r,
                r.AllowedOrigins.Select(o => RumOrigin.TryNormalize(o, out var canonical) ? canonical : null).OfType<string>().ToHashSet(StringComparer.Ordinal),
                r.QueryAllowlist.ToHashSet(StringComparer.Ordinal));
            return r.AppKeys.Select(k => KeyValuePair.Create(k, registration));
        }).ToDictionary(StringComparer.Ordinal);
    }

    private void Fail(string problem)
    {
        _current = null;
        if (problem == _problem) return;
        _problem = problem;
        log.LogWarning("RUM Gateway refuses all ingest: {Problem} at {Path}", problem, options.Value.SnapshotPath);
    }

    // Read before the server listens: ExecuteAsync runs in the background, and a first request mustn't find nothing loaded yet.
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Refresh();
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.PollInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken)) Refresh();
    }
}
