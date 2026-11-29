# Isolated live e2e

`run-all.sh` runs every browser journey (`console/e2e/*.mjs`) and the gated .NET tests (`HostCollector_*`, `SampleService_*`) against a
stack of its own, next to the shared `deploy/local` one, which it never touches.

```bash
deploy/local/e2e/run-all.sh                          # everything; summary in build/e2e/<project>/summary.txt, logs beside it
ONLY="rule-editor modules" SKIP_DOTNET=1 deploy/local/e2e/run-all.sh
KEEP_STACK=1 deploy/local/e2e/run-all.sh             # leave the stack up (the summary says how to remove it)
E2E_DOTNET_FULL=1 deploy/local/e2e/run-all.sh        # the whole test project against this stack
```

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

## The test plugin stays out of the release

`sample.jobs` lives in `test/Juice.Observability.TestPlugins`. Only `test/Juice.Observability.E2EHost` (a copy of the Host's composition plus the
`sample` module) references it, and only `e2e/Dockerfile.e2e` builds that host. `ReleaseImageTests` (it runs on CI) fails if a project under `src/` or
`samples/` references a test project, the release Dockerfiles build from anything but `src/`, the root `Dockerfile` mentions e2e, or a release
assembly carries the plugin.
