using System.Diagnostics;
using System.Text.Json;
using Juice.Notifications;
using Juice.Notifications.Rendering;
using Juice.Observability.Notifications;
using Juice.Observability.Rules.Notifications;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// What rendering the declared templates costs, measured where the number means something: alone (no other test runs beside it, as
    /// <see cref="SamplerAlone"/>'s), after a warm-up, as the median of many renders. <see cref="BodyParityTests"/> used to time its own renders
    /// against the renderer's 200 ms budget; under a full suite's load that gave 361 ms for a render that takes a few, so it proved nothing
    /// there. The renderer enforces its own budget (a render over it throws), so this is the check on the cost within it: a template or a
    /// renderer that costs several times what it does now (past <see cref="Budget"/>) fails here, long before it reaches the renderer's limit.
    /// </summary>
    [Trait("Milestone", "M50")]
    [Collection(typeof(RenderAlone))]
    public sealed class RenderTimingTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        /// <summary>A quarter of the renderer's own 200 ms budget: a warm render takes 2 to 7 ms alone, so this is several times above noise, and a render that reached it has slowed by an order of magnitude.</summary>
        internal static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(50);

        /// <summary>The median time of <paramref name="runs"/> calls of <paramref name="render"/>, after <paramref name="warmUp"/> calls that are not timed.</summary>
        internal static async Task<TimeSpan> MedianAsync(Func<Task> render, int warmUp = 5, int runs = 21)
        {
            for (var i = 0; i < warmUp; i++)
            {
                await render();
            }
            var times = new List<TimeSpan>();
            for (var i = 0; i < runs; i++)
            {
                var watch = Stopwatch.StartNew();
                await render();
                times.Add(watch.Elapsed);
            }
            return times.Order().ElementAt(runs / 2);
        }

        [Theory]
        [InlineData(Channels.Webhook, NotificationPlan.Firing)]
        [InlineData(Channels.Email, NotificationPlan.Firing)]
        [InlineData(Channels.Webhook, NotificationPlan.Resolved)]
        public async Task Declared_template_renders_well_inside_the_renderers_budget(string channel, string @event)
        {
            await TemplateWarmUp.EnsureAsync();
            // The longest variant of the parity list: the one that makes the template do the most.
            var (payload, id, _) = BodyParityTests.Frozen(@event, "service:<a href=\"x\">&'é" + new string('x', 400) + "@prod", "Errors\r\nBcc: x\t+ a \\ b", 123456789.123456789, "a+b\tc\\d\"");
            var type = @event == NotificationPlan.Resolved ? ObservabilityTypes.AlertResolved : ObservabilityTypes.AlertFiring;
            var node = System.Text.Json.Nodes.JsonNode.Parse(payload)!.AsObject();
            node.Remove("id");
            var model = new RenderModel(type, 1, "Alert", NotificationPriority.High, JsonSerializer.SerializeToElement(node), new Dictionary<string, string>(),
                new Dictionary<string, string> { ["self"] = "https://console.example/alerts/x" }, Delivery: new RenderDelivery(id));
            var template = BodyParityTests.DeclaredTemplate(type, channel);

            var median = await MedianAsync(async () => await TemplateRenderer.RenderAsync(template, model, Ct));

            TestContext.Current.SendDiagnosticMessage($"{channel} {@event}: median {median.TotalMilliseconds:0.00} ms");
            Assert.True(median < Budget, $"the median render of the {channel} template took {median.TotalMilliseconds:0.0} ms, over {Budget.TotalMilliseconds:0} ms (the renderer's budget is 200)");
        }
    }

    /// <summary>Tests that time the renderer run alone: nothing else runs beside them, so the load of the other tests is not in what they measure.</summary>
    [CollectionDefinition(DisableParallelization = true)]
    public sealed class RenderAlone;
}
