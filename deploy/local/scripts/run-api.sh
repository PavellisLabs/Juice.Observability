#!/usr/bin/env bash
# Runs the platform API (src/Juice.Observability.Host) against the local stack on http://localhost:5180.
# Applies migrations on start (Database:Migrate) and provisions the tenant from JUICE_PLATFORM_TENANT_ID.
set -euo pipefail
cd "$(dirname "$0")/.."
source .env

export ASPNETCORE_URLS=${ASPNETCORE_URLS:-http://localhost:5180}
export ASPNETCORE_ENVIRONMENT=${ASPNETCORE_ENVIRONMENT:-Development}
# 127.0.0.1, not localhost: these ports are published on IPv4 only, and on Windows .NET waits ~2 s on ::1 first.
# TLS, the server checked against the local CA: PostgreSQL refuses a connection without it (G1).
export ConnectionStrings__Platform="Host=127.0.0.1;Port=5433;Database=juice_observability;Username=juice;Password=$POSTGRES_PASSWORD;SSL Mode=VerifyFull;Root Certificate=$(pwd -W 2>/dev/null || pwd)/secrets/tls/ca.crt"
export ClickHouse__ConnectionString="Host=127.0.0.1;Port=8443;Protocol=https;Username=platform_reader;Password=$CLICKHOUSE_PLATFORM_PASSWORD;Database=otel"
export ClickHouse__CaFile="$(pwd -W 2>/dev/null || pwd)/secrets/tls/ca.crt"
export Platform__TenantKey=$JUICE_PLATFORM_TENANT_ID
export Auth__Authority=http://localhost:8080/realms/juice
export Auth__RequireHttpsMetadata=false   # Keycloak's published port is plain HTTP (its TLS back channel, 8443, is on juice-dev only); loopback
export Database__Migrate=true
export Rules__File="$(pwd -W 2>/dev/null || pwd)/rules.json"
export Notifications__Provisioning__Path="$(pwd -W 2>/dev/null || pwd)/notifications-provisioning.json"
export Integrations__Grafana__BaseUrl=http://localhost:3000
# The Console's bell (M54): inbox items for the people of this sign-in who hold a Console role; an item links to the Console.
export Notifications__Inbox__Enabled=${Notifications__Inbox__Enabled:-true}
export Notifications__ConsoleUrl=${Notifications__ConsoleUrl:-$ASPNETCORE_URLS}
# The platform's own metrics (docs/platform-metrics.md): the Collector's platform receiver, published on loopback, and the sampler's user.
here=$(pwd -W 2>/dev/null || pwd)
export Telemetry__Otlp__Endpoint=https://127.0.0.1:4319
export Telemetry__Otlp__TokenFile="$here/secrets/platform-otlp-token"
export Telemetry__Otlp__CaFile="$here/secrets/tls/ca.crt"
export Telemetry__CollectorHealthUrl=http://127.0.0.1:13133/
export ClickHouse__MonitorConnectionString="Host=127.0.0.1;Port=8443;Protocol=https;Username=platform_monitor;Password=${CLICKHOUSE_MONITOR_PASSWORD:-}"

exec dotnet run --project ../../src/Juice.Observability.Host --no-launch-profile -- "$@"
