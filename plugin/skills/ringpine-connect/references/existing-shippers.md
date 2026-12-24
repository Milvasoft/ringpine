# Keep the shipper, change the address

All of these use a sending key. `https://logs.example.com` stands for the Ringpine address.

| It sends to | Address | Key |
|---|---|---|
| Elasticsearch (Filebeat, Fluent Bit, Logstash, Vector) | `https://logs.example.com/elastic` | API key, bearer token, or the password of basic sign-in |
| Loki (Promtail, Alloy, Fluent Bit) | `https://logs.example.com/loki/api/v1/push` | bearer token or basic sign-in |
| Seq (Serilog.Sinks.Seq and other CLEF clients) | `https://logs.example.com` | as the Seq API key |
| Graylog, GELF over HTTP | `https://logs.example.com/gelf` | `X-Api-Key` |
| Splunk HTTP Event Collector | `https://logs.example.com` | `Authorization: Splunk KEY` |
| AWS Data Firehose, CloudWatch Logs | `https://logs.example.com/firehose` | access key |
| JSON with any field names | `https://logs.example.com/ingest/json` | `X-Api-Key` |

Syslog, GELF over UDP or TCP and Fluentd forward are off until the server sets a port (`RINGPINE_SYSLOG_PORT`, `RINGPINE_GELF_PORT`, `RINGPINE_FORWARD_PORT`). Syslog and GELF carry no key, so such a port belongs inside the user's own network only.

## Moving over

1. Send to both systems for a while if the shipper can, and compare the counts per service.
2. Check that service, level, version and exception arrive as such and not only as attributes.
3. Change saved searches and alerts, then stop sending to the old system. Do not delete its data; that is the user's decision.
