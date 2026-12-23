import { brand } from './lib'

export type HostWay = 'docker' | 'compose' | 'linux' | 'windows' | 'collector'
const P = brand.envPrefix.replace(/_$/, '') + '_', agent = `${brand.slug}-agent`, image = `ghcr.io/milvasoft/${agent}`
const sh = (v: string) => `'${v.replaceAll("'", `'\\''`)}'`
// PowerShell kıvrık tırnağı da tırnak sayar; Compose ve Collector ise $ işaretini değişken sanır
const ps = (v: string) => `'${v.replace(/['\u2018-\u201b]/g, '$&$&')}'`, yaml = (v: string) => JSON.stringify(v).replaceAll('$', '$$$$')

/** Kurulum komutları; agent/README.md ile aynı kalmalıdır. Anahtar komuta yazılmaz, ajan sorar: komutta kalsa kabuk
 * geçmişinde, süreç listesinde ve "docker inspect" çıktısında görünürdü. Yalnızca Collector ayarı onu içerir. */
export function hostCommands(url: string, key: string, way: HostWay, logs: boolean, journal = false, docker = false): string[] {
  const from = `https://github.com/milvasoft/${brand.slug}/releases/latest/download`, volume = `${agent}:/var/lib/${agent}`
  if (way === 'docker') return [`docker run --rm -it -v ${volume} ${image} key`, `docker run -d --name ${agent} --restart unless-stopped \\
  --network host --pid host --cgroupns host \\
  -v /:/host/root:ro,rslave -v /proc:/host/proc:ro -v /sys:/host/sys:ro \\
  -v /var/run/docker.sock:/var/run/docker.sock:ro \\
  -v ${volume} \\
  -e ${P}URL=${sh(url)} \\${logs ? `\n  -e ${P}CONTAINER_LOGS=true \\` : ''}
  ${image}`]
  if (way === 'compose') return [`services:
  ${agent}:
    image: ${image}
    restart: unless-stopped
    network_mode: host
    pid: host
    cgroup: host
    environment:
      ${P}URL: ${yaml(url)}${logs ? `\n      ${P}CONTAINER_LOGS: "true"` : ''}
    volumes:
      - /:/host/root:ro,rslave
      - /proc:/host/proc:ro
      - /sys:/host/sys:ro
      - /var/run/docker.sock:/var/run/docker.sock:ro
      - ${volume}

volumes:
  ${agent}:`, `docker compose run --rm ${agent} key && docker compose up -d`]
  // Tek zincir: özet tutmazsa program çalıştırılmaz
  if (way === 'linux') return [`f=${agent}-linux-$(uname -m | sed 's/x86_64/amd64/; s/aarch64/arm64/')
curl -fsSL --remote-name-all ${from}/$f ${from}/SHA256SUMS &&
  grep "  $f\$" SHA256SUMS | sha256sum -c - && chmod +x $f &&
  sudo${journal ? ` ${P}JOURNAL=true` : ''}${docker && logs ? ` ${P}CONTAINER_LOGS=true` : ''} ./$f install --url ${sh(url)}${docker ? ' --docker' : ''}`]
  if (way === 'windows') return [`$f = '${agent}-windows-' + $(if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'amd64' }) + '.exe'
Invoke-WebRequest "${from}/$f" -OutFile $f -UseBasicParsing
Invoke-WebRequest "${from}/SHA256SUMS" -OutFile SHA256SUMS -UseBasicParsing${docker && logs ? `
$env:${P}CONTAINER_LOGS = 'true'` : ''}
if ((Get-Content SHA256SUMS) -contains ((Get-FileHash $f -Algorithm SHA256).Hash + "  $f")) { & ".\\$f" install --url ${ps(url)}${docker ? ' --docker' : ''} } else { Write-Error 'The checksum does not match. Download it again.' }`]
  return [`receivers:
  hostmetrics:
    collection_interval: 15s
    root_path: /hostfs # only in a container, with / mounted there
    scrapers:
      cpu: { metrics: { system.cpu.utilization: { enabled: true }, system.cpu.logical.count: { enabled: true } } }
      load:
      memory: { metrics: { system.memory.utilization: { enabled: true }, system.memory.limit: { enabled: true } } }
      paging:
      filesystem: { metrics: { system.filesystem.utilization: { enabled: true } } }
      disk:
      network:
      system: { metrics: { system.uptime: { enabled: true } } }
  docker_stats:
    collection_interval: 15s
    metrics:
      container.uptime: { enabled: true }
      container.restarts: { enabled: true }
processors:
  resourcedetection:
    detectors: [env, system]
    system: { hostname_sources: [os] }
  resource:
    attributes: [{ key: service.name, value: host, action: insert }]
exporters:
  otlphttp/${brand.slug}:
    endpoint: ${yaml(url)}
    headers:
      x-api-key: ${yaml(key)}
service:
  pipelines:
    metrics:
      receivers: [hostmetrics, docker_stats]
      processors: [resourcedetection, resource]
      exporters: [otlphttp/${brand.slug}]`]
}
