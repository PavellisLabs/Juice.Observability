using Juice.Observability.Tests.Legacy;
using System.Text.Json;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Health.Delivery;
using Juice.Observability.Data;
using Juice.Observability.Rules.Notifications;

namespace Juice.Observability.Tests
{
    /// <summary>The rules of Phase 6 that need no database: what a silence matches, what happens to what it held, how an escalation moves, and what a channel writes.</summary>
    public class NotificationLogicTests
    {
        private static readonly DateTimeOffset Start = new(2026, 11, 2, 22, 0, 0, TimeSpan.Zero);
        private static readonly AlertContext Orders = new("errors", "service:shop/orders@production", AlertSeverity.Warning);

        private static Silence Silence(string[]? rules = null, string? service = null, string? environment = null, string? host = null, AlertSeverity? maximum = null, bool all = false,
            bool weekly = false, TimeSpan? length = null, DateTimeOffset? cancelled = null, DateTimeOffset? starts = null) => new()
            {
                Comment = "x", CreatedBy = "x", RuleKeys = rules ?? [], Service = service, Environment = environment, Host = host, MaximumSeverity = maximum, AllAlerts = all,
                StartsAt = starts ?? Start, EndsAt = (starts ?? Start) + (length ?? TimeSpan.FromHours(2)), RepeatWeekly = weekly, CancelledAt = cancelled,
            };

        [Theory]
        [InlineData("service:shop/orders@production", "shop/orders", "production", null)]
        [InlineData("service:orders@staging", "orders", "staging", null)]
        [InlineData("service:a@b@production", "a@b", "production", null)]
        [InlineData("host:db-1", null, null, "db-1")]
        [InlineData("environment:production", null, "production", null)]   // ServiceDown's alert for a whole environment: the route's and the silence's environment is read from it
        public void A_subject_is_read_from_its_key(string key, string? service, string? environment, string? host)
        {
            var context = new AlertContext("r", key, AlertSeverity.Info);
            Assert.Equal((service, environment, host), (context.Service, context.Environment, context.Host));
        }

        [Fact]
        public void A_one_off_silence_is_active_only_between_its_times()
        {
            var silence = Silence();
            Assert.False(SilenceMatcher.IsActive(silence, Start.AddSeconds(-1)));
            Assert.True(SilenceMatcher.IsActive(silence, Start));
            Assert.True(SilenceMatcher.IsActive(silence, Start.AddHours(2).AddSeconds(-1)));
            Assert.False(SilenceMatcher.IsActive(silence, Start.AddHours(2)));
            Assert.False(SilenceMatcher.IsActive(Silence(cancelled: Start), Start.AddHours(1)));
        }

        [Fact]
        public void A_weekly_window_comes_back_each_week_until_cancelled()
        {
            var window = Silence(weekly: true);
            Assert.True(SilenceMatcher.IsActive(window, Start.AddHours(1)));
            Assert.False(SilenceMatcher.IsActive(window, Start.AddDays(3)));
            Assert.True(SilenceMatcher.IsActive(window, Start.AddDays(7).AddHours(1)));
            Assert.False(SilenceMatcher.IsActive(window, Start.AddDays(7).AddHours(2)));
            Assert.True(SilenceMatcher.IsActive(window, Start.AddDays(70).AddMinutes(1)));
            Assert.False(SilenceMatcher.IsActive(Silence(weekly: true, cancelled: Start), Start.AddDays(7).AddHours(1)));
            Assert.False(SilenceMatcher.IsActive(window, Start.AddDays(-7).AddHours(1)));
        }

        [Fact]
        public void A_hold_ends_at_the_silence_s_end_or_this_week_s_window_end_and_holds_nothing_outside_it()
        {
            Assert.Equal(Start.AddHours(2), SilenceMatcher.HoldsUntil(Silence(), Start.AddMinutes(30)));
            Assert.Null(SilenceMatcher.HoldsUntil(Silence(), Start.AddHours(2)));
            Assert.Null(SilenceMatcher.HoldsUntil(Silence(cancelled: Start), Start.AddMinutes(30)));
            var window = Silence(weekly: true);
            Assert.Equal(Start.AddDays(14).AddHours(2), SilenceMatcher.HoldsUntil(window, Start.AddDays(14).AddMinutes(45)));
            Assert.Null(SilenceMatcher.HoldsUntil(window, Start.AddDays(14).AddHours(3)));
        }

        [Fact]
        public void Back_to_back_and_overlapping_holds_chain_to_the_last_end_and_a_gap_stops_the_chain()
        {
            var first = Silence();                                                                  // 0 h to 2 h
            var next = Silence(starts: Start.AddHours(2), length: TimeSpan.FromHours(3));            // starts as the first ends
            var overlap = Silence(starts: Start.AddHours(4), length: TimeSpan.FromHours(2));
            var later = Silence(starts: Start.AddHours(7), length: TimeSpan.FromHours(2));           // after a gap
            Assert.Equal(Start.AddHours(6), SilenceMatcher.HeldUntil([first, next, overlap, later], Start.AddMinutes(30)));
            Assert.Null(SilenceMatcher.HeldUntil([later], Start.AddMinutes(30)));
            var always = Silence(weekly: true, length: TimeSpan.FromDays(7));
            Assert.NotNull(SilenceMatcher.HeldUntil([always], Start.AddMinutes(30)));                // a never-ending chain still answers
        }

        public static TheoryData<string, bool> Scopes => new()
        {
            { "rule", true }, { "other-rule", false }, { "full-service", true }, { "short-service", true }, { "other-service", false }, { "environment", true }, { "other-environment", false },
            { "host", false }, { "at-severity", true }, { "below-severity", false }, { "all", true }, { "none", false }, { "two-fields-one-wrong", false },
        };

        [Theory]
        [MemberData(nameof(Scopes))]
        public void A_silence_matches_only_its_scope(string scope, bool expected)
        {
            var silence = scope switch
            {
                "rule" => Silence(rules: ["errors"]),
                "other-rule" => Silence(rules: ["latency"]),
                "full-service" => Silence(service: "shop/orders"),
                "short-service" => Silence(service: "orders"),
                "other-service" => Silence(service: "shop/billing"),
                "environment" => Silence(environment: "production"),
                "other-environment" => Silence(environment: "staging"),
                "host" => Silence(host: "db-1"),
                "at-severity" => Silence(maximum: AlertSeverity.Warning),
                "below-severity" => Silence(maximum: AlertSeverity.Info),
                "all" => Silence(all: true),
                "none" => Silence(),
                _ => Silence(service: "shop/orders", environment: "staging"),
            };
            Assert.Equal(expected, SilenceMatcher.Matches(silence, Orders));
        }

        [Fact]
        public void A_silence_of_an_environment_covers_its_environment_alert_and_the_label_a_route_matches_is_set()
        {
            var down = new AlertContext("service-down", "environment:production", AlertSeverity.Critical);

            Assert.True(SilenceMatcher.Matches(Silence(environment: "production"), down));
            Assert.False(SilenceMatcher.Matches(Silence(environment: "staging"), down));
            Assert.False(SilenceMatcher.Matches(Silence(service: "orders"), down));   // no service is named
            // ProducerAdapter's "environment" label and AlertEscalationContext's environment both read this property.
            Assert.Equal("production", down.Environment);
        }

        [Fact]
        public void A_silence_on_warnings_lets_a_critical_alert_through()
            => Assert.False(SilenceMatcher.Matches(Silence(maximum: AlertSeverity.Warning), Orders with { Severity = AlertSeverity.Critical }));

        [Theory]
        [InlineData(NotificationPlan.Firing, AlertState.Firing, false, false, true, HeldOutcome.Send)]
        [InlineData(NotificationPlan.Firing, AlertState.Resolved, false, false, true, HeldOutcome.Drop)]
        [InlineData(NotificationPlan.Escalated, AlertState.Firing, true, false, true, HeldOutcome.Send)]
        [InlineData(NotificationPlan.Escalated, AlertState.Resolved, true, false, true, HeldOutcome.Drop)]
        [InlineData(NotificationPlan.Resolved, AlertState.Resolved, true, false, true, HeldOutcome.Send)]
        [InlineData(NotificationPlan.Resolved, AlertState.Resolved, false, false, true, HeldOutcome.Drop)]
        // Acknowledged while held: someone is on it, so the firing is noise. A step follows its policy.
        [InlineData(NotificationPlan.Firing, AlertState.Firing, false, true, true, HeldOutcome.Drop)]
        [InlineData(NotificationPlan.Firing, AlertState.Firing, false, true, false, HeldOutcome.Drop)]
        [InlineData(NotificationPlan.Escalated, AlertState.Firing, true, true, true, HeldOutcome.Drop)]
        [InlineData(NotificationPlan.Escalated, AlertState.Firing, true, true, false, HeldOutcome.Send)]
        // A resolve still reaches whoever heard the firing, acknowledged or not.
        [InlineData(NotificationPlan.Resolved, AlertState.Resolved, true, true, true, HeldOutcome.Send)]
        public void What_a_silence_held_is_sent_only_if_it_still_matters(string @event, AlertState state, bool told, bool acknowledged, bool stopsOnAcknowledge, HeldOutcome expected)
            => Assert.Equal(expected, HeldNotification.Decide(@event, state, told, acknowledged, stopsOnAcknowledge));


        [Theory]
        [InlineData(AlertState.Resolved, false, true, true, false, true, EscalationAction.Stop, "resolved")]
        [InlineData(AlertState.Firing, true, true, true, false, true, EscalationAction.Stop, "acknowledged")]
        [InlineData(AlertState.Firing, true, false, true, false, true, EscalationAction.Notify, null)]
        [InlineData(AlertState.Firing, false, true, false, false, true, EscalationAction.Stop, "policy_disabled")]
        [InlineData(AlertState.Firing, false, true, true, false, false, EscalationAction.Wait, null)]
        [InlineData(AlertState.Firing, false, true, true, true, true, EscalationAction.Hold, "silenced")]
        [InlineData(AlertState.Firing, false, true, true, false, true, EscalationAction.Notify, null)]
        // A stop comes before anything else: being silenced or not yet due doesn't keep a finished escalation alive.
        [InlineData(AlertState.Resolved, false, true, true, true, false, EscalationAction.Stop, "resolved")]
        public void An_escalation_moves_according_to_its_policy(AlertState state, bool acknowledged, bool stopOnAcknowledge, bool enabled, bool silenced, bool due, EscalationAction action, string? reason)
        {
            var next = EscalationDecision.Next(state, acknowledged, stopOnAcknowledge, enabled, silenced, due ? Start : Start.AddMinutes(1), Start);
            Assert.Equal((action, reason), next);
        }

        public static TheoryData<IncidentState, IncidentState, bool> Moves => new()
        {
            { IncidentState.Open, IncidentState.Investigating, true }, { IncidentState.Open, IncidentState.Mitigated, true }, { IncidentState.Open, IncidentState.Resolved, true },
            { IncidentState.Investigating, IncidentState.Mitigated, true }, { IncidentState.Investigating, IncidentState.Resolved, true }, { IncidentState.Mitigated, IncidentState.Investigating, true },
            { IncidentState.Mitigated, IncidentState.Resolved, true }, { IncidentState.Resolved, IncidentState.Investigating, true },
            { IncidentState.Open, IncidentState.Open, false }, { IncidentState.Investigating, IncidentState.Open, false }, { IncidentState.Mitigated, IncidentState.Open, false },
            { IncidentState.Resolved, IncidentState.Open, false }, { IncidentState.Resolved, IncidentState.Mitigated, false }, { IncidentState.Resolved, IncidentState.Resolved, false },
        };

        [Theory]
        [MemberData(nameof(Moves))]
        public void An_incident_moves_only_along_its_lifecycle(IncidentState from, IncidentState to, bool allowed)
            => Assert.Equal(allowed, IncidentLifecycle.CanMove(from, to));

        [Theory]
        [InlineData("env:JUICE_WEBHOOK_OPS", true)]
        [InlineData("env:JUICE_WEBHOOK_", false)]
        [InlineData("env:DB_PASSWORD", false)]
        [InlineData("file:/run/juice/ops", true)]
        [InlineData("file:/run/juice/../../etc/passwd", false)]
        [InlineData("file:/etc/passwd", false)]
        [InlineData("file:/run/juice/deep/ops", false)]
        [InlineData("file:relative", false)]
        [InlineData("hunter2", false)]
        public void A_reference_from_the_api_can_only_name_what_the_deployment_set_aside(string reference, bool allowed)
        {
            var directory = OperatingSystem.IsWindows() ? "D:\\run\\juice" : "/run/juice";
            var path = OperatingSystem.IsWindows() ? reference.Replace("file:/run/juice", "file:D:\\run\\juice").Replace("/", "\\").Replace("file:\\etc", "file:D:\\etc") : reference;
            Assert.Equal(allowed, SecretReference.IsAllowedFromApi(path, "JUICE_WEBHOOK_", directory));
        }

        [Fact]
        public void Without_a_folder_the_api_cant_name_files_at_all()
            => Assert.False(SecretReference.IsAllowedFromApi("file:/run/juice/ops", "JUICE_WEBHOOK_", null));

        private static string Payload(string subject = "service:shop/orders@production", string type = NotificationPlan.Firing, string ruleName = "Orders errors", double? value = 0.25) => JsonSerializer.Serialize(new
        {
            id = Guid.NewGuid(), type, tenant = "t", escalation = (object?)null,
            alert = new { id = Guid.NewGuid(), rule = "orders-errors", ruleName, severity = "Critical", state = "Firing", subject, value, reason = "breach" },
        }, JsonSerializerOptions.Web);

        [Fact]
        public void A_service_name_cant_page_a_slack_channel_or_add_a_link()
        {
            var body = ChannelFormatter.SlackBody(NotificationView.Parse(Payload("service:<!channel> <http://evil.example|x>@production")), null);
            var text = JsonDocument.Parse(body).RootElement.GetProperty("blocks")[1].GetProperty("text").GetProperty("text").GetString()!;
            Assert.DoesNotContain("<!channel>", text);
            Assert.DoesNotContain("<http://evil.example", text);
            Assert.Contains("&lt;!channel&gt;", text);
        }

        [Fact]
        public void A_service_name_cant_add_a_link_in_teams()
        {
            var body = ChannelFormatter.TeamsBody(NotificationView.Parse(Payload("service:[click](http://evil.example)@production")), null);
            Assert.DoesNotContain("[click]", body);
            var content = JsonDocument.Parse(body).RootElement.GetProperty("attachments")[0];
            Assert.Equal("application/vnd.microsoft.card.adaptive", content.GetProperty("contentType").GetString());
            Assert.Equal("AdaptiveCard", content.GetProperty("content").GetProperty("type").GetString());
        }

        [Fact]
        public void A_rule_name_cant_add_a_mail_header()
        {
            var (subject, body) = ChannelFormatter.Email(NotificationView.Parse(Payload(ruleName: "Errors\r\nBcc: evil@example.com")), null);
            Assert.DoesNotContain('\n', subject);
            Assert.DoesNotContain('\r', subject);
            Assert.Contains("service:shop/orders@production: 0.25", body);
        }

        [Fact]
        public void A_notification_says_no_data_instead_of_zero()
            => Assert.Contains("no data", ChannelFormatter.Email(NotificationView.Parse(Payload(value: null)), null).Body);

        [Fact]
        public void A_link_appears_only_when_the_console_address_is_known()
        {
            var view = NotificationView.Parse(Payload());
            Assert.DoesNotContain("/alerts/", ChannelFormatter.SlackBody(view, null));
            Assert.Contains($"https://console.example/alerts/{view.Alerts[0].AlertId}", ChannelFormatter.SlackBody(view, "https://console.example/"));
            Assert.Contains($"https://console.example/alerts/{view.Alerts[0].AlertId}", ChannelFormatter.TeamsBody(view, "https://console.example"));
            Assert.Contains($"https://console.example/alerts/{view.Alerts[0].AlertId}", ChannelFormatter.Email(view, "https://console.example").Body);
        }

        [Fact]
        public void A_group_counts_everything_and_lists_a_bounded_few()
        {
            var id = Guid.NewGuid();
            var payload = NotificationView.Group(id, NotificationPlan.Firing, Start, Enumerable.Range(0, 15).Select(i => Payload($"service:s{i}@production")));
            var view = NotificationView.Parse(payload);
            Assert.Equal((NotificationPlan.Firing, 15), (view.Event, view.Alerts.Count));
            Assert.Equal("Firing: 15 alerts", ChannelFormatter.Title(view));
            var body = ChannelFormatter.SlackBody(view, null);
            Assert.Contains("s9@", body);
            Assert.DoesNotContain("s10@", body);
            Assert.Contains("and 5 more", body);
            using var document = JsonDocument.Parse(payload);
            Assert.Equal((id, NotificationView.GroupType, 15), (document.RootElement.GetProperty("id").GetGuid(), document.RootElement.GetProperty("type").GetString(), document.RootElement.GetProperty("count").GetInt32()));
        }
    }
}
