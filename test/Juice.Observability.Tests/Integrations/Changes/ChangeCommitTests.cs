using System.Net.Http.Json;
using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Api.Modules.Events;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Events;
using Juice.Observability.Tests.Integrations.Health;
using Juice.Observability.Tests.Integrations.Refs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Juice.Observability.Tests.Integrations.Refs.RefData;

namespace Juice.Observability.Tests.Integrations.Changes
{
    /// <summary>
    /// What a run saves of the changes it reported (I3, decision 4): with its outcome, its events and nothing else, under <c>integration:&lt;instance&gt;</c>, in the
    /// instance's tenant only. Local stack.
    /// </summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class ChangeCommitTests
    {
        private static readonly CoreEntityRef Checkout = CoreEntityRef.Service("shop", "checkout");
        private static readonly CoreEntityRef OrdersDb = CoreEntityRef.Resource(CoreResourceType.Database, "orders-db");

        private static DateTimeOffset Ago(int minutes) => DateTimeOffset.UtcNow.AddMinutes(-minutes);

        private static void Report(ICollectionSinks sinks)
        {
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(new(IntegrationChangeKind.Deployment, "deploy-1", "Deployed checkout 1.2", Ago(10), Checkout, "Prod", "1.1", "1.2",
                new Dictionary<string, string> { ["commit"] = "abc123", ["ignored"] = "x" })));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(new(IntegrationChangeKind.Configuration, "cfg-1", "Changed the pool size", Ago(5), OrdersDb)));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(new(IntegrationChangeKind.Other, "note-1", "Maintenance window", Ago(3))));
        }

        private static void Compose(Microsoft.AspNetCore.Builder.WebApplicationBuilder b) => b.AddObservabilityModule<EventsOneModule>();

        /// <summary>
        /// The outbox's envelopes for the changes integrations wrote. The platform records changes of its own (a rule change) with events too, so those are left out;
        /// an envelope that names a change that doesn't exist at all is an event of a transaction that didn't commit, and fails the test here.
        /// </summary>
        private static async Task<long> EnvelopesAsync(IntegrationHealthHost host)
        {
            await using var db = host.Platform();
            var sources = (await db.ChangeEvents.AsNoTracking().Select(c => new { c.Id, c.Source }).ToListAsync(Ct)).ToDictionary(c => c.Id, c => c.Source);
            var linked = 0L;
            foreach (var row in await db.Outbox.AsNoTracking().Where(o => o.EventTypeName == nameof(ModuleEventEnvelope)).ToListAsync(Ct))
            {
                var match = System.Text.RegularExpressions.Regex.Match(System.Text.Encoding.UTF8.GetString(row.PayloadBytes), @"changeEventId\\?""\s*:\s*\\?""([0-9a-fA-F-]{36})");
                if (!match.Success)
                {
                    // Another event of the platform's (an alert, a resource).
                    continue;
                }
                Assert.True(sources.TryGetValue(Guid.Parse(match.Groups[1].Value), out var source), "an event was written for a change that was never saved");
                if (source.StartsWith("integration:", StringComparison.Ordinal))
                {
                    linked++;
                }
            }
            return linked;
        }

        private static async Task<List<ChangeEvent>> ChangesAsync(IntegrationHealthHost host, Guid? tenant = null)
        {
            await using var db = host.Platform();
            // The platform records its own rule changes too (source "platform"): only what integrations wrote is of interest here.
            return await db.ChangeEvents.AsNoTracking().Where(c => (tenant == null || c.TenantId == tenant) && c.Source.StartsWith("integration:")).OrderBy(c => c.ExternalKey).ToListAsync(Ct);
        }

        [Fact]
        public async Task Run_commits_changes_with_outcome_and_publishes_event_in_same_transaction()
        {
            await using var host = await IntegrationHealthHost.StartAsync(compose: Compose);
            var instance = await host.AddAsync();
            var checkout = await host.ServiceAsync("shop", "checkout");
            var db = await host.ResourceAsync(ResourceType.Database, "orders-db");
            var measurements = new List<(double Value, Dictionary<string, object?> Tags)>();
            using var listener = Listen("juice.integration.sink.writes", measurements);

            await host.RunAsync(instance, Report);

            Assert.Equal("Succeeded", (await host.GetAsync(instance)).LastOutcome);
            var changes = await ChangesAsync(host);
            Assert.Equal(["cfg-1", "deploy-1", "note-1"], changes.Select(c => c.ExternalKey));
            var deploy = changes.Single(c => c.ExternalKey == "deploy-1");
            Assert.Equal((host.Host.TenantId, ChangeKind.Deployment, $"integration:{instance:N}", null, checkout, null, "prod", "1.1", "1.2"),
                (deploy.TenantId, deploy.Kind, deploy.Source, deploy.Actor, deploy.ServiceId, deploy.ResourceId, deploy.Environment, deploy.FromVersion, deploy.ToVersion));
            Assert.Equal(["commit"], deploy.Attributes.Keys);
            Assert.Equal(("Changed the pool size", db, null), (changes.Single(c => c.ExternalKey == "cfg-1").Summary, changes.Single(c => c.ExternalKey == "cfg-1").ResourceId,
                changes.Single(c => c.ExternalKey == "note-1").ServiceId));
            // One event per new change, committed with them (the outbox row exists because the same transaction wrote it).
            Assert.Equal(3, await EnvelopesAsync(host));
            lock (measurements)
            {
                Assert.Equal(3, measurements.Where(m => m.Tags["sink"] is "changes" && m.Tags["result"] is "committed").Sum(m => m.Value));
                Assert.Equal(3, measurements.Where(m => m.Tags["sink"] is "changes" && m.Tags["result"] is "accepted").Sum(m => m.Value));
            }
        }

        [Fact]
        public async Task Failed_stale_disabled_or_lease_lost_run_writes_no_change()
        {
            await using var host = await IntegrationHealthHost.StartAsync(new Dictionary<string, string?> { ["Modules:integrations:RunTimeout"] = "00:00:01" }, compose: Compose);
            var instance = await host.AddAsync();
            await host.ServiceAsync("shop", "checkout");
            await host.ResourceAsync(ResourceType.Database, "orders-db");
            async Task NothingAsync()
            {
                Assert.Empty(await ChangesAsync(host));
                Assert.Equal(0, await EnvelopesAsync(host));
            }

            // A Failed outcome, and a thrown exception.
            host.Control.Result = CollectionResult.Failed;
            host.Control.Failure = IntegrationFailure.Remote;
            await host.RunAsync(instance, Report);
            Assert.Equal("Failed", (await host.GetAsync(instance)).LastOutcome);
            await NothingAsync();
            host.Control.Result = CollectionResult.Succeeded;
            host.Control.ThrowOnCollect = true;
            await host.RunAsync(instance, Report);
            await NothingAsync();
            host.Control.ThrowOnCollect = false;

            // A timeout.
            host.Control.OnCollect = async (_, sinks, ct) =>
            {
                Report(sinks);
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            };
            await host.MakeDueAsync(instance);
            await host.PassAsync();
            Assert.Equal("Timeout", (await host.GetAsync(instance)).LastFailure);
            await NothingAsync();

            // A lost lease.
            using var lost = new CancellationTokenSource();
            host.Control.OnCollect = async (_, sinks, ct) =>
            {
                Report(sinks);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            };
            await host.MakeDueAsync(instance);
            var pass = host.OnePassAsync(lost.Token);
            await WaitUntilAsync(async () => (await host.GetAsync(instance)).RunToken is not null);
            await Task.Delay(300, Ct);
            await lost.CancelAsync();
            await pass;
            await host.State.WhenRunsDoneAsync();
            await NothingAsync();

            // Disabled while it ran, and changed by an admin (a newer version) while it ran.
            host.Control.OnCollect = async (_, sinks, _) =>
            {
                Report(sinks);
                await host.UpdateAsync(instance, i => { i.State = IntegrationState.Disabled; i.Version++; });
            };
            await host.UpdateAsync(instance, i => i.State = IntegrationState.Enabled);
            await host.MakeDueAsync(instance);
            await host.PassAsync();
            Assert.Equal(IntegrationState.Disabled, (await host.GetAsync(instance)).State);
            await NothingAsync();
            host.Control.OnCollect = async (_, sinks, _) =>
            {
                Report(sinks);
                await host.UpdateAsync(instance, i => i.Version++);
            };
            await host.UpdateAsync(instance, i => i.State = IntegrationState.Enabled);
            await host.MakeDueAsync(instance);
            await host.PassAsync();
            await NothingAsync();

            // The same run, left alone, saves them.
            host.Control.OnCollect = null;
            await host.RunAsync(instance, Report);
            Assert.Equal(3, (await ChangesAsync(host)).Count);
            Assert.Equal(3, await EnvelopesAsync(host));
        }

        [Fact]
        public async Task Rerun_same_keys_no_duplicates_counted_duplicate()
        {
            await using var host = await IntegrationHealthHost.StartAsync(compose: Compose);
            var instance = await host.AddAsync();
            await host.ServiceAsync("shop", "checkout");
            await host.ResourceAsync(ResourceType.Database, "orders-db");
            var measurements = new List<(double Value, Dictionary<string, object?> Tags)>();
            using var listener = Listen("juice.integration.sink.writes", measurements);

            await host.RunAsync(instance, Report);
            Assert.Equal(3, (await ChangesAsync(host)).Count);

            // The same three keys with other text, and a new one: the first rows stay as they were, and the new one is saved.
            await host.RunAsync(instance, sinks =>
            {
                Report2(sinks, "deploy-1", "Changed text");
                Report2(sinks, "cfg-1", "Changed text");
                Report2(sinks, "note-1", "Changed text");
                Report2(sinks, "note-2", "A new one");
            });

            var changes = await ChangesAsync(host);
            Assert.Equal(["cfg-1", "deploy-1", "note-1", "note-2"], changes.Select(c => c.ExternalKey));
            Assert.Equal("Deployed checkout 1.2", changes.Single(c => c.ExternalKey == "deploy-1").Summary);
            Assert.Equal(4, await EnvelopesAsync(host));
            lock (measurements)
            {
                Assert.Equal(4, measurements.Where(m => m.Tags["sink"] is "changes" && m.Tags["result"] is "committed").Sum(m => m.Value));
                Assert.Equal(3, measurements.Where(m => m.Tags["sink"] is "changes" && m.Tags["result"] is "duplicate").Sum(m => m.Value));
            }

            static void Report2(ICollectionSinks sinks, string key, string summary)
                => Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(new(IntegrationChangeKind.Other, key, summary, Ago(2))));
        }

        [Fact]
        public async Task Event_publisher_failure_rolls_back_changes_and_outcome()
        {
            var failing = new PublishFailure { Fail = true };
            await using var host = await IntegrationHealthHost.StartAsync(compose: b =>
            {
                Compose(b);
                b.Services.AddSingleton(failing);
                b.Services.AddScoped<IPlatformEventPublisher>(sp => new FailingPublisher(ActivatorUtilities.CreateInstance<PlatformEventPublisher>(sp), failing));
            });
            var instance = await host.AddAsync();
            await host.ServiceAsync("shop", "checkout");
            await host.ResourceAsync(ResourceType.Database, "orders-db");

            await host.RunAsync(instance, Report);

            // Nothing the run collected exists: not the changes, not an event. The outcome that could not be stored is recorded as Failed (#129).
            Assert.Empty(await ChangesAsync(host));
            Assert.Equal(0, await EnvelopesAsync(host));
            var after = await host.GetAsync(instance);
            Assert.Equal(("Failed", "Internal", null), (after.LastOutcome, after.LastFailure, after.RunToken));
            Assert.True(failing.Calls > 0, "the publisher was reached");

            failing.Fail = false;
            await host.MakeDueAsync(instance);
            await host.PassAsync();
            Assert.Equal("Succeeded", (await host.GetAsync(instance)).LastOutcome);
            Assert.Equal(3, (await ChangesAsync(host)).Count);
            Assert.Equal(3, await EnvelopesAsync(host));
        }

        [Fact]
        public async Task Subject_resolved_only_in_instance_tenant()
        {
            await using var host = await IntegrationHealthHost.StartAsync(compose: Compose);
            var instance = await host.AddAsync();
            var other = await host.OtherTenantAsync();
            // The key exists in another tenant only: it must not resolve.
            await host.ServiceAsync("shop", "checkout", other);
            await host.ResourceAsync(ResourceType.Database, "orders-db", other);

            await host.RunAsync(instance, Report);

            var changes = await ChangesAsync(host);
            // The change with no subject is saved; the two whose subjects exist elsewhere are dropped, and nothing was created for them.
            Assert.Equal(["note-1"], changes.Select(c => c.ExternalKey));
            Assert.Equal(host.Host.TenantId, changes.Single().TenantId);
            Assert.Empty(await ChangesAsync(host, other));
            await using var db = host.Platform();
            Assert.Equal(1, await db.Services.CountAsync(s => s.Name == "checkout", Ct));
            Assert.Equal(1, await db.Resources.CountAsync(r => r.Key == "orders-db", Ct));
        }

        [Fact]
        public async Task Unresolved_subject_dropped_counted()
        {
            await using var host = await IntegrationHealthHost.StartAsync(compose: Compose);
            var instance = await host.AddAsync();
            // A retired service doesn't resolve either.
            await host.ServiceAsync("shop", "checkout", retired: true);
            var measurements = new List<(double Value, Dictionary<string, object?> Tags)>();
            using var listener = Listen("juice.integration.sink.writes", measurements);

            await host.RunAsync(instance, Report);

            Assert.Equal("Succeeded", (await host.GetAsync(instance)).LastOutcome);
            Assert.Equal(["note-1"], (await ChangesAsync(host)).Select(c => c.ExternalKey));
            Assert.Equal(1, await EnvelopesAsync(host));
            lock (measurements)
            {
                Assert.Equal(2, measurements.Where(m => m.Tags["sink"] is "changes" && m.Tags["result"] is "unresolved").Sum(m => m.Value));
                Assert.Equal(1, measurements.Where(m => m.Tags["sink"] is "changes" && m.Tags["result"] is "committed").Sum(m => m.Value));
            }
        }

        [Fact]
        public async Task Unresolved_first_change_does_not_hide_a_valid_repeat_of_its_key()
        {
            await using var host = await IntegrationHealthHost.StartAsync(compose: Compose);
            var instance = await host.AddAsync();
            var measurements = new List<(double Value, Dictionary<string, object?> Tags)>();
            using var listener = Listen("juice.integration.sink.writes", measurements);

            // "same" is first reported for a service that doesn't exist, then with no subject: the second is the change. "lost" has no resolvable report at all.
            await host.RunAsync(instance, sinks =>
            {
                Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(new(IntegrationChangeKind.Deployment, "same", "unresolvable", Ago(5), CoreEntityRef.Service("shop", "ghost"))));
                Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(new(IntegrationChangeKind.Deployment, "same", "valid", Ago(5))));
                Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(new(IntegrationChangeKind.Deployment, "lost", "unresolvable", Ago(5), CoreEntityRef.Service("shop", "ghost"))));
            });

            var change = Assert.Single(await ChangesAsync(host));
            Assert.Equal(("same", "valid"), (change.ExternalKey, change.Summary));
            lock (measurements)
            {
                Assert.Equal(1, measurements.Where(m => m.Tags["sink"] is "changes" && m.Tags["result"] is "unresolved").Sum(m => m.Value));
            }
        }

        [Fact]
        public async Task Concurrent_run_and_identical_key_from_two_instances_both_kept()
        {
            await using var host = await IntegrationHealthHost.StartAsync(compose: Compose);
            var (one, two) = (await host.AddAsync(name: "one"), await host.AddAsync(name: "two"));
            host.Control.OnCollect = async (_, sinks, _) =>
            {
                Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(new(IntegrationChangeKind.Deployment, "same-key", "Deployed", Ago(2))));
                await Task.Delay(300);
            };
            await host.MakeDueAsync(one);
            await host.MakeDueAsync(two);
            await host.PassAsync();

            var changes = await ChangesAsync(host);
            Assert.Equal(2, changes.Count);
            Assert.Equal([$"integration:{one:N}", $"integration:{two:N}"], changes.Select(c => c.Source).Order());
            Assert.All(changes, c => Assert.Equal("same-key", c.ExternalKey));
            Assert.Equal(2, await EnvelopesAsync(host));
        }

        [Fact]
        public async Task Plugin_change_appears_in_timeline_and_alert_related()
        {
            await using var host = await IntegrationHealthHost.StartAsync(compose: Compose);
            var instance = await host.AddAsync();
            var checkout = await host.ServiceAsync("shop", "checkout");
            var breach = DateTimeOffset.UtcNow.AddMinutes(-5);
            Guid alertId;
            await using (var db = host.Platform())
            {
                var now = DateTimeOffset.UtcNow;
                var rule = new Rule { TenantId = host.Host.TenantId, Key = "checkout-errors", Name = "Checkout errors", Template = RuleTemplate.ErrorRate, Severity = AlertSeverity.Critical, Definition = "{}", DefinitionHash = "h", LoadedAt = now };
                var alert = new Alert
                {
                    TenantId = host.Host.TenantId, RuleId = rule.Id, DedupKey = "checkout-errors|service:shop/checkout", SubjectKey = "service:shop/checkout", SubjectType = HealthSubject.Service,
                    SubjectId = checkout, Severity = AlertSeverity.Critical, State = AlertState.Firing, BreachStartedAt = breach, FiredAt = breach.AddMinutes(1), LastEvaluatedAt = now, LastValue = 0.3,
                    Evidence = new() { ["template"] = "ErrorRate" },
                };
                db.AddRange(rule, alert);
                await db.SaveChangesAsync(Ct);
                alertId = alert.Id;
            }

            await host.RunAsync(instance, sinks => Assert.Equal(SinkWrite.Accepted,
                sinks.Changes.Record(new(IntegrationChangeKind.Deployment, "deploy-9", "Deployed checkout 9.0", breach.AddMinutes(-2), Checkout, null, "8.0", "9.0"))));

            var root = $"/api/v1/tenants/{host.Host.TenantId}";
            using var viewer = host.Host.As("viewer");
            var from = Uri.EscapeDataString(breach.AddHours(-1).ToString("O"));
            var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"));
            var timeline = await viewer.GetFromJsonAsync<JsonElement>($"{root}/timeline?serviceId={checkout}&from={from}&to={to}", Ct);
            var entry = Assert.Single(timeline.GetProperty("entries").EnumerateArray(), e => e.GetProperty("type").GetString() == "change");
            Assert.Equal("Deployed checkout 9.0", entry.GetProperty("title").GetString());
            Assert.Equal($"integration:{instance:N}", entry.GetProperty("detail").GetString());

            var related = await viewer.GetFromJsonAsync<JsonElement>($"{root}/alerts/{alertId}/related", Ct);
            var item = Assert.Single(related.GetProperty("items").EnumerateArray(), i => i.GetProperty("title").GetString() == "Deployed checkout 9.0");
            Assert.Equal("change", item.GetProperty("type").GetString());
            var listed = await viewer.GetFromJsonAsync<JsonElement>($"{root}/changes?serviceId={checkout}", Ct);
            Assert.Equal($"integration:{instance:N}", Assert.Single(listed.GetProperty("items").EnumerateArray()).GetProperty("source").GetString());
        }

        private sealed class PublishFailure
        {
            public volatile bool Fail;

            public int Calls;
        }

        /// <summary>The real publisher, which throws after the changes were written while <see cref="PublishFailure.Fail"/> is set: what the transaction must undo.</summary>
        private sealed class FailingPublisher(IPlatformEventPublisher inner, PublishFailure failure) : IPlatformEventPublisher
        {
            public bool HasSubscribers<TEvent>() where TEvent : ObservabilityEvent => inner.HasSubscribers<TEvent>();

            public Task PublishAsync(IReadOnlyCollection<ObservabilityEvent> events, CancellationToken ct)
            {
                Interlocked.Increment(ref failure.Calls);
                return failure.Fail ? throw new InvalidOperationException("the outbox is down") : inner.PublishAsync(events, ct);
            }
        }
    }
}
