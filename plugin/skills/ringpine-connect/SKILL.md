---
name: ringpine-connect
description: Connects an application to a Ringpine log server so that its logs, exceptions, traces, metrics and deploys arrive there. Use when the user wants to add Ringpine to a project, send logs or OpenTelemetry data to Ringpine, move an application from Seq, Loki, Elasticsearch, Graylog or Splunk to Ringpine, record deploys or upload source maps from CI, or finds that logs, traces or versions are missing in Ringpine.
license: Apache-2.0
---

# Connect an application to Ringpine

Ringpine groups errors into patterns and compares them between versions. That works only when lines carry a service name, a version and a message template, so connecting well matters more than connecting quickly.

## Before you change code

1. Find out what the project already uses: its logger, whether OpenTelemetry is set up, and how it reads settings.
2. You need the server address and a **sending key**. Keys are made in Ringpine under **Connect → New key**. Ask the user to create it and to put it where the project keeps its secrets.
   - Never write a key into source code, a committed file or the chat. Read it from the environment, for example `RINGPINE_URL` and `RINGPINE_KEY`. The SDKs do not read these two by themselves: pass them in code.
   - A sending key cannot read. For a browser, use a separate sending key, because every visitor can see it.
3. Choose one way for logs, not two. Two ways store every line twice.

| The project has | Use |
|---|---|
| A logger that an SDK supports | The SDK: [references/sdks.md](references/sdks.md) |
| A Sentry SDK (mobile, browser or server) | Keep it and change only its DSN: `https://SENDING_KEY@logs.example.com/1`. The [guide](https://github.com/Milvasoft/ringpine/blob/master/docs/operations.md) lists what is stored and how sentry-cli uploads source maps, dSYM and ProGuard files. Needs a server from 0.8.0 on |
| OpenTelemetry already exporting logs | Point its exporter at Ringpine: [references/opentelemetry.md](references/opentelemetry.md) |
| A shipper (Fluent Bit, Filebeat, Vector, Promtail, Logstash) or a Seq, Loki, Elasticsearch, Splunk or GELF client | Keep it and change only address and key: [references/existing-shippers.md](references/existing-shippers.md) |

Traces and metrics always come through OpenTelemetry. The SDKs send logs only.

## What every line should carry

- **service**: one fixed name per deployable, such as `checkout`. Use the same name for logs, traces, deploys and source maps. A different spelling shows up as a second service.
- **version**: the version or commit that is running. A new version is recorded as a deploy, and "what broke since the deploy" depends on it. Set `RINGPINE_VERSION`, `RINGPINE_ENV` and `RINGPINE_COMMIT` in the deployment; the SDKs read these three. In a container build, pass the commit as a build argument.
- **env**: `prod`, `test` and so on, spelled the same in every service.
- **message template**: `log.info('Order {OrderId} created', { OrderId })`, not a joined string. Lines with one template form one pattern, and `OrderId` becomes searchable.
- **the exception object** itself, not only its message, so the stack trace arrives.

Do not log passwords, tokens or card numbers. The server masks common secrets and personal data before storing, but that is a safety net.

Close or flush the logger when the process ends; the SDK guides say how. Without it the last lines, often the ones about a crash, are lost.

## Check that it works

Do not stop at "it compiles".

1. Send one line without the application. This tests address and key:

   ```bash
   curl -i "$RINGPINE_URL/ingest" -H "X-Api-Key: $RINGPINE_KEY" -d '{"@m":"Connection test","@l":"info","service":"connection-test"}'
   ```

   A 2xx answer means the line is on disk. 401 or 403: wrong key, or a reading key. 429: the key's limit is reached.
2. Start the application, cause one normal line and one handled error, then stop it cleanly.
3. Find both in Ringpine under **Logs** with `service = <name>`, or with the `search_logs` tool when Ringpine is connected as an MCP server. Check level, version, environment and stack trace.
4. With traces: open an error and check that it links to its trace.

If something is missing, see [references/troubleshooting.md](references/troubleshooting.md).

## Deploys and source maps in CI

Both are optional and need only a sending key. A changed `version` is already recorded as a deploy; reporting it from the pipeline adds the commit.

```bash
curl -f "$RINGPINE_URL/api/deploys" -H "X-Api-Key: $RINGPINE_KEY" -H "Content-Type: application/json" \
  -d "{\"service\":\"checkout\",\"version\":\"$VERSION\",\"commit\":\"$COMMIT\"}"
```

If the application writes a version, `version` must be exactly the same. If it writes none, a server from 0.7.0 on puts the reported version on its new lines. GitHub, GitLab and Azure DevOps can also report deploys by webhook, without a step in the pipeline: **Settings → Code and deploys → Deploy webhooks**.

For minified JavaScript, copy [tools/upload-sourcemaps.mjs](https://github.com/Milvasoft/ringpine/blob/master/tools/upload-sourcemaps.mjs) (one file, no dependencies) into the project and run it after the build, with the service and version of the log lines:

```bash
node tools/upload-sourcemaps.mjs dist --service shop-web --version "$VERSION" --delete
```

`--delete` removes the `.map` files from the output afterwards, so they are not published with the site.

## Finish

Tell the user which files changed, which settings each environment needs, and what you saw arrive in Ringpine. If you could not test against a server, say so.
