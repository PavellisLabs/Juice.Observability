#!/bin/sh
# The OTLP client settings come from the standard OpenTelemetry environment variables. The bearer token is read from the
# mounted file (the first token of otlp-tokens: its first word), so it is not in the compose file or the image.
set -eu
token=$(cut -d' ' -f1 "${SAMPLE_OTLP_TOKEN_FILE:-/run/otlp-token}" | head -n 1)
export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer%20${token}"
# Logs too: the Python agent attaches its logging handler only when asked.
export OTEL_LOGS_EXPORTER="${OTEL_LOGS_EXPORTER:-otlp}"
export OTEL_PYTHON_LOGGING_AUTO_INSTRUMENTATION_ENABLED="${OTEL_PYTHON_LOGGING_AUTO_INSTRUMENTATION_ENABLED:-true}"
exec opentelemetry-instrument python /app/app.py
