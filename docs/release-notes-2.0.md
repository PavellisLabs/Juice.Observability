# Juice Observability 2.0: release notes

2.0 splits Juice Observability in two. This repository is the **public core** (MIT): what one site needs to collect telemetry, see health, be alerted
and stay secure, offline. The features that add analysis, automation, scale or convenience moved to **modules** in private repositories, which a
distribution compiles into its image. The reasons and the full boundary are in [what's in the public core](public-core.md).

**1.x stays MIT.** Every 1.x release, up to the last one, keeps its licence, including the code that 2.0 moved out. Nothing already published is taken back.
Open decisions are marked `TBD (owner)` on this page and listed [at the end](#open-decisions).

## What moved where

| Feature in 1.x | Now | Module name (`GET /api/v1/modules`) |
|---|---|---|
| SLOs, error budgets, burn-rate alerts (the `SloBurn` rule template), the SLO pages | Observability Pro | `slos` |
| Correlation suggestions on alerts and incidents | Observability Pro | `correlation` |
| Capacity: the capacity calculator and view, load runs and their analysis, the calibrated capacity panel on the Overview | Observability Pro | `capacity` |
| Escalation policies and their selection; Slack and Teams delivery | Observability Pro | `escalation` |
| Agents, action requests, approvals, remediation, diagnostic bundles, the agent binary and its launcher | Observability Agent | `agents` |

**Stays in the core**, though it is easy to mistake for a moved feature: change events, the timeline, and the related changes ranked on an alert's page;
silences and the holds the notification pipeline keeps; basic incidents; the alert types and their escalate step (the core never sets the
policy label, so nothing escalates without the module); webhook, email and the Console's inbox; the dead-man alarm; the scale harness.

**Removed outright**, not moved (no 1.x deployments existed to migrate): the legacy webhooks, the shadow run and the migration tool.
The embedded Juice.Notifications pipeline is the only way the platform notifies ([refused 1.x keys](deployment.md#install)).

**New in the core** with 2.0: the module contract and composition in code, with `GET /api/v1/modules` (`Juice.Observability.Extensibility`, first
published with 2.0); integration instances and external references ([extensibility](extensibility.md)); retention of finished rows, off until
enabled, and incident assignment ([deployment](deployment.md#upgrading-and-rolling-back)); and the identity provider settings
([below](#identity-provider-and-claim-settings)).

## URL changes

API routes of the moved features follow the module pattern `/api/v1/tenants/{id}/{module}/…`. The Console's own routes (`slos`, `load-runs`,
`escalation`, `agents`, `agents/:id`, `approvals`) are unchanged.

| 1.x | 2.0 with the module |
|---|---|
| `…/alerts/{id}/suggestions…`, `…/incidents/{id}/suggestions` | `…/correlation/alerts/{id}/suggestions…`, `…/correlation/incidents/{id}/suggestions` |
| `…/load-runs…` | `…/capacity/load-runs…` |
| `…/telemetry/capacity?serviceId=` | `…/capacity/services/{serviceId}` |
| `…/escalation-policies…` | `…/escalation/policies…` |
| `…/action-requests…` | `…/agents/action-requests…` |
| `…/agents/…` | unchanged |
| `…/slos…` | unchanged (the module is named `slos`) |
| the `capacity` part of `/api/v1/platform/overview` | `…/capacity/platform` |
| the agent protocol `/agent/v1/*` and its port | unchanged: enrolled agents keep working |

Audit operations `correlation.*` and `escalation.*` keep their names, and the agents' become `agents.<old name>` (`agents.action.request.approve`).
Old audit rows stay as they were. Configuration keys keep their names: `Capacity:*`, `Agents:*`, `ActionApproval:*` and `Notifications:*`.

## A core-only site

Without the modules, each moved feature is absent, and its data is untouched:

| Feature | What a core-only site sees |
|---|---|
| SLOs | no `/slos` routes and no SLO pages; SLO burn rules are listed *template not installed* and not evaluated, with their alerts held as they are |
| Correlation suggestions | no suggestions on an alert or incident; the related changes list stays |
| Capacity | no `/capacity/…` routes and no Load runs page; the Overview's platform panel judges ClickHouse's CPU at fixed shares |
| Escalation and chat | nothing escalates; a Slack or Teams integration in the provisioning file is kept, reads unavailable ("provider not installed") and fails its deliveries; the policy admin page is not offered |
| Agents | no agent API, listener or pages. **A host with `Agents:Enabled=true` and no agents module refuses to start**, naming the fix. Pending action requests stay pending; inbox approvals answer `interaction_unhandled` |

The 14 tables of these features keep their rows. The core never reads, changes or drops them, and `GET /api/v1/modules` lists each feature that has rows
under `unclaimed`. The rows come back into use the day the module is added.

## Upgrading

The full steps, including backup, refused 1.x keys, the integration token file and the tenant Id move, are in the
[deployment guide](deployment.md#upgrading-from-1x-to-20). In short:

- **With the modules.** Use a distribution image, or your own host that adds the modules. Each module's first migration adopts the 1.x tables, keeping their
  names and data; enrolled agents reconnect with the same identity, with no re-enrolment. `unclaimed` is empty. The exception is escalation
  policies: the core's own migration drops their `steps` and `stop_on_acknowledge` columns first, so a 1.x policy arrives without its steps. Export
  the legacy tables before upgrading, and re-create the steps afterwards (see below).
- **Without the modules.** Use the core image. It starts, runs and leaves the moved features' tables alone. Remove `Agents:Enabled`, or the host refuses to start.

Either way the database upgrades itself on start. 2.0 drops the legacy notification tables, so rolling back means restoring the backup taken before.

**Keeping the legacy notification data.** The migration `RemoveLegacyNotifications` drops `webhook_endpoints`, `webhook_allowlist`, `webhook_deliveries`,
`webhook_attempts` and `alert_escalations`, and an escalation policy's `steps` and `stop_on_acknowledge`, and copies none of it into the pipeline. To keep
it, export it before upgrading, in `deploy/local` with the 1.x stack running:

```bash
for t in webhook_endpoints webhook_allowlist webhook_deliveries webhook_attempts alert_escalations escalation_policies; do
  docker compose exec -T postgres psql -U juice -d juice_observability -c "\copy public.$t TO STDOUT WITH (FORMAT csv, HEADER)" > "1x-$t.csv"
done
```

Then re-create what you still need in the [provisioning file](deployment.md#the-provisioning-file), or on the Notifications admin pages:

- Each row of `webhook_endpoints` (`key`, `kind`, `url`, `secret_ref`, `events`, `rule_keys`, `environments`, `minimum_severity`, `recipients`, `enabled`)
  becomes an integration with a target, and routes to that target. A webhook's `url` is the target's `address`; a Slack or Teams `url` is itself a secret,
  so it goes in an environment variable named by `addressRef`. `secret_ref` is already `env:NAME` or `file:/path` and carries over as `secretRef`. A
  route's `match` takes `events` as `type` (`alert.firing` becomes `observability.alert.firing`), and `rule_keys` and `environments` as the `rule` and
  `environment` labels; one route per severity from `minimum_severity` up. An email integration names its server, as the [configuration table](deployment.md#configuration) says.
- Each row of `webhook_allowlist` (`destination`, `ports`) is an `allowlist` entry.
- `webhook_deliveries`, `webhook_attempts` and `alert_escalations` are history and running state: keep the files as the record; nothing re-creates them.

1.x stored no signing secret, only the reference, so the files hold none. Treat them as private all the same: a Slack or Teams `url`, `recipients`
and the deliveries' `payload` are in them.

After upgrading, an `unspecified` environment appears if hosts send telemetry without `deployment.environment.name`.

## Identity provider and claim settings

The platform works with any OpenID Connect provider that issues JWT access tokens; Keycloak is the local and test provider only. The role and name claims
are settings, beside the tenant claim:

| Setting | Default | |
|---|---|---|
| `Auth:RoleClaim` | `roles` | a top-level claim with `viewer`, `operator` or `admin`, as a string or an array; compared case-insensitively |
| `Auth:NameClaim` | `preferred_username` | the actor recorded in the audit trail; it must be unique per user and controlled by the provider, never user-editable or an unverified email |
| `Auth:TenantClaim` | `platform_tenant` | must equal the deployment's `Platform:TenantKey` |
| the Console's `auth.roleClaim` in `config.json` | `roles` | hides controls a user can't use; set it with `Auth:RoleClaim`. The API decides every request |

The defaults keep 1.x tokens working unchanged. Opaque access tokens, and SAML or LDAP without an OpenID Connect broker, are not supported. Recipes for
Keycloak, Microsoft Entra ID, Okta and Auth0 are in the [deployment guide](deployment.md#identity-provider).

## Images and how to verify them

2.0 publishes the **core image**, `ghcr.io/pavellislabs/juice-observability`, public and signed keyless with cosign, with an SPDX SBOM and SLSA provenance.
Distributions publish their own images with the modules compiled in. Tags, the `cosign verify` command and its identity
(`release.yml` at an `api-<version>` tag of `PavellisLabs/Juice.Observability`; the exact regex is in the deployment guide) are in [deployment: Images](deployment.md#images). Each release's image digests
are listed with its release: `TBD (release)`.

## Organisation rename

The source moved from `creatorflow-io` to the `PavellisLabs` GitHub organisation: this repository is `PavellisLabs/Juice.Observability`, and its GitHub
Packages feed is `https://nuget.pkg.github.com/PavellisLabs/index.json`. NuGet package IDs on nuget.org and the npm scope `@juice-js` are unchanged.
nuget.org's trusted publishing policy must name the new owner before the first 2.0 package is published (`TBD (owner)`).

## Modules and versions

Modules declare the core versions they support, and a host outside the range refuses to start before it is built
([extensibility](extensibility.md#the-contract)).

## Open decisions

These are the owner's. The docs carry the recommendation, not a decision.

| | Decision | Recommendation |
|---|---|---|
| O7 | Licence texts for Observability Pro, Observability Agent and Enterprise (`TBD (owner)`) | set them before the private stable tags; a release candidate may ship with placeholders |
| O8 | The 1.x support window: how long 1.x gets security fixes after 2.0.0 (`TBD (owner)`) | 6 months, from the last 1.x branch, stated here when decided |
| O9 | Whether a final 1.x release is tagged. `Juice.Observability.Api` 1.3.1 is the last 1.x API on nuget.org and `@juice-js/observability` 1.4.0 the last console; the 1.4.0 API code was never tagged (`TBD (owner)`) | upgrade-test from both the released 1.3.1 and the 1.4.0 code; tag the final MIT 1.x release or leave 1.3.1 as the last |
| O10 | After 2.0.0, deprecate on nuget.org the 1.x packages of the moved code and of the legacy webhooks, pointing here (`TBD (owner)`) | deprecate as "legacy", not as vulnerable |
