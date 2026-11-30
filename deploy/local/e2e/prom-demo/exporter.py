# TEST ONLY (deploy/local/e2e/compose.e2e.yml, service prom-demo): a service that speaks Prometheus and nothing else. No OpenTelemetry, no Juice code.
# It serves /metrics in the Prometheus text format, so the platform Collector's prometheus/site scrape (collector/prometheus-site.yaml) is the only
# way its data reach Juice (console/e2e/prometheus-source.mjs, PrometheusSourceTests).
#   demo_queue_depth{queue="orders"}   a gauge above the journey's rule threshold
#   demo_requests_total{code="200"}    a counter that grows with every scrape
#   demo_hostile                       carries labels that try to set the tenant and reserved attributes: the pipeline must drop them
#   target_info                        the target's own resource labels (the convention): the receiver turns them into resource attributes
import http.server

# Quoted names are the text format's way to write a label that isn't a plain identifier (a dot in it).
HOSTILE = ('"juice.platform_tenant_id"="evil-tenant",juice_platform_tenant_id="evil-tenant","tenant.id"="evil-tenant",'
           '"juice.collector"="evil-collector",JUICE_Collector="evil-upper",api_key="s3cret"')
requests_total = 0


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        global requests_total
        if self.path != "/metrics":
            self.send_response(404)
            self.end_headers()
            return
        requests_total += 10
        body = (
            "# TYPE demo_queue_depth gauge\n"
            'demo_queue_depth{queue="orders"} 250\n'
            "# TYPE demo_requests_total counter\n"
            f'demo_requests_total{{code="200"}} {requests_total}\n'
            "# TYPE demo_hostile gauge\n"
            f"demo_hostile{{{HOSTILE}}} 1\n"
            # Hostile resource labels: another service's identity, a credential-like one, and a harmless one. The scrape drops the series.
            f'target_info{{{HOSTILE},"service.name"="victim-svc","service.instance.id"="victim-1",'
            '"deployment.environment.name"="prom-demo"} 1\n'
        ).encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/plain; version=0.0.4; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


http.server.ThreadingHTTPServer(("0.0.0.0", 9100), Handler).serve_forever()
