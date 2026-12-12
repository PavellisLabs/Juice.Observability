using Juice.Observability.Tests.Legacy;
using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Notifications;
using Juice.Notifications.Rendering;
using Juice.Observability.Data;
using Juice.Observability.Rules.Notifications;
using Juice.Observability.Notifications;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// The ported default templates (phase-5-plan p5-d8, waves §5.3 M46a) rendered in notifications' own sandbox against the request the producer
    /// adapter sends (the legacy payload without its id), compared with what legacy sends: the webhook body byte for byte but its id, and the chat
    /// and email text as <c>ChannelFormatter</c> writes it.
    /// </summary>
    [Trait("Milestone", "M46c")]
    public class DefaultTemplateTests
    {
        private static readonly Guid TenantId = Guid.Parse("0193f0aa-0000-7000-8000-0000000000f1");

        private static (Rule Rule, Alert Alert, AlertTransition Transition) Alert(AlertState state = AlertState.Firing, double? value = 0.25,
            string subject = "service:shop/orders@production", string ruleName = "Orders errors", string reason = "error rate 25% over 5%",
            Dictionary<string, string>? evidence = null)
        {
            var at = new DateTimeOffset(2026, 11, 26, 9, 30, 15, 123, TimeSpan.Zero);
            var rule = new Rule { TenantId = TenantId, Key = "orders-errors", Name = ruleName, Definition = "{}", DefinitionHash = "h" };
            var alert = new Alert
            {
                TenantId = TenantId, RuleId = rule.Id, DedupKey = "d", SubjectKey = subject, Severity = AlertSeverity.Critical, State = state,
                BreachStartedAt = at.AddMinutes(-3), FiredAt = at, ResolvedAt = state == AlertState.Resolved ? at.AddMinutes(20) : null, Evidence = evidence ?? [],
            };
            var transition = new AlertTransition { TenantId = TenantId, AlertId = alert.Id, ToState = state, At = alert.ResolvedAt ?? at, Value = value, Reason = reason };
            return (rule, alert, transition);
        }

        /// <summary>What the producer adapter sends as <c>data</c>: today's payload minus its id (waves §5.2).</summary>
        private static JsonElement Data(string payload)
        {
            var node = JsonNode.Parse(payload)!.AsObject();
            node.Remove("id");
            return JsonSerializer.SerializeToElement(node);
        }

        private static async Task<string> RenderAsync(string template, string payload, IReadOnlyDictionary<string, string>? links = null)
        {
            return await TemplateWarmUp.RenderAsync(template, new RenderModel(ObservabilityTypes.AlertFiring, 1, "Alert firing", NotificationPriority.High, Data(payload),
                new Dictionary<string, string>(), links ?? new Dictionary<string, string>()), TestContext.Current.CancellationToken);
        }

        /// <summary>The legacy payload as the template writes it before M46-0 gives it the delivery id: the same bytes, with <c>"id":null</c>.</summary>
        private static string WithoutId(string payload, Guid id) => payload.Replace($"\"id\":\"{id}\",\"type\"", "\"id\":null,\"type\"", StringComparison.Ordinal);

        public static TheoryData<string> Events => [NotificationPlan.Firing, NotificationPlan.Resolved];

        [Theory]
        [MemberData(nameof(Events))]
        public async Task The_webhook_body_is_the_legacy_payload_byte_for_byte_but_its_id(string @event)
        {
            var (rule, alert, transition) = Alert(@event == NotificationPlan.Firing ? AlertState.Firing : AlertState.Resolved,
                evidence: new() { ["slo"] = "orders-availability", ["sloName"] = "Orders <available> & \"fast\"" });
            var id = Guid.CreateVersion7();
            var legacy = NotificationPlan.Payload(id, @event, "0193f0aa-0000-7000-8000-0000000000f1", rule, alert, transition, null);

            var body = await RenderAsync(DefaultTemplates.Webhook, legacy);

            Assert.Equal(WithoutId(legacy, id), body);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(0.0)]
        [InlineData(1.5)]
        [InlineData(0.30000000000000004)]
        [InlineData(-42.0)]
        [InlineData(123456789.0)]
        public async Task Values_are_written_as_legacy_writes_them(double? value)
        {
            var (rule, alert, transition) = Alert(value: value);
            var id = Guid.CreateVersion7();
            var legacy = NotificationPlan.Payload(id, NotificationPlan.Firing, "t", rule, alert, transition, null);

            Assert.Equal(WithoutId(legacy, id), await RenderAsync(DefaultTemplates.Webhook, legacy));
        }

        [Fact]
        public async Task Text_a_receiver_could_misread_is_escaped_as_legacy_escapes_it()
        {
            var subject = "service:<script>&\"quote\"+'" + (char)0xE9 + "'" + (char)0x2028 + "@production";
            var (rule, alert, transition) = Alert(subject: subject, ruleName: "Errors\r\nBcc: x", reason: @"a	b\c");
            var id = Guid.CreateVersion7();
            var legacy = NotificationPlan.Payload(id, NotificationPlan.Firing, "t", rule, alert, transition, null);

            Assert.Equal(WithoutId(legacy, id), await RenderAsync(DefaultTemplates.Webhook, legacy));
        }

        [Fact]
        public async Task An_explanation_adds_one_Why_line_to_email_and_inbox_and_leaves_the_webhook_body_unchanged()
        {
            var (rule, alert, transition) = Alert();
            var id = Guid.CreateVersion7();
            var legacy = NotificationPlan.Payload(id, NotificationPlan.Firing, "t", rule, alert, transition, null);
            var node = JsonNode.Parse(legacy)!;
            node["alert"]!["explanation"] = "It failed <b>5 %</b>.\u0007\r\nBcc: x";
            var explained = node.ToJsonString();

            Assert.Equal(WithoutId(legacy, id), await RenderAsync(DefaultTemplates.Webhook, explained));
            Assert.Contains("\n  Reason: error rate 25% over 5%\n  Why: It failed <b>5 %</b>.   Bcc: x",(await RenderAsync(DefaultTemplates.Email, explained)).ReplaceLineEndings("\n"));
            // The inbox text is the explanation alone (it has the reason and the value in their units), the subject as a name.
            Assert.EndsWith("\nIt failed <b>5 %</b>.   Bcc: x", (await RenderAsync(DefaultTemplates.Inbox, explained)).ReplaceLineEndings("\n"));
        }

        [Fact]
        public async Task The_inbox_text_leaves_out_the_subject_the_title_names()
        {
            var (rule, alert, transition) = Alert();
            var node = JsonNode.Parse(NotificationPlan.Payload(Guid.Empty, NotificationPlan.Firing, "t", rule, alert, transition, null))!;
            node["alert"]!["explanation"] = "service:shop/orders@production failed 25% of 400 requests in the last 5 min, above 5%.";

            var inbox = (await RenderAsync(DefaultTemplates.Inbox, node.ToJsonString())).ReplaceLineEndings("\n");
            Assert.StartsWith("Title: Orders errors: shop/orders · production\n", inbox);
            Assert.EndsWith("\nFailed 25% of 400 requests in the last 5 min, above 5%.", inbox);
            // Email keeps the whole sentence: its subject line is the rule, not the service.
            Assert.Contains("Why: service:shop/orders@production failed 25%", (await RenderAsync(DefaultTemplates.Email, node.ToJsonString())).ReplaceLineEndings("\n"));
        }

        [Theory]
        [InlineData(AlertSeverity.Critical, "critical")]
        [InlineData(AlertSeverity.Warning, "high")]
        [InlineData(AlertSeverity.Info, "normal")]
        public void An_alerts_severity_is_its_notifications_priority(AlertSeverity severity, string priority)
            => Assert.Equal(priority, ProducerAdapter.PriorityOf(severity));

        [Fact]
        public async Task The_explanation_is_the_transitions_own_not_a_later_evaluations()
        {
            var (rule, alert, transition) = Alert(value: 0.2);
            rule.Definition = new Rules.RuleDefinition { Template = RuleTemplate.ErrorRate, Threshold = 0.1 }.ToJson();
            // The alert as the planner loads it: a later evaluation found no data.
            alert.Evidence = new() { ["condition"] = "NoData", ["samples"] = "0", ["threshold"] = "0.1", ["recoveryThreshold"] = "0.1" };
            var payload = NotificationPlan.Payload(Guid.Empty, NotificationPlan.Firing, "t", rule, alert, transition, null);
            static string Why(string payload, Rule rule, Alert alert, AlertTransition transition)
                => ProducerAdapter.Data(payload, rule, alert, transition).GetProperty("alert").GetProperty("explanation").GetString()!;

            var explanation = Why(payload, rule, alert, transition);

            // The no-data evaluation's 0 samples are not the firing's: the count is left unknown, not said as 0.
            Assert.StartsWith("service:shop/orders@production failed 20 % of ? requests", explanation);
            Assert.DoesNotContain("no usable data", explanation);

            // A resolution that is not a measured recovery (a disabled rule) claims no recovery; a measured one does.
            var (_, resolved, closed) = Alert(AlertState.Resolved, value: 0.2, reason: "rule_disabled");
            Assert.StartsWith("It was closed without a measured recovery: Rule disabled. It has resolved.", Why(payload, rule, resolved, closed));
            // Every close reason the platform writes reads as words; a module's own reason as it gave it.
            foreach (var (code, words) in new[] { ("rule_changed", "Rule changed"), ("service_forgotten", "Service forgotten"),
                ("cleared_before_firing", "Cleared before firing"), ("probe retired by its module", "probe retired by its module") })
            {
                var (_, a, t) = Alert(AlertState.Resolved, value: 0.2, reason: code);
                Assert.StartsWith($"It was closed without a measured recovery: {words}. It has resolved.", Why(payload, rule, a, t));
            }
            var (_, _, recovered) = Alert(AlertState.Resolved, value: 0.01, reason: "recovered");
            Assert.Contains("failed 1 % of ? requests in the last 5 min, back to at or below 10 %", Why(payload, rule, resolved, recovered));
            // A long sentence is kept whole up to 600 characters, past the 300 plain() allows.
            var node = JsonNode.Parse(payload)!;
            node["alert"]!["explanation"] = new string('x', 500);
            Assert.Contains(new string('x', 500), await RenderAsync(DefaultTemplates.Inbox, node.ToJsonString()));
        }

        [Fact]
        public async Task A_template_the_renderer_consistently_refuses_still_fails_the_byte_comparison()
        {
            // The retry is for a render cut off by the renderer's own budget, not for a template that is wrong: that fails with its exception.
            await Assert.ThrowsAsync<RenderException>(() => TemplateWarmUp.RenderAsync("{{ if }}", new RenderModel(ObservabilityTypes.AlertFiring, 1, "t", NotificationPriority.High,
                Data("{}"), new Dictionary<string, string>(), new Dictionary<string, string>()), TestContext.Current.CancellationToken, attempts: 2));
        }

        [Fact]
        public void Every_template_passes_the_sandbox_check()
        {
            foreach (var (channel, body) in DefaultTemplates.ByChannel)
            {
                Assert.True(TemplateRenderer.Check(body) is null, $"{channel}: {TemplateRenderer.Check(body)}");
            }
        }

        [Fact]
        public async Task An_escalated_body_has_the_escalated_type_its_step_and_the_deliverys_id()
        {
            var (rule, alert, transition) = Alert();
            var id = Guid.CreateVersion7();
            // Legacy's escalated payload: the firing transition, type alert.escalated, the policy and the step.
            var legacy = NotificationPlan.Payload(id, NotificationPlan.Escalated, "t", rule, alert, transition, ("paging", 2));
            var firing = NotificationPlan.Payload(Guid.CreateVersion7(), NotificationPlan.Firing, "t", rule, alert, transition, null);
            var model = new RenderModel(ObservabilityTypes.AlertFiring, 1, "Alert firing", NotificationPriority.High, Data(firing),
                new Dictionary<string, string>(), new Dictionary<string, string>(), Delivery: new RenderDelivery(id), Escalation: new RenderEscalation(2, "paging"));

            // (The chat half is the escalation module's: An_escalated_chat_title_has_its_step.)
            Assert.Equal(legacy, await TemplateWarmUp.RenderAsync(DefaultTemplates.Webhook, model, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task The_webhook_body_carries_the_deliverys_id()
        {
            var (rule, alert, transition) = Alert();
            var id = Guid.CreateVersion7();
            var legacy = NotificationPlan.Payload(id, NotificationPlan.Firing, "t", rule, alert, transition, null);
            var model = new RenderModel(ObservabilityTypes.AlertFiring, 1, "Alert firing", NotificationPriority.High, Data(legacy),
                new Dictionary<string, string>(), new Dictionary<string, string>(), Delivery: new RenderDelivery(id));

            Assert.Equal(legacy, await TemplateWarmUp.RenderAsync(DefaultTemplates.Webhook, model, TestContext.Current.CancellationToken));
        }

        public static TheoryData<string, double?, string?> Cases => new()
        {
            { NotificationPlan.Firing, 0.25, null },
            { NotificationPlan.Resolved, null, "orders-availability" },
            { NotificationPlan.Firing, 1234567.0, null },
        };

        // The Slack and Teams templates are the escalation module's (core 2.0 M5 D3): Slack_says_what_the_formatter_says and Teams_says_what_the_formatter_says are in its parity list.

        [Theory]
        [MemberData(nameof(Cases))]
        public async Task Email_says_what_the_formatter_says(string @event, double? value, string? slo)
        {
            var (rule, alert, transition) = Alert(@event == NotificationPlan.Firing ? AlertState.Firing : AlertState.Resolved, value,
                evidence: slo is null ? null : new() { ["slo"] = slo });
            var payload = NotificationPlan.Payload(Guid.CreateVersion7(), @event, "t", rule, alert, transition, null);
            var (subject, body) = ChannelFormatter.Email(NotificationView.Parse(payload), null);

            var email = JsonSerializer.Deserialize<EmailContent>(ChannelContent.Email(await RenderAsync(DefaultTemplates.Email, payload), "Alert firing"))!;

            Assert.Equal(subject, email.Subject);
            Assert.Equal(body.TrimEnd().ReplaceLineEndings("\n"), email.Text);
        }

        [Fact]
        public async Task Email_ends_with_the_alerts_link_as_the_formatter_does_with_a_console()
        {
            var (rule, alert, transition) = Alert();
            var payload = NotificationPlan.Payload(Guid.CreateVersion7(), NotificationPlan.Firing, "t", rule, alert, transition, null);
            var (_, body) = ChannelFormatter.Email(NotificationView.Parse(payload), "https://console.example/");
            var link = $"https://console.example/alerts/{alert.Id}";

            var rendered = await RenderAsync(DefaultTemplates.Email, payload, new Dictionary<string, string> { ["self"] = link });
            var email = JsonSerializer.Deserialize<EmailContent>(ChannelContent.Email(rendered, "Alert firing"))!;

            Assert.Equal(body.TrimEnd().ReplaceLineEndings("\n"), email.Text);
        }

        [Fact]
        public async Task A_rule_name_cant_add_a_mail_header()
        {
            var (rule, alert, transition) = Alert(ruleName: "Errors\r\nBcc: evil@example.com");
            var payload = NotificationPlan.Payload(Guid.CreateVersion7(), NotificationPlan.Firing, "t", rule, alert, transition, null);

            var email = JsonSerializer.Deserialize<EmailContent>(ChannelContent.Email(await RenderAsync(DefaultTemplates.Email, payload), "x"))!;

            // (The second chat title is the escalation module's: A_rule_name_cant_add_a_second_chat_title.)
            Assert.Equal("[Juice] Firing: Errors  Bcc: evil@example.com", email.Subject);
        }

        [Fact]
        public void The_declaration_has_a_template_per_core_channel_and_none_for_chat()
        {
            var templates = DefaultTemplates.Declaration();
            // And the inbox's, for the people an alert names when the host's inbox is on (M54). Slack and Teams are the escalation module's, added with AddAlertChannelTemplates.
            Assert.Equal(["webhook", "email", "inbox"], templates.EnumerateObject().Select(p => p.Name));
        }
    }
}
