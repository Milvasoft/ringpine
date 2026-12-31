# Measurements

Dates: 22 and 23 December 2026. Everything was measured on one development computer. It was busy with other work (processor close to 100%, little free memory), so read the speeds as a **lower bound**. Nothing was measured on a dedicated server.

## 1. How many tokens an AI agent uses

**Question:** With the incident packet and our tools, can an AI agent find the cause of an incident with fewer tokens than with raw log search, and without losing accuracy?

**Method:** Each scenario produces 8 hours of synthetic logs, about 76 thousand lines; the incident starts in the last hour. The model is `claude-sonnet-5-6` at medium effort, with 3 runs per scenario and arm. An answer counts as correct only if it names both the failing service and the root cause. In control scenarios without an incident it has to say "no incident". The token count is the sum of all input and output, including what is read from the cache. Code: [bench/TokenBench](../bench/TokenBench), raw results: [results](../bench/TokenBench/results).

| Arm | What the model sees |
|---|---|
| A | Only a raw log search tool (what common log MCP servers offer) |
| T | The last 200 lines, no tools |
| C | Only the incident packet, no tools |
| D | The MCP tools of the product: the incident packet and tools to look further |

### Blind test: the main result

The four scenarios were written by a separate agent that did not see the code of the packet. The packet was not changed after the result was known.

| Arm | Correct | Sure but wrong | Average tokens | Tokens per correct answer | Turns | List price |
|---|---|---|---|---|---|---|
| A, raw search | 11/12 | 0 | 322,429 | 351,741 | 21.3 | $0.366 |
| **D, product** | **11/12** | **0** | **42,082** | **45,907** | **10.3** | **$0.065** |
| C, packet only | 9/12 | 0 | 4,277 | 5,702 | 1 | $0.026 |

The product used **7.7 times fewer tokens** with the same accuracy. The goal was 5 times. The difference in money is smaller, 5.6 times, because most tokens of the raw search are cheap cache reads.

Wrong answers:
- Clock drift of a server (`skew`): the packet shows the symptom but not which server's clock is ahead. C missed it three times, D once. Newer versions name the server in the packet, with the direction and size of the error; these numbers were measured before that.
- Price file (`import`): A blamed an unrelated deploy once.

### Development scenarios

The packet was improved while looking at these scenarios, so the last row is a regression test, not an exam.

Each cell shows correct answers and average tokens.

| Round | Scenarios | A | T | C | D |
|---|---|---|---|---|---|
| First packet | 10 | 29/30 · 397,805 | 28/30 · 13,460 | 23/30 · 7,234 | 30/30 · 48,766 |
| Second packet, four scenarios not seen until then | 4 | 12/12 · 408,949 | 0/12 · 12,466 | 9/12 · 3,931 | 11/12 · 39,632 |
| Final packet | 14 | not measured again | not measured again | 42/42 · 3,836 | 42/42 · 25,482 |

- With the first packet, C gave a sure but wrong answer six times. Missing were: that the error was concentrated on one server, the line of a job that had stopped, and the effect of more traffic. All three were added to the packet.
- In the second round a "job that stopped silently" was missed: it had stopped in the middle of the window, so its count was not zero. The final packet works out how many more times a line should have arrived since it was last seen.
- "The last 200 lines" (T) is cheap and often enough while the error is still happening. It cannot show when it started, what changed, or a job that stopped.

### Limits

- The logs are synthetic. It was not tried on the logs of a real company.
- Only one model was tried. With 12 answers per arm, a difference of one answer means nothing; "the same accuracy" holds for this sample size.
- Prices were calculated from the list price of the model.

## 2. Load

The load generator numbers every line and compares them with the lines in the database at the end. Code: [bench/LoadTest](../bench/LoadTest).

| Run | Speed | Response time | Lost | Duplicate |
|---|---|---|---|---|
| 3 million lines, 8 connections | 254 thousand lines/s | median 24 ms | 0 | 0 |
| 6 million lines, 64 connections, inside the Docker network | 81 thousand lines/s | median 688 ms | 0 | 0 |
| 1 million lines at a steady 20 thousand lines/s | 20 thousand lines/s | median 124 ms, 99% under 622 ms | 0 | 0 |

The difference between the first two rows comes from the conditions, not from the product: in the second, the load generator, the server and the database shared the same small Docker machine. The response is sent after the lines are on disk. Disk use is about 57 bytes per line (13 million lines take 745 MB).

**Queries** on 10 million lines: the median of most searches, filters, charts, services and patterns is under half a second. The slowest are a chart that compares an attribute (1.3 s) and the incident packet (1.2 s). The times stayed similar while 20 thousand lines per second were being written.

## 3. What happens when something breaks

`bench/LoadTest/chaos.sh` breaks one part under load and then counts the lines.

| Scenario | Result |
|---|---|
| The database was stopped under load, then started | 0 lost, 0 duplicate |
| The server was killed with `kill -9` three times | 0 lost, 0 duplicate |
| The queue reached its limit (30 MB) | 323 requests got a 503 and tried again; 0 lost, 0 duplicate |
| The disk was really full (a 25 MB disk) | 374 requests got a 503 and tried again; 0 lost, 0 duplicate |

In the first attempt, killing the server produced 19 thousand duplicates in 500 thousand lines: the lines were on disk but the response could not be sent, so the client sent them again. The SDKs now give every batch an id (`X-Batch-Id`), and the server does not write the same id a second time within 10 minutes.

## 4. SDKs

`sdks/e2e/run.mjs`: every SDK sends 1,202 lines. The server is off at first, then answers 503, then works. The lines are counted through the API and MCP.

- Serilog, Microsoft.Extensions.Logging, NLog, Node, pino, winston, Python, Go, Java (Logback appender), Log4j2, PHP, Ruby, Rust: 13/13, each with 1,202/1,202 lines, with the error type and the line of code.
- Browser SDK: a log, an uncaught error and a rejected promise arrived from a page on another address.
- Wrong key, a server that never starts and a server that never answers: the application closed after 8.1 seconds at the latest and did not hang.
- Queue overflow: 10,500 of 15,000 lines arrived, and the loss of 4,500 was reported in one line with the right number.
- Clean installation: `tools/try-install.sh` installs the product from scratch, tries 13 SDKs, restarts it and removes it.
