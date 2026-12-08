# Pavellis Observability 2.2: release notes (draft)

## Fixed

- **OTLP/HTTP exports no longer fail now and then at the 60 s mark** (#287). The Collector's OTLP HTTP receivers (`otlp`,
  `otlp/platform`, `otlp/integrations`) now keep an idle connection for 120 s, not the default 60 s. Clients commonly keep a
  connection that long (.NET's pool, the OpenTelemetry SDK's metric export interval), so a client could reuse a connection just as
  the Collector closed it, and the request ended prematurely. A deployment that keeps its own copy of the Collector config should add
  `idle_timeout: 120s` to each OTLP HTTP receiver.
