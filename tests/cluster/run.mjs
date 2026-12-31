// Veritabanı kümesi: iki parça, her birinde iki kopya, üç Keeper. deploy/compose.cluster.yml dosyasını olduğu gibi kullanır.
//   dotnet build src/Server && node tests/cluster/run.mjs        Docker ister. Kendi açtığı her şeyi sonunda kaldırır.
import { execFileSync } from 'node:child_process'
import { join } from 'node:path'
import { N, bucket, cleanup, dbPassword, report, root, s3Key, s3Secret, server, sleep, sql, until } from '../features/lib.mjs'

const env = { ...process.env, DB_PASSWORD: dbPassword, TEST_S3_SECRET: s3Secret, COMPOSE_PROJECT_NAME: N.replace('features', 'cluster') }
const compose = (...a) => execFileSync('docker', ['compose', '-f', join(root, 'docker-compose.yml'), '-f', join(root, 'deploy/compose.cluster.yml'), '-f', join(root, 'tests/cluster/ports.yml'), ...a], { encoding: 'utf8', env, cwd: root, stdio: ['ignore', 'pipe', 'pipe'] })
const DB = { a: 18361, a2: 18362, b: 18363, b2: 18364 }, name = { a: 'database', a2: 'database-1b', b: 'database-2a', b2: 'database-2b' }, S3 = 18365
const url = (k) => `http://localhost:${DB[k]}`, CLUSTER = `${url('a')},${url('a2')};${url('b')},${url('b2')}`
const store = { BACKUP_S3_URL: `http://host.docker.internal:${S3}/backups/x`, BACKUP_S3_KEY: s3Key, BACKUP_S3_SECRET: s3Secret }
const r = report('cluster'), { ok } = r, opened = []
const each = (q) => Promise.all(Object.values(DB).map((p) => sql(q, p).then(Number, () => -1)))
const down = () => { try { compose('down', '-v', '--timeout', '1') } catch (e) { console.log(String(e.stderr)) } }

down()
try {
  compose('up', '-d', 'database', 'database-1b', 'database-2a', 'database-2b', 'keeper-1', 'keeper-2', 'keeper-3', 's3')
  await bucket('backups', S3)
  for (const p of Object.values(DB)) if (!(await until(async () => (await sql("SELECT count() FROM system.zookeeper WHERE path = '/'", p)) !== '', 90e3))) throw new Error('database did not start')
  const s = await server('logs', 18366, { CLICKHOUSE_URL: CLUSTER, JANITOR_SECONDS: 1, SHIPPERS: 4, FLUSH_MS: 500, ...store }); opened.push(s)
  const c = s.client(); await c.login()
  const hosts = async () => (await c.get('/system')).d.hosts, states = async () => (await hosts()).map((h) => h.state).join('')

  // ---- giriş ve sorgu
  let sent = 0, stop = false, lost = 0
  const batch = async (n, extra = {}) => { const x = await s.send(Array.from({ length: n }, (_, i) => ({ '@l': i % 10 ? 'Information' : 'Error', '@mt': 'order {n} {what}', n: sent + i, what: i % 2 ? 'paid' : 'packed', service: i % 3 ? 'web' : 'api', duration_ms: i, ...extra }))); if (x.ok) sent += n; else lost++ }
  for (let i = 0; i < 30; i++) { await batch(100); await sleep(60) }
  // Her parti rastgele bir parçaya gider: az parti olunca hepsi aynı parçaya düşebilir
  for (let i = 0; i < 40 && (await each('SELECT count() FROM logs.logs')).filter((x) => x > 0).length < 4; i++) { await batch(100); await sleep(700) }
  const total = async (who = c) => Number((await who.post('/dashboards/data', { from: '6h', kind: 'number', measure: { source: 'logs' } })).d.value)
  ok('every line is counted once', await until(async () => (await total()) === sent), [await total(), sent])
  const n = await each('SELECT count() FROM logs.logs')
  ok('both shards have lines, replicas are equal', await until(async () => { const [a, a2, b, b2] = await each('SELECT count() FROM logs.logs'); return a > 0 && b > 0 && a === a2 && b === b2 && a + b === sent }), n)
  const all = await c.get('/search?from=1h&limit=200&query=' + encodeURIComponent('level = error and what = packed'))
  ok('search over both shards', all.d.rows?.length === 200 && all.d.rows.every((x, i, l) => !i || x.ts <= l[i - 1].ts), all.d.error)
  const pat = (await c.get('/patterns?from=1h')).d
  ok('patterns are merged', pat.length === 4 && pat.reduce((a, p) => a + Number(p.after ?? p.count ?? p.n), 0) === sent, pat.slice?.(0, 4))
  const svc = (await c.get('/services?from=1h')).d
  ok('services', svc.length === 2 && svc.reduce((a, x) => a + Number(x.total), 0) === sent && svc.every((x) => Number(x.p95) > 0), svc)
  const top = (await c.post('/dashboards/data', { from: '1h', kind: 'top', measure: { source: 'logs', group: 'what' } })).d
  ok('group by attribute', top.rows?.reduce((a, x) => a + x.value, 0) === sent, top)
  // İzin adımları ayrı partilerde gider, böylece iki parçaya dağılır
  const T = '0af7651916cd43dd8448eb211c80319c', at = (ms) => String(BigInt(Date.now() - 5000 + ms) * 1000000n)
  for (let i = 0; i < 8; i++) {
    await fetch(s.base + '/v1/traces', { method: 'POST', headers: { 'content-type': 'application/json', 'x-api-key': 'test-ingest' }, body: JSON.stringify({ resourceSpans: [{ resource: { attributes: [{ key: 'service.name', value: { stringValue: 'svc' + i } }] }, scopeSpans: [{ spans: [{ traceId: T, spanId: String(i + 1).repeat(16), ...(i && { parentSpanId: '1'.repeat(16) }), name: 'step ' + i, kind: i ? 1 : 2, startTimeUnixNano: at(i), endTimeUnixNano: at(100 + i), ...(i === 5 && { status: { code: 2 } }) }] }] }] }) })
    await sleep(150)
  }
  const tr = await until(async () => { const d = (await c.get('/traces?from=1h&errors=true')).d; return d.length === 1 && Number(d[0].spans) === 8 && d })
  ok('trace with steps on both shards', tr && tr[0].name === 'step 0' && Number(tr[0].errors) === 1 && (await c.get(`/traces/${T}/spans`)).d.length === 8, tr)
  // Seyreltme: adımlar iki parçada, hata yalnızca ikinci parçadaki adımda. Karar yine izin bütününe göre verilir
  const put = (k, p) => sql(`INSERT INTO logs.spans (ts, trace_id, span_id, parent_id, name, kind, service, duration_ms, status) SELECT toStartOfHour(now()) - INTERVAL 4 HOUR + INTERVAL number % 3600 SECOND, lower(hex(MD5(toString(number)))), '${k}', if(${k} = 0, '', '0'), 'GET /thin', if(${k} = 0, 'server', 'internal'), 'thin', 5, if(${k} = 1 AND number < 100, 'error', '') FROM numbers(4000)`, p)
  await put(0, DB.a); await put(1, DB.b)
  await c.put('/settings/retention', { days: 30, metricDays: 30, traceDays: 30, maxGb: 0, diskPercent: 0, coldDays: 0, rules: [], traces: [{ percent: 10, slowMs: 1000, first: false }] })
  const policy = JSON.parse(await sql("SELECT value FROM logs.meta FINAL WHERE kind = 'setting' AND key = 'retention' FORMAT TSVRaw", DB.a))
  policy.ThinnedFrom = policy.TracesSince = new Date(Date.now() - 6 * 3600e3).toISOString()
  await sql(`INSERT INTO logs.meta (kind, key, value) VALUES ('setting', 'retention', '${JSON.stringify(policy)}')`, DB.a)
  const left = async (w = '1') => Promise.all([DB.a, DB.a2, DB.b, DB.b2].map((p) => sql(`SELECT count() FROM logs.spans WHERE service = 'thin' AND ${w}`, p).then(Number)))
  const whole = await until(async () => { const x = await left(); return x[0] < 900 && x.every((n) => n === x[0]) && x }, 60e3)
  ok('traces are thinned as a whole on both shards', whole && whole[0] > 350 && whole[0] < 700, whole ?? (await left()))
  ok('a trace that failed on the other shard stays', (await left("trace_id IN (SELECT lower(hex(MD5(toString(number)))) FROM numbers(100))")).every((n) => n === 100))
  const day = new Date(Date.now() - 6 * 3600e3).toISOString(), thin = (await c.get(`/operations?from=${day}&service=thin`)).d
  ok('request counts stay exact over both shards', thin.length === 1 && Number(thin[0].count) === 4000, thin)
  const m = await fetch(s.base + '/api/v1/import/prometheus', { method: 'POST', headers: { 'x-api-key': 'test-ingest' }, body: Array.from({ length: 40 }, (_, i) => `queue_depth{service="w${i}"} ${i}`).join('\n') })
  const prom = async (q) => (await c.get('/v1/query?query=' + encodeURIComponent(q))).d
  ok('PromQL over both shards', m.status === 204 && await until(async () => (await prom('sum(queue_depth)')).data.result[0]?.value[1] === '780'), await prom('sum(queue_depth)'))
  // Kimlikli istek her seferinde aynı parçaya gider ve bir kez yazılır; uzun pencere iki parçadan tek sonuç toplar
  const again = async (i) => (await fetch(s.base + '/api/v1/import/prometheus', { method: 'POST', headers: { 'x-api-key': 'test-ingest', 'x-batch-id': 'jobs-' + i }, body: `jobs_seen{app="a"} ${i + 1}` })).status
  const codes = []; for (let i = 0; i < 24; i++) codes.push(await again(i), await again(i))
  const seen = async () => Promise.all(['sum', 'count', 'max'].map(async (f) => (await prom(`${f}_over_time(jobs_seen[1h])`)).data.result[0]?.value[1]))
  ok('a repeated metric batch is written once, long windows add up both shards', codes.every((x) => x === 204) && await until(async () => (await seen()).join() === '300,24,24'), await seen())
  ok('the batches lie on both shards', (await each("SELECT count() FROM logs.metrics WHERE name = 'jobs_seen'")).every((x) => x > 0))
  const packet = (await c.get('/incident?from=1h')).d
  ok('incident packet', packet.text?.includes('order') && !packet.error, packet)
  const key = (await c.post('/keys', { name: 'agent', scope: 'read' })).d.secret, mcp = s.client(key)
  ok('agent tools', JSON.stringify(await mcp.mcp('search_logs', { query: 'what = paid', from: '1h' })).includes('paid'))
  ok('system page', (await c.get('/system')).d.storage.find((x) => x.table === 'logs').rows === sent && (await states()) === '2222', await hosts())

  // ---- bir kopya kapanır; yazmaya ve okumaya ara verilmez
  const flow = (async () => { while (!stop) { await batch(20); await sleep(100) } })()
  compose('stop', '-t', '2', name.a)
  const t0 = Date.now()
  ok('reads go on when a replica stops', await until(async () => (await total()) > 0, 20e3, 100)); console.log(`     answered again after ${Date.now() - t0} ms`)
  ok('settings can be written without the first replica', (await c.post('/users', { userName: 'ann', name: 'Ann', roles: ['viewer'], password: 'long-password-1' })).s < 300)
  ok('the page shows which one is down', await until(async () => (await states()) === '0222'), await hosts())
  await sleep(1500); compose('start', name.a)
  ok('it is used again once it has caught up', await until(async () => (await states()) === '2222', 60e3), await hosts())
  ok('the user is on the returned replica', await until(async () => (await sql("SELECT count() FROM logs.meta FINAL WHERE kind = 'user' AND value LIKE '%Ann%'", DB.a)) === '1'))

  // ---- bir kopya diskini kaybeder
  const id = compose('ps', '-aq', name.b2).trim(), vol = env.COMPOSE_PROJECT_NAME + '_logs-2b'
  execFileSync('docker', ['rm', '-f', id]); execFileSync('docker', ['volume', 'rm', vol])
  await until(async () => (await states())[3] === '0')
  compose('up', '-d', name.b2)
  ok('an empty replica gets its tables and data back', await until(async () => { const [, , b, b2] = await each('SELECT count() FROM logs.logs'); return b2 > 0 && Math.abs(b - b2) < 200 && (await states()) === '2222' }, 90e3), [await each('SELECT count() FROM logs.logs'), await hosts()])

  // ---- onarımı yarım kalmış kopya: tablolar var, sayaçları besleyen görünüm yok. Diğer kopya kapanınca satır oraya sayaçsız yazılmamalı
  const summed = async () => { const q = 'SELECT sum(count) FROM logs_all.pattern_minutes'; return Number(await sql(q, DB.a).catch(() => sql(q, DB.a2))) }
  stop = true; await flow; stop = false
  await until(async () => (await total()) === sent)
  await sql('DROP TABLE logs.pattern_minutes_mv SYNC', DB.b2)
  const views = async () => Number(await sql("SELECT count() FROM system.tables WHERE database = 'logs' AND engine = 'MaterializedView'", DB.b2)), all4 = Number(await sql("SELECT count() FROM system.tables WHERE database = 'logs' AND engine = 'MaterializedView'", DB.b))
  ok('a missing view is put back', await until(async () => (await views()) === all4 && (await states()) === '2222', 90e3), [await views(), all4, await hosts()])
  compose('stop', '-t', '2', name.b)
  for (let i = 0; i < 20; i++) { await batch(20); await sleep(50) }
  ok('the counts have every line', await until(async () => (await summed()) === sent && (await total()) === sent, 60e3), [await summed(), await total(), sent])
  compose('start', name.b)
  await until(async () => (await states()) === '2222', 60e3)
  const flow2 = (async () => { while (!stop) { await batch(20); await sleep(100) } })()

  // ---- bir parça tümüyle kapanır; satırlar diğerine gider ya da kuyrukta bekler
  compose('stop', '-t', '2', name.b, name.b2)
  await sleep(4000)
  compose('start', name.b, name.b2)
  await until(async () => (await states()) === '2222', 60e3)
  stop = true; await flow2
  ok('nothing is lost and nothing is written twice', await until(async () => (await total()) === sent, 120e3), [await total(), sent, lost])
  ok('replicas are equal again', await until(async () => { const [a, a2, b, b2] = await each('SELECT count() FROM logs.logs'); return a === a2 && b === b2 && a + b === sent }, 60e3), await each('SELECT count() FROM logs.logs'))

  // ---- iki kopya: satır ikisine de ulaşmadan yazılmış sayılmaz, biri geç kalınca yazma durmaz
  const load = (n = 20) => { let on = true; const run = (async () => { while (on) { await batch(n); await sleep(100) } })(); return async () => { on = false; await run } }
  const destroy = (k, volume) => { execFileSync('docker', ['rm', '-f', compose('ps', '-aq', name[k]).trim()]); execFileSync('docker', ['volume', 'rm', env.COMPOSE_PROJECT_NAME + '_' + volume]) }
  const healthy = (ms = 120e3) => until(async () => (await states()) === '2222', ms)
  const exact = (ms = 120e3) => until(async () => (await total()) === sent && (await summed()) === sent, ms), counts = async () => [await total(), await summed(), sent, await each('SELECT count() FROM logs.logs'), await states()]
  const waiting = async () => (await c.get('/system')).d.queue.rows

  // Kopya açık ama satır almıyor (ağı kopuk, diski yavaş)
  await sql('SYSTEM STOP FETCHES', DB.a2)
  const halt = load(), slow = Date.now()
  ok('a replica that takes no lines is left out', await until(async () => (await states())[1] === '1', 40e3), await hosts()); console.log(`     left out after ${Date.now() - slow} ms`)
  ok('writing goes on with one copy', await until(async () => (await total()) > sent - 100 && (await total()) > 0, 20e3), await counts())
  const t1 = Date.now(), saved = (await c.post('/users', { userName: 'bob', name: 'Bob', roles: ['viewer'], password: 'long-password-1' })).s
  ok('settings are saved without a wait', saved < 300 && Date.now() - t1 < 4000, [saved, Date.now() - t1])
  // Son satırlar yalnızca ilk kopyada. O kapanıp öteki açılır, sonra o döner: yazılmış satır geri alınmamalı, çiftlenmemeli
  await halt(); await until(async () => (await total()) === sent)
  compose('stop', '-t', '5', name.a); await sql('SYSTEM START FETCHES', DB.a2)
  const halt2 = load(); await sleep(45e3); compose('start', name.a)
  ok('both copies are used again once they are equal', await healthy(), await hosts())
  await halt2()
  ok('nothing is lost or doubled when the only copy with the last lines restarts', await exact(), await counts())
  ok('no file is kept back', await until(async () => (await waiting()) === 0, 60e3), await waiting())

  // Bir kopya durur, döner; sonra öteki diskiyle birlikte yok olur
  const halt3 = load(50)
  compose('stop', '-t', '2', name.a2); await sleep(8000); compose('start', name.a2)
  ok('the returned copy counts again', await healthy(), await hosts())
  destroy('a', 'logs'); await sleep(8000); compose('up', '-d', name.a)
  ok('the destroyed copy is filled again', await healthy(240e3), await hosts())
  await halt3()
  ok('every line survives the loss of one copy under load', await exact(), await counts())

  // Satırlar yalnızca ilk kopyadayken o kopya yok olur: henüz yazılmış sayılmadıkları için kuyruktan yeniden yazılırlar
  await sql('SYSTEM STOP FETCHES', DB.a2)
  // Parti hangi parçaya gideceğini adından alır: bu parçaya biri düşene kadar gönderilir
  const alone = async () => { const [a, a2] = await each('SELECT count() FROM logs.logs'); return a > a2 }
  for (let i = 0; i < 12 && !(await alone()); i++) { await batch(20); await until(alone, 600, 50) }
  ok('the lines are on the first copy only', await alone(), await each('SELECT count() FROM logs.logs'))
  destroy('a', 'logs'); await sql('SYSTEM START FETCHES', DB.a2)
  const before = await until(total)
  for (let i = 0; i < 10; i++) { await batch(20); await sleep(100) }
  ok('new lines are written while the others wait', await until(async () => (await total()) >= before + 200, 60e3), await counts())
  ok('the files of the missing lines are kept', (await total()) < sent && (await waiting()) >= sent - (await total()), [await waiting(), await counts()])
  compose('up', '-d', name.a)
  ok('the cluster is whole again', await healthy(240e3), await hosts())
  ok('lines that only the destroyed copy had are written again, once', await exact(), await counts())
  ok('the queue is empty', await until(async () => (await waiting()) === 0, 60e3), await waiting())
  ok('both shards have equal copies', await until(async () => { const [a, a2, b, b2] = await each('SELECT count() FROM logs.logs'); return a === a2 && b === b2 && a + b === sent }, 60e3), await counts())

  // ---- silme ve saklama
  const from = new Date(Date.now() - 6 * 3600e3).toISOString(), to = new Date().toISOString(), q = 'service = api and what = packed'
  const pre = (await c.post('/logs/purge/preview', { query: q, from, to })).d.count
  await c.post('/logs/purge', { query: q, from, to, expect: pre })
  ok('chosen lines are deleted on every shard and replica', await until(async () => (await each("SELECT count() FROM logs.logs WHERE service = 'api' AND attrs['what'] = 'packed'")).every((x) => x === 0) && (await total()) === sent - pre, 60e3), [pre, await total(), sent])
  ok('retention is set everywhere', (await c.put('/settings/retention', { days: 12, metricDays: 5, traceDays: 3, maxGb: 0, diskPercent: 0, coldDays: 0, rules: [{ levels: ['error'], days: 20 }] })).s === 204 && await until(async () => (await each("SELECT count() FROM system.tables WHERE database = 'logs' AND ((name = 'logs' AND create_table_query LIKE '%toIntervalDay(20)%') OR (name = 'spans' AND create_table_query LIKE '%toIntervalDay(3)%'))")).every((x) => x === 2)))

  // ---- yedek: küme → küme, küme → tek sunucu, tek sunucu → küme
  const backup = async (x) => { const k = (await x.get('/backups')).d.items.length; await x.post('/backups'); return until(async () => { const d = (await x.get('/backups')).d; return d.job?.status === 'failed' ? { error: d.job.error } : d.items.length > k && d.job?.status === 'done' && d.items[0] }, 60e3) }
  const kept = await total(), full = await backup(c)
  ok('backup of the cluster', full?.shards === 2, full)
  await batch(50); await until(async () => (await total()) === kept + 50)
  const inc = await backup(c)
  ok('only what is new the second time', inc?.base === full?.name && inc.bytes < full.bytes, inc)
  await batch(50)
  const restore = async (x, b) => { await x.post(`/backups/${b}/restore`); return until(async () => { const d = await x.get('/backups'); if (d.s === 401) await x.login(); return d.d.job?.kind === 'restore' && d.d.job.status !== 'running' && d.d.job }, 90e3) }
  const back = await restore(c, inc.name)
  ok('restored on the cluster', back?.status === 'done' && await until(async () => (await total()) === kept + 50 && (await states()) === '2222'), [back, await total(), kept])
  ok('restored lines are on both shards and replicas', await until(async () => { const [a, a2, b, b2] = await each('SELECT count() FROM logs.logs'); return a > 0 && b > 0 && a === a2 && b === b2 && a + b === kept + 50 }), await each('SELECT count() FROM logs.logs'))
  await batch(10)
  ok('new lines arrive after the restore', await until(async () => (await total()) === kept + 60), [await total(), kept])
  await s.stop()
  const one = await server('solo', 18367, { CLICKHOUSE_URL: url('a'), ...store }); opened.push(one)
  const o = one.client(); await o.login()
  const moved = await restore(o, inc.name)
  const o2 = one.client(); await o2.login()
  ok('a cluster backup opens on a single server', moved?.status === 'done' && await until(async () => (await total(o2)) === kept + 50), [moved, await total(o2)])
  const single = await backup(o2)
  await one.stop()
  const two = await server('second', 18368, { CLICKHOUSE_URL: CLUSTER, ...store }); opened.push(two)
  const w = two.client(); await w.login()
  const grown = await restore(w, single.name)
  const w2 = two.client(); await w2.login()
  ok('a single server moves to a cluster by its backup', single.shards === 0 && grown?.status === 'done' && await until(async () => (await total(w2)) === kept + 50) && (await sql('SELECT count() FROM second.logs', DB.b)) > 0, [grown, await total(w2)])
  ok('users come along', (await w2.get('/users')).d.some((u) => u.userName === 'ann'))
} catch (e) { r.bad++; console.log('FAIL ' + e.stack) } finally {
  for (const x of opened) { if (r.bad) console.log(x.out.split('\n').filter((l) => /warn|fail|crit|Exception/.test(l)).slice(-14).map((l) => '     server: ' + l.slice(0, 400)).join('\n')); await x.stop() }
  if (!process.env.KEEP) down(); cleanup()
}
console.log(r.bad ? `\n${r.bad} of ${r.n} checks failed` : `\nall ${r.n} checks passed`)
process.exit(r.bad ? 1 : 0)
