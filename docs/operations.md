# Running Ringpine

[Retention](#retention) · [Processing](#processing) · [Alerts](#alerts-maintenance-and-reports) · [Monitors](#monitors) · [Status pages](#status-pages) · [Backups](#backups) · [Cold storage](#cold-storage) · [Other inputs](#other-inputs) · [More than one server](#more-than-one-server) · [Database cluster](#database-cluster) · [Kubernetes](#kubernetes) · [Settings as code](#settings-as-code) · [Command line](#command-line) · [Monitoring the server](#monitoring-the-server) · [Sign-in rules](#sign-in-rules) · [User directory](#user-directory-scim) · [Upgrade](#upgrade)

## Retention

**Settings → Retention** sets how long logs, metrics and traces are kept. Exceptions keep some lines longer or shorter: by project, service or level, for example errors for 90 days and debug lines for 3.

Two more limits delete the oldest days first: a total size, and how full the database disk may get. Patterns and their first-seen time stay longer than the lines (`RINGPINE_PATTERN_RETENTION_DAYS`, 400), so an old error is not reported as new.

The size limits are checked every 30 minutes and right after you change them, and the current day is never deleted. On a server that fills quickly the data can pass a limit for that long, so leave room on the disk above it.

### Keeping a selection of traces

By default every trace is kept. A rule under **Settings → Retention → Keep a selection of traces** keeps all traces with an error, all traces an error log belongs to, all that take longer than a limit you set, the first one of each operation every minute, and a share of the rest. The first rule that matches the project counts.

- The choice is made half an hour after each hour ends, when all steps have arrived. A trace is kept whole or deleted whole, whichever server received it, and new traces are complete until then.
- Times of steps are kept to 100 nanoseconds. OTLP sends single nanoseconds; the last two digits are cut.
- Request counts, error rates and duration charts stay exact: they are read from a small table with one row for each request.
- A trace that passes through projects with different shares keeps the steps of each project by that project's rule.
- Traces from before the rule are not touched. Space is given back once a day has ended.
- If more than 5,000 unusual traces arrive in one minute, that minute is kept as it is.

### Sharing the space between projects

When the total size is reached, the oldest day of all projects is deleted. With **Share space between projects** the project that uses the most space loses its oldest data instead, so a noisy project does not push out the records of the others. On the same day, ordinary traces go first, then metrics and slow or failed traces, and logs last.

**Largest size of logs** limits logs alone, so metrics that are kept much longer are not deleted to make room for logs. **Largest size of traces** does the same for the steps of traces: when they grow past it, the project with the most traces loses its oldest day first, ordinary traces before slow and failed ones. Logs and metrics are not touched, and today is never deleted.

A **project limit** works on its own: a project that grows past it loses only its own oldest data. Data from today is never deleted, so a project can go past its limit during the day. The size of a project is an estimate, worked out from the length of its records.

An administrator can also delete the lines that match a search. The page shows how many there are first, and the deletion is recorded.

## Processing

**Settings → Processing** holds rules that change lines while they arrive, whatever format they come in. A rule has a condition (project, service, environment, level, search) and one action:

- **Extract fields** from the text: named patterns (`%{IP:client} %{INT:status}`), a regular expression with named groups, `key=value`, or JSON inside the text.
- **Drop lines**, or keep a share of them. Lines of one trace are kept or dropped together.
- **Change a field**: set, rename, copy, remove. Writing to `level`, `service` or `env` changes the line's own level, service or environment.
- **Hide values** by field name or pattern, on top of the built-in masking.
- **Count into a metric**, so a later rule can drop the lines and the count stays.

Rules run from top to bottom, and each one sees the result of the one before. The editor tries the unsaved rule on lines of the last 24 hours. Good to know:

- Only new lines are affected. Other servers pick up a change within a few seconds.
- The built-in masking runs after the rules, so extracted fields are masked too.
- A key that is bound to a service keeps that service, whatever a rule says.
- Dropped lines do not count towards the daily limit of a key.
- A pattern may take 50 ms per text. If it takes longer, the line is stored unchanged and counted as failed; after 5 such lines in 10 seconds the rule pauses for 30 seconds. A masking pattern that fails this way leaves its values visible, so keep those patterns simple; fields hidden by name stay hidden. Lookarounds and backreferences are the slow kind.
- Counts and metric points are written every 10 seconds. A server that is killed loses the last ones, but no lines.
- Trace steps only go through the rules that hide values.

## Alerts, maintenance and reports

Channels are set under Settings, Notification channels: e-mail, Slack, Teams, Google Chat, Telegram, PagerDuty, Discord, Mattermost, ntfy, Crewhall, Notifike and webhook. PagerDuty gets a trigger and, when the alert is over, a resolve with the same key.

**Notifike** sends the alert as e-mail, SMS, mobile push or WhatsApp. Enter the address of its API and the API key of an application that has a route for that kind of message. With a template key, Notifike writes the text from its own template; the variables are the fields listed below. WhatsApp always needs a template.

**Any other service.** A webhook can send your own text and headers. Choose Gotify, Pushover, Rocket.Chat, Webex, Feishu (Lark), DingTalk or WeCom to start from a working body, or write one:

```json
{ "title": "{{title}}", "message": "{{text}}\n{{url}}" }
```

The fields are `title`, `text`, `url`, `ack`, `status` (`firing`, `resolved` or `event`), `severity` (`critical`, `error`, `warning` or `info`), `kind`, `rule`, `project`, `service`, `env`, `host`, `id` and `time`. A body that starts with `{` or `[` is sent as JSON, everything else as plain text, unless you add a `Content-Type` header. Values are escaped to fit. Header values are stored encrypted and not shown again; everyone who can edit the channel sees the body.

**Channels of a project.** Whoever may manage all alerts of a project can add channels for that project, without the settings permission. Only the rules, monitors and reports of that project can use them. Such a channel cannot reach private addresses (10.x, 192.168.x, localhost and so on), so that it does not open the network of the server; an address that an administrator entered can. Channels for all projects need the settings permission.

**Acknowledge and pass on.** A rule can send an alert to a second channel when nobody acknowledges it in time. Acknowledge it in the alert history or with the link in the message. The link works for 7 days without signing in, and it needs the public address in Settings, General. Anyone who has the message can use it. When the alert is over, the second channel is told too.

**Maintenance** (Alerts, Maintenance) silences rules or services once or every week. Alerts in that time are in the history as silenced. If a problem is still there at the end, it is sent then. New errors that appeared during a maintenance are only recorded. Trouble with the log server itself is silenced only by a maintenance for all projects and services.

**Reports** (Alerts, Reports) send a daily or weekly summary at the time you choose. A report that was missed because the server was down is sent up to 12 hours late.

**Issue trackers** (Settings, Issue trackers) connect GitHub, GitLab, Jira and Azure DevOps, in the cloud or on your own server. Give the token only the right to read and write issues. The text of a new issue comes from the stored logs, so masked values stay masked, and you can change it before it is created. Open issues are checked every 5 minutes, at most 50 for each tracker in a round. When one is closed there, the error is resolved here. After a refused token or a rate limit the server waits 30 minutes.

With several servers, one of them does each of these jobs at a time.

## Monitors

**Jobs.** Each scheduled job gets a secret address. The job calls it when it is done, and the page has the lines to paste for cron, PowerShell and GitHub Actions:

- `/ping/TOKEN` or `/ping/TOKEN/success`: it went well. `/start` before the job is optional and measures how long it runs.
- `/fail`, or the exit code from 0 to 255: anything but 0 opens an alert. Up to 1,000 characters of text sent with POST are kept, masked like log lines.

An alert opens when a job fails, runs too long, or has not reported by the expected time plus the grace period, and closes at the next good run. Deleting or pausing a job, a check or a target, or switching off its alert, closes an open alert as "No longer watched". Watching starts with the first call. The schedule is an interval or a cron expression with five fields and a time zone. The address is shown once; anyone who has it can report for the job. One job can report 60 times a minute.

**Uptime.** The log server itself makes the check, every 30 seconds to 1 hour. A failure is tried again after 3 seconds before it counts. Kinds of check:

- **HTTP(S)**: status code, a text in the answer, or a value in a JSON answer (`checks[0].status`), with headers, a body and basic authentication if needed. **WebSocket**: the server accepts the connection.
- **TCP** port, **Ping**, and **DNS** with the record type, an expected value and the DNS server to ask.
- **PostgreSQL, MySQL, SQL Server, Redis, MongoDB, RabbitMQ**: the server answers in its own protocol and is not still starting. No sign-in, so no password is needed. For a port that accepts only TLS, use TCP. MySQL counts such calls as aborted connections: if it answers "host is blocked", raise `max_connect_errors` there.

Ping works in Docker without a setting. In Kubernetes, "This server may not send pings" means that the pod needs the safe sysctl `net.ipv4.ping_group_range`; the chart sets it with `server.ping: true`.

The list shows a strip of results for each check over 24 hours, 7, 30 or 90 days, all on the same time axis: a taller bar means slower answers than usual for that check, red from the top means failures. The first row shows how many checks failed at the same time. Checks that are down come first; the rest can be grouped by tag or service, searched and filtered by state. A check opens with its availability over four periods, response times, certificate and outages with their reason. It can be paused, edited, copied or deleted there. A copy takes over the stored passwords and header values as long as its address stays on the same server.

The strips are read with one query for all checks and kept in memory; after that only the newest results are read, at most every 10 seconds.

Good to know:

- Only roles that manage settings can add checks, because a check can reach what the server can reach. Private addresses are allowed on purpose, so that you can check your own services. If that is too much, limit the server's outgoing traffic in your network.
- Cloud metadata addresses (169.254.169.254 and the like) are refused, also behind a name or a redirect. At most 5 redirects are followed, never from https to http, and at most 1 MB of an answer is read. The outgoing proxy is not used.
- People without that role see the address without the part after `?`.
- Passwords and header values are stored encrypted, are never shown again and are not sent on when another server is redirected to. They have to be entered again when the address moves to another server.
- "Also write a log line" is off by default. A server with `RINGPINE_ROLE=query` cannot write these lines.

**Moving from Uptime Kuma.** Uptime, Import reads its JSON backup and first shows what will be added. Groups become tags. Push monitors become jobs with a new address, which you have to put into the job. Passwords for basic authentication are taken over; database passwords are not. Notification channels, history, reversed checks and kinds such as Docker, MQTT, gRPC, SNMP and game servers are not. An entry that is already there is left alone, so the file can be read twice.

**Targets** say which share of a service's requests must go well over 7, 28 or 30 days. Requests are server and consumer spans, or log lines that carry a duration. An alert opens when 2% of the error budget is used up within an hour, or 5% within six hours, and closes when it slows down. After a target is created, the past is counted in the background.

**Unusual values** is a kind of alert rule: it compares the count or duration with the same hours of earlier days and needs at least three such days. Working days and weekends are compared separately. The search of such a rule can use only level, service, environment, project, version and pattern.

Check results are kept 90 days (`RINGPINE_MONITOR_RETENTION_DAYS`), calls from jobs 400 days. With several servers, one of them runs all checks; if it stops, another takes over within a minute.

## Status pages

**Monitors, Status pages** makes pages that people can read without signing in, at `/status/NAME`. They are off until an administrator switches them on, and each page is a draft until you publish it. `RINGPINE_STATUS_PAGES=false` removes the feature: it can then not be switched on in the interface either.

**What visitors see:** the name, text and logo of the page, the names you give to groups and components, their state, one bar per day, and the incidents and maintenance you announce. They never see the name of a monitor, its address, its errors, a project or who wrote an update. The number of people reading a page does not matter to the database: all of them get the same prepared answer, which is renewed every 30 seconds.

**Incidents and maintenance** are written on the page of the status page. During maintenance a failing check counts neither as an outage nor in the availability. A page can also open an incident by itself when a monitor raises an alert, and resolve it when the monitor recovers. Alerts that are silenced are not announced. People who may only see some projects can write on a page when all of its monitors belong to those projects.

**Password.** One shared password for all visitors, remembered for 7 days. Changing it signs everyone out. The badge, the data and the feed then need it too.

**Subscribing.** Every page has an Atom feed at `/status/NAME/feed.xml`. For e-mail, choose an e-mail channel in the page and enter the public address in Settings, General. A new subscriber first gets a message with a link and is stored only after confirming it. Every message has a link to leave. Addresses are stored encrypted if `SECRET_KEY` is set. Limits: 20 subscription attempts a day from one address on the network, 2 confirmation messages in 6 hours to one mailbox (6 if it is entered on several pages; spellings such as `name+x@` count as the same mailbox), 60 an hour for one page, and 2,000 subscribers per page.

**Elsewhere.** `/status/NAME/badge.svg` and `/status/NAME/status.json` are for the whole page, `/status/NAME/c/COMPONENT/badge.svg` and `.../status.json` for one component. The page lists the addresses to copy.

**Own domain.** Enter a name such as `status.example.com` in the page, point it at the server and let your reverse proxy pass the `Host` header on. Only this page answers there; the sign-in and the API do not. To publish only status pages to the internet, let the proxy pass nothing but this name, or nothing but `/status/`.

Set `TRUST_PROXY=on` behind a reverse proxy. Without it all visitors look like one, so the limits for passwords and subscriptions are shared by everybody.

## Servers

The Servers page shows the machines that report their measurements: up or down, CPU, load, memory, disks, network, temperature, GPU and containers. **Add a server** creates an ingest key and shows the command for Docker, Docker Compose, a Linux service or a Windows service. The agent only opens connections to this server; the machine needs no open port. It can also send the logs of containers, the systemd journal and files; all settings are in [agent/README.md](../agent/README.md). All its settings, and a setup without direct access to the Docker socket, are in [agent/README.md](../agent/README.md).

- **Down** means that nothing arrived for 90 seconds. The time of arrival counts, so a machine with a wrong clock is not shown as down.
- **OpenTelemetry Collector** works too, with the `hostmetrics` and `docker_stats` receivers; the same window shows its settings. It must send the resource attribute `host.name`.
- **From a chart to the logs.** Click a point for the log lines of that server in that minute. A log line, an incident and the text for an AI agent name the state of the server in one line when it was unusual then: a disk, the memory or the processor above 90%, or a container that stopped or restarted.
- **Who sees what.** Measurements belong to the project of the key. A role that is limited to some services sees the servers only when the service `host` is one of them.
- **Alerts** are a kind of rule, for all servers or chosen ones: down, disk, memory, CPU, or a container that stops or restarts. Each server gets its own alert, which closes by itself. A disk, memory or CPU alert closes two points below the limit. Containers that ran less than five minutes in the last day are ignored, so one-time jobs do not warn. While a server is down, nothing is said about its containers. After this server starts, it waits about two minutes before it reports others as down.
- **Remove** a server that no longer exists from the menu on its page. It comes back if it reports again.

Values per minute are kept 14 days (`RINGPINE_HOST_MINUTE_DAYS`), averages of ten minutes 180 days (`RINGPINE_HOST_DAYS`). The full measurements follow the retention of metrics.

**Moving from Beszel.** Install the agent next to the Beszel agent, compare the numbers for a while, then remove the other one. History is not taken over.

### Servers with a wrong clock

A wrong clock mixes up the order of events across servers. The incident page, the text for an AI agent, the full evidence and the Servers page name such a server, with the direction and the size of the error. No agent is needed: the time stamps of log lines and traces are enough. Lines without a host name count for their service.

| What is seen | What is said |
|---|---|
| Lines or spans stamped later than the moment they arrived | The clock is ahead. |
| Calls between two servers where the called side starts before the caller or ends after it, in the median of at least five calls of the last hour | One clock is ahead of the other. When one of the two is known to be right, the other one is ahead or behind. |
| Lines that always arrive with the same delay of more than a minute, while other servers are on time | Behind, or sent late. Only traces between the servers can decide which. |

- **Differences up to 2 seconds are not reported.** Synchronized clocks are milliseconds apart; time stamps in whole seconds and the way over the network add up to about a second.
- **Imported old files, retries after an outage and long batches raise nothing**: their delay changes from line to line, a wrong clock gives the same difference all the time.
- **More than an hour ahead**: such lines are stored with the time they arrived (the original is in `original_timestamp`), so their order is right.
- **All servers ahead by the same amount**: the clock of this log server is probably the one that is behind.
- A clock that is only 2 to 60 seconds behind is found through traces alone, because many senders collect lines for some seconds.

The database keeps the smallest delay per sender and minute, for as long as the logs and at least 90 days. Lines received before the upgrade are not included.

## AI

AI is off until an administrator sets it up under Settings > AI. There are two kinds of provider:

- **Anthropic**, with your own key.
- **OpenAI-compatible**: any server with the OpenAI chat API, such as OpenAI, Azure OpenAI, Ollama, vLLM or LM Studio. Give the base address, the model and, if the server needs one, a key. "Test connection" checks the address, the model and whether it can call tools.

The log server makes the connection. In a container, `localhost` is the container itself: for a model on the same machine use `http://host.docker.internal:11434/v1` (on Linux add `extra_hosts: ["host.docker.internal:host-gateway"]` to the service).

What is sent, after masking:

- **Diagnose**: the evidence described [below](#diagnose), and what each further step finds.
- **Ask AI**: the question and what each step finds, including log lines and traces. The model has only tools that read, and sees only what the person asking may see.
- **Describe the search**: the sentence, and the names of services, environments and fields. The search is checked and shown first; it runs only when the person presses the button.
- **Explain new errors in alerts** (off by default): the incident packet of the service in the alert. The alert waits at most five seconds and is sent without the explanation if AI is slow or fails.

With a model that runs on your own server nothing leaves your network. The interface judges this by the address only: a gateway in your network that passes requests on, or a cloud model used through Ollama, does send them out. Masking finds known patterns only, so do not rely on it for everything that may be in a log line.

Limits are counted per day in UTC: requests per person (50), requests for everyone (500) and explained alerts (20). One question or diagnosis can take up to eight steps, so it can make several model calls; Settings > AI shows calls and tokens per day.

### Diagnose

**Diagnose** is on every error, log line (from `warn` up), trace and on the Incident page. Fixed rules first collect what is known around the time the problem began, and compare it with the three hours before:

- the logs, the error in full and the request it happened in
- calls between services that got slower, fail more often or stopped
- CPU, memory, disk and restarts of the servers and containers the service runs on
- failed uptime checks and jobs, and alerts
- deploys with their commits, and metrics of the application that changed
- the source code at the failing lines, at the commit that was running, and what the last commits changed there

The model then looks further with tools that only read, and hands in a cause, how sure it is, the evidence, what to do and, where code is the problem, a fix. The server compares each fix with the file in the repository: the model gets it back if it does not match, and the page says so if it still does not. Links to log lines, traces and commits appear only if they were in the evidence. The page also lists the sources that had no data, such as servers without the agent.

A diagnosis is a suggestion. Nothing is written to the repository; copy the patch, use `git apply --ignore-whitespace` and run your tests. Diagnoses are kept for 180 days. The person who made one and people who may see everything can open it.

To include the code, link the repository under **Settings → Code and deploys → Repositories**, enter a read-only token and switch on **Let AI read this code**. For the exact version, the log lines need `commit`, or a deploy hook has to report it; without it the branch is read and the page says so. Excerpts go to the AI provider, and people who may use AI for that service see them. Files such as `.env`, private keys and `appsettings.Production.json` are never read. GitHub, GitLab, Bitbucket and Azure DevOps are supported.

An AI agent gets the same evidence over MCP with `get_full_evidence`. With a control key it can also read the code.

Chats belong to the person who asked. They are deleted 90 days after the last question, or when the person deletes them. An answer can quote log lines, so a chat can keep such a quote after the line itself has been deleted.

## Backups

A backup holds everything: logs, patterns, users, settings. It is made by the database itself while Ringpine runs. After a full backup, the next ones store only what is new.

To an S3 compatible store:

```bash
BACKUP_S3_URL=https://s3.example.com/bucket/folder
BACKUP_S3_KEY=…
BACKUP_S3_SECRET=…
docker compose up -d
```

or to a Docker volume or folder:

```bash
docker compose -f docker-compose.yml -f deploy/compose.backup-folder.yml up -d
```

Then set the schedule under **Settings → Backups**, or run one now. A failed backup is reported through the "trouble in the log server" rule.

**Restore** on the same page replaces the current data. New lines wait in the disk queue meanwhile and are written afterwards. The replaced data is kept until you delete it on that page.

On an empty server, before anyone has an account:

```bash
docker compose run --rm server --backups                # list
docker compose run --rm server --restore NAME           # restore one
```

`SECRET_KEY` is not in the backup. Keep it somewhere safe: without it the stored secrets (sign-on, SMTP, tokens) have to be entered again.

## Cold storage

Old days can move to an S3 compatible store. They stay searchable; searches there are slower.

```bash
COLD_S3_URL=https://s3.example.com/bucket/logs/
COLD_S3_KEY=…
COLD_S3_SECRET=…
docker compose -f docker-compose.yml -f deploy/compose.cold.yml up -d
```

Then choose after how many days under **Settings → Retention**. Once tables use the cold store, the database cannot start without this file, so keep it in every later `docker compose` command.

## Other inputs

**Connect → Send logs** has settings to paste for each of these. Every input masks, checks limits and writes to the disk queue in the same way.

These use the normal address and an ingest key: Splunk HEC (`/services/collector`, `/event`, `/raw`), AWS Data Firehose (`/firehose`) and JSON with any field names (`/ingest/json`). HEC senders treat most 4xx answers as final, so a full queue or a reached limit is answered with 503 there. The Splunk universal forwarder uses Splunk's own protocol and is not supported; a heavy forwarder can send syslog.

Syslog and Fluent forward have their own ports and are off until you set one:

| Variable | |
|---|---|
| `RINGPINE_SYSLOG_PORT` | Syslog over UDP and TCP (RFC 5424 and RFC 3164), e.g. 5514 |
| `RINGPINE_SYSLOG_TLS_PORT` | Syslog over TLS, e.g. 6514 |
| `RINGPINE_SYSLOG_PROJECT` | The project the lines go to |
| `RINGPINE_SYSLOG_KEY` | Instead of a project: an ingest key. Its project, service and limits apply; deleting the key closes the input |
| `RINGPINE_SYSLOG_TIMEZONE` | Zone of RFC 3164 times, which carry none, e.g. `Europe/Berlin`. Default `UTC` |
| `RINGPINE_FORWARD_PORT`, `RINGPINE_FORWARD_TLS_PORT` | Fluentd and Fluent Bit `forward`, e.g. 24224 |
| `RINGPINE_FORWARD_PROJECT` | The project the lines go to |
| `RINGPINE_FORWARD_KEY` | An ingest key that senders must also have as their shared key |
| `RINGPINE_LISTEN_TLS_CERT`, `RINGPINE_LISTEN_TLS_KEY` | PEM files for the TLS ports. A renewed file is read without a restart |
| `RINGPINE_LISTEN_TLS_CLIENT_CA` | PEM file of an authority: only senders with a certificate from it may connect |

- Syslog has no key and no confirmation. Open its port only inside your network, or use TLS with client certificates. TCP senders are slowed down while the queue is full; UDP lines are dropped and counted.
- Forward confirms a chunk after it is on disk when the sender asks for it (`Require_ack_response`, `require_ack_response`). A chunk that arrives twice is stored once. Metrics and traces on this port are refused; send them over OpenTelemetry.
- In `docker-compose.yml` remove the `#` before the port and set `SYSLOG_PORT` or `FORWARD_PORT`. In the Helm chart set `service.syslogPort` or `service.forwardPort`.

## A small machine

```bash
docker compose -f docker-compose.yml -f deploy/compose.small.yml up -d
```

limits the server to 384 MB and the database to 1 GB; at rest both together use about 400 MB. In Kubernetes use `-f deploy/helm/ringpine/examples/small.yaml`. It suits up to a few thousand lines a second. Searches over long times are slower, one request may carry 8 MB, and everything else works the same. Leave the file out to go back; the data stays as it is.

## How soon a line shows up

A line is safe on disk before the sender gets its answer. It is written to the database at most one second later while somebody reads logs, in the interface, over the API or over MCP, or while many lines arrive. When nobody has looked for a minute and few lines come in, lines are collected for up to five seconds: the database then has less to merge. `RINGPINE_FLUSH_QUIET_MS` changes the five seconds; `0` always writes after one second. Setting `RINGPINE_FLUSH_MS` yourself fixes the time for both cases. A server with the role `ingest` always writes after one second, because it cannot see who reads.

## More than one server

Servers share one database. Each keeps its own disk queue, so give each its own volume and the same `RINGPINE_SECRET_KEY`. Put a load balancer in front; no sticky sessions are needed.

`RINGPINE_ROLE` splits the work: `ingest` only takes lines, `query` only serves the interface, the API and the alerts, `all` (the default) does both.

## Database cluster

Replicas hold the same lines: when one database server stops, another takes over and nothing is lost. Shards each hold a part of the lines: more shards take more lines and more disk.

```bash
docker compose -f docker-compose.yml -f deploy/compose.cluster.yml up -d
```

starts two shards with two replicas each and three keepers on one machine. This shows how it works; for real use put every database on its own machine. The parts are:

- `RINGPINE_CLICKHOUSE_URL` lists all database servers: `,` between replicas of the same shard, `;` between shards. `http://a1:8123,http://a2:8123;http://b1:8123,http://b2:8123`
- ClickHouse Keeper (or ZooKeeper), at least three of them. See [deploy/cluster/keeper.xml](../deploy/cluster/keeper.xml).
- [deploy/cluster/clickhouse.xml](../deploy/cluster/clickhouse.xml) on every database server. With more than one shard, `remote_servers` lists them in the same order as the address. If the cluster there is not called `ringpine`, set `RINGPINE_CLICKHOUSE_CLUSTER`.

Ringpine creates the replicated tables, chooses a healthy replica, and spreads lines over the shards. A line that was sent twice because an answer got lost is stored once.

What to know:

- With two replicas, a line counts as written when both have it. With three or more, the majority has to have it. Until then the line stays in the disk queue of the log server. If a server disappears with lines that only it had, their files are kept, and the lines are written again when an empty server takes its place.
- When one of two replicas is down or does not take new lines within 10 seconds, writing goes on with the other. **System** shows the replica as not reachable or catching up, and a "server problem" alert is sent after a minute. When it has every line again, both are waited for again. This needs no step. A replica that is late again and again is tried less often, at most five minutes apart.
- **What can still be lost:** while one of two replicas is away or catching up, new lines are on a single server. If that server is destroyed with its disk before the other is back, those lines are lost. Only a third replica closes this. Settings, metrics and other small writes do not pass through the disk queue: if the server that takes them is destroyed in that very moment, the sender gets an error and has to send them again. If a server is destroyed while a batch is on its way to the other, the lines are safe, but the counts behind patterns and charts can miss that batch: they travel separately.
- A database server that comes back with an empty disk gets its tables and lines again from its replica. No step is needed.
- **System** lists the database servers and their state. A server that is away for more than a minute is reported.
- **Moving from a single database:** make a backup, start with the cluster address, restore. The other direction works the same way. Adding a second address to a running single database is refused, because its tables are not replicated.
- A replica or a shard can be added to a cluster later: start the empty server, then add its address. A new shard gets its part of the new lines; old lines stay where they are until you restore a backup, which spreads everything evenly. Removing a shard removes its lines.

## Kubernetes

```bash
helm install ringpine oci://ghcr.io/milvasoft/charts/ringpine --namespace logs --create-namespace
```

or from a checkout, `helm install ringpine deploy/helm/ringpine`. The [values](../deploy/helm/ringpine/values.yaml) are commented; [examples/cluster.yaml](../deploy/helm/ringpine/examples/cluster.yaml) starts two shards with two replicas each, three keepers and two log servers; [examples/small.yaml](../deploy/helm/ringpine/examples/small.yaml) is for a [small machine](#a-small-machine).

The chart generates the admin password, the database password and the secret key once and keeps them on upgrades. Argo CD and other tools that only render the chart cannot keep them: create the secret yourself and set `existingSecret`.

`helm uninstall` leaves the volumes. Delete them yourself when you no longer need the logs.

Going from one database server to several needs a backup and a restore, as described above.

## Service map and metrics

The service map is worked out from traces. Once a minute, one of the servers matches the calls of the finished minutes and writes a small summary (table `call_minutes`); the page reads only that summary, so it stays quick with many traces. A minute is counted a second time ten minutes later, to include steps that arrived late. After an upgrade the last 24 hours are worked out in the background.

- A call to a service that sends traces itself is drawn as an arrow between the two. Otherwise the name comes from the span: `db.namespace` or `db.name`, `messaging.destination.name`, `peer.service`, `server.address`, or the host in `url.full`.
- For each service and minute the 100 busiest calls are kept.
- People see only the services they may read. Calls to other services appear as one box without a name.
- The summary is kept as long as the other summaries.

**Compare** on the Logs and Traces pages reads up to about 20,000 records on each side, spread over the whole time range. On a very long range, add a service first.

A dashboard opened with `?full=1` in the address starts in full-screen form; `&every=30` sets the refresh to 30 seconds (30, 60, 300 or 900).

## One sender for many projects

A **Send** key belongs to one project. For a collector that sends the logs of many projects, switch on **May write to other projects too** while creating the key, or create it with `"projects": ["shop", "billing"]` over the API.

- A field named `project` on a line, metric or trace resource chooses the project, and is then removed. A line that names a project the key may not use, or one that does not exist, goes to the key's own project and keeps the field, so nothing is lost.
- The header `X-Project` or `?project=` chooses for the whole request. Here an unknown project is an error (400).
- Do not put such a key in a browser or mobile app.

To read several projects in one call, separate them with commas: `?project=shop,billing`. Calls that change something need one project.

A collector that keeps no position of its own can ask where it stopped:
`GET /api/groups?fields=namespace,pod,container&order=last&settle=true&from=2d`. `settle` waits until the lines this server has accepted can be read; with several receiving servers, ask each of them or wait a few seconds more. Times are kept to the nanosecond for lines sent over OpenTelemetry or as JSON lines.

## Prometheus and PromQL

**Send metrics.** Ringpine takes the two formats Prometheus tools write. Use a **Send** key:

- Remote write, from Prometheus, Grafana Alloy, vmagent or the OpenTelemetry Collector: `POST /api/v1/write`

  ```yaml
  remote_write:
    - url: https://logs.example.com/api/v1/write
      authorization:
        credentials: YOUR_SEND_KEY
  ```

- Text format, for example from a script: `POST /api/v1/import/prometheus`

  ```sh
  echo 'jobs_done_total{service="worker"} 42' | curl --data-binary @- -H "Authorization: Bearer YOUR_SEND_KEY" https://logs.example.com/api/v1/import/prometheus
  ```

`service` or `job` becomes the service, `env` or `environment` the environment, `host` or `instance` the server. All labels are also kept as they were sent.

A sender that repeats a request after a lost answer can give it an id: `X-Batch-Id`, up to 100 characters, a new one for each batch. Ringpine writes the same id from the same key once, also when the server or the database restarted in between. Such a request is written on its own instead of being collected with others, so send at least a few hundred samples in each.

**Ask with PromQL.** `/api/v1/query`, `/api/v1/query_range`, `/api/v1/labels`, `/api/v1/label/<name>/values`, `/api/v1/series` and `/api/v1/metadata` answer like Prometheus, for all metrics, also those that came over OpenTelemetry. In Grafana add a **Prometheus** data source with the address of Ringpine and the header `Authorization: Bearer YOUR_READ_KEY`.

- A key sees only its own project. When a key may read several projects, series carry a `project` label.
- `increase_exact(x[5m])` is an addition of Ringpine for counting events, for example in alerts. It does not stretch the result to the edges of the range as `increase` does, starts from the last sample before the range (up to an hour back), and counts a series that was just born from zero, so the first error is counted at once. A first value that is large compared to the next step is taken as a counter that was already running.
- **Metric series a day for each project** under Settings → Retention stops labels with ever-changing values from slowing everything down. Known series go on when the limit is reached. Each receiving server counts what it sees.
- Histograms from OpenTelemetry appear as `name_sum` and `name_count`. For `histogram_quantile` send histograms in the Prometheus format, with `_bucket` series.
- One query returns at most 20,000 series and 11,000 points for each series, reads at most 10 million samples and runs for at most 30 seconds. `sum`, `count`, `avg`, `min`, `max` and `present_over_time` over long ranges are added up in the database when the range and the step share a length of five minutes or more, for example `[30d]` at one moment or `[1d]` with a step of `1h`. Then only the results count towards the 10 million.
- Rules and alerts written in PromQL are not run by Ringpine; use its own [alerts](#alerts-maintenance-and-reports).

## Readable JavaScript errors

Minified JavaScript reports lines like `a.js:2:4512`. With the source maps of that version, Ringpine shows the original file, line, function and code. Upload them from CI after the build, with the same service and version as in the log lines:

```bash
export RINGPINE_URL=https://logs.example.com RINGPINE_KEY=…     # a sending key is enough
node tools/upload-sourcemaps.mjs dist --service web --version 1.4.2 --delete
```

[tools/upload-sourcemaps.mjs](../tools/upload-sourcemaps.mjs) is one file without dependencies. `--delete` removes the `.map` files from the folder afterwards, so they are not published with the site.

- Maps are read when someone opens an error, so lines that arrived before the upload become readable too. The stored line does not change.
- One map can have 64 MB, one version 3000 files. A version that nobody needed for 90 days is deleted (`RINGPINE_SOURCEMAP_DAYS`). All maps together may take 5 GB (`RINGPINE_SOURCEMAP_MAX_MB`).
- They are in the database, so every server and every backup has them. Uploaded versions are listed under **Settings → Code and deploys → Source maps and symbols**.
- Maps usually contain your source code. Everyone who may read the logs of the service sees the lines around an error.
- Any key that can send logs can upload maps, also one that is used in a browser.

## Apps with a Sentry SDK

Ringpine accepts what the Sentry SDKs send, so an app that uses one only needs a new address (DSN). Create a sending key, then put it in front of the host:

```
https://YOUR_SENDING_KEY@logs.example.com/1
```

**Connect → Sentry SDK** shows it ready to paste for React Native, iOS, Android, Flutter, the browser and servers. The number at the end has no meaning. Keys created in the panel fit; a fixed key of your own (`RINGPINE_INGEST_KEY`) may hold only letters, digits and underscores here, because the JavaScript SDKs, React Native included, ignore an address with any other character in the key.

- **Service and version** come from the release: `com.example.shop@2.4.0+42` is version `2.4.0+42` of the service `com.example.shop`. A key made for one service decides the service itself.
- **Stored:** errors and crashes with breadcrumbs, device and user, messages, logs, transactions and spans (as traces), sessions, user feedback. **Not stored:** session replays, profiles, attachments such as screenshots, cron check-ins and metrics.
- **Apps** shows crash-free sessions and users for each version. The user id of a session is stored only as a hash.
- An app that is already installed keeps its old address until it is updated. Change the DSN in a new version of the app, and leave the old service running until enough people have updated.

### Readable crashes

`sentry-cli` and the Sentry plugins for Gradle, Xcode, Metro and bundlers can upload to Ringpine:

```bash
export SENTRY_URL=https://logs.example.com SENTRY_AUTH_TOKEN=YOUR_SENDING_KEY SENTRY_ORG=ringpine SENTRY_PROJECT=com.example.shop
sentry-cli sourcemaps upload dist                      # JavaScript; run "sourcemaps inject dist" first
sentry-cli upload-proguard mapping.txt                 # Android, R8 or ProGuard
sentry-cli debug-files upload path/to/dSYMs            # iOS, and native libraries of Android
```

`SENTRY_ORG` can be anything; `SENTRY_PROJECT` is the service. Symbols are matched by their id, not by version, so a crash that arrived before the upload becomes readable too. They are deleted 365 days after the upload (`RINGPINE_SYMBOL_DAYS`) and listed under **Settings → Code and deploys → Source maps and symbols**.

Frames inside the libraries of the phone's system keep the name the SDK sent, or only an address, because nobody uploads symbols for them.

## Links to code

Add the repository of a service under **Settings → Code and deploys → Repositories**. Lines of a stack trace then open in GitHub, GitLab, Bitbucket, Azure DevOps or an address of your own with `{path}`, `{line}` and `{commit}`.

- The link uses the commit of the recorded deploy of that version, otherwise the branch you enter.
- Stack traces often have the path of the build machine. Replace its start: `/app/` with `src/Shop/`, for example. A full path that no rule matches gets no link.

## All repositories with one token

With many repositories, connect the account instead: **Settings → Code and deploys → Connect account**. An account is an Azure DevOps organization, a GitHub organization or user, a GitLab group or user, or a Bitbucket workspace. The name is enough; for a server of your own, enter the address.

| Host | Token | For deploys, also |
|---|---|---|
| Azure DevOps | personal access token for the organization, *Code: Read* | *Build: Read* |
| GitHub | fine-grained token for all repositories, *Contents: Read-only* | *Actions: Read-only* |
| GitLab | group access token, role Reporter, `read_api` and `read_repository` | nothing |
| Bitbucket | workspace access token, *Repositories: Read* | *Pipelines: Read* |

- **Matching.** Every service that sent logs in the last 30 days and has no repository is listed. The server first looks for the repository that contains the commit the service runs, then compares names. When it is unsure it leaves the choice to you. Nothing is linked before you confirm. Azure DevOps finds a commit only by its full hash.
- **AI** may not read the code until you switch it on, for all selected repositories at once or for one later.
- **The token** can read every repository of the account, so give it no other right. It is stored encrypted, sent only to that host and never shown again. A new token is entered once and serves all services.
- The repository list is read every hour. When the host refuses the token, and a week before the end of the lifetime you entered, the alert rule for server problems tells you.
- **Disconnecting** keeps the addresses, so links to code lines go on working. Reading code and recording deploys stop.

**Deploys from pipelines.** Under **Deploy sources**, the pipelines of the linked repositories are listed with a suggestion: which services each one deploys, and where. Check those that deploy and save. The latest successful run is recorded at once, later ones within a few minutes; no webhook and no public address are needed. The version is the first seven characters of the commit, the time is the start of the run. Pull request builds do not count. If a webhook reports the same deploy, it is recorded once.

## Deploys from GitHub, GitLab and Azure DevOps

Instead of a step in CI, a webhook can record deploys. Create it under **Settings → Code and deploys → Deploy sources**; the page gives the address, the secret (shown once) and the events to choose. `/hooks/deploy/…` must be reachable from there. Requests without the right signature or token are refused.

- **What counts as a deploy:** a published release, a deployment that succeeded, or a GitHub workflow or GitLab pipeline that succeeded, if you enter its name.
- **Version:** the tag, or the first seven characters of the commit when there is no tag. It must be the version that your services write in their logs, or they write none: see below.
- **Pushes** are kept as a list of commits with their changed files, no code. When an error is new after a deploy, the commits of that deploy that changed the files in its stack trace are shown first. This is a hint, not a proof.

**Azure DevOps.** One webhook covers all pipelines of a project. In Azure DevOps create a service hook subscription of the type *Web Hooks* with the trigger *Build completed*. Enter the address, any user name, and the secret as the password. In Ringpine, list the pipelines that deploy and the services each one deploys:

```
Deploy API = api, worker
Deploy web = web
```

A successful run of a listed pipeline is a deploy with the first seven characters of its commit as the version. Other pipelines, failed runs and pull request builds are ignored; the page shows the last event and why it was not used.

**Services that write no version.** Once a deploy of a service is reported, by webhook or by API, new lines and traces of that service without a version get the version and commit of the last reported deploy. A version that the service writes itself always wins. Two limits:

- The names must match: the service, and the environment unless the deploy has none.
- The report arrives when the pipeline ends. Lines written between the start of the new version and that moment still carry the previous version. To be exact, let the service write its version.

## Working on an error

An error under **Patterns** has comments, a timeline and the affected versions, services, hosts, users and sessions. A person you mention in a comment gets a notice under the bell. Users and sessions are counted from the usual fields, such as `UserId` and `SessionId`.

Errors with the same cause can be merged: select them in the list. They become one line with one state and one person, and can be split again.

## Shared links

**Share** on a log line or an incident creates a link that opens without signing in. It shows a copy of that moment, not the live data, and works for the chosen number of days.

- The copy has what the person who shares it can see, with masked values still masked. A shared incident has no source code and no repository addresses; a shared log line has its stack trace as shown.
- Links can be deleted under **Settings → Shared links**. An administrator sees all of them there, sets the longest time, and can switch sharing off; existing links then stop working.
- Sharing is off until an administrator switches it on under Settings → Shared links. Creating links needs the permission "Share by link". The role Member has it; remove it there if only some people should share.
- Search engines are told not to list the pages. If nobody outside should reach them, block `/s/` in your reverse proxy.

## Settings as code

**Settings → Settings file** exports projects, notification channels, roles, processing rules, alert rules, uptime checks, objectives, reports, dashboards, shared searches and retention as one JSON file. Keep it in version control and apply it to the same server or another one.

- **No secrets.** Passwords, tokens and the addresses, headers and bodies of webhooks are replaced by placeholders such as `${channel.ops.secret}`; the list is under `placeholders`. A placeholder of an existing entry keeps the stored value. For a new entry you give the value when you import.
- **Compare first.** Choosing a file shows what would be added, changed and removed. Nothing is written until you apply it, and one wrong entry stops the whole file.
- **Removing is a switch.** Without it, entries that are missing from the file stay. With it, they are removed, but only in the sections the file contains.
- An entry is recognised by its `id`. Choose your own for new ones: letters, digits, `-` and `_`, at most 40.
- Users, sign-on providers, API keys, private searches, trackers, jobs that report by themselves (heartbeats) and uptime checks that send a password, headers or a body are not part of the file.

For CI, create a **settings key** on the same page. It opens only this file, but it can change roles: keep it like an administrator password.

```bash
export RINGPINE_URL=https://logs.example.com RINGPINE_SETTINGS_KEY=…
node tools/ringpine.mjs settings export --out settings.json
node tools/ringpine.mjs settings diff --file settings.json      # exit code 3 when something would change
RINGPINE_SECRET_CHANNEL_OPS_SECRET=… node tools/ringpine.mjs settings import --file settings.json
```

Without the tool, send `POST /api/settings/file` with `{ "file": …, "secrets": { "channel.ops.secret": "…" }, "remove": false, "apply": false }`. The answer has a `stamp`; send it back as `seen` together with `"apply": true`, and the file is applied only if nothing changed in between.

## Command line

[tools/ringpine.mjs](../tools/ringpine.mjs) is one file without dependencies and needs Node 20 or newer. Copy it where you need it.

```bash
export RINGPINE_URL=https://logs.example.com RINGPINE_KEY=…     # an API key with the scope "read"
node ringpine.mjs search 'level = error' --from 1h
node ringpine.mjs tail 'service = "checkout"'
node ringpine.mjs incident --service checkout --from 30m
node ringpine.mjs deploy --service checkout --version 1.4.2     # an ingest key is enough
node ringpine.mjs export 'level = error' --from 7d --format csv --out errors.csv
```

`--json` prints the raw answer, `--help` lists everything. The API behind it is described in [api.md](api.md).

## Monitoring the server

Set `METRICS_TOKEN` (outside Compose `RINGPINE_METRICS_TOKEN`) to a long random text and `/metrics` answers in the Prometheus text format to requests with that token. `RINGPINE_METRICS=true` without a token opens it to everyone who can reach the port; do that only in a closed network. It is off otherwise.

```yaml
scrape_configs:
  - job_name: ringpine
    metrics_path: /metrics
    authorization:
      credentials_file: /etc/prometheus/ringpine-token
    static_configs:
      - targets: ["logs-1:8080", "logs-2:8080"]
```

The counters belong to one copy of the server and start at zero when it starts, so list every copy, not the load balancer. Useful ones to watch:

| Metric | Watch for |
|---|---|
| `ringpine_rejected_total` | rises: lines are refused; `reason` says why |
| `ringpine_queue_bytes` | keeps growing: the database cannot keep up. The limit is `ringpine_queue_limit_bytes` |
| `ringpine_queue_accepting` | 0: new lines are refused |
| `ringpine_database_up` | 0: the database does not answer; lines wait on disk |
| `ringpine_queue_flush_seconds`, `ringpine_insert_seconds`, `ringpine_query_seconds` | slow disk, slow inserts, slow queries |

### After a sudden power loss

A line the server has answered with 200 is on the disk, in the queue or in the database, so it is still there when the machine comes back. In older versions the newest lines could be lost, and in the worst case the database did not open its tables again. The server then keeps writing "Database is not reachable", and the database log says "Suspiciously many broken parts". Upgrading alone does not repair that. To open it:

1. Copy the database volume first.
2. Save this as `recover.xml` and mount it into `/etc/clickhouse-server/config.d/` of the database, then recreate the database container:

   ```xml
   <clickhouse><merge_tree><max_suspicious_broken_parts>100000</max_suspicious_broken_parts></merge_tree></clickhouse>
   ```

3. When Ringpine answers again, remove the file and recreate the container once more.

Damaged parts are set aside in the `detached` folder of their table; everything else is readable. What was in them is lost. That can include recent changes to users and settings, so check those.

## Connecting applications by signing in

Claude and other MCP clients can connect with OAuth instead of a key. The address is `https://your-address/mcp`. Set the public address under **Settings → General** first; behind a proxy it is what the client compares its address with.

- You choose on the page that opens: **Only look** reads the logs, errors, traces and metrics you can see. **Manage** works in your name like a control key. Neither has more rights than you.
- The tokens work only for `/mcp`. An access token lasts an hour and is renewed by the application. A connection that is not used for 90 days ends.
- **Profile → Connected applications** lists them and disconnects them at once. Changing your password, signing out everywhere or a disabled account ends them too.
- Clients that run in a cloud, such as Claude on the web, reach your server from their own network. If you limit sign-in to certain networks, allow theirs or use a client on your own computer.
- The name on the page is what the application says about itself. The return address is checked, so go by that.

## Sign-in rules

**Settings → Security policy** applies to people, not to API keys. Changing these rules also needs the permission to manage users; sending the activity log to a new address needs the permission to read it.

- **Second step:** optional, required for everyone, or for chosen roles. A code from an authenticator app and a passkey both count. Whoever has none can only set one up at the next visit. Accounts that sign in only through a provider are not affected; ask for the second step there.
- **Passwords and sessions:** shortest password (10 to 128 characters) for new passwords, and how long a sign-in lasts (up to 14 days). A shorter time also ends older sessions.
- **Allowed networks:** only people from these networks can sign in and use the interface. You cannot save a list without your own address. Behind a reverse proxy set `TRUST_PROXY=on` first, otherwise the server sees the address of the proxy.
- **Locked out anyway?** Start the server with `POLICY_OFF=true` (outside Compose `RINGPINE_POLICY_OFF`). The second step and the networks are then not checked. Fix the policy and remove the variable.

**Passkeys** are added under **Profile**. A passkey replaces the password and the second step, and the device always asks for a fingerprint, face or PIN. They need https and a host name (or `localhost`); an IP address does not work. The server address under **Settings → General** decides for which name they are made: if you change it, people have to add their passkeys again. An administrator can remove the passkeys of someone who lost a device under **Users**.

**Activity log:** download it under **Settings → Activity**, or send new entries to a webhook, for example of a SIEM, under **Security policy**. The body is `{ "type": "activity", "entries": [ … ] }`. With a signing key it carries `X-Ringpine-Timestamp` and `X-Ringpine-Signature` like the alert webhook. Entries are sent again until the receiver answers with 2xx, so one can arrive twice.

### Encrypted SAML assertions

Nothing has to be switched on. The metadata of the server (**Settings → Single sign-on**, *Entity ID*) carries a certificate for encryption, and a provider that reads it can encrypt. If yours wants the certificate as a file, download it from the address under *Encryption certificate* in the same form.

- Accepted: AES-128 and AES-256, GCM or CBC, with the key wrapped by RSA-OAEP. RSA 1.5 is refused.
- Encryption does not replace the signature: the assertion or the response around it must still be signed by the provider.
- The private key is made the first time it is needed, is kept in the database like the other secrets (encrypted when `RINGPINE_SECRET_KEY` is set) and is never shown. If you change `RINGPINE_SECRET_KEY`, a new key is made and the provider needs the new certificate.
- A provider that was set up before this version has no certificate and goes on sending unencrypted assertions until it reads the metadata again.

## User directory (SCIM)

With SCIM 2.0 a directory creates, changes and switches off accounts here. Connect it under **Settings → User directory**; the page gives the address (`https://logs.example.com/scim/v2`) and a token that is shown once. The address must be reachable from the directory.

- **Entra ID:** Enterprise application → Provisioning → Automatic. Tenant URL is the address, Secret Token the token. Map `externalId` to `objectId`.
- **Okta:** App integration → Provisioning → SCIM. Unique identifier field `userName`, authentication HTTP Header with the token. Turn on creating, updating and deactivating users, and Push Groups.

What to know:

- Groups give roles through the lines in **Settings → User directory**. Someone in no matching group gets the default role, or none.
- An account that is switched off in the directory loses its open sessions at once. A deleted one is removed.
- The directory sees and changes only accounts it created. If you choose the sign-on provider of the same directory, accounts that came through it are taken over as well. The first account is never touched.
- When a directory is disconnected, its accounts stay and are managed by hand.

## Upgrade

Make a backup, then `docker compose pull && docker compose up -d` (or `helm upgrade`). Tables are changed at the start; this takes seconds. Lines sent meanwhile are retried by the client libraries.

**From 0.10 to 0.11:** the search index is rebuilt once in the background. Searches stay right meanwhile but take longer. With cold storage, old data is read once. Going back to 0.10 or older after that is not advised: those versions no longer find words that contain digits.

**From 0.2 to 0.3:** everyone has to sign in once more.
