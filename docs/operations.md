# Running Ringpine

[Retention](#retention) · [Backups](#backups) · [Cold storage](#cold-storage) · [More than one server](#more-than-one-server) · [Database cluster](#database-cluster) · [Kubernetes](#kubernetes) · [Upgrade](#upgrade)

## Retention

**Settings → Retention** sets how long logs, metrics and traces are kept. Exceptions keep some lines longer or shorter: by project, service or level, for example errors for 90 days and debug lines for 3.

Two more limits delete the oldest days first: a total size, and how full the database disk may get. Patterns and their first-seen time stay longer than the lines (`RINGPINE_PATTERN_RETENTION_DAYS`, 400), so an old error is not reported as new.

An administrator can also delete the lines that match a search. The page shows how many there are first, and the deletion is recorded.

## Backups

A backup holds everything: logs, patterns, users, settings. It is made by the database itself while Ringpine runs. After a full backup, the next ones store only what is new.

To an S3 compatible store:

```bash
BACKUP_S3_URL=https://s3.example.com/bucket/folder
BACKUP_S3_KEY=…
BACKUP_S3_SECRET=…
docker compose up -d
```

or to a Docker volume or folder:

```bash
docker compose -f docker-compose.yml -f deploy/compose.backup-folder.yml up -d
```

Then set the schedule under **Settings → Backups**, or run one now. A failed backup is reported through the "trouble in the log server" rule.

**Restore** on the same page replaces the current data. New lines wait in the disk queue meanwhile and are written afterwards. The replaced data is kept until you delete it on that page.

On an empty server, before anyone has an account:

```bash
docker compose run --rm server --backups                # list
docker compose run --rm server --restore NAME           # restore one
```

`SECRET_KEY` is not in the backup. Keep it somewhere safe: without it the stored secrets (sign-on, SMTP, tokens) have to be entered again.

## Cold storage

Old days can move to an S3 compatible store. They stay searchable; searches there are slower.

```bash
COLD_S3_URL=https://s3.example.com/bucket/logs/
COLD_S3_KEY=…
COLD_S3_SECRET=…
docker compose -f docker-compose.yml -f deploy/compose.cold.yml up -d
```

Then choose after how many days under **Settings → Retention**. Once tables use the cold store, the database cannot start without this file, so keep it in every later `docker compose` command.

## More than one server

Servers share one database. Each keeps its own disk queue, so give each its own volume and the same `RINGPINE_SECRET_KEY`. Put a load balancer in front; no sticky sessions are needed.

`RINGPINE_ROLE` splits the work: `ingest` only takes lines, `query` only serves the interface, the API and the alerts, `all` (the default) does both.

## Database cluster

Replicas hold the same lines: when one database server stops, another takes over and nothing is lost. Shards each hold a part of the lines: more shards take more lines and more disk.

```bash
docker compose -f docker-compose.yml -f deploy/compose.cluster.yml up -d
```

starts two shards with two replicas each and three keepers on one machine. This shows how it works; for real use put every database on its own machine. The parts are:

- `RINGPINE_CLICKHOUSE_URL` lists all database servers: `,` between replicas of the same shard, `;` between shards. `http://a1:8123,http://a2:8123;http://b1:8123,http://b2:8123`
- ClickHouse Keeper (or ZooKeeper), at least three of them. See [deploy/cluster/keeper.xml](../deploy/cluster/keeper.xml).
- [deploy/cluster/clickhouse.xml](../deploy/cluster/clickhouse.xml) on every database server. With more than one shard, `remote_servers` lists them in the same order as the address. If the cluster there is not called `ringpine`, set `RINGPINE_CLICKHOUSE_CLUSTER`.

Ringpine creates the replicated tables, chooses a healthy replica, and spreads lines over the shards. A line that was sent twice because an answer got lost is stored once.

What to know:

- With two replicas, a line is confirmed when one of them has it. If that server is destroyed in the next moment, before the other has copied it, the line is lost. With three or more replicas the majority has to have it.
- A database server that comes back with an empty disk gets its tables and lines again from its replica. No step is needed.
- **System** lists the database servers and their state. A server that is away for more than a minute is reported.
- **Moving from a single database:** make a backup, start with the cluster address, restore. The other direction works the same way. Adding a second address to a running single database is refused, because its tables are not replicated.
- A replica or a shard can be added to a cluster later: start the empty server, then add its address. A new shard gets its part of the new lines; old lines stay where they are until you restore a backup, which spreads everything evenly. Removing a shard removes its lines.

## Kubernetes

```bash
helm install ringpine oci://ghcr.io/milvasoft/charts/ringpine --namespace logs --create-namespace
```

or from a checkout, `helm install ringpine deploy/helm/ringpine`. The [values](../deploy/helm/ringpine/values.yaml) are commented; [examples/cluster.yaml](../deploy/helm/ringpine/examples/cluster.yaml) starts two shards with two replicas each, three keepers and two log servers.

The chart generates the admin password, the database password and the secret key once and keeps them on upgrades. Argo CD and other tools that only render the chart cannot keep them: create the secret yourself and set `existingSecret`.

`helm uninstall` leaves the volumes. Delete them yourself when you no longer need the logs.

Going from one database server to several needs a backup and a restore, as described above.

## Upgrade

Make a backup, then `docker compose pull && docker compose up -d` (or `helm upgrade`). Tables are changed at the start; this takes seconds. Lines sent meanwhile are retried by the client libraries.

**From 0.2 to 0.3:** everyone has to sign in once more.
