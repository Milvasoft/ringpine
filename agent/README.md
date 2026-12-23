# ringpine-agent

One small program per server. It sends the measurements of the machine and its containers, and if you want their logs, to your Ringpine server. It replaces a metrics agent and a log shipper at once.

- **Machine:** CPU, load, memory, swap, disks, disk and network traffic, uptime, temperature, NVIDIA GPU.
- **Containers (Docker, Podman):** CPU, memory, network, uptime, restarts, state and health.
- **Logs:** output of containers, the systemd journal, and plain files. All off until you switch them on.

It opens no port and only makes connections to your server. If the server is away, data waits on disk and is sent later.

## Install

Create an ingest key first. **Servers → Add a server** in Ringpine does that and shows these commands filled in. Use a key without a fixed service name; otherwise everything arrives under that one name.

The key is not part of the commands. The agent asks for it, so it does not stay in the command history, the list of processes or the output of `docker inspect`.

### Docker

```bash
docker run --rm -it -v ringpine-agent:/var/lib/ringpine-agent ghcr.io/milvasoft/ringpine-agent key

docker run -d --name ringpine-agent --restart unless-stopped \
  --network host --pid host --cgroupns host \
  -v /:/host/root:ro,rslave -v /proc:/host/proc:ro -v /sys:/host/sys:ro \
  -v /var/run/docker.sock:/var/run/docker.sock:ro \
  -v ringpine-agent:/var/lib/ringpine-agent \
  -e RINGPINE_URL='https://logs.example.com' \
  -e RINGPINE_CONTAINER_LOGS=true \
  ghcr.io/milvasoft/ringpine-agent
```

The first line stores the key in the volume of the agent, readable only by its owner. Run it again to change the key, then restart the container. Without a terminal, pipe the key in (`-i` instead of `-it`), or mount a secret and name it in `RINGPINE_KEY_FILE`.

> **The Docker socket is as powerful as root.** Whoever can talk to it can start a container that owns the machine, and `:ro` on the mount does not change that: it protects the file, not what is said through it. The agent only sends GET requests, but if that is not enough for you, use [compose.example.yml](compose.example.yml). There a small proxy holds the socket and lets only read requests through, and the agent runs as an ordinary user. Reading is still sensitive: it shows the environment variables of your containers. Without the socket, leave its line out; you then get the machine but no containers.

```bash
export RINGPINE_URL=https://logs.example.com
docker compose -f compose.example.yml run --rm --no-deps ringpine-agent key
docker compose -f compose.example.yml up -d
```

On Fedora, RHEL and others with SELinux, add `--security-opt label=disable`. For Podman, mount `/run/podman/podman.sock` instead of the Docker socket.

### Linux with systemd

```bash
f=ringpine-agent-linux-$(uname -m | sed 's/x86_64/amd64/; s/aarch64/arm64/')
from=https://github.com/milvasoft/ringpine/releases/latest/download
curl -fsSL --remote-name-all $from/$f $from/SHA256SUMS &&
  grep "  $f$" SHA256SUMS | sha256sum -c - && chmod +x $f &&
  sudo RINGPINE_JOURNAL=true ./$f install --url 'https://logs.example.com'
```

The program is started only if its checksum is right. The checksums come from the same release, so they show a damaged download, not a release that somebody replaced.

`install` asks for the key, copies the program to `/usr/local/bin`, writes the settings to `/etc/ringpine-agent/agent.env` (only root can read it) and starts the unit `ringpine-agent`. The service runs as a temporary user without rights of its own; it may read the journal and the files of the group `adm`. It cannot reach Docker unless you add `--docker`, which puts it in the `docker` group, with the consequences described above.

All `RINGPINE_*` variables you give to `install` are kept. Run it again with a newer program to update, or to change settings; it asks for the key only if none is stored. For an install without questions, add `--key-file key.txt`; the content of that file is copied into the settings.

### Windows

In a terminal opened with "Run as administrator":

```powershell
$f = 'ringpine-agent-windows-' + $(if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'amd64' }) + '.exe'
$from = 'https://github.com/milvasoft/ringpine/releases/latest/download'
Invoke-WebRequest "$from/$f" -OutFile $f -UseBasicParsing
Invoke-WebRequest "$from/SHA256SUMS" -OutFile SHA256SUMS -UseBasicParsing
if ((Get-Content SHA256SUMS) -contains ((Get-FileHash $f -Algorithm SHA256).Hash + "  $f")) { & ".\$f" install --url 'https://logs.example.com' } else { Write-Error 'The checksum does not match. Download it again.' }
```

The service has its own account without administrator rights. With `--docker` it runs as LocalSystem, because Docker's pipe asks for that. Settings are in `C:\ProgramData\ringpine-agent\agent.env`, messages in `data\agent.log` next to it. Only administrators can open that folder. If it already exists and belongs to somebody else, or is a link, `install` stops and says so. Load average and temperature do not exist on Windows.

### macOS

`install` does not cover macOS. Run `ringpine-agent run` yourself or from launchd.

## Commands

| Command | What it does |
|---|---|
| `run` | Collects and sends until stopped. The default. |
| `once` | Prints one sample and sends nothing. Shows what the agent sees. |
| `check` | Tests the address, the key and the access to Docker. |
| `key` | Asks for the ingest key and keeps it in the data folder. For containers; `install` asks by itself. |
| `install`, `uninstall` | Adds or removes the service. `uninstall --purge` also deletes the settings and the waiting data. |
| `version` | Prints the version. |

In a container: `docker exec ringpine-agent /ringpine-agent check`.

## Settings

Environment variables, or `NAME=value` lines in the settings file. The environment wins. `RINGPINE_CONFIG` names another file.

| Name | Default | |
|---|---|---|
| `RINGPINE_URL` | | Address of the server, for example `https://logs.example.com` |
| `RINGPINE_KEY`, `RINGPINE_KEY_FILE` | | The ingest key, or a file that holds it. If neither is set, the key saved with the command `key` is used. |
| `RINGPINE_CA_FILE` | | Extra certificate authority (PEM) for a server with a private certificate. Certificates are always checked. |
| `RINGPINE_INTERVAL` | `15s` | 5 to 60 seconds. A server that is silent for 90 seconds counts as down. |
| `RINGPINE_HOST_NAME` | name of the machine | Must be different on each machine |
| `RINGPINE_ENVIRONMENT` | | For example `production` |
| `RINGPINE_ATTRIBUTES` | | Added to everything: `team=shop,region=eu` |
| `RINGPINE_HOST_METRICS` | `true` | |
| `RINGPINE_GPU` | `true` | Used when `nvidia-smi` is installed. Not available in the container image. |
| `RINGPINE_CONTAINER_METRICS` | `true` | Used when Docker or Podman is reachable |
| `RINGPINE_CONTAINER_LOGS` | `false` | |
| `RINGPINE_CONTAINERS_INCLUDE`, `RINGPINE_CONTAINERS_EXCLUDE` | | See below |
| `RINGPINE_DOCKER_HOST` | the usual socket | `unix:///var/run/docker.sock`, `tcp://docker-proxy:2375`, `npipe:////./pipe/docker_engine` |
| `RINGPINE_JOURNAL` | `false` | Needs `journalctl`, so it works as a service but not in the container image |
| `RINGPINE_JOURNAL_INCLUDE`, `RINGPINE_JOURNAL_EXCLUDE` | | Names of units without `.service`, `*` allowed |
| `RINGPINE_FILES` | | See below |
| `RINGPINE_FILES_EXCLUDE` | | Patterns for paths or file names |
| `RINGPINE_BUFFER_MB` | `256` | Most disk space for data that waits |
| `RINGPINE_DATA_DIR` | `/var/lib/ringpine-agent` | Positions in the logs and waiting data |

**Choosing containers.** A comma-separated list of names, images or labels, with `*` and `?`: `web-*`, `image:ghcr.io/shop/*`, `label:team=shop`, `label:debug`. Exclude wins over include. A container can also opt out itself with the label `ringpine.logs=false` or `ringpine.metrics=false`.

**Files.** `RINGPINE_FILES=/var/log/nginx/*.log,shop=/srv/shop/logs/*.log`. The name before `=` becomes the service; without it the folder name is used, or the file name for files directly in `/var/log`. Rotation by renaming and by truncating is handled, also while the agent is stopped. A truncated file is recognised by its size or its first 256 bytes. Files must be UTF-8 text. In the container, files of the machine are under `/host/root`: `/host/root/var/log/nginx/*.log`. Dates without a time zone are read in the zone of the machine; in the container that is UTC, unless you set `TZ`, for example `TZ=Europe/Berlin`.

## Good to know

- **Where logs begin.** The agent starts with lines written after its first start, not with old ones. After that it continues where it stopped. If it is killed in the middle of a transfer, the lines of the last seconds can arrive twice; none are skipped as long as Docker, the journal or the file still has them.
- **What becomes of a line.** JSON lines are split into fields, with the level, message, stack trace and trace id recognised under their usual names. In other lines the level is looked for at the start. The lines of a stack trace (Java, .NET, Python, Node.js, Go) are joined. Lines above 256 KB are cut.
- **Server away or busy.** The agent tries again with growing pauses, up to about half a minute, or after the time the server asks for (at most a minute for measurements, an hour for logs). When the disk buffer is full, the oldest measurements are dropped and reading of logs pauses.
- **No loop.** The agent never sends its own output. If the Ringpine server runs on the same machine, its few lines are sent like those of any container; leave it out with `RINGPINE_CONTAINERS_EXCLUDE` if you do not want them.
- **Left out on purpose:** virtual and network file systems, partitions, LVM and RAID devices (their disks are counted), loopback, bridges and virtual cables. A network file system whose server is away could block the agent.
- **What leaves the machine:** the values above, the names of disks, network cards, containers and images, and the logs you switched on. The machine id is sent only as a hash.

## Build

Go 1.26 or later, no C compiler:

```bash
cd agent
CGO_ENABLED=0 go build -trimpath -ldflags "-s -w" .
go test ./...
docker build -t ringpine-agent .
```

Names and units of the measurements follow the OpenTelemetry conventions and are sent as OTLP over HTTP, so any OTLP receiver can take them.
