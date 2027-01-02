# Changes to the server

The client libraries have their own versions; see [sdks](sdks).

## 0.15.0

- New sign-in screen: a pine forest made of log lines. It answers as you type, and on sign-in the camera looks down on the tree, its lines close into rings and the panel opens through them. It stands still when your system asks for less motion, and draws less on slower devices.
- The simple sign-in screen is redrawn too. Choose between the two under **Settings → General → Sign-in screen**. Both show a password on request and say when Caps Lock is on.
- Added to the home screen of a phone or tablet, the interface opens as an app, in portrait and landscape, and the system bars take the colour of your theme instead of white. If you added it before, remove it and add it again. After you change the theme, the bars of an added app can take a day or more to follow; adding it again does it at once.
- On tablets: notifications and your account stay visible at the bottom of the menu on low screens, menu rows are larger for fingers, and the mark of the open page under **Settings** sits in its place in portrait.

## 0.14.0

- SAML: encrypted assertions are accepted. The server makes its own key for this, and its metadata carries the certificate. [How](docs/operations.md#encrypted-saml-assertions)
- After an upgrade the browser shows the new interface at once. Before, it could keep opening the old one for a while.
- Servers with a wrong clock are found and named: the incident page, the text for an AI agent and the Servers page say which clock is ahead or behind and by how much. [How](docs/operations.md#servers-with-a-wrong-clock).
- Database cluster with two replicas: a line now counts as written when both have it, so losing one server no longer loses the newest lines. When one replica is down or late, writing goes on with the other, and **System** says so. [What to know](docs/operations.md#database-cluster).
- The compose files and the chart start ClickHouse 26.12. It opens the files of 26.8 as they are; back up first, as before every database upgrade.

## 0.13.1

- The logo is drawn in motion while the interface opens and while a whole page loads. Short waits do not show it, and it stays still when your system asks for less motion.
- Clicking a line under **Around this line** opens its details.
- When the server cannot be reached, the message stays on the screen between retries.

## 0.13.0

- MCP: Claude and other clients connect by signing in (OAuth), without a key. Enter `https://your-address/mcp` as a custom connector, sign in, and choose whether it may only look or also manage. Connected applications are listed in your profile and can be disconnected there. [How](docs/operations.md#connecting-applications-by-signing-in).

## 0.12.4

- Storage: data the server has accepted now survives a sudden power loss of the database machine. Before, up to the last 30 seconds could be lost. Existing tables get the setting on the next start. A database that no longer opens after a power loss: [how to recover](docs/operations.md#after-a-sudden-power-loss).
- Database: ClickHouse's own trace table is turned off; it had no time limit. This needs the new `deploy/clickhouse.xml`.

## 0.12.3

- Notifications: mark all as read and clear all. Clearing empties only your own list; the alert history stays. Opening the bell no longer marks everything as read, opening a notification marks that one.

## 0.12.2

- Deploys: a pipeline that only builds (CI next to a CD) or publishes packages is no longer suggested as a deploy.
- Code: the repository of a service that was linked through a Git account can be changed. The form had locked it.
- Retention: a size limit for traces alone. The project with the most traces loses its oldest day first, ordinary traces before slow and failed ones; logs and metrics are not touched.
- Traces: the API says when a trace has more steps than it returned and gives up to 5,000, the list takes `maxMs` and up to 1,000 rows. The trace page tells when a long trace is cut.

## 0.12.1

- Git accounts: suggestions tell a front end, an API and a worker apart. General words in a project's name (`ShopApp`) and environment or number in a service's name (`shop-worker-test-01`) no longer mislead them.
- PromQL: `sum`, `count`, `avg`, `min`, `max` and `present_over_time` over long ranges are added up in the database instead of reading every sample. Questions about 30 days answer faster and no longer reach the 10 million sample limit.
- Metrics: a request with an `X-Batch-Id` is written once, even when it is sent again after a restart.

## 0.12.0

- **Git accounts**: connect an Azure DevOps organization, a GitHub organization, a GitLab group or a Bitbucket workspace once, with one read-only token. All its repositories come along; services are matched with them by the commit they run or by name, and you confirm the list in one go. A new token is entered in one place. [How](docs/operations.md#all-repositories-with-one-token)
- **Deploys without a webhook**: choose which pipelines of a connected account deploy which services. Their successful runs are recorded within a few minutes.

## 0.11.1

- Logs: **Exclude** in the filter list, on each field of a line and on the line itself (lines like this one, its service, its level). What is excluded shows above the list; one click brings it back.

## 0.11.0

- **PromQL**: the Prometheus query API under `/api/v1`, so Grafana can use Ringpine as a Prometheus data source. It covers all metrics, also those from OpenTelemetry. [How](docs/operations.md#prometheus-and-promql)
- Metrics in the Prometheus formats are accepted: remote write and text.
- **Keep a selection of traces**: failed and slow traces always stay, of the rest only a share. Request counts stay exact. Off until you add a rule.
- **Share space between projects**: when the size limit is reached, the project that uses the most space loses its oldest data first. A project can also have its own limit.
- A send key can write to several projects; a field of the line or a header chooses. Several projects can be read in one call.
- New call `/api/groups`: lines counted by several fields, with the first and last line of each group. Times of lines are kept to the nanosecond.
- New limits: size of logs alone, and metric series a day for each project.
- Fixed: a search with `~` or `*` for text with a backslash could miss lines. Two harmless texts are no longer masked: token numbers of language models and a field name after an empty password.
- Logs take less space: in our measurement with mixed lines 41.6 bytes a line instead of 55.7. Words with digits, such as ids, moved to a much smaller index. Searching for one takes a few milliseconds longer than before.
- The index is rebuilt once in the background after the upgrade. Searches stay right meanwhile but take longer. **After the upgrade, 0.10 and older no longer find words that contain digits**, so make a backup first.

## 0.10.0

- The text indexes are compressed. The gain depends on the lines: a few percent of the disk at best, nothing when most words are unique numbers and ids. Existing installations switch by themselves; lines already written shrink when the database merges them.
- A search that finds nothing takes fewer steps.
- While nobody reads logs and few lines arrive, lines are written every five seconds instead of every second, so the database works less. `RINGPINE_FLUSH_QUIET_MS` changes it.
- New settings for a small machine, about 400 MB of memory: `deploy/compose.small.yml`, and `examples/small.yaml` in the Helm chart.

## 0.9.0

- **Diagnose** on an error, a log line, a trace and the Incident page: AI combines logs, the failing request, calls between services, CPU, memory and disk of the servers, uptime checks, alerts, deploys, metrics and the source code. It answers with the cause, the evidence in order of time, what to do now and later, and a code fix as a patch. It replaces "Explain with AI" in the interface; `POST /api/ai/explain` stays.
- Ringpine can read the code of a linked repository on GitHub, GitLab, Bitbucket and Azure DevOps with a read-only token. Reading by AI is off until you switch it on for a repository. Nothing is ever written to it, and files that usually hold secrets are not read.
- New MCP tools: `get_full_evidence`, `find_code_files`, `read_code`, `read_commit` and `code_history`. The four that read code need a control key.
- The daily quota of a key no longer opens for a moment while usage is being saved.

## 0.8.2

- Apps: a session that crashed stays crashed when the app reports the same session as closed after a restart, as Android apps do. The crash-free rate was too high.

## 0.8.1

- Lines read by the agent keep the service name that the application writes itself. Since 0.6.1 the name of the container's Compose service replaced it.

## 0.8.0

- Apps that use a Sentry SDK can send to Ringpine; only the DSN changes. Errors, crashes, breadcrumbs, devices, logs, traces and sessions are stored. `sentry-cli` uploads source maps, dSYM files, native libraries and ProGuard mappings, and stack traces of iOS and Android show function, file and line.
- New page **Apps**: crash-free sessions and users, crashes and versions of mobile and web apps.
- An error shows the steps that led to it and the device it happened on.
- AI agents can control the whole server: new MCP tools `get_overview`, `find_calls`, `call_read`, `call_change` and `call_delete` reach everything the API can do. Changing needs a new kind of key, **Control**, which acts in the name of the person who made it.
- A deleted notification channel no longer stays on uptime checks, heartbeats, SLOs and reports, where it looked as if somebody would be told.
- The API description shows the right fields for calls that shared a schema name.

## 0.7.0

- Azure DevOps can report deploys: one service hook for all pipelines of a project, with a list of which pipeline deploys which services.
- Lines and traces without a version get the version and commit of the last deploy reported for their service, so "what broke since the deploy" works without changing the application.

## 0.6.2

- Logs: a second click on a value in the filter list removes it from the search instead of adding it again. Active values are marked.
- Traces: requests that a library names only `GET` or `POST` show where they go (`POST api.example.com`) or which path was asked for (`GET /orders/{id}`). Requests to addresses that do not exist are grouped as `GET (no route)`.

## 0.6.1

- A name inside a message, such as `[{ServiceName}] Started` or `http://{Host}/`, is no longer taken for the application or the machine that wrote the line. On OpenTelemetry logs the resource decides.
- Fields without a value leave their place in the message empty instead of showing `{PathBase}`.
- `environment` in lower case is understood as the environment.

## 0.6.0

- Uptime has a new list: a strip of results, availability and response time for each check over 24 hours to 90 days, checks that are down first, groups by tag or service, search and filters. A check shows its outages with their reason and can be copied.
- Lines from Seq clients that name the application `AppName` or `ApplicationName` get it as their service instead of "unknown". `service_name` and `deployment_environment` are understood too.

## 0.5.0

- Alert channels for Crewhall and Notifike. Notifike sends e-mail, SMS, mobile push and WhatsApp.
- A webhook can send your own text and headers to any service, with ready bodies for Gotify, Pushover, Rocket.Chat, Webex, Feishu (Lark), DingTalk and WeCom.
- Channels of a project: whoever manages the alerts of a project can add them without the settings permission. They cannot reach private addresses.

## 0.4.0

- Alert channels for PagerDuty, Discord, Mattermost and ntfy.
- Create an issue in GitHub, GitLab, Jira or Azure DevOps from an error, and resolve the error when the issue is closed.
- Maintenance windows, once or weekly: alerts are recorded but not sent.
- Alerts that nobody acknowledges in time go to a second channel. Acknowledge in the interface or with a link in the message.
- Daily and weekly reports by e-mail or in a channel.
- Monitors: scheduled jobs that report in by calling a secret address, with an alert when one fails, runs too long or does not run.
- Uptime checks for websites, APIs, WebSocket, TCP ports, ping, DNS records, PostgreSQL, MySQL, SQL Server, Redis, MongoDB and RabbitMQ, with response time, availability and a warning before a certificate expires.
- Import of an Uptime Kuma backup. Tags for monitors, and pause and resume.
- Status pages that anyone can read without signing in: state and history of your services, incidents, planned maintenance, own domain, optional password, e-mail subscription, Atom feed, badges and JSON. Off until an administrator switches them on.
- Targets (SLO) for the share of good or fast requests of a service, the remaining error budget, and an alert when it is used up too fast.
- Alert rules for unusual values: the count or duration compared with the same hours of earlier days, with a preview of when it would have fired.
- Servers: CPU, memory, disks, network, temperature, GPU and containers of your machines, sent by a small agent or an OpenTelemetry Collector. A click on a chart opens the logs of that server in that minute.
- Alerts when a server is down, a disk, memory or CPU passes a limit, or a container stops or keeps restarting; one alert per server.
- Log lines, incidents and the text for an AI agent name the state of the server when it was unusual at that time.
- Processing rules: extract fields from messages, drop or sample lines, change fields, hide more values, and count lines into a metric while they arrive. Each rule can be tried on recent lines before it is saved.
- Service map: who calls whom, with databases, queues and outside services, request rate, errors and p95.
- Metrics page: search every metric, split and filter it, put it on a dashboard or make an alert from it.
- A page for each operation: rate, errors, spread of durations, slowest and failed requests, before and after a deploy.
- Compare: what errors, slow requests or a search of your own have in common compared with the rest.
- Logs: extra columns, compact or full-text rows, jump to a time.
- Dashboards: text, a service and environment choice for all charts, full screen, duplicate.
- More inputs: syslog over UDP, TCP and TLS, Splunk HTTP Event Collector, Fluentd and Fluent Bit "forward", AWS Data Firehose with CloudWatch Logs, and JSON with any field names. Syslog and forward are off until you set their port.
- AI with a provider of your choice: Anthropic, or any OpenAI-compatible server such as OpenAI, Azure OpenAI, Ollama, vLLM or LM Studio. Daily limits, and calls and tokens per day. The AI page moved from Connect to Settings.
- Ask AI: questions about the logs in your own words, with the steps taken and links to the lines, traces and patterns behind the answer.
- Describe a search in a sentence; the query is checked and shown before it runs.
- Optional short AI explanation in alerts about new errors.
- Settings as code: export and import projects, channels, roles, rules, dashboards, searches, retention and more as one JSON file, with a comparison before anything is written.
- Source maps: upload them from CI, and errors of minified JavaScript show the original file, line, function and code.
- Links to code: lines of a stack trace open in GitHub, GitLab, Bitbucket, Azure DevOps or an address of your own, at the deployed commit.
- Error page: comments with mentions, a timeline, affected versions, services, hosts, users and sessions, and merging errors that have the same cause.
- Deploys from GitHub and GitLab webhooks, without a step in CI. For an error that is new after a deploy, the commits that changed the failing files are listed first.
- Share one log line or incident with a read-only link that expires. Off until an administrator switches it on.
- Passkeys for accounts with a password.
- User directory: Entra ID, Okta and others create, change and switch off accounts through SCIM 2.0.
- Security policy: required second step, shortest password, session lifetime and allowed networks. The activity log can be downloaded and sent to a webhook.
- API description at `/api/openapi.json` and in [docs/api.md](docs/api.md), a command line tool, and `/metrics` for Prometheus (off until you set a token).

**Fixed**

- Database cluster: a replica that lost its disk could be used again before its repair was complete. Lines written there were stored but missing from charts and counts.
- A backup or restore says "done" only after it has cleaned up, and a restore finishes even if the database stumbles after the tables are swapped.
- Errors that the database reports late are shown with their reason.

## 0.3.0

After the upgrade everyone has to sign in once more. Tables are changed at the first start, which takes seconds. Make a copy of the volumes, or a backup, before you upgrade.

**New**
- Projects: keys, lines and members belong to a project. A key can have a limit per minute and per day.
- Issues: give an error to someone, mute it, mark it resolved. It opens again when it returns in a later version.
- Traces, dashboards, and alerts on metrics and durations.
- Saved searches, and download of search results as CSV or NDJSON.
- Retention by project, service and level, limits by size and disk use, and deletion of the lines that match a search.
- Backups on a schedule to S3 or a folder, and restore.
- Cold storage: old days on S3, still searchable.
- Input from Elasticsearch, Loki and GELF senders.
- SAML sign-in, and a list of your open sessions.
- Chinese and French.
- A database cluster with replicas and shards.
- A ready image, `ghcr.io/milvasoft/ringpine`, and a Helm chart.

## 0.2.0

Users, roles, single sign-on (OpenID Connect, LDAP), two-step sign-in, alert rules, notification channels, activity log.

## 0.1.0

Collection, search, patterns, masking, deploys, the incident packet and the MCP server.
