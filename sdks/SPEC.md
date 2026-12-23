# SDK behaviour

Every SDK does the same thing, so that switching languages brings no surprises. `sdks/e2e/run.mjs` checks these rules against a real server.

1. **The application never waits.** A log call only puts the event in a memory queue. Network work happens in the background.
2. **The queue is bounded:** 10,000 events. When it is full, new events are dropped and counted. After the next successful send (never after a refusal, which would loop) the SDK writes one warning log with the number that was dropped, so the loss is visible in the UI. This note does not count against the limit.
3. **Batches:** at most 500 events or about 1 MB, sent at the latest 2 seconds after the first event. Body: one JSON object per line, gzip.
4. **Request:** `POST {url}/ingest` with `X-Api-Key` and `X-Batch-Id`, a random id that stays the same while the same batch is retried.
5. **Answers:**
   - 2xx: the server has the batch on disk; it is removed from the queue.
   - 429, 408, 5xx or no connection: the same batch is retried, after 0.5 s doubling up to 30 s (`Retry-After` wins when present).
   - 413: the batch is halved and retried; a single event that is too large is dropped and counted.
   - Other 4xx: the batch cannot succeed; it is dropped, counted, and one line is written to standard error.
6. **Close** sends what is left, for at most 5 seconds.
7. **No loss, no doubles.** If the connection breaks after the server saved a batch but before the answer arrived, the SDK sends the batch again and the server recognises its id, also after a crash of the server. The server remembers ids for at least 10 minutes. A batch can still appear twice when it comes back later than that, when the retry reaches another server of a cluster, or when PHP takes it from its spool file.

## Event fields

| Field | Meaning |
|---|---|
| `@t` | time, ISO 8601 UTC |
| `@l` | level: trace, debug, info, warn, error, fatal |
| `@m` | rendered message |
| `@mt` | message template, when the language's logger has one. Lines with the same template form one pattern |
| `@x` | exception with stack trace, as the language prints it |
| `@tr`, `@sp` | trace and span id of the active OpenTelemetry span, when there is one |
| `service`, `env`, `version`, `commit`, `host` | where the line comes from |
| `logger` | logger or category name |
| anything else | attributes |

`env`, `version` and `commit` can also come from the environment variables `RINGPINE_ENV`, `RINGPINE_VERSION` and `RINGPINE_COMMIT`. A changed `version` is recorded as a deploy.
