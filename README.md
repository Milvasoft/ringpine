<p><img src="brand/yatay-renkli.svg" alt="Ringpine" width="300"></p>

**Ringpine tells you what broke. Most log tools give you a search box and leave the rest to you.**

When errors start, Ringpine compares the time before and after and shows which error is new, which deploy it began with, the file and line it comes from, and the services it reached. You read it on one page. Your AI agent gets the same facts as one small packet instead of thousands of raw lines: in a blind test it found the cause as often as with raw log search, 11 times out of 12, and used **7.7 times fewer tokens** ([method, results and limits](docs/olcumler.md), in Turkish).

![The incident page: checkout 1.5.0 was deployed, and a coupon error in CartService.cs line 142 has appeared since](docs/images/incident.png)

It is open source and runs on your own server. No AI is needed to produce this page.

- **Knows what is new.** Lines are grouped into patterns as they arrive, so "errors first seen since the last deploy" is a stored fact, not a search.
- **Does not lose lines.** A request is confirmed after its lines are on disk. If the database is down, lines wait in a disk queue. If the queue is full, senders get 503 and try again.
- **Masks** e-mail addresses, card numbers, tokens and passwords before they are stored, and again before anything goes to an AI.
- **Works with your agent.** A built-in MCP server with ten tools.
- **Tells you.** A new error, too many lines, silence or trouble in the log server itself reaches the bell, e-mail, Slack, Teams, Google Chat, Telegram or a webhook.
- **Tracks an error to its end.** Give it to someone, mute it, mark it resolved. If it comes back in a later version, it opens again and you are told.
- **Fits a team.** Projects with their own members, limits per key, roles, single sign-on (OpenID Connect, SAML, LDAP), two-step sign-in and a record of who changed what.
- **Shows more than lines.** Traces, metrics and dashboards from the same data.
- **Keeps what you choose.** Retention by project, service or level, backups, cold storage on S3, and a replicated database when one server is not enough.
- **Collects** from .NET (Serilog, ILogger, NLog), Node, browser, Python, Java, Go, PHP, Ruby, Rust, OpenTelemetry and plain HTTP. Tools that already send to Elasticsearch, Loki, Graylog (GELF) or Seq only need a new address.
- **Speaks** English, Turkish, Chinese and French.

![The log page: search, filters by level and service, a chart of errors and warnings, and the lines](docs/images/logs.png)

![A dashboard: errors, requests and p95 as numbers, errors by service over time, the most frequent error types, and durations](docs/images/dashboard.png)

![A trace: the steps of one failed request in three services, and its log lines below](docs/images/trace.png)

Status: 0.3, not yet used in production.

## Start

You need Docker and about 2 GB of free memory.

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
| Anything else | OTLP over HTTP or gRPC (port 4317): logs, metrics and traces | [sdks/SPEC.md](sdks/SPEC.md) |

Already have a log shipper? Point it here and use an ingest key:

| It sends to | Address | Key |
|---|---|---|
| Elasticsearch (Filebeat, Fluent Bit, Logstash, Vector) | `http://localhost:8080/elastic` | API key, bearer token, or the password of basic sign-in |
| Loki (Promtail, Alloy, Fluent Bit) | `http://localhost:8080/loki/api/v1/push` | bearer token or basic sign-in |
| Graylog (GELF over HTTP) | `http://localhost:8080/gelf` | `X-Api-Key` |
| Graylog (GELF over UDP and TCP) | the port in `RINGPINE_GELF_PORT` | none: open this port only to your own network |
| Seq (CLEF) | `http://localhost:8080` | as before |

Send the `version` of your application with its logs. A new version is recorded as a deploy. Your pipeline can also report it with the commit and the changed files (**Deploys → Report from your pipeline**), which lets the packet point at the suspect file.

## Connect an AI agent

Create a read key under **Connect → AI agents**, then:

```bash
claude mcp add --transport http ringpine http://localhost:8080/mcp --header "Authorization: Bearer YOUR_READ_KEY"
```

Ask "what broke since the last deploy?". Grouping and comparison are ordinary code; no AI runs on your server. The optional **Explain with AI** button sends the masked packet to Anthropic with your own key, only when you press it.

## Users and single sign-on

Add people under **Settings → Users**. A new user gets a temporary password and chooses their own at the first sign-in. Three roles are built in: *Admin* does everything, *Member* reads logs, records fixes and writes alert rules, *Viewer* only reads. Make your own under **Settings → Roles**. Nobody can give a permission they do not have.

**Projects** separate teams or customers: a key belongs to a project, its lines land there, and members see only their projects. A key can have a limit per minute and per day.

**Settings → Single sign-on** connects Google, Microsoft Entra ID, Keycloak, any other OpenID Connect or SAML 2.0 provider, or LDAP / Active Directory:

1. Set the address people use under **Settings → General**.
2. Add the provider. Register the redirect address shown there (`https://logs.example.com/api/auth/sso/callback`) with it, and paste the client ID and secret. For SAML, give it the metadata address shown there and paste its metadata. Assertions must be signed; encrypted ones are not supported.
3. Press **Test**, then choose who gets in: e-mail domains, a role for new accounts, and roles by group.

With a group list, roles are set again at every sign-in, so removing someone from the group is enough. Once single sign-on works you can switch password sign-in off. If that locks you out, start the server with `ADMIN_PASSWORD`: the first account can always sign in with it.

## Alerts

![The alerts page: rules on the left, two of them recently fired, and the history on the right](docs/images/alerts.png)

Two rules are on from the start: a new error, and trouble in the log server. Add your own under **Alerts**: more lines than usual, or none at all, for any search, or a metric or duration that passes a limit. While you write a rule the page shows how often it would have been true in the last day.

Channels are under **Settings → Notification channels**. A webhook with a signing key carries `X-Ringpine-Timestamp` and `X-Ringpine-Signature: sha256=…`, the HMAC-SHA256 of `timestamp.body`.

## Settings

Set these in the shell or in a `.env` file next to `docker-compose.yml`.

| Compose variable | Default | |
|---|---|---|
| `PORT`, `GRPC_PORT` | 8080, 4317 | Published ports |
| `ADMIN_PASSWORD` | asked on first visit | Fixed password of the first account (user name `admin` unless you chose another) |
| `SECRET_KEY` | none | Encrypts stored secrets (sign-on, SMTP, tokens, AI key). Any long random text; if you lose it, enter those secrets again |
| `TRUST_PROXY` | off | Set to `on` when the server is reached only through a reverse proxy: visitor address and HTTPS are then read from `X-Forwarded-*` |
| `DB_PASSWORD` | `logs` | Database password; the database has no published port |
| `INGEST_KEY` | none | A fixed ingest key, for automated setups |
| `RETENTION_DAYS` | 30 | Days that logs are kept until you change it under **Settings → Retention** |
| `BACKUP_S3_URL`, `BACKUP_S3_KEY`, `BACKUP_S3_SECRET` | none | Where backups go |
| `AI_KEY` | none | Anthropic key for "Explain with AI" |

The server reads more settings as `RINGPINE_*` variables; the list is in [Settings.cs](src/Server/Settings.cs). The ones you may need:

| Variable | Default | |
|---|---|---|
| `RINGPINE_ROLE` | `all` | `ingest` or `query` splits the work over several servers that share one database |
| `RINGPINE_QUEUE_MAX_MB` | 10240 | Size of the disk queue |
| `RINGPINE_SHIPPERS` | 2 | Parallel writers to the database |
| `RINGPINE_MASK_PERSONAL` | on | Masking of e-mail addresses, phone, card, IBAN and Turkish ID numbers. Passwords and tokens are always masked |
| `RINGPINE_ALERT_SECONDS` | 30 | How often alert rules are checked |
| `RINGPINE_PATTERN_RETENTION_DAYS` | 400 | How long "first seen" is remembered |
| `RINGPINE_GELF_PORT`, `RINGPINE_GELF_PROJECT` | off | Accept GELF over UDP and TCP on this port, into this project |
| `RINGPINE_CLICKHOUSE_URL` | `http://localhost:8123` | One database, or a [cluster](docs/operations.md#database-cluster) |

**High volume:** keep the queue on a local SSD, add `ingest` servers behind a load balancer, give each its own disk, and give the database most of the memory. Measured speeds are in [docs/olcumler.md](docs/olcumler.md).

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
