using System.Diagnostics.Metrics;
using Juice.Notifications;
using Juice.Observability.Api;
using Juice.Observability.Notifications;
using Juice.Observability.Tests.Incidents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>A module's optional send (core 2.0 M5, A6, W-29): dropped and counted when its recipients are refused, never failing the save. No database.</summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class OptionalSendTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static (IServiceProvider Services, ModuleNotificationQueue Queue, IncidentNoticeTests.RecordingClient Client) Setup(Func<NotificationToSend, int, Exception?> refuse)
        {
            var queue = new ModuleNotificationQueue();
            var client = new IncidentNoticeTests.RecordingClient(refuse);
            var services = new ServiceCollection()
                .AddSingleton(queue).AddSingleton<INotificationClient>(client).AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance)
                .BuildServiceProvider();
            return (services, queue, client);
        }

        private static NotificationToSend Send(string key) => new("observability.sample.ping", key);

        private static NotificationToSend WithRecipients(string key, params NotificationRecipientSpec[] recipients) => Send(key) with { Recipients = recipients };

        private static readonly NotificationRecipientSpec Role = new(RecipientKinds.Role, Id: "admin", Resolver: "signed-in");
        private static readonly NotificationRecipientSpec Address = new("address", "email", "ops@example.invalid");

        private static Exception? RefuseRecipients(NotificationToSend r, int _)
            => r.IdempotencyKey == "optional"
                ? new NotificationRefusedException(ErrorCodes.RecipientNotAllowed, "no resolver", [new NotificationFieldError("/recipients/0", "no resolver")])
                : null;

        [Fact]
        public async Task Optional_refusal_of_a_non_role_recipient_still_throws()
        {
            // A forbidden external recipient is a module bug: the pointer names recipient 1, an address, even though recipient 0 is a role.
            var (services, queue, client) = Setup((r, _) => new NotificationRefusedException(ErrorCodes.RecipientNotAllowed, "no",
                [new NotificationFieldError("/recipients/0", "no"), new NotificationFieldError("/recipients/1", "no")]));
            queue.Add("m", new ModuleOptionalSend(WithRecipients("optional", Role, Address)));

            await Assert.ThrowsAsync<NotificationRefusedException>(() => ModuleNotificationFlush.FlushAsync(services, "m", Ct));
            Assert.Empty(client.Sent);
        }

        [Fact]
        public async Task Optional_refusal_without_field_errors_still_throws()
        {
            var (services, queue, _) = Setup((r, _) => new NotificationRefusedException(ErrorCodes.RecipientNotAllowed, "no"));
            queue.Add("m", new ModuleOptionalSend(WithRecipients("optional", Role)));

            await Assert.ThrowsAsync<NotificationRefusedException>(() => ModuleNotificationFlush.FlushAsync(services, "m", Ct));
        }

        // The counter is process-wide, so parallel tests refusing requests add to it too; a measurement is taken only on the async flow that set this.
        private static readonly AsyncLocal<List<(string Call, string Code)>?> Counting = new();

        [Fact]
        public async Task Optional_refused_recipients_dropped_counted_others_sent()
        {
            var (services, queue, client) = Setup(RefuseRecipients);
            var counted = new List<(string Call, string Code)>();
            Counting.Value = counted;
            using var listener = new MeterListener();
            listener.InstrumentPublished = (i, l) =>
            {
                if (i.Meter.Name == "Juice.Observability" && i.Name == "juice.observability.notifications.refused")
                {
                    l.EnableMeasurementEvents(i);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                if (Counting.Value is null)
                {
                    return;
                }
                string call = "", code = "";
                foreach (var t in tags)
                {
                    if (t.Key == "call")
                    {
                        call = (string)t.Value!;
                    }
                    else if (t.Key == "code")
                    {
                        code = (string)t.Value!;
                    }
                }
                lock (counted)
                {
                    counted.Add((call, code));
                }
            });
            listener.Start();
            queue.Add("m", Send("first"));
            queue.Add("m", new ModuleOptionalSend(WithRecipients("optional", Role)));
            queue.Add("m", Send("last"));

            await ModuleNotificationFlush.FlushAsync(services, "m", Ct);

            Assert.Equal(["first", "last"], client.Sent.Select(s => s.IdempotencyKey));
            Assert.Equal([("send", "inbox_off")], counted);
            Assert.False(queue.Pending("m"));
        }

        [Fact]
        public async Task Optional_other_refusal_still_throws()
        {
            var (services, queue, _) = Setup((r, _) => new NotificationRefusedException(ErrorCodes.NotFound, "x"));
            queue.Add("m", new ModuleOptionalSend(WithRecipients("optional", Role)));

            await Assert.ThrowsAsync<NotificationRefusedException>(() => ModuleNotificationFlush.FlushAsync(services, "m", Ct));
        }

        [Fact]
        public async Task NonOptional_refused_recipients_still_throws()
        {
            var (services, queue, client) = Setup(RefuseRecipients);
            queue.Add("m", WithRecipients("optional", Role));
            queue.Add("m", Send("after"));

            var refused = await Assert.ThrowsAsync<NotificationRefusedException>(() => ModuleNotificationFlush.FlushAsync(services, "m", Ct));

            Assert.Equal(ErrorCodes.RecipientNotAllowed, refused.Code);
            Assert.Empty(client.Sent);
        }

        [Fact]
        public async Task Real_pipeline_optional_roles_refused_leaves_no_request_or_correlation_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await Juice.Observability.Tests.Modules.ModuleTestHost.StartAsync(
                b => b.AddObservabilityModule<Juice.Observability.Tests.ModuleNotifications.NotifySampleModule>(), database, hostedServices: true);
            await Exec(database, "UPDATE notifications.recipient_resolvers SET enabled = false WHERE key = 'signed-in'");
            var key = $"a6:{Guid.NewGuid()}";

            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<Juice.Observability.Data.PlatformDbContext>();
                await using var transaction = await db.Database.BeginTransactionAsync(Ct);
                scope.ServiceProvider.GetRequiredKeyedService<IModuleNotifications>(Juice.Observability.Tests.ModuleNotifications.NotifySampleModule.Name)
                    .EnqueueOptional(new NotificationToSend(Juice.Observability.Tests.ModuleNotifications.NotifySampleModule.Ping, key) { CorrelationKey = key, Recipients = [Role] });

                await ModuleNotificationFlush.FlushAsync(scope.ServiceProvider, Juice.Observability.Tests.ModuleNotifications.NotifySampleModule.Name, Ct);
                await transaction.CommitAsync(Ct);
            }

            Assert.Equal(0, await Count(database, $"SELECT count(*) FROM notifications.requests WHERE idempotency_key = '{key}' OR correlation_key = '{key}'"));
            Assert.Equal(0, await Count(database, $"SELECT count(*) FROM notifications.correlations WHERE key = '{key}'"));
        }

        private static async Task Exec(ScratchDatabase database, string sql)
        {
            await using var connection = new Npgsql.NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        private static async Task<long> Count(ScratchDatabase database, string sql)
        {
            await using var connection = new Npgsql.NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
        }

        [Fact]
        public void Interface_default_for_other_implementers_throws_not_supported()
        {
            IModuleNotifications other = new Plain();
            Assert.Throws<NotSupportedException>(() => other.EnqueueOptional(Send("k")));
        }

        private sealed class Plain : IModuleNotifications
        {
            public void Enqueue(NotificationToSend notification) { }
        }
    }
}
