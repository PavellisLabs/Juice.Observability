# Isolated live e2e

`run-all.sh` runs every browser journey (`console/e2e/*.mjs`) and the gated .NET tests (`HostCollector_*`, `SampleService_*`) against a
stack of its own, next to the shared `deploy/local` one, which it never touches.

```bash
deploy/local/e2e/run-all.sh                          # everything; summary in build/e2e/<project>/summary.txt, logs beside it
ONLY="rule-editor modules" SKIP_DOTNET=1 deploy/local/e2e/run-all.sh
KEEP_STACK=1 deploy/local/e2e/run-all.sh             # leave the stack up (the summary says how to remove it)
E2E_DOTNET_FULL=1 deploy/local/e2e/run-all.sh        # the whole test project against this stack
```

## A kept stack stops getting telemetry (`KEEP_STACK=1`)

`run-all.sh` starts two background generators for the demo shop (`console/e2e/demo-traffic.mjs` and `deploy/local/e2e/demo-orders.mjs`, both with a 7200 s
limit) as children of the runner, and its EXIT trap (`teardown`) kills them, also with `KEEP_STACK=1`. After the runner exits, nothing sends telemetry to
the kept stack any more, and the Console's charts and the metric windows (about 15 minutes) run empty: a journey that needs a chart series (`ux2-kit`'s
Service page waits for `svg text`; `rule-editor`'s subject preview at 390 px is probably the same) then fails on a kept stack although it passes on a fresh
one (seen 4 Dec 2026: `ux2-kit` 0 of 10 and `rule-editor` 8 of 10 in a loop on a kept stack, both 3 of 3 on a fresh stack, on the branch and on its base).

So: **a loop of telemetry journeys longer than about 15 minutes needs a fresh stack per loop** (`ONLY=<journey>` on a new `E2E_PROJECT`), not `KEEP_STACK=1` and
a repeat. Journeys that don't read telemetry (the `notifications-admin/*` ones, `inbox/bell`, `signin`-style checks) are fine on a kept stack: `secrets` ran 25 of 25
in a row on one. (Not tried: restarting the two generators by hand against a kept stack's Collector port.)

## The second identity provider (`oidc-portability`)

`console/e2e/oidc-portability.mjs` proves the platform against a provider that isn't Keycloak (W-31): `ghcr.io/navikt/mock-oauth2-server` (pinned in
`compose.e2e.yml`, profile `oidc2`, config in `oidc2/mock.json`), whose tokens keep the roles in `groups`, the name in `email`, and have no `roles` or
`preferred_username`. It can't run in the main journey loop, because it needs the API on the other provider, so `run-all.sh` runs it as a **second phase**:
it recreates only `platform-api` with `E2E_API_AUTHORITY`, `E2E_API_ROLE_CLAIM=groups` and `E2E_API_NAME_CLAIM=email` (read by `compose.e2e.yml`, defaults
Keycloak's), runs the journey, then recreates `platform-api` again without them and stops the mock. The journey answers the Console's `config.json` itself
(`roleClaim: "groups"`), and its browser maps the host name `oidc2` to loopback so the issuer is the same URL for the browser and the API.
`ONLY=oidc-portability` runs just this phase. A restart of one container inside the run was judged less fragile than a separate stack or mode: it reuses the
built image and the database, and the other journeys have finished by then.

## The embedded notification pages (`notifications-admin/*`)

The four journeys in `console/e2e/notifications-admin/` (`configure`, `deliveries`, `no-access`, `secrets`) run after the others, named
`notifications-admin/<name>` (`ONLY="notifications-admin/no-access"`, or `ONLY=notifications-admin` for all four; their logs are `notifications-admin-<name>.log`).
They cover the Notifications pages embedded in the Console: the core's own `/notifications/api/v1/access`, the viewer/operator/admin mapping from the core's
roles, the Alerts › Notifications menu, a signed webhook delivery from a real alert, and secret scoping. They need the embedded pipeline (the release image has it),
not the test module `sample`, so they are not in `core-host-only.txt`. `compose.e2e.yml` gives `platform-api` `Notifications__Delivery__AllowHttpToAllowlisted=true`
and `NOTIFICATIONS_SECRET_E2E_HOOK` (the journeys' signing secret, a fixed test value: the stack is isolated). The journeys' webhook receiver binds the host's
private IPv4 address and the container reaches it over the LAN; on Linux CI that may need `extra_hosts: ["host.docker.internal:host-gateway"]` (unverified).

## Results

The stack folder is deleted at teardown, so the run copies its logs, `summary.txt` and the .NET test trx (`dotnet-test.trx`) to
`build/e2e-results/<project>-<timestamp>/` (also when a step fails or the run is interrupted); the path is printed last.

## Steps and strict mode

In order: the journeys, `deploy/local/tests/verify.sh` on this stack (`SKIP_VERIFY=1` skips it; it also doesn't run when `ONLY` narrows the run),
then the .NET tests. `E2E_STRICT=1` (the default) makes a skip a failure:

- a journey that prints `skipped: ...`, and a `verify.sh` that skips its Grafana checks (`checks skipped`), fail;
- a .NET test that skips fails unless it is listed in `expected-skips.txt` (`kind | Namespace.Class.Method | reason`, checked by
  `check-skips.sh`; the summary names each expected skip with its reason). Today: only
  `LocalStackResolutionTests.Ports_default_to_the_shared_stacks` (it skips whenever `JUICE_STACK_*` is set, as here).
- "Not Run" in the test summary counts `[Fact(Explicit = true)]` tests: `DeadManDrill` (a 2-minute drill, run on demand), listed as `explicit`.
  More "Not Run" tests than the list's explicit entries fail.

`verify.sh` reads the stack's addresses from `JUICE_STACK_HOST`, `JUICE_STACK_TEST_COLLECTOR_PORT`, `JUICE_STACK_TEST_COLLECTOR_METRICS_PORT`,
`JUICE_STACK_COLLECTOR_PORT`, `JUICE_STACK_PLATFORM_OTLP_PORT`, `JUICE_STACK_INTEGRATIONS_PORT`, `JUICE_STACK_API_PORT`, `JUICE_STACK_GRAFANA_PORT`,
`JUICE_STACK_KEYCLOAK` (a URL) and its `.env`/`secrets/` from `JUICE_STACK_DEPLOY`; unset, each is the shared stack's value. `run-all.sh` exports
them all, so the isolated run never touches the shared stack's ports.

## What is isolated

| | shared stack | e2e stack |
|---|---|---|
| compose project | `juice-observability` | `juice-obs-e2e` (`E2E_PROJECT`) |
| `.env`, `secrets/`, CA, tenant | `deploy/local/` | `build/e2e/<project>/` (a copy of `deploy/local`, `init.sh` run there) |
| ports | 5180, 8080, 4317/4318, 4320, 5433, 8123, 14318, 14320, 3000 | free ports, on loopback (`E2E_*_PORT` in its `.env`) |
| Keycloak | dev-infra's | its own, same realm; redirect URIs for the free ports added to its copy of the realm only |
| API image | `Dockerfile` (release) | `e2e/Dockerfile.e2e`: the release host plus the test module `sample` (plugin `sample.jobs`) |
| telemetry | the shared Collector | its own Collectors; demo traffic and seeds go to its Collector only |

Journeys and tests find the stack through environment variables, whose defaults are the shared stack's values:
`JUICE_STACK_DEPLOY` (the folder with `.env` and `secrets/`), `KEYCLOAK`, `BASE`, `JUICE_STACK_API_PORT`, `JUICE_STACK_COLLECTOR_PORT`,
`JUICE_STACK_TEST_COLLECTOR_PORT`, `JUICE_STACK_GRAFANA_PORT` (`console/e2e/stack.mjs`), and for the .NET tests `JUICE_STACK_HOST`,
`JUICE_STACK_POSTGRES_PORT`, `JUICE_STACK_CLICKHOUSE_PORT`, `JUICE_STACK_TEST_COLLECTOR_PORT`, `JUICE_STACK_INTEGRATIONS_PORT`, `JUICE_STACK_TEST_INTEGRATIONS_PORT`, `JUICE_STACK_KEYCLOAK`, `JUICE_STACK_DEPLOY`
(`LocalStack`). `JUICE_STACK_DEPLOY` wins over every other way of finding a stack, so a run never falls back to the shared stack's secrets.

## Another image under the same journeys (`API_IMAGE`, `E2E_OVERLAY`)

`API_IMAGE=<image>` runs platform-api from that image (the published core image, or a distribution built from it) and skips the `Dockerfile.e2e` build; an image
`docker image inspect` can't find is refused before anything starts. `E2E_OVERLAY=<compose file>` lays one more compose file over the stack (listener ports, TLS
secrets, module settings). Both are plain environment variables: nothing about a module is named here. The journeys that need the test module `sample`
(`core-host-only.txt`) are reported `core-host-only` and not run on a given image; they belong to the e2e image.

    API_IMAGE=juice-observability:local E2E_PROJECT=juice-obs-e2e-m6a bash deploy/local/e2e/run-all.sh

## The test plugin stays out of the release

`sample.jobs` lives in `test/Juice.Observability.TestPlugins`. Only `test/Juice.Observability.E2EHost` (a copy of the Host's composition plus the
`sample` module) references it, and only `e2e/Dockerfile.e2e` builds that host. `ReleaseImageTests` (it runs on CI) fails if a project under `src/` or
`samples/` references a test project, the release Dockerfiles build from anything but `src/`, the root `Dockerfile` mentions e2e, or a release
assembly carries the plugin.
