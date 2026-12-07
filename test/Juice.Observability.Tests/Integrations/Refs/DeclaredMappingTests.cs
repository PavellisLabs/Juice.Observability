using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Health;
using Microsoft.EntityFrameworkCore;
using static Juice.Observability.Tests.Integrations.Refs.RefData;

namespace Juice.Observability.Tests.Integrations.Refs
{
    /// <summary>The references API and the admin's Declared mappings: tenancy, concurrency, audit, history and supersession (decision 6). Local stack.</summary>
    [Trait("Milestone", "INT-I2")]
    public sealed class DeclaredMappingTests
    {
        private sealed record Setup(IntegrationHealthHost Host, Guid Instance, Guid RefId, Guid Checkout, Guid Pay, HttpClient Admin)
        {
            public string Base => $"/api/v1/tenants/{Host.Host.TenantId}/integrations/external-refs";

            public string Declared(string type = "service") => $"{Base}/{RefId}/mappings/declared/{type}";

            public async Task<string> EtagAsync()
            {
                using var response = await Admin.GetAsync($"{Base}/{RefId}", Ct);
                return response.Headers.ETag!.Tag;
            }
        }

        /// <summary>A reference the plugin reported, with an Identifier mapping to <c>checkout</c> (and <c>pay</c> existing too).</summary>
        private static async Task<Setup> SetupAsync(IntegrationHealthHost host)
        {
            var instance = await host.AddAsync();
            var checkout = await host.ServiceAsync("shop", "checkout");
            var pay = await host.ServiceAsync("shop", "pay");
            await host.RunAsync(instance, ReportJob);
            var reference = Assert.Single(await host.RefsAsync(instance));
            return new Setup(host, instance, reference.Id, checkout, pay, host.Host.As("admin"));
        }

        private static void ReportJob(ICollectionSinks sinks)
        {
            sinks.ExternalRefs.Upsert(new("sample.job", "j1", "Nightly"));
            sinks.Mappings.Map("sample.job", "j1", CoreEntityRef.Service("shop", "checkout"), MappingBasis.Identifier, "same name");
        }

        private static async Task<(HttpResponseMessage Response, JsonElement Json)> PutAsync(HttpClient client, string url, object body, string? ifMatch)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(body) };
            if (ifMatch is not null)
            {
                request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }
            var response = await client.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            return (response, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
        }

        private static async Task<List<AuditRecord>> AuditsAsync(IntegrationHealthHost host, string operation)
        {
            await using var db = host.Platform();
            return await db.AuditRecords.AsNoTracking().Where(a => a.Operation == operation).OrderBy(a => a.OccurredAt).ToListAsync(Ct);
        }

        [Fact]
        public async Task Declare_change_remove_audited_with_history()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);

            var (first, json) = await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay, note = "it is pay" }, await s.EtagAsync());
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var mappings = json.GetProperty("mappings").EnumerateArray().ToList();
            var declared = Assert.Single(mappings, m => m.GetProperty("basis").GetString() == "declared");
            Assert.Equal((s.Pay, "shop/pay", "it is pay", "service"), (declared.GetProperty("subjectId").GetGuid(), declared.GetProperty("subjectName").GetString(),
                declared.GetProperty("evidence").GetString(), declared.GetProperty("subjectType").GetString()));
            // The plugin's mapping to checkout is superseded, kept as history.
            var plugin = Assert.Single(mappings, m => m.GetProperty("basis").GetString() == "identifier");
            Assert.NotEqual(JsonValueKind.Null, plugin.GetProperty("supersededAt").ValueKind);

            // Change it: a new row, the old one superseded.
            var (second, _) = await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Checkout }, await s.EtagAsync());
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            var rows = await host.MappingsAsync();
            Assert.Equal(2, rows.Count(m => m.Basis == StoredBasis.Declared));
            var active = Assert.Single(rows, m => m.Basis == StoredBasis.Declared && m.SupersededAt == null);
            Assert.Equal((s.Checkout, "admin-user"), (active.SubjectId, active.CreatedBy));
            Assert.Single(rows, m => m.Basis == StoredBasis.Declared && m.SupersededAt != null && m.SubjectId == s.Pay);
            // The plugin's mapping is to the declared subject now: active again.
            Assert.Null(Assert.Single(rows, m => m.Basis == StoredBasis.Identifier).SupersededAt);

            // Remove it: gone from the active ones, kept as history; removing again is fine.
            using var delete = await s.Admin.DeleteAsync(s.Declared(), Ct);
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            using var again = await s.Admin.DeleteAsync(s.Declared(), Ct);
            Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
            rows = await host.MappingsAsync();
            Assert.DoesNotContain(rows, m => m.Basis == StoredBasis.Declared && m.SupersededAt == null);
            Assert.Equal(2, rows.Count(m => m.Basis == StoredBasis.Declared));

            var declares = await AuditsAsync(host, "integrations.mapping.declare");
            Assert.Equal(2, declares.Count);
            Assert.All(declares, a => Assert.Equal((AuditOutcome.Succeeded, "admin-user", s.RefId.ToString()), (a.Outcome, a.Actor, a.TargetId)));
            Assert.Equal(("", s.Pay.ToString("N")), (declares[0].Metadata["oldSubjectId"], declares[0].Metadata["newSubjectId"]));
            Assert.Equal((s.Pay.ToString("N"), s.Checkout.ToString("N")), (declares[1].Metadata["oldSubjectId"], declares[1].Metadata["newSubjectId"]));
            var removes = await AuditsAsync(host, "integrations.mapping.remove");
            var removed = Assert.Single(removes);
            Assert.Equal(s.Checkout.ToString("N"), removed.Metadata["oldSubjectId"]);
            // Never attributes or the plugin's text.
            Assert.DoesNotContain(declares.Concat(removes), a => a.Metadata.Values.Any(v => v.Contains("Nightly", StringComparison.Ordinal) || v.Contains("payments", StringComparison.Ordinal)));
        }

        [Fact]
        public async Task Declare_same_subject_idempotent()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, await s.EtagAsync());
            var etag = await s.EtagAsync();
            var before = (await host.MappingsAsync()).Count;

            var (response, _) = await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, etag);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(before, (await host.MappingsAsync()).Count);
            Assert.Equal(etag, await s.EtagAsync());
            Assert.Single(await AuditsAsync(host, "integrations.mapping.declare"));
        }

        [Fact]
        public async Task Missing_if_match_428_stale_412()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            var etag = await s.EtagAsync();

            Assert.Equal(HttpStatusCode.PreconditionRequired, (await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, null)).Response.StatusCode);
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, "\"999\"")).Response.StatusCode);
            Assert.DoesNotContain(await host.MappingsAsync(), m => m.Basis == StoredBasis.Declared);

            // Someone else declares first: the tag this admin read is stale.
            Assert.Equal(HttpStatusCode.OK, (await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, etag)).Response.StatusCode);
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Checkout }, etag)).Response.StatusCode);
            Assert.Single(await host.MappingsAsync(), m => m.Basis == StoredBasis.Declared);
        }

        [Fact]
        public async Task Subject_in_other_tenant_400()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            var other = await host.OtherTenantAsync();
            var foreign = await host.ServiceAsync("shop", "checkout", other);

            var (response, json) = await PutAsync(s.Admin, s.Declared(), new { subjectId = foreign }, await s.EtagAsync());

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            // The Console matches this text (external-ref.page.ts badRequestText; integration-refs.spec.ts pins the same string).
            Assert.Equal("is not a service of this deployment", json.GetProperty("errors").GetProperty("subjectId")[0].GetString());
            // A subject of the wrong type is as good as none, and so is a missing id.
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(s.Admin, s.Declared("resource"), new { subjectId = s.Pay }, await s.EtagAsync())).Response.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(s.Admin, s.Declared(), new { }, await s.EtagAsync())).Response.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(s.Admin, s.Declared("nonsense"), new { subjectId = s.Pay }, await s.EtagAsync())).Response.StatusCode);
            Assert.DoesNotContain(await host.MappingsAsync(), m => m.Basis == StoredBasis.Declared);
        }

        [Fact]
        public async Task Ref_of_other_tenant_404()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            var other = await host.OtherTenantAsync();
            await using var db = host.Platform();
            var otherKey = (await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == other, Ct)).Key;
            using var client = host.Host.As("admin", otherKey);
            var otherBase = $"/api/v1/tenants/{other}/integrations/external-refs";

            // The other tenant's own caller asks for this tenant's reference by id: not found, on every verb.
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{otherBase}/{s.RefId}", Ct)).StatusCode);
            var list = await client.GetFromJsonAsync<JsonElement>(otherBase, Ct);
            Assert.Empty(list.GetProperty("items").EnumerateArray());
            // (the mutation is refused by the tenant check first, so the reference's existence is not even asked)
            Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(client, $"{otherBase}/{s.RefId}/mappings/declared/service", new { subjectId = s.Pay }, "\"1\"")).Response.StatusCode);
            // The deployment's admin through this tenant's route with an id that isn't a reference of it.
            Assert.Equal(HttpStatusCode.NotFound, (await s.Admin.GetAsync($"{s.Base}/{Guid.NewGuid()}", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(s.Admin, $"{s.Base}/{Guid.NewGuid()}/mappings/declared/service", new { subjectId = s.Pay }, "\"1\"")).Response.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await s.Admin.DeleteAsync($"{s.Base}/{Guid.NewGuid()}/mappings/declared/service", Ct)).StatusCode);
        }

        [Fact]
        public async Task Non_admin_403_audited()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            using var op = host.Host.As("operator");
            using var viewer = host.Host.As("viewer");

            Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(op, s.Declared(), new { subjectId = s.Pay }, await s.EtagAsync())).Response.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync(s.Declared(), Ct)).StatusCode);
            Assert.DoesNotContain(await host.MappingsAsync(), m => m.Basis == StoredBasis.Declared);
            Assert.Single(await AuditsAsync(host, "integrations.mapping.declare"), a => a.Outcome == AuditOutcome.Denied);
            Assert.Single(await AuditsAsync(host, "integrations.mapping.remove"), a => a.Outcome == AuditOutcome.Denied);
            // Reads are open to the read floor, with no attributes withheld and nothing of an admin's.
            Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"{s.Base}/{s.RefId}", Ct)).StatusCode);
        }

        [Fact]
        public async Task Non_deployment_tenant_403()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            await SetupAsync(host);
            var other = await host.OtherTenantAsync();
            await using var db = host.Platform();
            var otherKey = (await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == other, Ct)).Key;
            using var client = host.Host.As("admin", otherKey);

            var (response, _) = await PutAsync(client, $"/api/v1/tenants/{other}/integrations/external-refs/{Guid.NewGuid()}/mappings/declared/service", new { subjectId = Guid.NewGuid() }, "\"1\"");

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(1, (await AuditsAsync(host, "integrations.mapping.declare")).Count(a => a.Outcome == AuditOutcome.Denied && a.TenantId == other));
        }

        [Fact]
        public async Task Declared_supersedes_plugin_mapping_and_rerun_keeps_superseded()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, await s.EtagAsync());

            // The plugin reports its mapping again, and one to the declared subject too, and one of another subject type.
            await host.RunAsync(s.Instance, sinks =>
            {
                ReportJob(sinks);
                sinks.Mappings.Map("sample.job", "j1", CoreEntityRef.Service("shop", "pay"), MappingBasis.Rule, "rule");
            });

            var rows = await host.MappingsAsync();
            var identifier = Assert.Single(rows, m => m.Basis == StoredBasis.Identifier);
            Assert.NotNull(identifier.SupersededAt);
            Assert.True(identifier.LastSeen > identifier.FirstSeen);
            // To the declared subject: not superseded, it agrees with it.
            Assert.Null(Assert.Single(rows, m => m.Basis == StoredBasis.Rule).SupersededAt);
            Assert.Single(rows, m => m.Basis == StoredBasis.Declared && m.SupersededAt == null);
        }

        [Fact]
        public async Task Remove_declared_restores_plugin_mapping()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, await s.EtagAsync());
            Assert.NotNull(Assert.Single(await host.MappingsAsync(), m => m.Basis == StoredBasis.Identifier).SupersededAt);

            using var delete = await s.Admin.DeleteAsync(s.Declared(), Ct);

            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            Assert.Null(Assert.Single(await host.MappingsAsync(), m => m.Basis == StoredBasis.Identifier).SupersededAt);
        }

        [Fact]
        public async Task Declare_racing_run_commit_serializes_one_active_declared()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            var services = new List<Guid> { s.Pay };
            for (var i = 0; i < 4; i++)
            {
                services.Add(await host.ServiceAsync("shop", "svc" + i));
            }

            for (var round = 0; round < services.Count; round++)
            {
                var subject = services[round];
                var other = $"svc{round % 4}";
                // A run that reports a new plugin mapping each round, while an admin declares.
                var run = host.RunAsync(s.Instance, sinks =>
                {
                    ReportJob(sinks);
                    sinks.Mappings.Map("sample.job", "j1", CoreEntityRef.Service("shop", other), MappingBasis.Rule, "r" + round);
                });
                var declare = Task.Run(async () =>
                {
                    for (var attempt = 0; attempt < 5; attempt++)
                    {
                        var (response, _) = await PutAsync(s.Admin, s.Declared(), new { subjectId = subject }, await s.EtagAsync());
                        if (response.StatusCode == HttpStatusCode.OK)
                        {
                            return;
                        }
                        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
                    }
                    Assert.Fail("never declared");
                }, Ct);
                await Task.WhenAll(run, declare);

                var rows = await host.MappingsAsync();
                var active = Assert.Single(rows, m => m.Basis == StoredBasis.Declared && m.SupersededAt == null);
                // Whatever the order, no plugin mapping to another subject is left active under a Declared one.
                Assert.All(rows.Where(m => m.Basis != StoredBasis.Declared), m => Assert.Equal(m.SubjectId != active.SubjectId, m.SupersededAt != null));
            }
        }

        /// <summary>Waits until exactly <paramref name="count"/> sessions of this test's database are blocked on a lock (the held row), so the order they queue in is the one the test chose.</summary>
        private static async Task WaitForLockWaitersAsync(IntegrationHealthHost host, int count)
        {
            await using var db = host.Platform();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                var waiting = await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync(Ct);
                if (waiting == count)
                {
                    return;
                }
                Assert.True(DateTime.UtcNow < deadline, $"{waiting} sessions waiting on the lock, expected {count}");
                await Task.Delay(50, Ct);
            }
        }

        /// <summary>
        /// Both orders in which the declare and the run's commit can reach the reference's lock, each forced: the second request is sent only once the first
        /// is seen blocked on the held row, and Postgres queues the waiters in arrival order.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Declare_and_run_commit_both_wait_for_the_reference_lock(bool declareFirst)
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            var before = (await host.GetAsync(s.Instance)).LastRunAt;
            var etag = await s.EtagAsync();
            await using var db = host.Platform();
            await using var side = new Npgsql.NpgsqlConnection(db.Database.GetConnectionString());
            await side.OpenAsync(Ct);
            await using var held = await side.BeginTransactionAsync(Ct);
            await using (var lockRow = new Npgsql.NpgsqlCommand($"SELECT id FROM integrations.external_refs WHERE id = '{s.RefId}' FOR UPDATE", side, held))
            {
                await lockRow.ExecuteNonQueryAsync(Ct);
            }

            // Both start while another transaction holds the row: neither can get past the lock. The second is sent only once the first is seen waiting.
            Task<(HttpResponseMessage Response, JsonElement Json)> StartDeclare() => PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, etag);
            Task StartRun() => host.RunAsync(s.Instance, sinks =>
            {
                ReportJob(sinks);
                sinks.Mappings.Map("sample.job", "j1", CoreEntityRef.Service("shop", "checkout"), MappingBasis.Rule, "rule");
            });
            Task<(HttpResponseMessage Response, JsonElement Json)> declare;
            Task run;
            if (declareFirst)
            {
                declare = StartDeclare();
                await WaitForLockWaitersAsync(host, 1);
                run = StartRun();
            }
            else
            {
                run = StartRun();
                await WaitForLockWaitersAsync(host, 1);
                declare = StartDeclare();
            }
            await WaitForLockWaitersAsync(host, 2);
            Assert.False(declare.IsCompleted, "the declare went on while the reference was locked");
            Assert.False(run.IsCompleted, "the run's commit went on while the reference was locked");
            Assert.DoesNotContain(await host.MappingsAsync(), m => m.Basis is StoredBasis.Declared or StoredBasis.Rule);

            await held.CommitAsync(Ct);
            // A bounded wait: a declare or a run that never finishes fails the test rather than hanging the suite.
            var (response, _) = await declare.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            await run.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            if (declareFirst)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            else
            {
                // The run took the lock first and its mapping changed the reference's ETag, so the declare (sent with the old one) is refused as stale: that is
                // the contract, and the caller reads the ETag again and repeats it.
                Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
                (response, _) = await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, await s.EtagAsync());
            }

            // Whichever took the lock first, the other saw its result: one active Declared mapping, the plugin's to the other subject superseded, the run's outcome kept.
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var rows = await host.MappingsAsync();
            var active = Assert.Single(rows, m => m.Basis == StoredBasis.Declared && m.SupersededAt == null);
            Assert.Equal(s.Pay, active.SubjectId);
            Assert.All(rows.Where(m => m.Basis != StoredBasis.Declared), m => Assert.NotNull(m.SupersededAt));
            Assert.Contains(rows, m => m.Basis == StoredBasis.Rule);
            var after = await host.GetAsync(s.Instance);
            Assert.Equal("Succeeded", after.LastOutcome);
            Assert.True(after.LastRunAt > before);
        }

        [Fact]
        public async Task If_match_star_is_not_a_tag_for_a_declare()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);

            var (response, _) = await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, "*");

            Assert.Equal(HttpStatusCode.PreconditionRequired, response.StatusCode);
            Assert.DoesNotContain(await host.MappingsAsync(), m => m.Basis == StoredBasis.Declared);
        }

        [Fact]
        public async Task Early_returns_leave_no_transaction_open()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            var etag = await s.EtagAsync();

            await PutAsync(s.Admin, $"{s.Base}/{Guid.NewGuid()}/mappings/declared/service", new { subjectId = s.Pay }, etag);
            await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, "\"999\"");
            await PutAsync(s.Admin, s.Declared(), new { subjectId = Guid.NewGuid() }, etag);
            await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, etag);
            await PutAsync(s.Admin, s.Declared(), new { subjectId = s.Pay }, await s.EtagAsync());
            await s.Admin.DeleteAsync($"{s.Base}/{Guid.NewGuid()}/mappings/declared/service", Ct);
            await s.Admin.DeleteAsync(s.Declared("resource"), Ct);

            await using var db = host.Platform();
            var open = await db.Database.SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'").SingleAsync(Ct);
            Assert.Equal(0, open);
            // And the writes of the refused ones didn't happen.
            Assert.Single(await host.MappingsAsync(), m => m.Basis == StoredBasis.Declared);
        }

        [Fact]
        public async Task List_is_newest_first_across_pages()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            foreach (var id in new[] { "j2", "j3" })
            {
                await Task.Delay(5, Ct);
                await host.RunAsync(s.Instance, sinks => sinks.ExternalRefs.Upsert(new("sample.job", id, id)));
            }

            var seen = new List<string>();
            string? cursor = null;
            do
            {
                var page = await s.Admin.GetFromJsonAsync<JsonElement>(s.Base + "?limit=1" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), Ct);
                seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("externalId").GetString()!));
                cursor = page.GetProperty("nextCursor").GetString();
            }
            while (cursor is not null);

            Assert.Equal(["j3", "j2", "j1"], seen);
        }

        [Fact]
        public async Task List_and_detail_shapes_filters_and_paging()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var s = await SetupAsync(host);
            await host.RunAsync(s.Instance, sinks =>
            {
                ReportJob(sinks);
                sinks.ExternalRefs.Upsert(new("sample.job", "j2", "Weekly 50%_report"));
                sinks.ExternalRefs.Upsert(new("sample.job", "j3", "Other"));
            });

            var all = await s.Admin.GetFromJsonAsync<JsonElement>(s.Base, Ct);
            Assert.Equal(3, all.GetProperty("items").GetArrayLength());
            var one = await s.Admin.GetFromJsonAsync<JsonElement>(s.Base + "?limit=1", Ct);
            Assert.Equal(1, one.GetProperty("items").GetArrayLength());
            Assert.NotEqual(JsonValueKind.Null, one.GetProperty("nextCursor").ValueKind);
            var next = await s.Admin.GetFromJsonAsync<JsonElement>(s.Base + "?limit=1&cursor=" + Uri.EscapeDataString(one.GetProperty("nextCursor").GetString()!), Ct);
            Assert.NotEqual(one.GetProperty("items")[0].GetProperty("id").GetGuid(), next.GetProperty("items")[0].GetProperty("id").GetGuid());
            // A search is a text search: the wildcard characters are only characters.
            Assert.Equal(1, (await s.Admin.GetFromJsonAsync<JsonElement>(s.Base + "?q=" + Uri.EscapeDataString("50%_"), Ct)).GetProperty("items").GetArrayLength());
            Assert.Equal(1, (await s.Admin.GetFromJsonAsync<JsonElement>(s.Base + "?q=" + Uri.EscapeDataString("%"), Ct)).GetProperty("items").GetArrayLength());
            Assert.Equal(3, (await s.Admin.GetFromJsonAsync<JsonElement>(s.Base + $"?instance={s.Instance}&kind=sample.job&stale=false", Ct)).GetProperty("items").GetArrayLength());
            Assert.Equal(0, (await s.Admin.GetFromJsonAsync<JsonElement>(s.Base + "?stale=true", Ct)).GetProperty("items").GetArrayLength());

            var detail = await s.Admin.GetFromJsonAsync<JsonElement>($"{s.Base}/{s.RefId}", Ct);
            Assert.Equal(("sample.job", "j1", "Nightly", false), (detail.GetProperty("kind").GetString(), detail.GetProperty("externalId").GetString(), detail.GetProperty("displayName").GetString(),
                detail.GetProperty("stale").GetBoolean()));
            Assert.Equal(s.Instance, detail.GetProperty("instanceId").GetGuid());
            Assert.StartsWith("jobs", detail.GetProperty("instanceName").GetString());
            var mapping = Assert.Single(detail.GetProperty("mappings").EnumerateArray());
            Assert.Equal(("identifier", "shop/checkout", 1d), (mapping.GetProperty("basis").GetString(), mapping.GetProperty("subjectName").GetString(), mapping.GetProperty("confidence").GetDouble()));
        }
    }
}
