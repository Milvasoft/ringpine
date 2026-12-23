import { brand } from './lib'

/** Bağlan sayfasındaki örnekler. Paket adları brand.json'dan gelir; SDK testleri aynı çağrıları kullanır. */
export const GROUPS = ['libraries', 'shippers', 'traces'] as const
type Group = (typeof GROUPS)[number]
interface Snippet { id: string; label: string; install: string; code: string; group: Group }
export function snippets(url: string, key: string, service: string): Snippet[] {
  const B = brand.name, s = brand.slug, E = brand.envPrefix
  const host = new URL(url).hostname, otlp = `OTEL_EXPORTER_OTLP_ENDPOINT=${url}\nOTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf\nOTEL_EXPORTER_OTLP_HEADERS=x-api-key=${key}\nOTEL_SERVICE_NAME=${service}`
  const libraries: Omit<Snippet, 'group'>[] = [
    { id: 'dotnet', label: '.NET · Serilog', install: `dotnet add package ${brand.nugetPrefix}.Serilog`, code: `Log.Logger = new LoggerConfiguration()\n    .WriteTo.${B}("${url}", "${key}", service: "${service}")\n    .CreateLogger();\n\nLog.Information("Order {OrderId} created", 4412);` },
    { id: 'mel', label: '.NET · ILogger', install: `dotnet add package ${brand.nugetPrefix}.Extensions.Logging`, code: `builder.Logging.Add${B}("${url}", "${key}", service: "${service}");` },
    { id: 'nlog', label: '.NET · NLog', install: `dotnet add package ${brand.nugetPrefix}.NLog`, code: `<extensions><add assembly="${brand.nugetPrefix}.NLog" /></extensions>\n<targets>\n  <target name="${s}" type="${B}" url="${url}" key="${key}" service="${service}" />\n</targets>\n<rules><logger name="*" minlevel="Info" writeTo="${s}" /></rules>` },
    { id: 'node', label: 'Node.js', install: `npm install ${brand.npmPrefix}node`, code: `import { createLogger } from '${brand.npmPrefix}node'\n\nconst log = createLogger({ url: '${url}', key: '${key}', service: '${service}' })\nlog.info('Order {OrderId} created', { OrderId: 4412 })\n\n// pino:    pino({ transport: { target: '${brand.npmPrefix}node/pino', options: { url, key, service } } })\n// winston: new ${B}Transport({ url, key, service })  from '${brand.npmPrefix}node/winston'` },
    { id: 'browser', label: 'Browser', install: `npm install ${brand.npmPrefix}browser`, code: `import { init } from '${brand.npmPrefix}browser'\n\n// The key is visible to visitors: create a separate sending key for the browser.\nconst log = init({ url: '${url}', key: '${key}', service: '${service}-web' })\nlog.warn('Coupon {Code} was refused', { Code: 'WINTER' })` },
    { id: 'python', label: 'Python', install: `pip install ${brand.pypi}`, code: `import logging\nfrom ${s}_client import ${B}Handler\n\nlogging.basicConfig(level=logging.INFO, handlers=[${B}Handler("${url}", "${key}", service="${service}")])\nlogging.info("Order %s created", 4412)` },
    { id: 'java', label: 'Java', install: `implementation("${brand.mavenGroup}:${s}-client:0.1.2")`, code: `<!-- logback.xml (SLF4J, Spring Boot) -->\n<appender name="REMOTE" class="${brand.javaPackage}.LogServerAppender">\n  <url>${url}</url>\n  <key>${key}</key>\n  <service>${service}</service>\n</appender>\n<root level="INFO"><appender-ref ref="REMOTE" /></root>\n\n<!-- log4j2.xml: <LogServer name="REMOTE" url="…" key="…" service="…" />  packages="${brand.javaPackage}" -->` },
    { id: 'go', label: 'Go', install: `go get ${brand.goModule}`, code: `h := ${s}.NewHandler(${s}.Options{URL: "${url}", Key: "${key}", Service: "${service}"})\ndefer h.Close()\nslog.SetDefault(slog.New(h))\n\nslog.Info("order created", "OrderId", 4412)` },
    { id: 'php', label: 'PHP', install: `composer require ${brand.composer}`, code: `$log = new Monolog\\Logger('app');\n$log->pushHandler(new ${B}\\Handler('${url}', '${key}', '${service}'));\n$log->info('Order {OrderId} created', ['OrderId' => 4412]);` },
    { id: 'ruby', label: 'Ruby', install: `gem install ${brand.gem}`, code: `require "${s}_client"\n\nlog = ${B}Client::Logger.new("${url}", "${key}", service: "${service}")\nlog.info("Order {OrderId} created", OrderId: 4412)` },
    { id: 'rust', label: 'Rust', install: `cargo add ${brand.crate} tracing tracing-subscriber`, code: `let (layer, guard) = ${s}_client::layer("${url}", "${key}", "${service}");\ntracing_subscriber::registry().with(layer).init();\n\ntracing::info!(order_id = 4412, "order created");\ndrop(guard); // sends what is left` },
    { id: 'otel', label: 'OpenTelemetry', install: '', code: `${otlp}\nOTEL_LOGS_EXPORTER=otlp\nOTEL_METRICS_EXPORTER=otlp\nOTEL_TRACES_EXPORTER=otlp` },
    { id: 'http', label: 'HTTP', install: '', code: `curl ${url}/ingest -H "X-Api-Key: ${key}" --data-binary @- <<'EOF'\n{"level":"info","service":"${service}","message":"Order 4412 created","OrderId":4412}\nEOF\n\n# ${E}: one JSON object per line. Success means the line is on disk.` },
  ]
  // Zaten çalışan toplayıcılar: yalnızca adres ve anahtar değişir
  const shippers: Omit<Snippet, 'group'>[] = [
    { id: 'fluentbit', label: 'Fluent Bit', install: '', code: `[OUTPUT]\n    Name            es\n    Match           *\n    Host            ${host}\n    Port            ${new URL(url).port || (url.startsWith('https') ? 443 : 80)}\n    Path            /elastic\n    HTTP_User       ${s}\n    HTTP_Passwd     ${key}\n    tls             ${url.startsWith('https') ? 'On' : 'Off'}\n    Suppress_Type_Name On` },
    { id: 'filebeat', label: 'Filebeat', install: '', code: `output.elasticsearch:\n  hosts: ["${url}/elastic"]\n  api_key: "${s}:${key}"\nsetup.ilm.enabled: false\nsetup.template.enabled: false` },
    { id: 'logstash', label: 'Logstash', install: '', code: `output {\n  elasticsearch {\n    hosts => ["${url}"]\n    path => "/elastic"\n    user => "${s}"\n    password => "${key}"\n    manage_template => false\n    ilm_enabled => false\n  }\n}` },
    { id: 'vector', label: 'Vector', install: '', code: `[sinks.${s}]\ntype = "elasticsearch"\ninputs = ["my_source"]\nendpoints = ["${url}/elastic"]\nauth.strategy = "basic"\nauth.user = "${s}"\nauth.password = "${key}"` },
    { id: 'bulk', label: 'Elasticsearch _bulk', install: '', code: `curl ${url}/elastic/${service}/_bulk -H "Authorization: Bearer ${key}" \\\n  -H "Content-Type: application/x-ndjson" --data-binary @- <<'EOF'\n{"create":{}}\n{"@timestamp":"${new Date().toISOString()}","log.level":"error","service.name":"${service}","message":"Payment refused"}\nEOF` },
    { id: 'promtail', label: 'Promtail', install: '', code: `clients:\n  - url: ${url}/loki/api/v1/push\n    bearer_token: ${key}` },
    { id: 'alloy', label: 'Grafana Alloy', install: '', code: `loki.write "${s}" {\n  endpoint {\n    url          = "${url}/loki/api/v1/push"\n    bearer_token = "${key}"\n  }\n}` },
    { id: 'gelf', label: 'GELF', install: '', code: `curl ${url}/gelf -H "X-Api-Key: ${key}" \\\n  -d '{"version":"1.1","host":"web-1","short_message":"Payment refused","level":3,"_service":"${service}"}'\n\n# UDP and TCP: set GELF_PORT=12201 on the server. Those lines carry no key, so open the port only inside your network.\n# docker run --log-driver gelf --log-opt gelf-address=udp://${host}:12201 --log-opt tag=${service} …` },
  ]
  const traces: Omit<Snippet, 'group'>[] = [
    { id: 't-env', label: 'OpenTelemetry', install: '', code: `${otlp}\nOTEL_TRACES_EXPORTER=otlp` },
    { id: 't-node', label: 'Node.js', install: 'npm install @opentelemetry/api @opentelemetry/auto-instrumentations-node', code: `${otlp}\nNODE_OPTIONS="--require @opentelemetry/auto-instrumentations-node/register" node server.js` },
    { id: 't-python', label: 'Python', install: 'pip install opentelemetry-distro opentelemetry-exporter-otlp && opentelemetry-bootstrap -a install', code: `${otlp}\nopentelemetry-instrument python app.py` },
    { id: 't-java', label: 'Java', install: '', code: `# opentelemetry-javaagent.jar: github.com/open-telemetry/opentelemetry-java-instrumentation\n${otlp}\njava -javaagent:opentelemetry-javaagent.jar -jar app.jar` },
    { id: 't-dotnet', label: '.NET', install: 'dotnet add package OpenTelemetry.Extensions.Hosting\ndotnet add package OpenTelemetry.Instrumentation.AspNetCore\ndotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol', code: `builder.Services.AddOpenTelemetry()\n    .ConfigureResource(r => r.AddService("${service}"))\n    .WithTracing(t => t.AddAspNetCoreInstrumentation().AddOtlpExporter(o =>\n    {\n        o.Endpoint = new Uri("${url}/v1/traces");\n        o.Protocol = OtlpExportProtocol.HttpProtobuf;\n        o.Headers = "x-api-key=${key}";\n    }));` },
    { id: 't-collector', label: 'Collector', install: '', code: `exporters:\n  otlphttp/${s}:\n    endpoint: ${url}\n    headers:\n      x-api-key: ${key}\nservice:\n  pipelines:\n    traces: { receivers: [otlp], exporters: [otlphttp/${s}] }\n    logs: { receivers: [otlp], exporters: [otlphttp/${s}] }\n    metrics: { receivers: [otlp], exporters: [otlphttp/${s}] }` },
  ]
  const tag = (l: Omit<Snippet, 'group'>[], group: Group) => l.map((x): Snippet => ({ ...x, group }))
  return [...tag(libraries, 'libraries'), ...tag(shippers, 'shippers'), ...tag(traces, 'traces')]
}
export const mcpSnippets = (url: string, key: string) => [
  { id: 'claude', label: 'Claude Code', code: `claude mcp add --transport http ${brand.slug} ${url}/mcp --header "Authorization: Bearer ${key}"` },
  { id: 'json', label: 'JSON', code: JSON.stringify({ mcpServers: { [brand.slug]: { type: 'http', url: `${url}/mcp`, headers: { Authorization: `Bearer ${key}` } } } }, null, 2) },
]
