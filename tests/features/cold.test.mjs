// Soğuk depo: eski günler S3'e taşınır, aranabilir kalır; boyut sınırı silmek yerine taşır.
import { COLD, bucket, server, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  await bucket('cold')
  if (!(await until(async () => (await sql('SELECT 1', COLD)) === '1', 60e3))) throw new Error('database with cold storage did not start')
  const q = (x) => sql(x, COLD)
  const s = await server('cold', port, { CLICKHOUSE_URL: `http://localhost:${COLD}`, JANITOR_SECONDS: 1 }); opened.push(s)
  const c = s.client(); await c.login()
  ok('cold storage is seen', (await c.get('/settings/retention')).d.cold === true)
  const put = (b) => c.put('/settings/retention', { days: 30, metricDays: 30, traceDays: 7, maxGb: 0, diskPercent: 0, coldDays: 7, rules: [], ...b })
  await put()
  const add = (day, n = 2000) => q(`INSERT INTO cold.logs (id, ts, level, service, env, pattern_id, template, message, duration_ms) SELECT number + ${day * 1e6}, now64(9) - INTERVAL ${day} DAY, 'info', 'api', 'prod', 5, 'old day', concat('day ${day} ', randomString(200)), nan FROM numbers(${n})`)
  await add(10); await add(3); await add(0)
  const where = async (day) => q(`SELECT DISTINCT disk_name FROM system.parts WHERE active AND database = 'cold' AND table = 'logs' AND partition = toString(today() - ${day})`)
  ok('old days move to S3', await until(async () => (await where(10)).startsWith('cold')), await where(10))
  ok('recent days stay', (await where(3)) === 'default' && (await where(0)) === 'default', [await where(3), await where(0)])
  const rows = (await c.get('/search?from=30d&limit=1&query=' + encodeURIComponent('message ~ "day 10"'))).d
  ok('moved lines stay searchable', rows.rows?.length === 1, rows)
  await put({ maxGb: 0.0000005 })
  ok('size limit moves instead of deleting', await until(async () => (await where(3)).startsWith('cold')) && (await q('SELECT count() FROM cold.logs')) === '6000', [await where(3), await q('SELECT count() FROM cold.logs')])
  ok('today stays on the local disk', (await where(0)) === 'default')
}
