using System.Runtime.CompilerServices;
using System.Text.Json;
using Juice.Notifications;
using Juice.Notifications.Rendering;
using Juice.Observability.Data;
using Juice.Observability.Notifications;
using Juice.Observability.Rules;
using Juice.Observability.Rules.Notifications;

namespace Juice.Observability.Tests.BaselineReadsTests
{
    /// <summary>
    /// A baseline alert's sentence (W-53, console design §4): pinned by <c>Fixtures/baseline-explanations.json</c>, the only place its wording is tested.
    /// The email and inbox carry it whole within their 600 characters, whatever the names.
    /// </summary>
    [Trait("Milestone", "2a")]
    public sealed class BaselineExplanationTests
    {
        private const string Subject = "service:shop/orders@production";

        private sealed record Case(string Name, RuleTemplate Template, AlertState State, Dictionary<string, string> Evidence, string Why, string Resolves);

        private static string FixturePath([CallerFilePath] string here = "")
            => Path.Combine(Path.GetDirectoryName(here)!, "..", "Fixtures", "baseline-explanations.json");

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

        public static TheoryData<string> Cases => [.. Load().Select(c => c.Name)];

        private static List<Case> Load() => JsonSerializer.Deserialize<List<Case>>(File.ReadAllText(FixturePath()), Json)!;

        private static RuleDefinition Rule(RuleTemplate template, Action<RuleDefinition>? configure = null)
        {
            var rule = new RuleDefinition
            {
                Key = "orders-baseline", Name = "Orders errors", Template = template, Service = "shop/orders", Window = TimeSpan.FromMinutes(5),
                ForDuration = TimeSpan.Zero, RecoveryDuration = TimeSpan.Zero, Cooldown = TimeSpan.Zero, Threshold = 0.05,
                ThresholdSource = new RuleThresholdSource { Provider = "baseline", Settings = JsonDocument.Parse("{}").RootElement.Clone() },
            };
            configure?.Invoke(rule);
            return rule;
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void Fixture_sentences(string name)
        {
            var c = Load().Single(c => c.Name == name);
            var explanation = AlertExplainer.Explain(Rule(c.Template), c.Evidence, c.State, Subject);
            Assert.Equal(c.Why, explanation.Why);
            Assert.Equal(c.Resolves, explanation.Resolves);
        }

        [Fact]
        public void A_fixed_rule_keeps_its_template_sentence()
        {
            var c = Load()[0];
            var evidence = new Dictionary<string, string>(c.Evidence);
            evidence.Remove("thresholdSource");
            Assert.StartsWith($"{Subject} failed 2.14 % of 400 requests", AlertExplainer.Explain(Rule(c.Template, r => r.ThresholdSource = null), evidence, c.State, Subject).Why);
        }

        [Fact]
        public void Markup_and_control_characters_in_the_subject_never_reach_the_sentence()
        {
            var c = Load()[0];
            var explanation = AlertExplainer.Explain(Rule(c.Template), c.Evidence, c.State, "service:<script>x</script>\u0007\r\nBcc: y@production");
            var text = $"{explanation.Why} {explanation.Resolves}";
            Assert.DoesNotContain("<script>", text);
            Assert.DoesNotContain(text, char.IsControl);
            // The fallback names the subject: control characters become spaces, on one line.
            var missing = new Dictionary<string, string>(c.Evidence);
            missing.Remove("centre");
            Assert.DoesNotContain(AlertExplainer.Explain(Rule(c.Template), missing, c.State, "service:a\u0007\r\nb@p").Why, char.IsControl);
        }

        /// <summary>The longest names a baseline metric rule can have, unicode units included: the email and inbox keep the whole sentence.</summary>
        [Theory]
        [InlineData(AlertState.Firing)]
        [InlineData(AlertState.Resolved)]
        public async Task Email_and_inbox_carry_the_whole_sentence_within_600_characters_Async(AlertState state)
        {
            var metric = "m" + new string('x', 254);
            var unit = string.Concat(Enumerable.Repeat("µ😀{ü}", 50));
            var rule = Rule(RuleTemplate.MetricThreshold, r =>
            {
                r.Metric = new MetricSpec { Name = metric, Kind = MetricKind.Gauge, Aggregation = MetricAggregation.Last, Comparison = Comparison.Above };
                r.Name = string.Concat(Enumerable.Repeat("Règle 😀 ", 40));
                r.ForDuration = TimeSpan.FromMinutes(10);
                r.RecoveryDuration = TimeSpan.FromMinutes(10);
                r.Cooldown = TimeSpan.FromMinutes(30);
            });
            var evidence = new Dictionary<string, string>
            {
                ["condition"] = "Breach", ["from"] = "2026-12-08T13:55:00Z", ["to"] = "2026-12-08T14:00:00Z", ["value"] = "123456789.123", ["samples"] = "1",
                ["threshold"] = "987654321.987", ["recoveryThreshold"] = "876543210.876", ["thresholdSource"] = "baseline", ["centre"] = "123456.789", ["spread"] = "0.000123456",
                ["k"] = "9.5", ["floor"] = "987654321.987", ["direction"] = "above", ["seasonality"] = "weekly", ["bucket"] = "Wed 23:00",
                ["timeZone"] = "America/Argentina/ComodRivadavia" + new string('z', 200), ["history"] = "28", ["metric"] = metric, ["unit"] = unit,
                ["aggregation"] = "Last", ["filters"] = new string('f', 300),
            };
            var subject = "service:" + string.Concat(Enumerable.Repeat("ünïcødé/😀<b>", 40)) + "@production";
            var stored = new Rule { TenantId = Guid.NewGuid(), Key = rule.Key, Name = rule.Name, Definition = rule.ToJson(), DefinitionHash = "h" };
            var at = new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero);
            var alert = new Alert
            {
                TenantId = stored.TenantId, RuleId = stored.Id, DedupKey = "d", SubjectKey = subject, Severity = AlertSeverity.Critical, State = state,
                BreachStartedAt = at, FiredAt = at, ResolvedAt = state == AlertState.Resolved ? at.AddMinutes(20) : null, Evidence = evidence,
            };
            var transition = new AlertTransition { TenantId = stored.TenantId, AlertId = alert.Id, ToState = state, At = at, Value = 123456789.123, Reason = "recovered" };
            var payload = NotificationPlan.Payload(Guid.Empty, state == AlertState.Firing ? NotificationPlan.Firing : NotificationPlan.Resolved, "t", stored, alert, transition, null);
            var data = ProducerAdapter.Data(payload, stored, alert, transition);

            var explanation = data.GetProperty("alert").GetProperty("explanation").GetString()!;

            Assert.True(explanation.Length <= 600, $"{explanation.Length}: {explanation}");
            Assert.Contains(state == AlertState.Firing ? "Normal for Wednesdays at 23:00" : "is back to normal", explanation);
            Assert.EndsWith(".", explanation);
            // No half of a surrogate pair: UTF-8 would turn it into U+FFFD.
            Assert.Equal(explanation, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(explanation)));
            foreach (var template in new[] { DefaultTemplates.Email, DefaultTemplates.Inbox })
            {
                var body = await TemplateWarmUp.RenderAsync(template, new RenderModel(ObservabilityTypes.AlertFiring, 1, "Alert firing", NotificationPriority.High,
                    data, new Dictionary<string, string>(), new Dictionary<string, string>()), TestContext.Current.CancellationToken);
                Assert.Contains(explanation.Replace("service:", "").Replace("@", " · "), body.Replace("service:", "").Replace("@", " · "));
            }
        }
    }
}
