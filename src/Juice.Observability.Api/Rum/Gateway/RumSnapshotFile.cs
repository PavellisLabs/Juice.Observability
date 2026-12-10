using System.Text.Json;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Rum.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Rum.Gateway
{
    /// <summary>
    /// The one writer of the Gateway's snapshot: the deployment tenant's enabled registrations that have an active key, sorted by source. Written in the
    /// caller's transaction under <see cref="LockAsync"/> and before its commit, so a failed write rolls the change back and the old file stays.
    /// </summary>
    internal sealed class RumSnapshotFile(IOptions<RumOptions> options, IOptions<PlatformOptions> platform, TimeProvider clock)
    {
        /// <summary>Taken by every registration and key write, and by the worker: one writer at a time, and key counts that can't race.</summary>
        public static Task LockAsync(PlatformDbContext db, CancellationToken ct)
            => db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({WorkerLease.KeyOf("rum-snapshot")})", ct);

        public async Task WriteAsync(PlatformDbContext db, RumDbContext rum, CancellationToken ct)
        {
            if (options.Value.SnapshotPath is not { Length: > 0 } path) return;
            var tenantId = await db.Tenants.Where(t => t.Key == platform.Value.TenantKey).Select(t => t.Id).FirstOrDefaultAsync(ct);
            var registrations = await rum.Registrations.AsNoTracking().Where(r => r.TenantId == tenantId && r.DisabledAt == null).ToListAsync(ct);
            var ids = registrations.Select(r => r.SourceId).ToList();
            var keys = (await rum.AppKeys.AsNoTracking().Where(k => ids.Contains(k.SourceId) && k.RevokedAt == null).OrderBy(k => k.CreatedAt).ToListAsync(ct))
                .ToLookup(k => k.SourceId, k => k.Key);
            var routes = (await rum.RouteTemplates.AsNoTracking().Where(t => ids.Contains(t.SourceId)).OrderBy(t => t.Template).ToListAsync(ct))
                .ToLookup(t => t.SourceId, t => t.Template);
            var serviceIds = registrations.Select(r => r.ServiceId).ToList();
            var services = await db.Services.AsNoTracking().Where(s => serviceIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);

            var snapshot = new RumSnapshot(1, clock.GetUtcNow(), registrations.Where(r => keys[r.SourceId].Any()).OrderBy(r => r.SourceId).Select(r =>
                new RumSnapshotRegistration(r.SourceId, services[r.ServiceId].Namespace, services[r.ServiceId].Name, r.Environment, r.Profile, [.. keys[r.SourceId]],
                    r.AllowedOrigins, r.QueryAllowlist, SampleRate(r), r.RetentionDays, r.RatePerKeyPerSecond, r.RatePerClientPerMinute, [.. routes[r.SourceId]])).ToList());
            await WriteFileAsync(path, JsonSerializer.Serialize(snapshot, JsonSerializerOptions.Web), ct);
        }

        /// <summary>The stored <c>real</c> as the decimal it was given (0.1, not 0.100000001…).</summary>
        public static double SampleRate(RumRegistration registration) => (double)(decimal)registration.SampleRate;

        /// <summary>Replaces the file by rename, so a reader never sees half of one. Owner and group read it (0640): the Gateway reads through its group.</summary>
        public static async Task WriteFileAsync(string path, string text, CancellationToken ct)
        {
            var temp = path + ".tmp";
            // Created with its mode, never readable by others even for a moment; a leftover temp file would keep its old mode, so it goes first.
            var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            }
            File.Delete(temp);
            await using (var writer = new StreamWriter(temp, create))
            {
                await writer.WriteAsync(text.AsMemory(), ct);
            }
            File.Move(temp, path, overwrite: true);
        }
    }
}
