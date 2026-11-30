using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NotificationsDbContext = Juice.Notifications.Data.NotificationsDbContext;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// What 2.0 claims and nothing else covered, live: an email integration declared in a provisioning file reaching a real SMTP server
    /// (Mailpit on the notifications stack). The Slack delivery and the acknowledgement stopping an escalation are the escalation module's (core 2.0 M5 D3):
    /// they are in its parity list under the same names.
    /// </summary>
    [Trait("Milestone", "M50")]
    public sealed class LiveChannelDeliveryTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const int MailpitSmtpPort = 1026, MailpitApiPort = 8026;

        private static bool Listening(int port)
        {
            try
            {
                using var client = new TcpClient();
                return client.ConnectAsync(IPAddress.Loopback, port).Wait(TimeSpan.FromSeconds(1)) && client.Connected;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ─── Email ─────────────────────────────────────────────────────────────

        [Fact]
        public async Task Email_ProvisionedSmtpIntegration_ReachesMailpit_WithTheTemplatesSubjectAndBody()
        {
            LocalStack.RequireAvailable();
            Assert.SkipUnless(Listening(MailpitSmtpPort) && Listening(MailpitApiPort), "Mailpit (the notifications stack's, SMTP 1026, API 8026) isn't running");
            await using var database = await LocalStack.CreateDatabaseAsync();
            var recipient = $"m50-{Guid.NewGuid():N}@example.invalid";
            await using var file = ProvisionedHost.WriteIntegration("mail", new
            {
                channel = "email", kind = "smtp", settings = new { server = "local", from = "alerts@example.invalid" },
                targets = new Dictionary<string, object> { ["ops"] = new { address = recipient } },
            }, "ops");
            var settings = ProvisionedHost.Settings(file.Path);
            settings["Notifications:Delivery:SmtpServers:local:Host"] = "localhost";
            settings["Notifications:Delivery:SmtpServers:local:Port"] = MailpitSmtpPort.ToString();
            settings["Notifications:Delivery:SmtpServers:local:Security"] = "None";
            await using var factory = new ApiTests.ApiFactory(database, settings: settings);
            _ = factory.Server;
            var (_, transition) = await ProducerAdapterTests.FireAsync(database);

            await ProducerAdapterTests.PlanAsync(factory, database, transition);

            using var mailpit = new HttpClient { BaseAddress = new Uri($"http://localhost:{MailpitApiPort}") };
            JsonElement? message = null;
            await ProvisionedHost.WaitAsync(() =>
            {
                var found = JsonDocument.Parse(mailpit.GetStringAsync($"/api/v1/search?query={Uri.EscapeDataString($"to:{recipient}")}", Ct).GetAwaiter().GetResult()).RootElement;
                message = found.GetProperty("messages").GetArrayLength() > 0 ? found.GetProperty("messages")[0].Clone() : null;
                return message is not null;
            }, "the email to reach Mailpit");
            Assert.StartsWith("[Juice]", message!.Value.GetProperty("Subject").GetString());
            var full = JsonDocument.Parse(await mailpit.GetStringAsync($"/api/v1/message/{message.Value.GetProperty("ID").GetString()}", Ct)).RootElement;
            Assert.Equal("alerts@example.invalid", full.GetProperty("From").GetProperty("Address").GetString());
            var text = full.GetProperty("Text").GetString()!;
            Assert.Contains("Orders errors", text);
            Assert.Contains("orders-errors", text);
            await ProvisionedHost.WaitAsync(() =>
            {
                using var scope = factory.Services.CreateScope();
                return scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Deliveries.AsNoTracking()
                    .Any(d => d.Channel == "email" && (d.Status == Juice.Notifications.DeliveryStatus.Delivered || d.Status == Juice.Notifications.DeliveryStatus.Accepted));
            }, "the email delivery to be marked delivered");
        }
    }
}
