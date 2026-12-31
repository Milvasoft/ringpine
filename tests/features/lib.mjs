// Özellik denemelerinin ortak parçaları: tek ClickHouse kapsayıcısı, her bölüm için ayrı veritabanı ve ayrı sunucu.
import { execFileSync, spawn } from 'node:child_process'
import { createHash, createHmac, randomBytes } from 'node:crypto'
import { mkdtempSync, readFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

export const root = fileURLToPath(new URL('../../', import.meta.url)), brand = JSON.parse(readFileSync(join(root, 'brand.json')))
export const P = brand.envPrefix + '_', N = brand.slug + '-features', CH = 18140, dbPassword = randomBytes(12).toString('hex')
export const S3 = 18144, s3Key = 'testkey', s3Secret = process.env.TEST_S3_SECRET ?? randomBytes(16).toString('hex'), s3 = (bucket) => `http://host.docker.internal:${S3}/${bucket}`
export const tmp = mkdtempSync(join(tmpdir(), N))
export const docker = (...a) => execFileSync('docker', a, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] })
export const sleep = (ms) => new Promise((r) => setTimeout(r, ms))
export const until = async (f, ms = 40e3, every = 250) => { const end = Date.now() + ms; for (;;) { try { const v = await f(); if (v) return v } catch { /* henüz hazır değil */ } if (Date.now() > end) return null; await sleep(every) } }
export const sql = async (q, port = CH) => { const r = await fetch(`http://localhost:${port}/`, { method: 'POST', headers: { 'X-ClickHouse-User': 'logs', 'X-ClickHouse-Key': dbPassword }, body: q }), t = await r.text(); if (!r.ok) throw new Error(t); return t.trim() }
export const cleanup = () => { try { rmSync(tmp, { recursive: true, force: true }) } catch { /* Windows dosyayı geç bırakabilir */ } }

/** Soğuk depolu ayrı veritabanı: depo adresi açılışta gerektiği için ortak olanla karışmaz. */
export const COLD = 18145
export const cold = () => docker('run', '-d', '--name', `${N}-cold`, '-p', `${COLD}:8123`, '--add-host', 'host.docker.internal:host-gateway', '-v', `${join(root, 'deploy/clickhouse-cold.xml')}:/etc/clickhouse-server/config.d/cold.xml:ro`, '-e', `COLD_S3_URL=${s3('cold')}/logs/`, '-e', `COLD_S3_KEY=${s3Key}`, '-e', `COLD_S3_SECRET=${s3Secret}`, '-e', 'CLICKHOUSE_USER=logs', '-e', `CLICKHOUSE_PASSWORD=${dbPassword}`, process.env.CLICKHOUSE_IMAGE ?? 'clickhouse/clickhouse-server:26.12.13.5-alpine')
/** Kovayı imzalı istekle oluşturur. İçine bir dosya da yazar: yeni açılan depo ilk yazmada yer ayırırken veritabanının süre sınırını aşabiliyor. */
export async function bucket(name, port = S3) {
  await put(name, port)
  await put(`${name}/ready`, port, 'ready')
}

async function put(name, port, body = '') {
  const h = (k, v) => createHmac('sha256', k).update(v).digest(), sha = (v) => createHash('sha256').update(v).digest('hex')
  const t = new Date().toISOString().replace(/[-:]|\.\d+/g, ''), d = t.slice(0, 8), host = `localhost:${port}`, scope = `${d}/us-east-1/s3/aws4_request`
  const canon = `PUT\n/${name}\n\nhost:${host}\nx-amz-content-sha256:${sha(body)}\nx-amz-date:${t}\n\nhost;x-amz-content-sha256;x-amz-date\n${sha(body)}`
  const sig = createHmac('sha256', h(h(h(h('AWS4' + s3Secret, d), 'us-east-1'), 's3'), 'aws4_request')).update(`AWS4-HMAC-SHA256\n${t}\n${scope}\n${sha(canon)}`).digest('hex')
  if (!(await until(async () => { const r = await fetch(`http://${host}/${name}`, { method: 'PUT', body: body || undefined, headers: { 'x-amz-date': t, 'x-amz-content-sha256': sha(body), authorization: `AWS4-HMAC-SHA256 Credential=${s3Key}/${scope}, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=${sig}` } }); return r.ok || r.status === 409 }))) throw new Error('bucket was not created')
}

/** Bir denemenin sonuçları. */
export function report(part) {
  const x = { n: 0, bad: 0, ok(name, pass, got) { x.n++; if (!pass) x.bad++; console.log(`${pass ? 'ok  ' : 'FAIL'} ${part}: ${name}${pass ? '' : '   → ' + JSON.stringify(got)?.slice(0, 500)}`) } }
  return x
}

/** Kendi veritabanıyla çalışan sunucu ve ona konuşan küçük istemciler. */
export async function server(db, port, env = {}) {
  const base = `http://localhost:${port}`, s = { base, db, port, out: '' }
  s.start = async (more = {}) => {
    s.out = ''
    s.proc = spawn('dotnet', [join(root, `src/Server/bin/${process.env.CONF ?? 'Debug'}/net10.0/${brand.name}.Server.dll`), '--contentRoot', join(root, 'src/Server')], { env: { ...process.env, ...Object.fromEntries(Object.entries({ CLICKHOUSE_URL: `http://localhost:${CH}`, CLICKHOUSE_USER: 'logs', CLICKHOUSE_PASSWORD: dbPassword, DATABASE: db, DATA_DIR: join(tmp, db), PORT: port, GRPC_PORT: 0, INGEST_KEY: 'test-ingest', ALERT_SECONDS: 2, FLUSH_MS: 200, SECRET_KEY: 'test-secret-key', MIN_FREE_DISK_MB: 1, ADMIN_PASSWORD: 'test-password-1', ...env, ...more }).map(([k, v]) => [P + k, String(v)])) } })
    s.proc.stdout.on('data', (x) => (s.out += x)); s.proc.stderr.on('data', (x) => (s.out += x))
    if (!(await until(async () => (await (await fetch(base + '/api/auth')).json()).ready, 150e3))) throw new Error('server did not start\n' + s.out)
    await until(async () => (await fetch(base + '/ready')).ok)
  }
  s.stop = () => new Promise((r) => { if (!s.proc || s.proc.exitCode !== null || s.proc.signalCode) return r(); s.proc.once('exit', r); s.proc.kill() })
  /** Oturum açmış tarayıcı ya da anahtarla konuşan betik. */
  s.client = (key) => {
    let cookie = ''
    const c = async (path, method = 'GET', body, headers = {}) => {
      const r = await fetch(base + path, { method, headers: { ...(cookie && { cookie }), ...(key && { authorization: 'Bearer ' + key }), ...(body !== undefined && { 'content-type': 'application/json' }), ...headers }, body: body === undefined ? undefined : typeof body === 'string' ? body : JSON.stringify(body) })
      for (const h of r.headers.getSetCookie()) cookie = h.split(';')[0]
      const t = await r.text(); let d; try { d = JSON.parse(t) } catch { d = t }
      return { s: r.status, d, h: r.headers }
    }
    c.get = (p) => c('/api' + p); c.post = (p, b = {}) => c('/api' + p, 'POST', b); c.put = (p, b = {}) => c('/api' + p, 'PUT', b); c.del = (p, b) => c('/api' + p, 'DELETE', b)
    c.login = (userName = 'admin', password = 'test-password-1') => c('/api/auth/login', 'POST', { userName, password })
    c.cookie = () => cookie
    c.mcp = async (name, args = {}) => { const r = await c('/mcp', 'POST', { jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name, arguments: args } }, { accept: 'application/json, text/event-stream' }); const x = typeof r.d === 'string' ? JSON.parse(r.d.split('\n').find((l) => l.startsWith('data:'))?.slice(5) ?? '{}') : r.d; return x.result?.content?.[0]?.text ?? JSON.stringify(x.error ?? r.d) }
    return c
  }
  s.send = async (lines, key = 'test-ingest') => fetch(base + '/ingest', { method: 'POST', headers: { 'x-api-key': key }, body: lines.map((l) => JSON.stringify({ '@t': new Date().toISOString(), ...l })).join('\n') })
  /** Sayı istenen değere gelene ve yazma bitene kadar bekler: satır, aynı yazmanın sayaçlarından az önce görünür. */
  s.rows = (n, where = '1') => until(async () => Number(await sql(`SELECT count() FROM ${db}.logs WHERE ${where}`)) >= n && await sql("SELECT count() FROM system.processes WHERE query_kind = 'Insert' AND query LIKE 'INSERT INTO " + db + ".%'") === '0')
  await s.start()
  return s
}
