using Npgsql;

namespace Juice.Observability.Tests
{
    /// <summary>G1: the stack's PostgreSQL takes TLS only (deploy/local/postgres/pg_hba.conf); every other stack test connects over it.</summary>
    public class PostgresTlsTests
    {
        [Fact]
        public async Task A_connection_without_TLS_is_refused_Async()
        {
            LocalStack.RequireAvailable();
            var plain = new NpgsqlConnectionStringBuilder(LocalStack.PostgresConnection("juice_observability")) { SslMode = SslMode.Disable, Pooling = false };
            await using var connection = new NpgsqlConnection(plain.ConnectionString);

            var e = await Assert.ThrowsAsync<PostgresException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
            Assert.Equal(PostgresErrorCodes.InvalidAuthorizationSpecification, e.SqlState);
            Assert.Contains("no encryption", e.MessageText);
        }
    }
}
