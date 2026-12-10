# Pavellis Observability quickstart

Try [Pavellis Observability](https://github.com/PavellisLabs/Juice.Observability/tree/@BRANCH@) on one machine, with no clone of the source and no setup.
This repository holds only what runs it: the compose file, its configuration and the pinned image `ghcr.io/pavellislabs/juice-observability:@VERSION@`.
It is generated from the main repository's release @VERSION@; open issues and pull requests there.

**For trying the product only, never to deploy.** Its credentials are fixed and public, OTLP is plaintext and Keycloak runs in dev mode. Every port is
bound to 127.0.0.1; do not change that. For a real site see the
[deployment guide](https://github.com/PavellisLabs/Juice.Observability/blob/@BRANCH@/docs/deployment.md).

## Requirements

Docker with Compose 2.24 or later, internet access (about 1 GB to download, plus Python libraries for the demo app), and the ports 18180, 18181 and 18318 free
on this machine (edit them in `.env`).

## Start

```bash
docker compose up -d --wait
```

The first start takes about 5 minutes, depending on bandwidth. When it is healthy, open http://localhost:18180 and sign in as **demo** with the password
**demo**. The demo service `sample-orders` is listed in Services about two minutes later.

Stop and remove all data: `docker compose down -v`.

## Send your own app

1. In the shell that starts your app:

   ```bash
   export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:18318
   export OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
   export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer%20demo-only-otlp-token"
   export OTEL_SERVICE_NAME=<your-service>
   export OTEL_RESOURCE_ATTRIBUTES=service.namespace=<your-app>,deployment.environment.name=local,service.version=1.0.0
   ```

   Only the HTTP receiver is published, so the protocol line is required. Write `deployment.environment.name` exactly so.
2. Start your app with its OpenTelemetry agent (no code change) and send it a request. It is listed in Services about two minutes after its first span.

The [main repository](https://github.com/PavellisLabs/Juice.Observability/tree/@BRANCH@#send-your-own-apps-telemetry) has per-language steps; the
[documentation](https://github.com/PavellisLabs/Juice.Observability/tree/@BRANCH@/docs) covers the rest.

## Check where it comes from

The release's `observability-quickstart-@VERSION@.zip` has a build provenance attestation from the main repository's release workflows. If you
download the zip, check it with the [GitHub CLI](https://cli.github.com/) before you unpack it:

```bash
gh attestation verify observability-quickstart-@VERSION@.zip --repo PavellisLabs/Juice.Observability
```

This repository's sync runs the same check before it updates these files.

## License

MIT, see the LICENSE file.
