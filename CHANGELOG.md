# Changes to the server

The client libraries have their own versions; see [sdks](sdks).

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
