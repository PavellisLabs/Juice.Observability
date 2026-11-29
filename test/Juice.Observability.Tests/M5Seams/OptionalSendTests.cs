using System.Diagnostics.Metrics;
using Juice.Notifications;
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

        private static Exception? RefuseRecipients(NotificationToSend r, int _)
            => r.IdempotencyKey == "optional" ? new NotificationRefusedException(ErrorCodes.RecipientNotAllowed, "no resolver") : null;

        [Fact]
        public async Task Optional_refused_recipients_dropped_counted_others_sent()
        {
            var (services, queue, client) = Setup(RefuseRecipients);
            var counted = new List<(string Call, string Code)>();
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
            queue.Add("m", new ModuleOptionalSend(Send("optional")));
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
            queue.Add("m", new ModuleOptionalSend(Send("optional")));

            await Assert.ThrowsAsync<NotificationRefusedException>(() => ModuleNotificationFlush.FlushAsync(services, "m", Ct));
        }

        [Fact]
        public async Task NonOptional_refused_recipients_still_throws()
        {
            var (services, queue, client) = Setup(RefuseRecipients);
            queue.Add("m", Send("optional"));
            queue.Add("m", Send("after"));

            var refused = await Assert.ThrowsAsync<NotificationRefusedException>(() => ModuleNotificationFlush.FlushAsync(services, "m", Ct));

            Assert.Equal(ErrorCodes.RecipientNotAllowed, refused.Code);
            Assert.Empty(client.Sent);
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
