<p><img src="brand/yatay-renkli.svg" alt="Ringpine" width="300"></p>

**Ringpine tells you what broke. Most log tools give you a search box and leave the rest to you.**

When errors start, Ringpine compares the time before and after and shows which error is new, which deploy it began with, the file and line it comes from, and the services it reached. You read it on one page. Your AI agent gets the same facts as one small packet instead of thousands of raw lines: in a blind test it found the cause as often as with raw log search, 11 times out of 12, and used **7.7 times fewer tokens** ([method, results and limits](docs/measurements.md)).

![Ringpine in 36 seconds: lines arrive live, a search leaves only the errors, one error shows the failing line of code, its request is followed through three services, the incident page shows what broke after the deploy, then the service map and a server](docs/images/tour.webp)

It is open source and runs on your own server. No AI is needed to produce this page.

- **Knows what is new.** Lines are grouped into patterns as they arrive, so "errors first seen since the last deploy" is a stored fact, not a search.
- **Finds the cause and writes the fix.** One button combines logs, requests, server load, deploys and your source code into a cause, the evidence for it and a patch. [More](#from-an-error-to-its-fix)
- **Does not lose lines.** A request is confirmed after its lines are on disk. If the database is down, lines wait in a disk queue. If the queue is full, senders get 503 and try again.
- **Masks** e-mail addresses, card numbers, tokens and passwords before they are stored, and again before anything goes to an AI.
- **Works with your agent.** A built-in MCP server searches logs, finds what broke and, with a control key, sets up monitors, alerts, dashboards and everything else on the server.
- **Tells you.** A new error, too many lines, silence or trouble in the log server itself reaches the bell, e-mail, Slack, Teams, Google Chat, Telegram, PagerDuty, Discord, Mattermost, ntfy, Crewhall, Notifike (SMS, WhatsApp, push) or a webhook with your own text.
- **Tracks an error to its end.** Give it to someone, mute it, mark it resolved. If it comes back in a later version, it opens again and you are told.
- **Fits a team.** Projects with their own members, limits per key, roles, single sign-on (OpenID Connect, SAML, LDAP), two-step sign-in and a record of who changed what.
- **Shows more than lines.** Traces, a map of who calls whom, metrics and dashboards from the same data. Grafana can read the metrics with [PromQL](docs/operations.md#prometheus-and-promql).
- **Watches your servers.** A small agent sends CPU, memory, disks and containers. A click on the chart opens the logs of that server in that minute.
- **Checks from outside.** Websites, APIs, ports, databases, certificates and scheduled jobs, with a status page for your users. A backup of Uptime Kuma can be imported.
- **Keeps what you choose.** Retention by project, service or level, a selection of traces, a space limit for each project, backups, cold storage on S3, and a replicated database when one server is not enough.
- **Collects** from .NET (Serilog, ILogger, NLog), Node, browser, Python, Java, Go, PHP, Ruby, Rust, OpenTelemetry and plain HTTP. Tools that already send to Elasticsearch, Loki, Splunk (HEC), Fluentd, Graylog (GELF), Seq or a syslog server only need a new address.
- **Replaces Sentry for errors.** Apps with a Sentry SDK (React Native, iOS, Android, Flutter, browser, server) only need a new DSN: crashes with readable stack traces, the steps before them, devices, crash-free sessions by version. [How](docs/operations.md#apps-with-a-sentry-sdk)
- **Speaks** English, Turkish, Chinese and French.

Status: before 1.0. [Changes](CHANGELOG.md) say what to look at when you upgrade.

## From an error to its fix

Press **Diagnose** on an error, a log line, a request or an incident. Ringpine puts everything it knows about that moment side by side and compares it with the hours before:

| | |
|---|---|
| **Logs** | the error in full, what is new and what stopped |
| **Requests** | the failing request step by step, and which call between services got slower or fails more often |
| **Servers** | CPU, memory, disk and restarts of the machines and containers involved |
| **Uptime checks and alerts** | what failed from outside at the same time |
| **Deploys** | the release before it, its commits and what they changed |
| **Metrics** | those of the application that left their usual range |
| **Source code** | the failing lines, at the commit that was running |

AI then follows the leads with tools that only read, and answers with the cause, how sure it is, the evidence in order of time, what to do now, what keeps it from coming back, and **a code fix as a patch**.

![A diagnosis on sample data: the cause in one sentence, what to do now, a code fix as a diff, and the evidence from deploy, server, call, log and code with links](docs/images/diagnose.png)

- **Checked, not just written.** The server compares every suggested fix with the file in your repository and sends the model back when it does not match. Links appear only for log lines, requests and commits that were really in the evidence.
- **Honest about gaps.** It names what it could not see, such as a server without the agent.
- **Your choice.** It runs only when you press it, with Anthropic, any OpenAI-compatible service or a model on your own server. Reading code is off until you allow it for a repository on GitHub, GitLab, Bitbucket or Azure DevOps. Nothing is ever written there, and files that usually hold secrets are not read.

A diagnosis is a suggestion: read it and run your tests. [How it works and what is sent](docs/operations.md#diagnose). Your own agent gets the same evidence over MCP with `get_full_evidence`.

## Start

You need Docker and about 2 GB of free memory. With less, use the settings for [a small machine](docs/operations.md#a-small-machine).

```bash
docker compose up -d
```

Open http://localhost:8080 and create the first account. Whoever opens the page first creates it, so on a reachable server set `ADMIN_PASSWORD` before you start, and put HTTPS in front. Then create a key under **Connect**; the page has ready-to-paste code for every language.

Try it without an application:

```bash
curl http://localhost:8080/ingest -H "X-Api-Key: YOUR_KEY" -d '{"@m":"Hello","@l":"info","service":"shell"}'
```

or fill it with sample data that contains a real-looking incident: `node tools/demo.mjs http://localhost:8080 YOUR_KEY`.

## Send logs

```csharp
Log.Logger = new LoggerConfiguration()
    .WriteTo.Ringpine("http://localhost:8080", "YOUR_KEY", service: "checkout")
    .CreateLogger();
```

| Language | Install | Guide |
|---|---|---|
| .NET | `dotnet add package Ringpine.Serilog` (or `Ringpine.Extensions.Logging`, `Ringpine.NLog`) | [sdks/dotnet](sdks/dotnet) |
| Node, pino, winston | `npm install @milvasoft/ringpine-node` | [sdks/node](sdks/node) |
| Browser | `npm install @milvasoft/ringpine-browser` | [sdks/browser](sdks/browser) |
| Python | `pip install ringpine-client` | [sdks/python](sdks/python) |
| Java (Logback, Log4j2) | `com.milvasoft:ringpine-client:0.1.2` | [sdks/java](sdks/java) |
| Go | `go get github.com/Milvasoft/ringpine/sdks/go` | [sdks/go](sdks/go) |
| PHP | `composer require milvasoft/ringpine` | [sdks/php](sdks/php) |
| Ruby | `gem install ringpine-client` | [sdks/ruby](sdks/ruby) |
| Rust | `cargo add ringpine-client tracing tracing-subscriber` | [sdks/rust](sdks/rust) |
| Prometheus, Grafana Alloy, vmagent | Remote write to `/api/v1/write` | [How](docs/operations.md#prometheus-and-promql) |
| Anything else | OTLP over HTTP or gRPC (port 4317): logs, metrics and traces | [sdks/SPEC.md](sdks/SPEC.md) |

Already have a log shipper? Point it here and use an ingest key:

| It sends to | Address | Key |
|---|---|---|
| Elasticsearch (Filebeat, Fluent Bit, Logstash, Vector) | `http://localhost:8080/elastic` | API key, bearer token, or the password of basic sign-in |
| Loki (Promtail, Alloy, Fluent Bit) | `http://localhost:8080/loki/api/v1/push` | bearer token or basic sign-in |
| Graylog (GELF over HTTP) | `http://localhost:8080/gelf` | `X-Api-Key` |
| Graylog (GELF over UDP and TCP) | the port in `RINGPINE_GELF_PORT` | none: open this port only to your own network |
| Splunk HTTP Event Collector | `http://localhost:8080` | `Authorization: Splunk YOUR_KEY` |
| Fluentd, Fluent Bit (forward) | the port in `RINGPINE_FORWARD_PORT` | shared key, when `RINGPINE_FORWARD_KEY` is set |
| Syslog (rsyslog, syslog-ng, Docker, network devices) | the port in `RINGPINE_SYSLOG_PORT` | none: open this port only to your own network |
| AWS Data Firehose, CloudWatch Logs | `https://logs.example.com/firehose` | access key |
| JSON with any field names | `http://localhost:8080/ingest/json` | `X-Api-Key` |
| Seq (CLEF) | `http://localhost:8080` | as before |

Send the `version` of your application with its logs. A new version is recorded as a deploy. Your pipeline can also report it with the commit and the changed files (**Deploys → Report from your pipeline**), which lets the packet point at the suspect file.

## Connect an AI agent

**Claude, by signing in:** under Settings → Connectors → Add custom connector enter `https://your-address/mcp`. Your server asks you to sign in and to choose what Claude may do. No key is needed; the server has to be reachable from the internet over https.

**With a key:** create a read key under **Connect → AI agents**, then:

```bash
claude mcp add --transport http ringpine http://localhost:8080/mcp --header "Authorization: Bearer YOUR_READ_KEY"
```

With a **control key** instead of a read key, the agent can also do what you can do in the interface: create monitors, alerts and dashboards, change settings, manage users. It acts in your name, never has more rights than you, and every change is in the activity log.

Three [skills](plugin/skills) teach the agent the rest: how to connect an application, in which order to look for the cause of an error, and how to manage the server. In Claude Code:

```bash
claude plugin marketplace add Milvasoft/ringpine --sparse .claude-plugin plugin
claude plugin install ringpine@ringpine
```

Other agents: `npx skills add Milvasoft/ringpine`.

Ask "what broke since the last deploy?". Grouping and comparison are ordinary code; no AI runs on your server. The optional [**Diagnose**](#from-an-error-to-its-fix) button sends the masked evidence to the AI provider you set up, only when you press it. That can be Anthropic, any OpenAI-compatible service, or a model on your own server; see [AI](docs/operations.md#ai).

## Users and single sign-on

Add people under **Settings → Users**. A new user gets a temporary password and chooses their own at the first sign-in. Three roles are built in: *Admin* does everything, *Member* reads logs, records fixes and writes alert rules, *Viewer* only reads. Make your own under **Settings → Roles**. Nobody can give a permission they do not have.

**Projects** separate teams or customers: a key belongs to a project, its lines land there, and members see only their projects. A key can have a limit per minute and per day.

**Settings → Single sign-on** connects Google, Microsoft Entra ID, Keycloak, any other OpenID Connect or SAML 2.0 provider, or LDAP / Active Directory:

1. Set the address people use under **Settings → General**.
2. Add the provider. Register the redirect address shown there (`https://logs.example.com/api/auth/sso/callback`) with it, and paste the client ID and secret. For SAML, give it the metadata address shown there and paste its metadata. Assertions must be signed; they may also be [encrypted](docs/operations.md#encrypted-saml-assertions).
3. Press **Test**, then choose who gets in: e-mail domains, a role for new accounts, and roles by group.

With a group list, roles are set again at every sign-in, so removing someone from the group is enough. Once single sign-on works you can switch password sign-in off. If that locks you out, start the server with `ADMIN_PASSWORD`: the first account can always sign in with it.

## Alerts

Two rules are on from the start: a new error, and trouble in the log server. Add your own under **Alerts**: more lines than usual, or none at all, for any search, or a metric or duration that passes a limit. While you write a rule the page shows how often it would have been true in the last day.

Channels are under **Settings → Notification channels**. A webhook with a signing key carries `X-Ringpine-Timestamp` and `X-Ringpine-Signature: sha256=…`, the HMAC-SHA256 of `timestamp.body`.

Everything the interface does is also in the [API](docs/api.md). Dashboards, rules, roles and more can be kept as [one file](docs/operations.md#settings-as-code), and there is a small [command line tool](docs/operations.md#command-line).

## Settings

Set these in the shell or in a `.env` file next to `docker-compose.yml`.

| Compose variable | Default | |
|---|---|---|
| `PORT`, `GRPC_PORT` | 8080, 4317 | Published ports |
| `ADMIN_PASSWORD` | asked on first visit | Fixed password of the first account (user name `admin` unless you chose another) |
| `SECRET_KEY` | none | Encrypts stored secrets (sign-on, SMTP, tokens, AI key). Any long random text; if you lose it, enter those secrets again |
| `TRUST_PROXY` | off | Set to `on` when the server is reached only through a reverse proxy: visitor address and HTTPS are then read from `X-Forwarded-*` |
| `METRICS_TOKEN` | none | Opens `/metrics` for Prometheus with this token. [Details](docs/operations.md#monitoring-the-server) |
| `POLICY_OFF` | off | `true` is the way back in when a [sign-in rule](docs/operations.md#sign-in-rules) locks everyone out |
| `DB_PASSWORD` | `logs` | Database password; the database has no published port |
| `INGEST_KEY` | none | A fixed ingest key, for automated setups |
| `RETENTION_DAYS` | 30 | Days that logs are kept until you change it under **Settings → Retention** |
| `BACKUP_S3_URL`, `BACKUP_S3_KEY`, `BACKUP_S3_SECRET` | none | Where backups go |
| `AI_KEY` | none | Key of the AI provider: Anthropic, or the server in `AI_URL` |
| `AI_URL` | none | Address of an OpenAI-compatible AI server; the provider and address can then not be changed under Settings |

The server reads more settings as `RINGPINE_*` variables; the list is in [Settings.cs](src/Server/Settings.cs). The ones you may need:

| Variable | Default | |
|---|---|---|
| `RINGPINE_ROLE` | `all` | `ingest` or `query` splits the work over several servers that share one database |
| `RINGPINE_QUEUE_MAX_MB` | 10240 | Size of the disk queue |
| `RINGPINE_SHIPPERS` | 2 | Parallel writers to the database |
| `RINGPINE_FLUSH_QUIET_MS` | 5000 | How long lines are [collected](docs/operations.md#how-soon-a-line-shows-up) while nobody reads logs |
| `RINGPINE_MASK_PERSONAL` | on | Masking of e-mail addresses, phone, card, IBAN and Turkish ID numbers. Passwords and tokens are always masked |
| `RINGPINE_ALERT_SECONDS` | 30 | How often alert rules are checked |
| `RINGPINE_PATTERN_RETENTION_DAYS` | 400 | How long "first seen" is remembered |
| `RINGPINE_MONITOR_RETENTION_DAYS` | 90 | How long results of [uptime checks](docs/operations.md#monitors) are kept |
| `RINGPINE_HOST_MINUTE_DAYS` | 14 | How long values per minute of [servers](docs/operations.md#servers) are kept |
| `RINGPINE_HOST_DAYS` | 180 | How long their ten-minute averages are kept |
| `RINGPINE_STATUS_PAGES` | on | `false` removes [status pages](docs/operations.md#status-pages); otherwise an administrator can switch them on |
| `RINGPINE_SOURCEMAP_DAYS`, `RINGPINE_SOURCEMAP_MAX_MB` | 90, 5120 | How long [source maps](docs/operations.md#readable-javascript-errors) that nobody needs are kept, and how much space all of them may take |
| `RINGPINE_SYMBOL_DAYS` | 365 | How long [symbols](docs/operations.md#apps-with-a-sentry-sdk) of iOS, Android and native code are kept after the upload |
| `RINGPINE_GELF_PORT`, `RINGPINE_GELF_PROJECT` | off | Accept GELF over UDP and TCP on this port, into this project |
| `RINGPINE_SYSLOG_PORT`, `RINGPINE_FORWARD_PORT` | off | Accept syslog, or Fluentd's forward protocol. [More settings](docs/operations.md#other-inputs) |
| `RINGPINE_CLICKHOUSE_URL` | `http://localhost:8123` | One database, or a [cluster](docs/operations.md#database-cluster) |

**High volume:** keep the queue on a local SSD, add `ingest` servers behind a load balancer, give each its own disk, and give the database most of the memory. Measured speeds are in [docs/measurements.md](docs/measurements.md).

**Retention, backups, cold storage, database cluster, Kubernetes, upgrades:** [docs/operations.md](docs/operations.md).

## Develop

```bash
cd ui && npm ci && npx vite build && cd ..      # interface, served by the server
dotnet test tests/Server.Tests -c Release       # unit tests
node tests/access/run.mjs                       # users, roles, sign-on, alerts against real Keycloak, OpenLDAP and mail
node tests/features/run.mjs                     # projects, issues, retention, backups, cold storage, other log formats
node tests/chart/run.mjs                        # the Helm chart in kind
node tests/cluster/run.mjs                      # two shards with two replicas: failover, loss of a disk, moving by backup
tools/try-install.sh                            # clean install, all SDKs, restart, uninstall
bench/LoadTest/chaos.sh sunucu                  # kill the server under load and count lines
```

Design and decisions: [docs/plan.md](docs/plan.md), research with sources: [docs/research](docs/research) (Turkish). Name, package ids and namespaces come from [brand.json](brand.json); `node tools/rename.mjs NewName` changes them everywhere.

## Licence

[Apache-2.0](LICENSE).
