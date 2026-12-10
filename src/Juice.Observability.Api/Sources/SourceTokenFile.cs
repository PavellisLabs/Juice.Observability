using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Juice.Observability.Api.Rum;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Sources
{
    /// <summary>Per-source OTLP tokens (ZT-1 G2, W-71): <c>Otlp:SourceTokens</c>. Off until <see cref="File"/> is set.</summary>
    public sealed class SourceTokenOptions
    {
        public const string Section = "Otlp:SourceTokens";

        /// <summary>The Collector's token file. In a volume the Collector shares (deploy/local), so a rewrite reaches its file watch.</summary>
        public string? File { get; set; }

        /// <summary>The shared tokens scripts/init.sh writes, copied into <see cref="File"/> while <see cref="AllowLegacy"/> is true.</summary>
        public string? LegacyFile { get; set; }

        /// <summary>Whether the shared tokens are still accepted. The Collector stamps what they send <c>juice.source.id=legacy</c>.</summary>
        public bool AllowLegacy { get; set; } = true;

        /// <summary>The longest a token may live (ZT §7: at most a year), and a new token's lifetime when none is asked for.</summary>
        public int MaxDays { get; set; } = 365;

        /// <summary>How often the file is rewritten without a change, which drops expired tokens.</summary>
        public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);
    }

    /// <summary>The token text: <c>jot_&lt;source Id, 32 hex&gt;_&lt;64 hex&gt;</c>. The Collector reads the source Id from it (collector/config.yaml).</summary>
    public static partial class SourceTokenText
    {
        public static string New(Guid sourceId) => $"jot_{sourceId:N}_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}";

        public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        public static bool IsToken(string text) => Shape().IsMatch(text);

        [GeneratedRegex("^jot_[0-9a-f]{32}_[0-9a-f]{64}$")]
        private static partial Regex Shape();
    }

    /// <summary>
    /// The one writer of the Collector's token file. The database keeps only hashes, so a rewrite keeps the lines of the file whose token is still
    /// active, adds the one just issued, and appends the shared tokens while they are allowed. It runs inside the caller's transaction and before
    /// its commit, under a lock that every writer takes: a failed write rolls the change back, and a rewrite never drops a token being issued.
    /// The file is rewritten in place, never replaced by rename, so the Collector keeps watching the same file (#334, W-88). With Browser RUM on,
    /// the RUM receiver's file is rewritten the same way, and each file gets its own kind's tokens only: <c>Otlp</c> to the backend receiver,
    /// <c>RumGateway</c> to the RUM one (W-83).
    /// </summary>
    public sealed class SourceTokenFile(IOptions<SourceTokenOptions> options, IOptions<RumOptions> rum, TimeProvider clock)
    {
        public bool Enabled => options.Value.File is { Length: > 0 };

        /// <summary>The shared tokens the file holds now: what to move to per-source tokens before they are turned off.</summary>
        public int LegacyCount => options.Value.AllowLegacy ? Legacy().Count() : 0;

        /// <summary>Taken by every writer, in its transaction. Take it before counting a source's tokens, so two issues can't both see one.</summary>
        public static Task LockAsync(PlatformDbContext db, CancellationToken ct)
            => db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({WorkerLease.KeyOf("source-token-file")})", ct);

        public async Task RewriteAsync(PlatformDbContext db, string? issued, CancellationToken ct)
        {
            await LockAsync(db, ct);
            var now = clock.GetUtcNow();
            var active = await db.SourceTokens.AsNoTracking().Where(t => t.RevokedAt == null && t.ExpiresAt > now)
                .Join(db.TelemetrySources, t => t.SourceId, s => s.Id, (t, s) => new { t.Hash, s.Kind }).ToDictionaryAsync(t => t.Hash, t => t.Kind, ct);
            await WriteAsync(options.Value.File!, TelemetrySourceKind.Otlp, active, issued, options.Value.AllowLegacy ? Legacy() : [], ct);
            if (rum.Value is { Enabled: true, GatewayTokensFile: { Length: > 0 } gatewayTokens })
            {
                await WriteAsync(gatewayTokens, TelemetrySourceKind.RumGateway, active, issued, [], ct);
            }
        }

        private static async Task WriteAsync(string path, TelemetrySourceKind kind, Dictionary<string, TelemetrySourceKind> active, string? issued, IEnumerable<string> legacy,
            CancellationToken ct)
        {
            bool Of(string token) => SourceTokenText.IsToken(token) && active.TryGetValue(SourceTokenText.Hash(token), out var k) && k == kind;
            var lines = Tokens(path).Where(Of).ToList();
            if (issued is not null && Of(issued)) lines.Add(issued);
            lines.AddRange(legacy);
            // An empty file isn't an empty list to the Collector: keep one line nobody knows, which no sender can use.
            if (lines.Count == 0) lines.Add(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));

            // The file is the only place the tokens are kept in full, and a rewrite in place empties it before it writes: the copy is written first,
            // so a crash between the two loses nothing (Tokens reads both; a token no longer active is dropped either way).
            var text = Encoding.UTF8.GetBytes(string.Join('\n', lines.Distinct()) + "\n");
            await WriteInPlaceAsync(path + ".tmp", text, ct);
            await WriteInPlaceAsync(path, text, ct);
        }

        private static async Task WriteInPlaceAsync(string path, byte[] text, CancellationToken ct)
        {
            var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, BufferSize = 0 };
            if (!OperatingSystem.IsWindows())
            {
                // The Collector reads it through its group (the folder's, deploy/local/docker-compose.yml).
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            }
            await using var file = new FileStream(path, options);
            // Emptied, then written in one call: the Collector keeps what it has while the file is empty, and the last change it sees is the whole file.
            file.SetLength(0);
            await file.WriteAsync(text, ct);
            file.Flush(flushToDisk: true);
        }

        /// <summary>The shared tokens' lines as they are (a token and a name; the Collector reads the first field).</summary>
        private IEnumerable<string> Legacy()
            => options.Value.LegacyFile is { Length: > 0 } file && System.IO.File.Exists(file)
                ? System.IO.File.ReadLines(file).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#') && !SourceTokenText.IsToken(l.Split(' ')[0]))
                : [];

        private static IEnumerable<string> Tokens(string path)
            => Lines(path).Concat(Lines(path + ".tmp"));

        private static IEnumerable<string> Lines(string path)
            => System.IO.File.Exists(path) ? System.IO.File.ReadLines(path).Select(l => l.Trim()) : [];
    }
}
