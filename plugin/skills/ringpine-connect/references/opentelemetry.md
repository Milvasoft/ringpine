# OpenTelemetry

Ringpine takes logs, traces and metrics as OTLP: over HTTP on its normal address, over gRPC on port 4317. Prefer HTTP; it needs no extra port.

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=https://logs.example.com
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS=x-api-key=YOUR_KEY
OTEL_SERVICE_NAME=checkout
OTEL_RESOURCE_ATTRIBUTES=service.version=1.4.2,deployment.environment.name=prod
OTEL_TRACES_EXPORTER=otlp
OTEL_METRICS_EXPORTER=otlp
OTEL_LOGS_EXPORTER=none
```

Set `OTEL_LOGS_EXPORTER=otlp` only when no Ringpine SDK or shipper sends the logs. `OTEL_SERVICE_NAME` must equal the service name of the logs.

An endpoint set **in code** for one signal needs the full path: `/v1/traces`, `/v1/metrics` or `/v1/logs`. The environment variable above adds it by itself.

| Language | Start |
|---|---|
| Node.js | `npm install @opentelemetry/api @opentelemetry/auto-instrumentations-node`, then `NODE_OPTIONS="--require @opentelemetry/auto-instrumentations-node/register"` |
| Python | `pip install opentelemetry-distro opentelemetry-exporter-otlp`, `opentelemetry-bootstrap -a install`, then `opentelemetry-instrument python app.py` |
| Java | `java -javaagent:opentelemetry-javaagent.jar -jar app.jar` |
| .NET | packages `OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Instrumentation.AspNetCore`, `OpenTelemetry.Exporter.OpenTelemetryProtocol`, then the code below |

```csharp
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("checkout", serviceVersion: version))
    .WithTracing(t => t.AddAspNetCoreInstrumentation().AddOtlpExporter());   // reads the variables above
```

## Collector

```yaml
exporters:
  otlphttp/ringpine:
    endpoint: https://logs.example.com
    headers:
      x-api-key: ${env:RINGPINE_KEY}
service:
  pipelines:
    traces: { receivers: [otlp], exporters: [otlphttp/ringpine] }
    metrics: { receivers: [otlp], exporters: [otlphttp/ringpine] }
```

## Common mistakes

- **No traces from Node.js:** instrumentation must load before `express`, `pg` and the rest. An `import` at the top of the main file is too late when other imports sit beside it. Use `--require` or `--import`, or a small entry file that starts telemetry and then loads the application.
- **Thousands of traces with one database step:** a worker that polls its database creates a trace per query. Record database steps only inside a request or job, for example `requireParentSpan: true` for the Node.js `pg` instrumentation.
- **Metrics every second:** leave the export interval at its default of 60 seconds unless the user asks for more.
- **Traces about sending telemetry:** with HTTP client instrumentation on, exclude calls to the Ringpine address.
- **Health checks** can drown the rest. Filter them out in the instrumentation, if the user agrees.
