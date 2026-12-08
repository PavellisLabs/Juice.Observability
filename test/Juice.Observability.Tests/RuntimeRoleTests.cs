using System.Diagnostics;
using System.Net.Http.Json;
using Juice.Observability.Api;
using Juice.Observability.Tests.Modules;
using Npgsql;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// G3 (whitebook W-70): the migrator migrates (<c>Database:MigrateOnly</c>), deploy/local/postgres/runtime-role.sh grants the API's role rows
    /// only, and the API runs as that role. Each test makes a role of its own (roles are the server's, not the database's) and drops it.
    /// </summary>
    public sealed class RuntimeRoleTests : IAsyncDisposable
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly string _role = "zt_runtime_" + Guid.NewGuid().ToString("N")[..10];
        private const string Password = "runtime-role-test";
        private ScratchDatabase? _database;

        private static string Repo()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        private string Runtime => new NpgsqlConnectionStringBuilder(_database!.ConnectionString) { Username = _role, Password = Password }.ConnectionString;

        private async Task<ScratchDatabase> EmptyAsync() => _database = await LocalStack.CreateEmptyDatabaseAsync();

        /// <summary>The migrator's run: what platform-migrate does.</summary>
        private async Task MigrateOnlyAsync()
        {
            var builder = CoreHost.CreateBuilder(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Platform"] = _database!.ConnectionString, ["Database:MigrateOnly"] = "true", ["Platform:TenantKey"] = LocalStack.TenantKey,
            });
            builder.Services.AddJuiceObservability(builder.Configuration);
            await using var app = builder.Build();
            Assert.True(await app.MigrateOnlyAsync(Ct));
        }

        /// <summary>What postgres-access does: the script, in the stack's PostgreSQL container, as the owner.</summary>
        private void GrantRuntimeRole()
        {
            var info = new ProcessStartInfo("docker") { WorkingDirectory = LocalStack.DeployDirectory!, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            // run-all names the stack's container; otherwise the deploy folder's compose project.
            var container = Environment.GetEnvironmentVariable("POSTGRES_CONTAINER");
            string[] exec = string.IsNullOrEmpty(container) ? ["compose", "exec", "-T"] : ["exec", "-i"];
            foreach (var arg in exec.Concat(["-e", "PGUSER=juice", "-e", $"PGDATABASE={_database!.Name}", "-e", $"RUNTIME_ROLE={_role}",
                "-e", $"RUNTIME_PASSWORD={Password}", string.IsNullOrEmpty(container) ? "postgres" : container, "sh", "-s"]))
            {
                info.ArgumentList.Add(arg);
            }
            using var process = Process.Start(info)!;
            process.StandardInput.Write(File.ReadAllText(Path.Combine(Repo(), "deploy", "local", "postgres", "runtime-role.sh")).ReplaceLineEndings("\n"));
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync(Ct);
            Assert.True(process.WaitForExit(60_000), "runtime-role.sh timed out");
            Assert.True(process.ExitCode == 0, error.Result);
        }

        private async Task OwnerAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(_database!.ConnectionString);
            await connection.OpenAsync(Ct);
            await new NpgsqlCommand(sql, connection).ExecuteNonQueryAsync(Ct);
        }

        private async Task<string?> AsRuntimeAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(Runtime);
            await connection.OpenAsync(Ct);
            try
            {
                return (await new NpgsqlCommand(sql, connection).ExecuteScalarAsync(Ct))?.ToString();
            }
            catch (PostgresException e)
            {
                return e.SqlState;
            }
        }

        private Task<ModuleTestHost> StartAsRuntimeAsync()
            => ModuleTestHost.StartAsync(hostedServices: true, settings: new Dictionary<string, string?>
            {
                ["ConnectionStrings:Platform"] = Runtime, ["Database:Migrate"] = "false", ["Retention:Enabled"] = "true",
            });

        [Fact]
        public async Task The_API_runs_as_the_runtime_role_which_writes_rows_but_not_the_schema_Async()
        {
            LocalStack.RequireAvailable();
            await EmptyAsync();
            await MigrateOnlyAsync();
            GrantRuntimeRole();

            // It starts (the tenant row is its first write) and reads and writes through the API.
            await using (var host = await StartAsRuntimeAsync())
            {
                var changes = $"/api/v1/tenants/{await AsRuntimeAsync("SELECT id FROM tenants")}/changes";
                using var reported = await host.As("operator").PostAsJsonAsync(changes, new { kind = "deployment", summary = "zt-runtime" }, Ct);
                Assert.True(reported.IsSuccessStatusCode, await reported.Content.ReadAsStringAsync(Ct));
                using var listed = await host.As("viewer").GetAsync(changes, Ct);
                Assert.Contains("zt-runtime", await listed.Content.ReadAsStringAsync(Ct));
            }

            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsRuntimeAsync("CREATE TABLE zt_evil (i int)"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsRuntimeAsync("CREATE SCHEMA zt_evil"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsRuntimeAsync("ALTER TABLE tenants ADD COLUMN zt int"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsRuntimeAsync("TRUNCATE audit_records"));
            // The migration history: read (the start checks it), never written.
            Assert.NotEqual("0", await AsRuntimeAsync("SELECT count(*) FROM \"__EFMigrationsHistory\""));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsRuntimeAsync("DELETE FROM \"__EFMigrationsHistory\""));
        }

        [Fact]
        public async Task A_schema_a_later_migration_adds_is_granted_in_the_same_run_Async()
        {
            LocalStack.RequireAvailable();
            await EmptyAsync();
            await MigrateOnlyAsync();
            GrantRuntimeRole();

            // A module's schema and history, as its migration makes them (the owner), then the grant step that follows every migration.
            await OwnerAsync("CREATE SCHEMA zt_module; CREATE TABLE zt_module.items (id bigserial PRIMARY KEY, v text); CREATE TABLE zt_module.\"__EFMigrationsHistory\" (id text)");
            Assert.Equal("1", await AsRuntimeAsync("INSERT INTO zt_module.items (v) VALUES ('a') RETURNING id"));
            GrantRuntimeRole();
            Assert.Equal("2", await AsRuntimeAsync("INSERT INTO zt_module.items (v) VALUES ('b') RETURNING id"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsRuntimeAsync("INSERT INTO zt_module.\"__EFMigrationsHistory\" VALUES ('x')"));
        }

        [Fact]
        public async Task An_unmigrated_database_stops_the_API_with_what_to_run_Async()
        {
            LocalStack.RequireAvailable();
            await EmptyAsync();
            GrantRuntimeRole();

            var e = await Assert.ThrowsAsync<InvalidOperationException>(StartAsRuntimeAsync);
            Assert.Contains("run the migrator first", e.Message);
        }

        [Fact]
        public async Task A_role_without_its_grants_stops_the_API_with_what_to_run_Async()
        {
            LocalStack.RequireAvailable();
            await EmptyAsync();
            await MigrateOnlyAsync();
            await OwnerAsync($"CREATE ROLE {_role} LOGIN PASSWORD '{Password}'");

            var e = await Assert.ThrowsAsync<InvalidOperationException>(StartAsRuntimeAsync);
            Assert.Contains("postgres/runtime-role.sh", e.Message);
        }

        public async ValueTask DisposeAsync()
        {
            if (_database is null)
            {
                return;
            }
            NpgsqlConnection.ClearPool(new NpgsqlConnection(Runtime));
            await _database.DisposeAsync();
            await using var connection = new NpgsqlConnection(LocalStack.PostgresConnection("postgres"));
            await connection.OpenAsync();
            await new NpgsqlCommand($"DROP ROLE IF EXISTS {_role}", connection).ExecuteNonQueryAsync();
        }
    }
}
