# API

The interface uses the same API you can use. The full description is generated from the running server as an OpenAPI 3.1 document at `/api/openapi.json`; it needs a sign-in or a key like every other address.

```bash
curl https://logs.example.com/api/openapi.json -H "Authorization: Bearer $KEY" -o openapi.json
```

## Keys

Create a key under **Connect** and send it as `Authorization: Bearer <key>` or `X-Api-Key: <key>`.

| Key | Can |
|---|---|
| Send | send logs, metrics and traces, record deploys |
| Read | read and export; optionally one project or service only |
| Control | everything its owner can do, in the owner's name. For [AI agents](../README.md#connect-an-ai-agent) and scripts. Only a signed-in person can create one; it cannot change passwords or sign-in methods, and it stops when the account is closed |
| Settings | read and write the [settings file](operations.md#settings-as-code), nothing else. Created under **Settings → Settings file** |

Keep keys out of web pages and repositories. A key can have an end date.

## Common to all calls

- `from` and `to` take a time (`2026-01-31T10:00:00Z`) or an age: `15m`, `2h`, `7d`. Times in answers are UTC.
- `project=<id>` limits a call to one project.
- `query` is the search language of the Logs page, for example `level = error and service = "checkout"`.
- Errors are `{ "error": "code" }` with a 4xx or 5xx status:

| Status | Meaning |
|---|---|
| 400 | A value is wrong. For a query, `position` says where |
| 401, 403 | No valid key; the key lacks a permission (`permission`) |
| 422 | The query needs too much time or memory: choose a shorter time |
| 429 | Too many attempts |
| 503 | The server is starting or the database does not answer |

## Read calls

| Call | Gives |
|---|---|
| `GET /api/search?query=&from=&to=&limit=&cursor=` | Lines, newest first |
| `GET /api/logs/{id}`, `GET /api/logs/{id}/context?each=25` | One line; the lines around it |
| `GET /api/tail?query=` | New lines as server-sent events |
| `GET /api/histogram?query=&from=&to=&buckets=` | Counts over time |
| `GET /api/group?field=&query=&from=&to=&limit=` | The most frequent values of a field |
| `GET /api/patterns?state=&service=&from=&to=` | Error patterns |
| `GET /api/services?from=&to=` | Services with their counts |
| `GET /api/traces?service=&errors=&minMs=`, `GET /api/traces/{id}/spans` | Traces |
| `GET /api/incident?from=&service=&version=&maxTokens=` | A short summary of what went wrong, also as text |
| `GET /api/export?format=ndjson&query=&from=&to=&limit=` | Lines as a file, `ndjson` or `csv` |

Search and take the following page:

```bash
curl -G https://logs.example.com/api/search -H "Authorization: Bearer $KEY" \
  --data-urlencode 'query=level = error' -d from=1h -d limit=100
```

```json
{ "rows": [ { "id": "…", "ts": "…", "level": "error", "service": "checkout", "message": "…" } ], "cursor": "…", "partial": false }
```

Send `cursor` back with the same query for the next page; there is none at the end. `partial: true` means that only a part of the time range was searched.

## Record a deploy

```bash
curl https://logs.example.com/api/deploys -H "X-Api-Key: $KEY" -H "Content-Type: application/json" \
  -d '{ "service": "checkout", "version": "1.4.2", "commit": "3f2c1ab" }'
```

Lines of that service that carry no version get this one from now on, unless `time` is more than six hours ago.

How to send logs is in the [README](../README.md#send-logs). For scripts there is a [command line tool](operations.md#command-line).
