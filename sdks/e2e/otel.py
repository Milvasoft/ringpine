"""Official OpenTelemetry client against the server, over gRPC and over HTTP/protobuf.
pip install opentelemetry-sdk opentelemetry-exporter-otlp opentelemetry-instrumentation-logging; python sdks/e2e/otel.py HTTP_URL GRPC_HOST:PORT INGEST_KEY READ_KEY"""
import json, logging, sys, time, urllib.parse, urllib.request
from opentelemetry import trace
from opentelemetry._logs import set_logger_provider
from opentelemetry.exporter.otlp.proto.grpc._log_exporter import OTLPLogExporter as GrpcLogs
from opentelemetry.exporter.otlp.proto.grpc.metric_exporter import OTLPMetricExporter as GrpcMetrics
from opentelemetry.exporter.otlp.proto.http._log_exporter import OTLPLogExporter as HttpLogs
from opentelemetry.exporter.otlp.proto.http.metric_exporter import OTLPMetricExporter as HttpMetrics
from opentelemetry.instrumentation.logging.handler import LoggingHandler
from opentelemetry.sdk._logs import LoggerProvider
from opentelemetry.sdk._logs.export import BatchLogRecordProcessor
from opentelemetry.sdk.metrics import MeterProvider
from opentelemetry.sdk.metrics.export import PeriodicExportingMetricReader
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import TracerProvider

url, grpc, key, read = sys.argv[1:5]
ok = True


def get(path, **q):
    r = urllib.request.Request(f"{url}/api{path}?{urllib.parse.urlencode(q)}", headers={"x-api-key": read})
    return json.load(urllib.request.urlopen(r))


def fail():
    raise KeyError("card was refused")


for kind in ("grpc", "http"):
    run, h = f"{kind}-{int(time.time())}", {"x-api-key": key}
    res = Resource.create({"service.name": f"e2e-otel-{kind}", "service.version": "1.0.0", "deployment.environment.name": "e2e"})
    le = GrpcLogs(endpoint=grpc, insecure=True, headers=tuple(h.items())) if kind == "grpc" else HttpLogs(endpoint=url + "/v1/logs", headers=h)
    me = GrpcMetrics(endpoint=grpc, insecure=True, headers=tuple(h.items())) if kind == "grpc" else HttpMetrics(endpoint=url + "/v1/metrics", headers=h)
    lp, tp = LoggerProvider(resource=res), TracerProvider(resource=res)
    lp.add_log_record_processor(BatchLogRecordProcessor(le))
    mp = MeterProvider(resource=res, metric_readers=[PeriodicExportingMetricReader(me, export_interval_millis=1000)])
    log = logging.getLogger(run)
    log.setLevel(logging.INFO)
    log.addHandler(LoggingHandler(logger_provider=lp))
    c, d = mp.get_meter("m").create_counter("orders"), mp.get_meter("m").create_histogram("latency", unit="ms")
    with tp.get_tracer("t").start_as_current_span("checkout") as span:
        tid = f"{span.get_span_context().trace_id:032x}"
        for i in range(500):
            log.info("Order %s created", i, extra={"Run": run})
        try:
            fail()
        except KeyError:
            log.exception("Payment failed for %s", 7, extra={"Run": run})
    for i in range(3):
        c.add(10)
        d.record(20 + i)
        time.sleep(1.2)
    lp.shutdown()
    mp.shutdown()
    time.sleep(4)
    n = sum(int(r["n"]) for r in get("/histogram", **{"from": "1h", "query": f'Run = "{run}"'})["rows"])
    e = get("/search", **{"from": "1h", "query": f'Run = "{run}" and level = error'})["rows"][0]
    names = {m["name"]: m["kind"] for m in get("/metrics", **{"from": "1h"}) if m["service"] == f"e2e-otel-{kind}"}
    lat = [r["value"] for r in get("/metrics/series", **{"from": "1h", "service": f"e2e-otel-{kind}", "name": "latency"})["rows"]]
    good = n == 501 and e["exception_type"].endswith("KeyError") and e["trace_id"] == tid and e["source_line"] and e["version"] == "1.0.0" and e["env"] == "e2e" and names == {"orders": "counter", "latency": "histogram"} and all(20 <= v <= 23 or v == 0 for v in lat)
    ok &= good
    print("ok  " if good else "FAIL", kind, n, e["exception_type"], e["source_file"], e["source_line"], e["trace_id"] == tid, names, lat)
sys.exit(not ok)
