using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Juice.Observability.Discovery
{
    /// <summary><see cref="Retired"/>: services retired in this pass; <see cref="Restored"/>: retired services that reported again.</summary>
    public sealed record ReconcileResult(int Services, int Instances, int Resources, int Dependencies, int Deactivated, int Pruned,
        int Retired = 0, int Restored = 0);

    /// <summary>
    /// Upserts observations into the domain model by natural key, within one tenant. Applying the same observations
    /// again changes nothing: first-seen only moves earlier and last-seen only later. Never deletes services or
    /// resources; instances go inactive and are pruned after the retention (D3), and services silent for
    /// <see cref="DiscoveryOptions.ServiceRetireAfter"/> are retired, and restored when they report again. The caller owns the transaction.
    /// </summary>
    public sealed class Reconciler(PlatformDbContext db, Normalizer normalizer, DiscoveryOptions options, TimeProvider clock)
    {
        private readonly IPlatformEventPublisher? events;

        /// <summary>With the publisher of the events modules handle (core side: it isn't in the module contract).</summary>
        internal Reconciler(PlatformDbContext db, Normalizer normalizer, DiscoveryOptions options, TimeProvider clock, IPlatformEventPublisher? events)
            : this(db, normalizer, options, clock) => this.events = events;

        // What changed, for the modules that handle it (with none, nothing is collected and nothing is read for it); published at the end of the
        // window, in the caller's transaction, so the events commit with the window and its checkpoint, or not at all.
        private readonly List<(string Kind, Guid Id, string Change)> _changes = [];
        private bool _notify, _notifyChange;
        private readonly List<(Guid ChangeId, Guid ServiceId)> _versionChanges = [];
        private readonly Dictionary<string, DeploymentEnvironment> _environments = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Application> _applications = new(StringComparer.Ordinal);
        private readonly Dictionary<(string, string), Service> _services = new();
        // Browser applications (RUM): never matched, updated or created from backend telemetry; telemetry using one's name is left out and logged.
        private readonly HashSet<(string, string)> _browser = [];
        private readonly HashSet<(string, string)> _browserConflicts = [];
        private readonly Dictionary<(ResourceType, string), Resource> _resources = new();
        private readonly Dictionary<(Guid, Guid, string), ServiceInstance> _instances = new();
        private readonly Dictionary<(Guid, Guid), ServiceEnvironment> _serviceEnvironments = new();
        private readonly Dictionary<(Guid, Guid, DependencyRelation, Guid?, Guid?), Dependency> _dependencies = new();
        // Dependencies created by this pass: their spans before the checkpoint were never counted.
        private readonly HashSet<(Guid, Guid, DependencyRelation, Guid?, Guid?)> _created = new();
        private int _newServices, _newInstances, _newResources, _newDependencies, _restored;
        private readonly List<Service> _createdServices = [];

        /// <summary>
        /// Applies one window's observations. <c>readThrough</c> is how far discovery has read (the window's end): retirement is measured
        /// from it rather than the clock, so a discovery catching up after an outage doesn't retire services whose newer telemetry it has
        /// yet to read. Null: the clock.
        /// </summary>
        public async Task<ReconcileResult> ApplyAsync(Guid tenantId, IReadOnlyList<ResourceObservation> resources,
            IReadOnlyList<ServiceLinkObservation> links, IReadOnlyList<ResourceUseObservation> uses, CancellationToken cancellationToken,
            DateTimeOffset? readThrough = null)
        {
            _notify = events?.HasSubscribers<ResourceChangedEvent>() == true;
            _changes.Clear();
            _versionChanges.Clear();
            _createdServices.Clear();
            _notifyChange = events?.HasSubscribers<ChangeRecordedEvent>() == true;
            await LoadAsync(tenantId, resources, links, uses, cancellationToken);
            var versions = new List<(Service Service, DeploymentEnvironment Environment, string Version, string? Known, DateTimeOffset At)>();

            foreach (var o in resources)
            {
                var hosts = normalizer.Resources(o).Select(r => UpsertResource(tenantId, r, o.FirstSeen, o.LastSeen)).ToList();
                if (normalizer.Service(o.ServiceNamespace, o.ServiceName) is not { } key)
                {
                    continue; // host-only telemetry
                }
                if (Browser(key)) continue;
                var service = UpsertService(tenantId, key, o.FirstSeen, o.LastSeen);
                if (o.Juice && !service.SignalPacks.Contains(Signals.JuiceSignals.Name)) service.SignalPacks = [.. service.SignalPacks, Signals.JuiceSignals.Name];
                var environment = UpsertEnvironment(tenantId, o.Environment, o.FirstSeen, o.LastSeen);
                UpsertServiceEnvironment(tenantId, service, environment, o.FirstSeen, o.LastSeen);
                if (normalizer.Instance(o) is { } instanceKey)
                {
                    var known = _instances.ContainsKey((service.Id, environment.Id, instanceKey.Key));
                    var instance = UpsertInstance(tenantId, service, environment, instanceKey, o.FirstSeen, o.LastSeen);
                    if (o.Scraped) instance.Scraped = true;
                    if (o.LastSeen >= instance.LastSeen)
                    {
                        var version = normalizer.Value(o.ServiceVersion);
                        if (version.Length > 0)
                        {
                            // Only a new instance or one that changed version can announce a version: during a rollout the old
                            // instances keep reporting theirs, which must not read as going back.
                            if (!known || instance.ServiceVersion != version)
                            {
                                versions.Add((service, environment, version, KnownVersion(service, environment, instance), o.FirstSeen));
                            }
                            instance.ServiceVersion = version;
                        }
                        if (hosts.FirstOrDefault(r => r.Type == ResourceType.Host) is { } host) instance.HostResourceId = host.Id;
                    }
                }
            }

            foreach (var o in links)
            {
                if (normalizer.Service(o.SourceNamespace, o.SourceName) is not { } source
                    || normalizer.Service(o.TargetNamespace, o.TargetName) is not { } target
                    || Browser(source) || Browser(target))
                {
                    continue;
                }
                var relation = o.SourceKind == "Producer" ? DependencyRelation.PublishesTo : DependencyRelation.Calls;
                var environment = UpsertEnvironment(tenantId, o.Environment, o.FirstSeen, o.LastSeen);
                var from = UpsertService(tenantId, source, o.FirstSeen, o.LastSeen);
                var to = UpsertService(tenantId, target, o.FirstSeen, o.LastSeen);
                UpsertDependency(tenantId, environment, from, relation, to.Id, null, DependencyConfidence.Observed, o.Spans, o.FreshSpans, o.FirstSeen, o.LastSeen);
            }

            foreach (var o in uses)
            {
                if (normalizer.Service(o.ServiceNamespace, o.ServiceName) is not { } source
                    || Browser(source)
                    || normalizer.UsedResource(o) is not { } used)
                {
                    continue;
                }
                var relation = used.Type == ResourceType.Database ? DependencyRelation.UsesDatabase
                    : o.SpanKind == "Consumer" ? DependencyRelation.ConsumesFrom : DependencyRelation.PublishesTo;
                var environment = UpsertEnvironment(tenantId, o.Environment, o.FirstSeen, o.LastSeen);
                var from = UpsertService(tenantId, source, o.FirstSeen, o.LastSeen);
                var resource = UpsertResource(tenantId, used, o.FirstSeen, o.LastSeen);
                // Only the service reports the interaction; the destination or database never does (D3).
                UpsertDependency(tenantId, environment, from, relation, null, resource.Id, DependencyConfidence.Inferred, o.Spans, o.FreshSpans, o.FirstSeen, o.LastSeen);
            }
            RecordVersionChanges(tenantId, versions);
            await LinkScrapedAsync(tenantId, cancellationToken);

            await db.SaveChangesAsync(cancellationToken);

            // Alerts raised before discovery met a service name it by key (service:ns/name@environment) with no subject: link the open ones, in this tenant.
            // Idempotent (only empty links are filled), and the alert's dedup key is untouched. A link is never undone, so only a key that names exactly
            // one (namespace, name) is linked here: the service part is cut at the last '@' and compared whole, and a namespaced service is left to the
            // rule evaluator, which knows the observation's namespace and name ("shop/orders" is also the empty namespace's service of that name). The same goes
            // for a name with '@': service "orders" in environment "eu@prod" has the key of service "orders@eu" in "prod".
            foreach (var created in _createdServices.Where(s => s.Namespace.Length == 0 && !s.Name.Contains('/') && !s.Name.Contains('@')))
            {
                var part = $"service:{created.Name}";
                var candidates = await db.Alerts.AsNoTracking()
                    .Where(a => a.TenantId == tenantId && a.SubjectType == HealthSubject.Service && a.SubjectId == null
                        && a.State != AlertState.Resolved && a.SubjectKey.StartsWith(part + "@"))
                    .Select(a => new { a.Id, a.SubjectKey }).ToListAsync(cancellationToken);
                var ids = candidates.Where(a => a.SubjectKey[..a.SubjectKey.LastIndexOf('@')] == part).Select(a => a.Id).ToList();
                var id = created.Id;
                if (ids.Count > 0)
                {
                    await db.Alerts.Where(a => a.TenantId == tenantId && ids.Contains(a.Id) && a.SubjectId == null)
                        .ExecuteUpdateAsync(s => s.SetProperty(a => a.SubjectId, id), cancellationToken);
                }
            }

            var now = clock.GetUtcNow();
            var inactiveBefore = now - options.InstanceInactiveAfter;
            var deactivating = db.Instances.Where(i => i.TenantId == tenantId && i.State == InstanceState.Active && i.LastSeen < inactiveBefore);
            if (_notify) Note("instance", "deactivated", await deactivating.Select(i => i.Id).ToListAsync(cancellationToken));
            var deactivated = await deactivating.ExecuteUpdateAsync(s => s.SetProperty(i => i.State, InstanceState.Inactive), cancellationToken);
            var pruneBefore = now - options.InstanceRetention;
            var pruning = db.Instances.Where(i => i.TenantId == tenantId && i.State == InstanceState.Inactive && i.LastSeen < pruneBefore);
            if (_notify) Note("instance", "pruned", await pruning.Select(i => i.Id).ToListAsync(cancellationToken));
            var pruned = await pruning.ExecuteDeleteAsync(cancellationToken);

            var retired = 0;
            if (options.ServiceRetireAfter > TimeSpan.Zero)
            {
                var through = readThrough ?? now;
                var retireBefore = (through < now ? through : now) - options.ServiceRetireAfter;
                var retiring = db.Services.Where(s => s.TenantId == tenantId && s.Kind == ServiceKind.Backend && s.RetiredAt == null && s.LastSeen < retireBefore);
                if (_notify) Note("service", "retired", await retiring.Select(s => s.Id).ToListAsync(cancellationToken));
                retired = await retiring.ExecuteUpdateAsync(s => s.SetProperty(x => x.RetiredAt, now), cancellationToken);
            }
            if (_changes.Count + _versionChanges.Count > 0)
            {
                await events!.PublishAsync([
                    .. _changes.Select(c => (ObservabilityEvent)new ResourceChangedEvent(c.Kind, c.Id, c.Change) { EventId = Guid.CreateVersion7(), TenantId = tenantId, At = now }),
                    .. _versionChanges.Select(c => (ObservabilityEvent)new ChangeRecordedEvent(c.ChangeId, ChangeKind.Version.ToString(), c.ServiceId) { EventId = Guid.CreateVersion7(), TenantId = tenantId, At = now }),
                ], cancellationToken);
            }

            if (_browserConflicts.Count > 0)
            {
                // The context's logger factory: the Reconciler is built per window by callers that don't pass one.
                db.GetService<ILoggerFactory>().CreateLogger<Reconciler>().LogWarning(
                    "Discovery left out backend telemetry named like a browser application: {Services}",
                    string.Join(", ", _browserConflicts.Select(k => k.Item1.Length > 0 ? $"{k.Item1}/{k.Item2}" : k.Item2)));
            }

            return new ReconcileResult(_newServices, _newInstances, _newResources, _newDependencies, deactivated, pruned, retired, _restored);
        }

        private bool Browser((string, string) key)
        {
            if (!_browser.Contains(key)) return false;
            _browserConflicts.Add(key);
            return true;
        }

        private void Note(string kind, string change, IEnumerable<Guid> ids)
        {
            if (_notify)
            {
                _changes.AddRange(ids.Select(id => (kind, id, change)));
            }
        }

        /// <summary>
        /// A service's first version isn't a change, since nothing says what came before. After that, a different version from a newer instance is
        /// recorded, with no actor: telemetry shows that it changed, not who changed it.
        /// </summary>
        private void RecordVersionChanges(Guid tenantId, List<(Service Service, DeploymentEnvironment Environment, string Version, string? Known, DateTimeOffset At)> versions)
        {
            foreach (var (service, environment, version, known, at) in versions.OrderBy(v => v.At))
            {
                var link = _serviceEnvironments[(service.Id, environment.Id)];
                if (link.CurrentVersionAt is { } latest && at < latest)
                {
                    continue; // an older instance reported late
                }
                var previous = link.CurrentVersion ?? known;
                link.CurrentVersion = version;
                link.CurrentVersionAt = at;
                if (previous is null || previous == version)
                {
                    continue;
                }
                var name = service.Namespace.Length > 0 ? $"{service.Namespace}/{service.Name}" : service.Name;
                var recorded = new ChangeEvent
                {
                    TenantId = tenantId, Kind = ChangeKind.Version, Source = ChangeEvent.TelemetrySource,
                    Summary = Bounded($"{name} moved from {previous} to {version} in {environment.Key}", 500),
                    ServiceId = service.Id, Environment = environment.Key, FromVersion = Bounded(previous, 128), ToVersion = Bounded(version, 128),
                    OccurredAt = at, RecordedAt = clock.GetUtcNow(),
                    ExternalKey = $"version:{service.Id:N}:{environment.Id:N}:{at.UtcTicks}",
                };
                db.ChangeEvents.Add(recorded);
                if (_notifyChange) _versionChanges.Add((recorded.Id, service.Id));
            }
        }

        /// <summary>
        /// The version already on record for a service, for when <see cref="ServiceEnvironment.CurrentVersion"/> isn't set yet: an install from before
        /// it existed knows its instances' versions, and shouldn't lose the first change after upgrading.
        /// </summary>
        private string? KnownVersion(Service service, DeploymentEnvironment environment, ServiceInstance instance)
            => instance.ServiceVersion ?? _instances.Values
                .Where(i => i.ServiceId == service.Id && i.EnvironmentId == environment.Id && i != instance && i.ServiceVersion != null)
                .OrderByDescending(i => i.FirstSeen).Select(i => i.ServiceVersion).FirstOrDefault();

        private static string Bounded(string text, int length) => text.Length <= length ? text : text[..length];

        // Loads the existing records the observations can match, bounded by the names they carry.
        private async Task LoadAsync(Guid tenantId, IReadOnlyList<ResourceObservation> resources,
            IReadOnlyList<ServiceLinkObservation> links, IReadOnlyList<ResourceUseObservation> uses, CancellationToken cancellationToken)
        {
            foreach (var e in await db.Environments.Where(e => e.TenantId == tenantId).ToListAsync(cancellationToken))
                _environments[e.Key] = e;
            // Environments this window needs but isn't holding are created race-free (the rule evaluator creates them too), then held.
            var wanted = resources.Select(o => o.Environment).Concat(links.Select(o => o.Environment)).Concat(uses.Select(o => o.Environment))
                .Select(normalizer.EnvironmentKey).Where(k => !_environments.ContainsKey(k)).Distinct().ToList();
            foreach (var (key, e) in await EnvironmentStore.EnsureAsync(db, tenantId, wanted, clock.GetUtcNow(), cancellationToken))
                _environments[key] = e;
            foreach (var a in await db.Applications.Where(a => a.TenantId == tenantId).ToListAsync(cancellationToken))
                _applications[a.Key] = a;

            var names = resources.Select(o => normalizer.Service(o.ServiceNamespace, o.ServiceName))
                .Concat(links.Select(o => normalizer.Service(o.SourceNamespace, o.SourceName)))
                .Concat(links.Select(o => normalizer.Service(o.TargetNamespace, o.TargetName)))
                .Concat(uses.Select(o => normalizer.Service(o.ServiceNamespace, o.ServiceName)))
                .Where(k => k is not null).Select(k => k!.Value.Name).Distinct().ToList();
            foreach (var s in await db.Services.Where(s => s.TenantId == tenantId && names.Contains(s.Name)).ToListAsync(cancellationToken))
            {
                if (s.Kind == ServiceKind.Browser) _browser.Add((s.Namespace, s.Name));
                else _services[(s.Namespace, s.Name)] = s;
            }

            var resourceKeys = resources.SelectMany(normalizer.Resources)
                .Concat(uses.Select(normalizer.UsedResource).Where(r => r is not null).Select(r => r!))
                .Select(r => r.Key).Distinct().ToList();
            foreach (var r in await db.Resources.Where(r => r.TenantId == tenantId && resourceKeys.Contains(r.Key)).ToListAsync(cancellationToken))
                _resources[(r.Type, r.Key)] = r;

            var serviceIds = _services.Values.Select(s => s.Id).ToList();
            foreach (var se in await db.ServiceEnvironments.Where(x => x.TenantId == tenantId && serviceIds.Contains(x.ServiceId)).ToListAsync(cancellationToken))
                _serviceEnvironments[(se.ServiceId, se.EnvironmentId)] = se;
            foreach (var i in await db.Instances.Where(i => i.TenantId == tenantId && serviceIds.Contains(i.ServiceId)).ToListAsync(cancellationToken))
                _instances[(i.ServiceId, i.EnvironmentId, i.InstanceKey)] = i;
            foreach (var d in await db.Dependencies.Where(d => d.TenantId == tenantId && serviceIds.Contains(d.SourceServiceId)).ToListAsync(cancellationToken))
                _dependencies[(d.EnvironmentId, d.SourceServiceId, d.Relation, d.TargetServiceId, d.TargetResourceId)] = d;
        }

        private DeploymentEnvironment UpsertEnvironment(Guid tenantId, string raw, DateTimeOffset first, DateTimeOffset last)
        {
            var key = normalizer.EnvironmentKey(raw);
            if (!_environments.TryGetValue(key, out var environment))
            {
                environment = new DeploymentEnvironment
                {
                    TenantId = tenantId, Key = key, Type = Normalizer.EnvironmentTypeOf(key), FirstSeen = first, LastSeen = last
                };
                db.Environments.Add(environment);
                _environments[key] = environment;
            }
            Seen(environment, first, last, (e, f) => e.FirstSeen = f, (e, l) => e.LastSeen = l, e => e.FirstSeen, e => e.LastSeen);
            return environment;
        }

        private Service UpsertService(Guid tenantId, (string Namespace, string Name) key, DateTimeOffset first, DateTimeOffset last)
        {
            if (!_services.TryGetValue(key, out var service))
            {
                var application = UpsertApplication(tenantId, Normalizer.ApplicationKey(key.Namespace), first, last);
                service = new Service
                {
                    TenantId = tenantId, Namespace = key.Namespace, Name = key.Name, ApplicationId = application.Id,
                    FirstSeen = first, LastSeen = last
                };
                db.Services.Add(service);
                _services[key] = service;
                _newServices++;
                _createdServices.Add(service);
                Note("service", "created", [service.Id]);
            }
            // Telemetry newer than any it had brings a retired service back; the overlap's re-read of what it had already seen doesn't.
            // Compared at PostgreSQL's precision (microseconds): telemetry times are finer, so a re-read row is otherwise a few ticks "newer".
            if (service.RetiredAt is not null && last.UtcTicks / 10 > service.LastSeen.UtcTicks / 10)
            {
                service.RetiredAt = null;
                _restored++;
                Note("service", "restored", [service.Id]);
            }
            Seen(service, first, last, (s, f) => s.FirstSeen = f, (s, l) => s.LastSeen = l, s => s.FirstSeen, s => s.LastSeen);
            if (service.ApplicationId is { } applicationId
                && _applications.Values.FirstOrDefault(a => a.Id == applicationId) is { } app)
            {
                Seen(app, first, last, (a, f) => a.FirstSeen = f, (a, l) => a.LastSeen = l, a => a.FirstSeen, a => a.LastSeen);
            }
            return service;
        }

        private void UpsertServiceEnvironment(Guid tenantId, Service service, DeploymentEnvironment environment,
            DateTimeOffset first, DateTimeOffset last)
        {
            if (!_serviceEnvironments.TryGetValue((service.Id, environment.Id), out var link))
            {
                link = new ServiceEnvironment { TenantId = tenantId, ServiceId = service.Id, EnvironmentId = environment.Id, FirstSeen = first, LastSeen = last };
                db.ServiceEnvironments.Add(link);
                _serviceEnvironments[(service.Id, environment.Id)] = link;
            }
            Seen(link, first, last, (l, f) => l.FirstSeen = f, (l, v) => l.LastSeen = v, l => l.FirstSeen, l => l.LastSeen);
        }

        private Application UpsertApplication(Guid tenantId, string key, DateTimeOffset first, DateTimeOffset last)
        {
            if (!_applications.TryGetValue(key, out var application))
            {
                application = new Application { TenantId = tenantId, Key = key, DisplayName = key, FirstSeen = first, LastSeen = last };
                db.Applications.Add(application);
                _applications[key] = application;
            }
            return application;
        }

        // #253 (W-66): a scraped instance is the metrics endpoint of the active process, in the same service and environment, whose host.name is the
        // target's host. If several match (a restart's overlap), the newest: a port is bound by one process. Recomputed each pass; display and counting only.
        private async Task LinkScrapedAsync(Guid tenantId, CancellationToken cancellationToken)
        {
            var scraped = _instances.Values.Where(i => i.Scraped).ToList();
            if (scraped.Count == 0) return;
            var activeAfter = clock.GetUtcNow() - options.InstanceInactiveAfter;
            var processes = _instances.Values.Where(i => !i.Scraped && i.HostResourceId is not null && i.LastSeen >= activeAfter).ToList();
            var hostIds = processes.Select(p => p.HostResourceId!.Value).ToHashSet();
            var hosts = _resources.Values.Where(r => hostIds.Contains(r.Id)).ToDictionary(r => r.Id, r => r.Attributes.GetValueOrDefault("host.name", ""));
            var unloaded = hostIds.Where(id => !hosts.ContainsKey(id)).ToList();
            foreach (var r in await db.Resources.AsNoTracking().Where(r => r.TenantId == tenantId && unloaded.Contains(r.Id)).ToListAsync(cancellationToken))
                hosts[r.Id] = r.Attributes.GetValueOrDefault("host.name", "");
            foreach (var s in scraped)
            {
                var host = TargetHost(s.InstanceKey);
                s.ProcessInstanceId = host.Length == 0 ? null : processes
                    .Where(p => p.ServiceId == s.ServiceId && p.EnvironmentId == s.EnvironmentId && hosts.GetValueOrDefault(p.HostResourceId!.Value) == host)
                    .MaxBy(p => p.FirstSeen)?.Id;
            }
        }

        /// <summary>The host of a scrape target's <c>host:port</c> (an IPv6 address without its brackets), lowercase as discovery keeps host names.</summary>
        internal static string TargetHost(string target)
        {
            var colon = target.LastIndexOf(':');
            return (colon > 0 && !target.EndsWith(']') ? target[..colon] : target).Trim('[', ']').ToLowerInvariant();
        }

        private ServiceInstance UpsertInstance(Guid tenantId, Service service, DeploymentEnvironment environment,
            (string Key, InstanceKeySource Source) key, DateTimeOffset first, DateTimeOffset last)
        {
            if (!_instances.TryGetValue((service.Id, environment.Id, key.Key), out var instance))
            {
                instance = new ServiceInstance
                {
                    TenantId = tenantId, ServiceId = service.Id, EnvironmentId = environment.Id, InstanceKey = key.Key,
                    KeySource = key.Source, FirstSeen = first, LastSeen = last
                };
                db.Instances.Add(instance);
                _instances[(service.Id, environment.Id, key.Key)] = instance;
                _newInstances++;
                Note("instance", "created", [instance.Id]);
            }
            Seen(instance, first, last, (i, f) => i.FirstSeen = f, (i, l) => i.LastSeen = l, i => i.FirstSeen, i => i.LastSeen);
            if (instance.LastSeen >= clock.GetUtcNow() - options.InstanceInactiveAfter)
            {
                instance.State = InstanceState.Active;
            }
            return instance;
        }

        private Resource UpsertResource(Guid tenantId, ResourceKey key, DateTimeOffset first, DateTimeOffset last)
        {
            if (!_resources.TryGetValue((key.Type, key.Key), out var resource))
            {
                resource = new Resource
                {
                    TenantId = tenantId, Type = key.Type, Key = key.Key, DisplayName = key.DisplayName,
                    Attributes = key.Attributes, FirstSeen = first, LastSeen = last
                };
                db.Resources.Add(resource);
                _resources[(key.Type, key.Key)] = resource;
                _newResources++;
                Note("resource", "created", [resource.Id]);
            }
            else if (last > resource.LastSeen)
            {
                resource.DisplayName = key.DisplayName;
                resource.Attributes = Normalizer.Bounded(new Dictionary<string, string>(resource.Attributes.Concat(key.Attributes)
                    .GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.Last().Value)));
            }
            Seen(resource, first, last, (r, f) => r.FirstSeen = f, (r, l) => r.LastSeen = l, r => r.FirstSeen, r => r.LastSeen);
            return resource;
        }

        private void UpsertDependency(Guid tenantId, DeploymentEnvironment environment, Service source, DependencyRelation relation,
            Guid? targetService, Guid? targetResource, DependencyConfidence confidence, long spans, long freshSpans, DateTimeOffset first, DateTimeOffset last)
        {
            var key = (environment.Id, source.Id, relation, targetService, targetResource);
            if (!_dependencies.TryGetValue(key, out var dependency))
            {
                dependency = new Dependency
                {
                    TenantId = tenantId, EnvironmentId = environment.Id, SourceServiceId = source.Id, Relation = relation,
                    TargetServiceId = targetService, TargetResourceId = targetResource, Confidence = confidence,
                    FirstSeen = first, LastSeen = last
                };
                db.Dependencies.Add(dependency);
                _dependencies[key] = dependency;
                _created.Add(key);
                _newDependencies++;
                Note("dependency", "created", [dependency.Id]);
            }
            else if (confidence == DependencyConfidence.Observed)
            {
                dependency.Confidence = DependencyConfidence.Observed;
            }
            // Span counts accumulate per window. A window re-reads an overlap before the checkpoint (late telemetry), so
            // a known dependency adds only the spans after it; one created now adds them all, as no earlier pass saw any.
            dependency.SpanCount += _created.Contains(key) ? spans : freshSpans;
            Seen(dependency, first, last, (d, f) => d.FirstSeen = f, (d, l) => d.LastSeen = l, d => d.FirstSeen, d => d.LastSeen);
        }

        private static void Seen<T>(T item, DateTimeOffset first, DateTimeOffset last, Action<T, DateTimeOffset> setFirst,
            Action<T, DateTimeOffset> setLast, Func<T, DateTimeOffset> getFirst, Func<T, DateTimeOffset> getLast)
        {
            if (first < getFirst(item)) setFirst(item, first);
            if (last > getLast(item)) setLast(item, last);
        }
    }
}
