// İzleri seçerek saklama ve yerin projeler arasında paylaşılması.
import { server, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('thinning', port, { JANITOR_SECONDS: 1 }); opened.push(s)
  const c = s.client(); await c.login()
  await c.post('/projects', { id: 'shop', name: 'Shop' }); await c.post('/projects', { id: 'quiet', name: 'Quiet' })
  const base = { days: 30, metricDays: 30, traceDays: 30, maxGb: 0, diskPercent: 0, coldDays: 0, rules: [] }
  const put = (b) => c.put('/settings/retention', { ...base, ...b })
  ok('off by default', (await c.get('/settings/retention')).d.traces.length === 0 && (await c.get('/settings/retention')).d.thinnedFrom === null)
  ok('bad share is refused', (await put({ traces: [{ percent: 101 }] })).d.error === 'trace_rule_invalid')
  ok('unknown project is refused', (await put({ traces: [{ project: 'nope', percent: 5 }] })).d.error === 'project_unknown')

  // Dört saat önceki bir saat: her izde bir giriş, iki iç adım
  const span = (from, n, { ms = 10, status = "''", project = '', name = "'GET /a'", at = 'number % 3600', tag }) => sql(`INSERT INTO thinning.spans (ts, trace_id, span_id, parent_id, name, kind, service, duration_ms, status, project)
    SELECT toStartOfHour(now()) - INTERVAL 4 HOUR + INTERVAL ${at} SECOND + INTERVAL k MILLISECOND, lower(hex(MD5(concat('${tag}', toString(number))))), toString(k), if(k = 0, '', '0'), if(k = 0, ${name}, 'step'), if(k = 0, 'server', 'internal'), 'web', if(k = 0, ${ms}, 1), if(k = 2, ${status}, ''), '${project}' FROM numbers(${from}, ${n}) ARRAY JOIN [0, 1, 2] AS k`)
  await span(0, 20000, { tag: 'plain' }); await span(0, 200, { tag: 'bad', status: "'error'" }); await span(0, 7000, { tag: 'slow', ms: 5000 }); await span(0, 1000, { tag: 'other', project: 'shop' })
  await span(0, 3, { tag: 'rare', name: "'nightly'", at: '1800 + number' })
  await span(0, 50, { tag: 'logged' })
  // Kökü bir saatte, adımları sonraki saatte: iki saat ayrı ayrı elenir ama iz bölünmez
  await sql(`INSERT INTO thinning.spans (ts, trace_id, span_id, parent_id, name, kind, service, duration_ms, status, project)
    SELECT toStartOfHour(now()) - INTERVAL 4 HOUR - INTERVAL 5 MILLISECOND + INTERVAL k * 10 MILLISECOND, 'edge', toString(k), if(k = 0, '', '0'), 'edge', if(k = 0, 'server', 'internal'), 'web', 20, '', '' FROM (SELECT arrayJoin([0, 1, 2]) AS k)`)
  await sql("INSERT INTO thinning.logs (id, ts, level, service, message, trace_id, duration_ms) SELECT number + 1, toStartOfHour(now()) - INTERVAL 4 HOUR + INTERVAL number SECOND, 'error', 'web', 'x', lower(hex(MD5(concat('logged', toString(number))))), nan FROM numbers(50)")
  const kept = async (tag, n) => Number(await sql(`SELECT uniqExact(trace_id) FROM thinning.spans WHERE trace_id IN (SELECT lower(hex(MD5(concat('${tag}', toString(number))))) FROM numbers(${n}))`))
  const h = 3600e3, from = new Date(Math.floor(Date.now() / h) * h - 5 * h).toISOString(), to = new Date(Math.floor(Date.now() / h) * h - 2 * h).toISOString()
  const ops = async () => (await c.get(`/operations?from=${from}&to=${to}`)).d.map((o) => [o.project, o.name, o.count, o.errors, Math.round(o.slowest)].join(' ')).sort().join('; ')
  const before = await ops()

  ok('rules are saved', (await put({ traces: [{ project: 'shop', percent: 100 }, { percent: 10, slowMs: 1000, first: true }] })).s === 204)
  ok('lines from before the setting stay', (await kept('plain', 20000)) === 20000)
  // Ayar altı saat önce açılmış gibi
  const v = JSON.parse(await sql("SELECT value FROM thinning.meta FINAL WHERE kind = 'setting' AND key = 'retention' FORMAT TSVRaw"))
  v.ThinnedFrom = v.TracesSince = new Date(Date.now() - 6 * h).toISOString()
  await sql(`INSERT INTO thinning.meta (kind, key, value) VALUES ('setting', 'retention', '${JSON.stringify(v)}')`)
  const thin = await until(async () => { const n = await kept('plain', 20000); return n < 2500 && n })
  ok('about a tenth of the ordinary traces stays', thin > 1700 && thin < 2500, thin)
  ok('all failed traces stay', (await kept('bad', 200)) === 200)
  ok('all slow traces stay, more than one command holds', (await kept('slow', 7000)) === 7000, await kept('slow', 7000))
  ok('traces of an error log stay', (await kept('logged', 50)) === 50)
  ok('a rare operation keeps an example', (await kept('rare', 3)) >= 1)
  ok('a trace across two hours stays whole', (await sql("SELECT count() FROM thinning.spans WHERE trace_id = 'edge'")) === '3')
  ok('the other rule keeps everything', (await kept('other', 1000)) === 1000)
  ok('a trace stays whole or goes whole', (await sql("SELECT countIf(n != 3) FROM (SELECT count() AS n FROM thinning.spans GROUP BY trace_id)")) === '0')
  ok('request counts stay exact', before.length > 0 && (await ops()) === before, [before, await ops()])
  const slo = await c.post('/slos', { name: 'Web', enabled: true, source: 'traces', project: 'default', service: 'web', env: '', limitMs: 0, percent: 99, days: 7, alert: false, channels: [] })
  ok('an objective added later counts all requests', slo.s < 300 && await until(async () => Number(await sql('SELECT sum(total) FROM thinning.slo_minutes')) === 27254), [slo, await sql('SELECT sum(total) FROM thinning.slo_minutes')])
  ok('it catches up to the last full hour', await until(async () => JSON.parse(await sql("SELECT value FROM thinning.meta FINAL WHERE kind = 'job' AND key = 'thin' FORMAT TSVRaw")).Hour >= new Date(Math.floor(Date.now() / h) * h - 3 * h).toISOString().slice(0, 19)))

  // ---- yer paylaşımı: gürültülü proje kendi eskisini verir, sessiz projeye dokunulmaz
  const logs = (project, day, n) => sql(`INSERT INTO thinning.logs (id, ts, level, service, message, project, duration_ms) SELECT number, now64(9) - INTERVAL ${day} DAY, 'info', 'fat', randomPrintableASCII(1000), '${project}', nan FROM numbers(${n})`)
  for (const day of [5, 4, 3]) await logs('shop', day, 6000)
  await logs('quiet', 6, 500); await logs('quiet', 5, 500)
  const count = async (project, day) => Number(await sql(`SELECT count() FROM thinning.logs WHERE service = 'fat' AND project = '${project}' AND toDate(ts) = today() - ${day}`))
  const size = Number(await sql("SELECT sum(bytes_on_disk) FROM system.parts WHERE active AND database = 'thinning' AND table IN ('logs', 'spans', 'metrics', 'requests')"))
  await put({ maxGb: (size * 0.8) / 2 ** 30, fair: true })
  ok('the largest project gives up its oldest day', await until(async () => (await count('shop', 5)) === 0), await count('shop', 5))
  ok('the quiet project keeps its older day', (await count('quiet', 6)) === 500 && (await count('quiet', 5)) === 500 && (await count('shop', 3)) === 6000)
  await put({ fair: false, caps: [{ project: 'quiet', gb: 0.00001 }] })
  ok('a project limit works on its own', await until(async () => (await count('quiet', 6)) + (await count('quiet', 5)) === 0) && (await count('shop', 4)) === 6000)
  ok('a project has one limit', (await put({ caps: [{ project: 'quiet', gb: 1 }, { project: 'quiet', gb: 2 }] })).d.error === 'cap_invalid')
  const back = (await c.get('/settings/retention')).d
  ok('settings read back', back.caps[0].project === 'quiet' && back.fair === false && back.thinnedFrom !== null, back)
}
