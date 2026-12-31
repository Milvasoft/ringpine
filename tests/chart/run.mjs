// Helm paketi: kind içinde önce tek sunucu, sonra küme kurulur; log gönderilir, bir veritabanı kapatılır, yükseltmede parolalar korunur.
//   docker build -t ghcr.io/milvasoft/ringpine:0.3.0 . && node tests/chart/run.mjs        Docker, kind ve kubectl ister.
import { execFileSync, spawn } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { cleanup, report, root, sleep, until } from '../features/lib.mjs'

const K = 'ringpine-chart', ctx = 'kind-' + K, chart = join(root, 'deploy/helm/ringpine'), version = readFileSync(join(chart, 'Chart.yaml'), 'utf8').match(/^appVersion: "(.+)"/m)[1]
const run = (f, a, input) => execFileSync(f, a, { encoding: 'utf8', input, stdio: ['pipe', 'pipe', 'pipe'], maxBuffer: 1 << 26 })
const kube = (...a) => run('kubectl', ['--context', ctx, ...a])
// Helm kurulu olmayabilir; kapsayıcıdan çalışır ve kümeye kind ağı üzerinden bağlanır
const helm = (...a) => run('docker', ['run', '--rm', '-i', '--network', 'kind', '-v', `${chart}:/chart:ro`, '--entrypoint', 'sh', 'alpine/helm:3.19.0', '-c', 'cat > /tmp/k && chmod 600 /tmp/k && exec helm --kubeconfig /tmp/k "$@"', 'helm', ...a], run('kind', ['get', 'kubeconfig', '--name', K, '--internal']))
const small = ['--set', 'server.resources=null,database.resources=null,keeper.resources=null', '--set', 'server.persistence.size=1Gi,database.persistence.size=1Gi,keeper.persistence.size=1Gi', '--set', 'server.queueMaxMb=200', '--set', 'secrets.ingestKey=test-ingest', '--set', 'service.syslogPort=5514,service.forwardPort=24224,secrets.forwardKey=test-ingest']
const r = report('chart'), { ok } = r
let forward
const secret = (ns, key) => Buffer.from(kube('-n', ns, 'get', 'secret', 'ringpine', '-o', `jsonpath={.data.${key}}`), 'base64').toString()
async function open(ns, port) {
  forward?.kill()
  forward = spawn('kubectl', ['--context', ctx, '-n', ns, 'port-forward', 'svc/ringpine', `${port}:80`], { stdio: 'ignore' })
  const base = `http://localhost:${port}`
  if (!(await until(async () => (await fetch(base + '/ready')).ok))) throw new Error('not reachable')
  const login = await fetch(base + '/api/auth/login', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ userName: 'admin', password: secret(ns, 'admin-password') }) })
  const cookie = login.headers.getSetCookie()[0]?.split(';')[0] ?? ''
  return {
    signedIn: login.ok,
    get: async (p) => (await fetch(base + '/api' + p, { headers: { cookie } })).json(),
    count: async () => Number((await (await fetch(base + '/api/dashboards/data', { method: 'POST', headers: { cookie, 'content-type': 'application/json' }, body: JSON.stringify({ from: '1h', kind: 'number', measure: { source: 'logs' } }) })).json()).value),
    send: async (n) => (await fetch(base + '/ingest', { method: 'POST', headers: { 'x-api-key': 'test-ingest' }, body: Array.from({ length: n }, (_, i) => JSON.stringify({ '@t': new Date().toISOString(), '@mt': 'line {i}', i, service: 'web' })).join('\n') })).ok,
  }
}
const drop = () => { try { run('kind', ['delete', 'cluster', '--name', K]) } catch { /* yoktu */ } }

drop()
try {
  run('kind', ['create', 'cluster', '--name', K, '--wait', '120s'])
  // Hazır imajlar kümeye elden verilir; kind'in kendi yükleyicisi çok mimarili imajlarda takılıyor
  for (const i of [`ghcr.io/milvasoft/ringpine:${version}`, 'clickhouse/clickhouse-server:26.12.13.5-alpine', 'clickhouse/clickhouse-keeper:26.12.13.5-alpine'])
    execFileSync('docker', ['exec', '-i', `${K}-control-plane`, 'ctr', '-n=k8s.io', 'images', 'import', '--local', '--platform', 'linux/' + (process.arch === 'arm64' ? 'arm64' : 'amd64'), '-'], { input: execFileSync('docker', ['save', i], { maxBuffer: 2 ** 31 - 1 }), stdio: ['pipe', 'ignore', 'pipe'], maxBuffer: 1 << 26 })

  helm('install', 'ringpine', '/chart', '-n', 'one', '--create-namespace', '--wait', '--timeout', '5m', ...small)
  let c = await open('one', 18371)
  ok('one server and one database', c.signedIn && (await c.send(50)) && await until(async () => (await c.count()) === 50))
  const before = [secret('one', 'secret-key'), secret('one', 'db-password')].join()
  helm('upgrade', 'ringpine', '/chart', '-n', 'one', '--wait', '--timeout', '5m', '-f', '/chart/examples/small.yaml', ...small, '--set', 'server.env.RINGPINE_FLUSH_MS=300')
  c = await open('one', 18371)
  ok('an upgrade keeps passwords and lines', [secret('one', 'secret-key'), secret('one', 'db-password')].join() === before && c.signedIn && await until(async () => (await c.count()) === 50))
  ok('the small installation takes its settings', kube('-n', 'one', 'exec', 'ringpine-0', '--', 'printenv', 'RINGPINE_SHIPPERS').trim() === '1' && kube('-n', 'one', 'exec', 'ringpine-database-0-0', '--', 'sh', '-c', `clickhouse-client -u "$CLICKHOUSE_USER" --password "$CLICKHOUSE_PASSWORD" -q "SELECT getSetting('max_threads'), (SELECT value FROM system.server_settings WHERE name = 'max_server_memory_usage')"`).trim() === '2\t700000000')
  helm('uninstall', 'ringpine', '-n', 'one', '--wait')

  helm('install', 'ringpine', '/chart', '-n', 'many', '--create-namespace', '--wait', '--timeout', '8m', ...small, '-f', '/chart/examples/cluster.yaml')
  c = await open('many', 18372)
  let sent = 0
  for (let i = 0; i < 12; i++) { if (await c.send(20)) sent += 20; await sleep(400) }
  ok('two shards with two replicas', c.signedIn && await until(async () => (await c.count()) === sent) && (await c.get('/system')).hosts.map((h) => h.state).join('') === '2222', await c.get('/system').then((s) => s.hosts))
  kube('-n', 'many', 'delete', 'pod', 'ringpine-database-0-0', '--wait=false')
  for (let i = 0; i < 12; i++) { if (await c.send(20)) sent += 20; await sleep(400) }
  ok('nothing is lost when a database pod is replaced', await until(async () => (await c.count()) === sent && (await c.get('/system')).hosts.map((h) => h.state).join('') === '2222', 180e3), [await c.count(), sent, (await c.get('/system')).hosts])
} catch (e) {
  r.bad++; console.log('FAIL ' + e.stack + '\n' + (e.stderr ?? ''))
  try { console.log(kube('get', 'pods', '-A')); console.log(kube('get', 'events', '-A', '--field-selector', 'type=Warning').split('\n').slice(-15).join('\n')) } catch { /* küme yok */ }
} finally { forward?.kill(); if (!process.env.KEEP) drop(); cleanup() }
console.log(r.bad ? `\n${r.bad} of ${r.n} checks failed` : `\nall ${r.n} checks passed`)
process.exit(r.bad ? 1 : 0)
