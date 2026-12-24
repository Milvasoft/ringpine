# Query language

The same language works on the Logs page, in alerts, in the MCP tools and in the API.

| Write | Finds |
|---|---|
| `timeout` | the word in message, exception or an attribute value |
| `"connection reset"` | the words in this order |
| `time*` | text that contains `time`; slower than a whole word |
| `level = error` | exactly this level |
| `level >= warn` | this level and above: trace, debug, info, warn, error, fatal |
| `service = checkout` | equal; `!=` for not equal |
| `path = /api/*` | `*` stands for any text |
| `path like '%health%'` | `%` any text, `_` one character, any case; quotes are required |
| `message ~ refused` | contains, any case |
| `StatusCode >= 500` | number comparison on an attribute |
| `service in (checkout, payment)` | one of these |
| `has(OrderId)` | the field is there; `not has(OrderId)` for missing |

Combine with `and`, `or`, `not` and parentheses. `and` binds tighter than `or`. Conditions next to each other mean `and`.

## Fields

`level`, `service`, `project`, `env`, `host`, `version`, `commit`, `message`, `template`, `trace_id`, `span_id`, `exception`, `exception_type`, `file`, `line`, `function`, `pattern` (its id), `id`, `duration_ms`. Any other name is an attribute. Attribute names are case-sensitive: `OrderId` is not `orderid`.

## Careful

- Whole words are fast because they are indexed. `time*`, `like` and `~` read more: add a service and a short time.
- Searching for part of a word finds nothing: `connect` does not find `connection`. Use `connect*`.
- A bare word ignores case in message and exception, but not in attribute values.
- Quote values with spaces, brackets or commas: `exception_type = "System.TimeoutException"` works with or without quotes, `user = "Ada L."` needs them.
- `!=` on an attribute also finds lines that do not have it. Add `has(Field)` when that matters.
- Time is not part of the query. Use `from` and `to`: `15m`, `2h`, `7d`, or UTC like `2026-01-31T10:00:00Z`.
- An error names the position in the query where it went wrong.
