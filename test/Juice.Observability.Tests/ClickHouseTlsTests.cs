using System.Security.Authentication;
using ClickHouse.Driver.ADO;
using Juice.Observability.Discovery;

namespace Juice.Observability.Tests
{
    /// <summary>G1: the stack's ClickHouse takes TLS only on the network (deploy/local/clickhouse/tls.xml), and the API trusts its CA by ClickHouse:CaFile.</summary>
    public class ClickHouseTlsTests
    {
        [Fact]
        public async Task The_stack_CA_is_trusted_for_ClickHouse_Async()
        {
            LocalStack.RequireAvailable();
            await using var connection = new ClickHouseOptions { CaFile = LocalStack.CaFile }.Open(LocalStack.ClickHouseReader);

            Assert.Equal(1, Convert.ToInt32(await SelectOneAsync(connection)));
        }

        [Fact]
        public async Task Without_the_CA_the_certificate_is_refused_Async()
        {
            LocalStack.RequireAvailable();
            await using var connection = new ClickHouseOptions().Open(LocalStack.ClickHouseReader);

            var e = await Assert.ThrowsAnyAsync<Exception>(() => SelectOneAsync(connection));
            Assert.NotNull(Innermost<AuthenticationException>(e));
        }

        [Fact]
        public async Task Plain_HTTP_is_refused_Async()
        {
            LocalStack.RequireAvailable();
            await using var connection = new ClickHouseOptions().Open(LocalStack.ClickHouseReader.Replace("Protocol=https", "Protocol=http"));

            await Assert.ThrowsAnyAsync<Exception>(() => SelectOneAsync(connection));
        }

        private static async Task<object?> SelectOneAsync(ClickHouseConnection connection)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        }

        private static T? Innermost<T>(Exception? e) where T : Exception
        {
            for (; e is not null; e = e.InnerException) if (e is T found) return found;
            return null;
        }
    }
}
