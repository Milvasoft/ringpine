// Saklama kuralları, boyut sınırı, disk uyarısı ve logların kalıcı silinmesi.
import { server, sleep, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('retention', port, { JANITOR_SECONDS: 1 }); opened.push(s)
  const c = s.client(); await c.login()
  await c.post('/projects', { id: 'shop', name: 'Shop' })
  const first = (await c.get('/settings/retention')).d
  ok('defaults come from the environment', first.days === 30 && first.fromSettings === false && first.disks.length > 0 && first.cold === false, first)
  ok('bad values are refused', (await c.put('/settings/retention', { days: 0, metricDays: 1, traceDays: 1 })).d.error === 'days_invalid')
  let id = 1
  const add = (n, day, level, service, project = '', text = 'line') => sql(`INSERT INTO retention.logs (id, ts, level, service, env, pattern_id, template, message, project, duration_ms) SELECT ${id++ * 1e6} + number, now64(9) - INTERVAL ${day} DAY, '${level}', '${service}', 'prod', cityHash64('${text}'), '${text}', '${text}', '${project}', nan FROM numbers(${n})`)
  const count = async (w = '1') => Number(await sql(`SELECT count() FROM retention.logs WHERE ${w}`))
  await add(100, 5, 'debug', 'api'); await add(100, 5, 'error', 'api'); await add(50, 5, 'debug', 'api', 'shop'); await add(70, 12, 'info', 'noisy-1'); await add(40, 0, 'debug', 'api')
  const put = (b) => c.put('/settings/retention', { days: 30, metricDays: 10, traceDays: 7, maxGb: 0, diskPercent: 0, coldDays: 0, rules: [], ...b })
  const saved = await put({ rules: [{ levels: ['error', 'fatal'], days: 90 }, { project: 'default', levels: ['debug'], days: 3 }, { service: 'noisy-*', days: 7 }] })
  ok('policy is saved', saved.s === 204, saved.d)
  ok('short rules delete only their lines', await until(async () => (await count("level = 'debug' AND project = '' AND ts < now() - 86400")) === 0 && (await count("service = 'noisy-1'")) === 0), [await count("level = 'debug' AND project = ''"), await count("service = 'noisy-1'")])
  await add(10, 35, 'error', 'api')
  ok('everything else stays', (await count("level = 'error'")) === 110 && (await count("project = 'shop'")) === 50 && (await count("level = 'debug' AND ts > now() - 86400")) === 40)
  const loose = await sql(`SELECT name FROM system.tables WHERE database = 'retention' AND engine LIKE '%MergeTree' AND NOT (create_table_query LIKE '%fsync_after_insert = 1%' AND create_table_query LIKE '%fsync_part_directory = 1%' AND create_table_query LIKE '%min_compressed_bytes_to_fsync_after_merge = 1%')`)
  ok('every table writes through to the disk before a line leaves the queue', loose.trim() === '' && Number(await sql(`SELECT count() FROM system.tables WHERE database = 'retention' AND engine LIKE '%MergeTree'`)) > 20, loose)
  const ddl = await sql('SHOW CREATE TABLE retention.logs'), mddl = await sql('SHOW CREATE TABLE retention.metrics')
  ok('table keeps the longest rule', ddl.includes('toIntervalDay(90)') && mddl.includes('toIntervalDay(10)'), ddl.slice(-300))
  ok('late lines inside the longest rule keep their time', (await s.send([{ '@t': new Date(Date.now() - 60 * 864e5).toISOString(), '@mt': 'late error', '@l': 'Error', service: 'api' }])).status === 201 && await until(async () => (await count("message = 'late error' AND ts < now() - 86400 * 59")) === 1))

  // ---- silme
  await sql(`INSERT INTO retention.logs (id, ts, level, service, env, version, pattern_id, template, message, duration_ms) VALUES (1, now64(9) - 60, 'info', 'crm', 'prod', '1.0', 501, 'secret of ada', 'secret of ada', nan), (2, now64(9) - 60, 'info', 'crm', 'prod', '1.0', 502, 'visit {n}', 'visit 1', nan), (3, now64(9) - 60, 'info', 'crm', 'prod', '1.0', 502, 'visit {n}', 'visit 2 secret', nan), (4, now64(9) - 60, 'info', 'gone', 'prod', '1.0', 503, 'secret gone', 'secret gone', nan)`)
  const q = { query: 'secret', from: '1h' }
  const p = await c.post('/logs/purge/preview', q)
  ok('preview counts', p.d.count === 3, p.d)
  ok('a time range is required', (await c.post('/logs/purge', { query: 'secret', expect: 3 })).d.error === 'range_required')
  await add(500, 0, 'info', 'crm', '', 'secret flood')
  const changed = await c.post('/logs/purge', { ...q, expect: 3 })
  ok('a much larger match needs a new confirmation', changed.s === 409 && changed.d.count === 503, changed)
  await sql("ALTER TABLE retention.logs DELETE WHERE template = 'secret flood' SETTINGS mutations_sync = 1")
  ok('delete is accepted', (await c.post('/logs/purge', { ...q, expect: 3 })).s === 202)
  const done = await until(async () => { const l = (await c.get('/logs/purge')).d; return l[0].status !== 'waiting' && l[0].status !== 'running' && l[0] })
  ok('delete finishes', done.status === 'done' && done.count === 3, done)
  ok('only matching lines are gone', (await count("service = 'crm'")) === 1 && (await count("service = 'gone'")) === 0)
  ok('a pattern without lines is gone, texts included', (await sql('SELECT count() FROM retention.patterns WHERE pattern_id IN (501, 503)')) === '0' && Number(await sql('SELECT count() FROM retention.patterns WHERE pattern_id = 502')) > 0)
  ok('counts are corrected', (await sql('SELECT sum(count) FROM retention.pattern_minutes WHERE pattern_id = 502')) === '1', await sql('SELECT * FROM retention.pattern_minutes WHERE pattern_id = 502'))
  ok('a service without lines loses its deploys', (await sql("SELECT count() FROM retention.versions WHERE service = 'gone'")) === '0' && (await sql("SELECT count() FROM retention.versions WHERE service = 'crm'")) !== '0')
  ok('it is written to the activity log', (await c.get('/activity?action=logs.')).d.some((a) => a.action === 'logs.delete' && a.detail.includes('3 lines')))
  await c.post('/users', { userName: 'mem', roles: ['member'], password: 'temp-password-1' })
  const mem = s.client(); await mem.login('mem', 'temp-password-1'); await mem.post('/me/password', { current: 'temp-password-1', password: 'own-password-12' })
  ok('members cannot delete', (await mem.post('/logs/purge', { ...q, expect: 0 })).s === 403)

  // ---- boyut sınırı
  await sql("INSERT INTO retention.logs (id, ts, level, service, env, pattern_id, template, message, duration_ms) SELECT number, now64(9) - INTERVAL (8 + number % 2) DAY, 'info', 'fat', 'prod', 1, 'fat', concat(randomString(2000), toString(number)), nan FROM numbers(20000)")
  const size = Number(await sql("SELECT sum(bytes_on_disk) FROM system.parts WHERE active AND database = 'retention'"))
  ok('test data is over the limit', size > 25e6, size)
  await put({ maxGb: (size * 0.7) / 2 ** 30, rules: [{ levels: ['error'], days: 90 }] })
  ok('size limit drops the oldest days first', await until(async () => (await count("service = 'fat' AND toDate(ts) = today() - 9")) === 0), await count("service = 'fat'"))
  ok('and stops when it fits', (await count("service = 'fat' AND toDate(ts) = today() - 8")) > 0 && (await count('ts > now() - 86400')) > 0)

  await put({ diskPercent: 1 })
  ok('disk warning', await until(async () => (await c.get('/notices')).d.some((x) => x.data.problem === 'disk' && x.status === 'firing')))
  await put({ diskPercent: 99 })
  const ended = async () => (await c.get('/notices')).d.some((x) => x.data.problem === 'disk' && x.status === 'resolved')
  // Yedek klasörü testi çalıştıran makinenin diskindedir; o disk gerçekten doluysa (sınırdan 3 puan aşağısı) uyarı kapanmamalı
  const used = Math.max(...(await c.get('/settings/retention')).d.disks.map((d) => 100 - (100 * d.free) / d.total))
  if (used < 96) ok('disk warning ends', await until(ended))
  else { await sleep(5000); ok('disk warning stays while a disk is full', !(await ended()), used) }
}
