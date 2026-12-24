# Without MCP

Both ways need a reading key in the environment. Do not print it.

## Command line

[tools/ringpine.mjs](https://github.com/Milvasoft/ringpine/blob/master/tools/ringpine.mjs) is one file without dependencies for Node.js 20 or newer.

```bash
export RINGPINE_URL=https://logs.example.com RINGPINE_KEY=…
node ringpine.mjs incident --service checkout --from 30m
node ringpine.mjs search 'level = error' --from 1h
node ringpine.mjs tail 'service = checkout'
node ringpine.mjs export 'level = error' --from 7d --format csv --out errors.csv
```

`--json` prints the raw answer, `--help` lists everything.

## HTTP

```bash
curl -G "$RINGPINE_URL/api/incident" -H "Authorization: Bearer $RINGPINE_KEY" -d service=checkout -d from=2h
curl -G "$RINGPINE_URL/api/search" -H "Authorization: Bearer $RINGPINE_KEY" \
  --data-urlencode 'query=level = error' -d from=1h -d limit=50
```

| Call | Gives |
|---|---|
| `/api/incident?from=&service=&version=` | What went wrong, in short |
| `/api/patterns?service=&from=&to=` | Error patterns |
| `/api/search?query=&from=&to=&limit=&cursor=` | Lines, newest first |
| `/api/group?field=&query=&from=&to=` | The most frequent values of a field |
| `/api/histogram?query=&from=&to=&buckets=` | Counts over time |
| `/api/logs/{id}`, `/api/logs/{id}/context?each=25` | One line; the lines around it |
| `/api/traces?service=&errors=&minMs=`, `/api/traces/{id}/spans` | Traces |

`partial: true` means that only a part of the time range was searched. 422 means the query was too heavy: choose a shorter time or add a service. The full description is at `/api/openapi.json` on the server.
