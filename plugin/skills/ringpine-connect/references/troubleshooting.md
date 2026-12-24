# Something does not arrive

Start with the `curl` line from the skill. If it succeeds, address and key are right and the problem is in the application.

| What you see | Look at |
|---|---|
| Nothing at all, no error | SDKs report problems on standard error, prefixed `[ringpine]`. Read the application's own output |
| 401 or 403 | Key missing, deleted, expired or a reading key. In containers, check that the variable reaches the process |
| 429 | The key's limit per minute or day. The SDK keeps trying; raise the limit or log less |
| `curl` works on the host, the container sends nothing | `localhost` inside a container is the container. Use the server's service name on the shared network |
| The last lines before a stop are missing | The logger is not closed: see the SDK guide |
| Lines arrive without a version | `RINGPINE_VERSION` is not set where the process runs, and no deploy with this service and environment was reported |
| One application appears as two services | Logs and traces use different names, or two loggers have their own |
| Every line appears twice | Two ways send the same logs, for example an SDK and OpenTelemetry logs |
| Every line is its own pattern | Messages are joined strings. Use templates with named values |
| The key is refused only for some services | The key was made for one service |
| Errors have no stack trace | Only `ex.Message` is logged. Pass the exception object |
| JavaScript errors show `a.js:2:4512` | No source maps for exactly this service and version |
| Logs without a trace link | No active OpenTelemetry span, or it starts after the logger is called |
