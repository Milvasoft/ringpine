import { brand } from './lib'

/** Bağlan sayfasındaki örnekler. Paket adları brand.json'dan gelir; SDK testleri aynı çağrıları kullanır. */
export function snippets(url: string, key: string, service: string): { id: string; label: string; install: string; code: string }[] {
  const B = brand.name, s = brand.slug, E = brand.envPrefix
  return [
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
    { id: 'otel', label: 'OpenTelemetry', install: '', code: `OTEL_EXPORTER_OTLP_ENDPOINT=${url}\nOTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf\nOTEL_EXPORTER_OTLP_HEADERS=x-api-key=${key}\nOTEL_SERVICE_NAME=${service}\nOTEL_LOGS_EXPORTER=otlp\nOTEL_METRICS_EXPORTER=otlp` },
    { id: 'http', label: 'HTTP', install: '', code: `curl ${url}/ingest -H "X-Api-Key: ${key}" --data-binary @- <<'EOF'\n{"level":"info","service":"${service}","message":"Order 4412 created","OrderId":4412}\nEOF\n\n# ${E}: one JSON object per line. Success means the line is on disk.` },
  ]
}
export const mcpSnippets = (url: string, key: string) => [
  { id: 'claude', label: 'Claude Code', code: `claude mcp add --transport http ${brand.slug} ${url}/mcp --header "Authorization: Bearer ${key}"` },
  { id: 'json', label: 'JSON', code: JSON.stringify({ mcpServers: { [brand.slug]: { type: 'http', url: `${url}/mcp`, headers: { Authorization: `Bearer ${key}` } } } }, null, 2) },
]
