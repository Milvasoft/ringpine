// Every number, name and command on the site comes from here. Texts per language are in i18n/.
// Sources: README.md, CHANGELOG.md, docs/operations.md and docs/measurements.md of the same version.
export const VERSION = '0.12.4'

/** Demo shop, 6 hours of tools/demo.mjs. The counts add up to 48,306 lines. */
export const PATTERNS = [
  { svc: 'gateway', lv: 'info', t: 'HTTP {Method} {Path} started', n: 9081 },
  { svc: 'checkout', lv: 'info', t: 'Checkout started for order {OrderId} by {Email}', n: 9081 },
  { svc: 'inventory', lv: 'info', t: 'Reserved {Items} items for order {OrderId}', n: 9081 },
  { svc: 'payment', lv: 'info', t: 'Charged {Amount} for order {OrderId} in {Elapsed} ms', n: 8530 },
  { svc: 'gateway', lv: 'info', t: 'HTTP {Method} {Path} responded {StatusCode} in {Elapsed} ms', n: 8530 },
  { svc: 'checkout', lv: 'debug', t: 'Cart loaded with {Items} items', n: 2738 },
  { svc: 'inventory', lv: 'warn', t: 'Stock is low for {Sku}: {Left} left', n: 161 },
  { svc: 'gateway', lv: 'warn', t: 'HTTP {Method} {Path} responded {StatusCode} in {Elapsed} ms', n: 134 },
  { svc: 'payment', lv: 'error', t: 'Bank {Bank} did not answer in {Elapsed} ms', n: 134 },
  { svc: 'gateway', lv: 'error', t: 'HTTP {Method} {Path} responded {StatusCode} in {Elapsed} ms', n: 418, fresh: true },
  { svc: 'checkout', lv: 'error', t: 'Coupon could not be applied to order {OrderId}', n: 418, fresh: true },
]
export const TOTAL = PATTERNS.reduce((a, p) => a + p.n, 0)

export const INCIDENT = {
  count: 418, seconds: 2, tokens: 863, from: '1.4.2', to: '1.5.0', service: 'checkout', commit: '9f2c1ab40de1', note: 'Percentage coupons',
  file: 'src/Checkout/CartService.cs', line: 142, fn: 'ApplyCoupon', type: 'NullReferenceException', files: ['src/Checkout/CartService.cs', 'src/Checkout/CouponRules.cs', 'tests/CouponTests.cs'],
  bars: [47, 43, 31, 41, 34, 31, 40, 33, 27, 36, 32, 23], // twelve parts of the two hours after the deploy
  chain: [
    { ms: 0, svc: 'gateway', lv: 'info', m: 'HTTP POST /checkout started' },
    { ms: 8, svc: 'checkout', lv: 'info', m: 'Checkout started for order 73420 by <email:6b8f8d7b>' },
    { ms: 25, svc: 'inventory', lv: 'info', m: 'Reserved 2 items for order 73420' },
    { ms: 40, svc: 'checkout', lv: 'error', m: 'Coupon could not be applied to order 73420' },
    { ms: 55, svc: 'gateway', lv: 'error', m: 'HTTP POST /checkout responded 500 in 69 ms' },
  ],
  spans: [
    { name: 'POST /checkout', svc: 'gateway', at: 0, ms: 57, bad: true, depth: 0 },
    { name: 'Checkout', svc: 'checkout', at: 6, ms: 45, bad: true, depth: 1 },
    { name: 'Reserve items', svc: 'inventory', at: 18, ms: 9, depth: 2 },
  ],
}

/** The same six hours against the six before. */
export const DASH = [{ id: 'errors', now: 970, was: 123 }, { id: 'requests', now: 9053, was: 8980 }, { id: 'charged', now: 8530, was: 8875 }, { id: 'slow', now: 264, was: 264, ms: true }]
export const ERROR_TYPES = [{ name: 'System.NullReferenceException', n: 418 }, { name: 'System.TimeoutException', n: 134 }]

/** docs/measurements.md, section 1, blind test: four scenarios, three runs each. */
export const BENCH = { runs: 12, times: 7.7, model: 'claude-sonnet-5-6', arms: [{ id: 'raw', right: 11, tokens: 322429, turns: 21.3, usd: 0.366 }, { id: 'ringpine', right: 11, tokens: 42082, turns: 10.3, usd: 0.065 }] }

/** docs/measurements.md, sections 2 and 3. */
export const LOAD = { peak: 254000, peakLines: 3e6, medianMs: 24, steady: 20000, steadyP99: 622, bytesPerLine: 57 }
export const CHAOS = [{ id: 'db' }, { id: 'kill' }, { id: 'queue', refused: 323 }, { id: 'disk', refused: 374 }]

export const TOOLS = ['get_incident_packet', 'get_full_evidence', 'list_patterns', 'compare_windows', 'search_logs', 'aggregate_logs', 'get_log', 'get_trace', 'list_projects', 'find_code_files', 'read_code', 'read_commit', 'code_history', 'record_resolution', 'set_issue_status', 'get_overview', 'find_calls', 'call_read', 'call_change', 'call_delete']

export const CMD = {
  clone: 'git clone https://github.com/Milvasoft/ringpine\ncd ringpine\ndocker compose up -d',
  curl: `curl http://localhost:8080/ingest -H "X-Api-Key: YOUR_KEY" \\\n  -d '{"@m":"Hello","@l":"info","service":"shell"}'`,
  demo: 'node tools/demo.mjs http://localhost:8080 YOUR_KEY',
  mcp: 'claude mcp add --transport http ringpine http://localhost:8080/mcp \\\n  --header "Authorization: Bearer YOUR_READ_KEY"',
}
export const HOSTING = [
  { id: 'one', cmd: 'docker compose up -d' },
  { id: 'cluster', cmd: 'docker compose -f docker-compose.yml \\\n  -f deploy/compose.cluster.yml up -d' },
  { id: 'helm', cmd: 'helm install ringpine \\\n  oci://ghcr.io/milvasoft/charts/ringpine \\\n  --namespace logs --create-namespace' },
]

export const CLIENTS = [
  { id: 'dotnet', name: '.NET', also: 'Serilog, ILogger, NLog', install: 'dotnet add package Ringpine.Serilog', code: 'Log.Logger = new LoggerConfiguration()\n    .WriteTo.Ringpine("http://localhost:8080", "YOUR_KEY",\n        service: "checkout")\n    .CreateLogger();' },
  { id: 'node', name: 'Node', also: 'pino, winston', install: 'npm install @milvasoft/ringpine-node', code: "import { createLogger } from '@milvasoft/ringpine-node'\n\nconst log = createLogger({\n  url: 'http://localhost:8080', key: 'YOUR_KEY', service: 'checkout',\n})\nlog.info('Order {OrderId} created', { OrderId: 4412 })" },
  { id: 'browser', name: 'Browser', also: '', install: 'npm install @milvasoft/ringpine-browser', code: "import { init } from '@milvasoft/ringpine-browser'\n\nconst log = init({\n  url: 'https://logs.example.com',\n  key: 'YOUR_BROWSER_KEY', service: 'shop-web',\n})\nlog.warn('Coupon {Code} was refused', { Code: 'WINTER' })" },
  { id: 'python', name: 'Python', also: 'logging', install: 'pip install ringpine-client', code: 'import logging\nfrom ringpine_client import RingpineHandler\n\nlogging.basicConfig(level=logging.INFO, handlers=[\n    RingpineHandler("http://localhost:8080", "YOUR_KEY",\n                    service="checkout")])\nlogging.info("Order %s created", 4412)' },
  { id: 'java', name: 'Java', also: 'Logback, Log4j2', install: 'com.milvasoft:ringpine-client:0.1.2', code: '<appender name="REMOTE"\n          class="com.milvasoft.ringpine.LogServerAppender">\n  <url>http://localhost:8080</url>\n  <key>YOUR_KEY</key>\n  <service>checkout</service>\n</appender>' },
  { id: 'go', name: 'Go', also: 'log/slog', install: 'go get github.com/Milvasoft/ringpine/sdks/go', code: 'h := ringpine.NewHandler(ringpine.Options{\n    URL: "http://localhost:8080", Key: "YOUR_KEY",\n    Service: "checkout"})\ndefer h.Close()\nslog.SetDefault(slog.New(h))\n\nslog.Info("order created", "OrderId", 4412)' },
  { id: 'php', name: 'PHP', also: 'Monolog', install: 'composer require milvasoft/ringpine', code: "$log = new Monolog\\Logger('app');\n$log->pushHandler(new Ringpine\\Handler(\n    'http://localhost:8080', 'YOUR_KEY', 'checkout'));\n$log->info('Order {OrderId} created', ['OrderId' => 4412]);" },
  { id: 'ruby', name: 'Ruby', also: 'Rails', install: 'gem install ringpine-client', code: 'require "ringpine_client"\n\nlog = RingpineClient::Logger.new("http://localhost:8080",\n  "YOUR_KEY", service: "checkout")\nlog.info("Order {OrderId} created", OrderId: 4412)' },
  { id: 'rust', name: 'Rust', also: 'tracing', install: 'cargo add ringpine-client tracing tracing-subscriber', code: 'use tracing_subscriber::prelude::*;\n\nlet (layer, guard) = ringpine_client::layer(\n    "http://localhost:8080", "YOUR_KEY", "checkout");\ntracing_subscriber::registry().with(layer).init();\n\ntracing::info!(order_id = 4412, "order created");' },
]
/** Tools that already send somewhere else only need a new address. */
export const SHIPPERS = [
  { name: 'OpenTelemetry', from: 'OTLP over HTTP or gRPC', at: ':4317' },
  { name: 'Elasticsearch', from: 'Filebeat, Fluent Bit, Logstash, Vector', at: '/elastic' },
  { name: 'Loki', from: 'Promtail, Alloy, Fluent Bit', at: '/loki/api/v1/push' },
  { name: 'Graylog (GELF)', from: 'HTTP, UDP, TCP', at: '/gelf' },
  { name: 'Seq (CLEF)', from: 'Serilog', at: '/' },
  { name: 'Splunk HEC', from: 'Splunk forwarders, Docker, Kafka Connect', at: '/services/collector' },
]
export const CHANNELS = ['Slack', 'Teams', 'Discord', 'Mattermost', 'Google Chat', 'Telegram', 'ntfy', 'PagerDuty', 'Crewhall', 'Notifike', 'Webhook']

/** Shown in this order; texts in i18n under `more.items`. Add an id here and its text there to extend the list. */
export const MORE = ['masking', 'issues', 'projects', 'sso', 'audit', 'dashboards', 'retention', 'cold', 'backup', 'languages']
export const LIMITS = ['status', 'bench', 'hardware', 'skew', 'replicas', 'saml', 'masking']

/** The section "It watches more than logs". Calls are those of tools/demo.mjs; `bad` of `all` requests failed, from the pattern counts above. The other values are samples. */
const count = (svc, lv) => PATTERNS.filter((p) => p.svc === svc && lv.includes(p.lv)).reduce((a, p) => a + p.n, 0), ASKED = PATTERNS[0].n, PAID = PATTERNS[3].n + PATTERNS[8].n
export const WATCH = {
  nodes: [
    { id: 'gateway', x: 0, y: 124, all: ASKED, bad: count('gateway', ['warn', 'error']) },
    { id: 'checkout', x: 168, y: 124, all: ASKED, bad: count('checkout', ['error']) },
    { id: 'inventory', x: 336, y: 20, all: ASKED, bad: 0 },
    { id: 'shop', kind: 'PostgreSQL', x: 336, y: 124 },
    { id: 'payment', x: 336, y: 228, all: PAID, bad: PATTERNS[8].n },
    { id: 'stock-cache', kind: 'Redis', x: 504, y: 20 },
    { id: 'bank.example', x: 504, y: 228, all: PAID, bad: PATTERNS[8].n },
  ],
  tall: { gateway: [116, 0], checkout: [116, 88], inventory: [0, 186], shop: [116, 186], payment: [232, 186], 'stock-cache': [0, 274], 'bank.example': [232, 274] }, // the same map on a phone
  calls: [['gateway', 'checkout'], ['checkout', 'inventory'], ['checkout', 'shop'], ['checkout', 'payment'], ['inventory', 'stock-cache'], ['payment', 'bank.example']],
  hosts: [['gateway-1', 22, 41, 38], ['checkout-1', 47, 63, 52], ['payment-1', 31, 58, 93]],
  boxes: [['checkout', 39, 44], ['stock-cache', 4, 18]],
  alert: { host: 'payment-1', disk: 93, limit: 90, first: 'Slack', wait: 15, second: 'PagerDuty' },
  days: 90,
  // Minutes without an answer, by day. The share is rounded down and a day counts as down from 10%, as in StatusMath.
  parts: [['site', {}], ['checkout', { 71: 40 }], ['payment', { 33: 190 }]],
  steps: ['get_incident_packet', 'list_patterns', 'get_trace'], // the model gets the read-only tools of the MCP server
}
