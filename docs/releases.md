# Releases

A release is a rollout of one version to one environment, read from the change events (core 2.1). It adds no table. `IReleases` (scoped, read-only) is in `Juice.Observability.Extensibility`.

**Grouping.** A release is a consecutive run, in time order, of `Deployment` or `Version` changes with the same service, environment key (case-insensitive) and `ToVersion` (exact: `v1.2` is not `1.2`). Changes without a service, an environment or a `ToVersion` are ignored. `Id` is the smallest change id of the run, so a late event joining the run keeps the id. A pipeline's deployment and the version change telemetry shows are one release when they name the same version. Only the instance that changes version announces it, so a rollout where old and new instances report alternately is one release.

**State.** Only the newest run of a service and environment has instance counts: `InstancesOnNew` of `InstancesTotal` active instances report `ToVersion`.
- all of them (or none are active): `complete`, with `CompletedAt` the latest first-seen time on the new version (never before `StartedAt`);
- otherwise `rolling`, and `stalled` once it is more than 30 minutes old.

An older run counts none and has no `CompletedAt`. It is `rolled-back` when the next run's `ToVersion` is this run's `FromVersion`, and `complete` otherwise.

**Reading.** A run is read with 30 days of changes before the window, so one that began just before it keeps its start and id. `GET /api/v1/tenants/{tenantId}/releases?serviceId=&environment=&from=&to=` lists the releases that started in the window (default the last 24 hours, at most 30 days, else 400), newest first, at most 200 (`{ items, truncated }`). `GET /releases/{releaseId}` returns one, or 404 (another tenant's id is as unknown as any other). A `serviceId` of another tenant lists nothing.
