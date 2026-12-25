// Birden çok projeye yazan anahtar, birkaç projeyi birlikte okuma, alanlara göre son satır, günlük seri sınırı.
import { server, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('several', port, { JANITOR_SECONDS: 1 }); opened.push(s)
  const c = s.client(); await c.login()
  for (const id of ['red', 'blue', 'green']) await c.post('/projects', { id, name: id })
  const key = async (b) => (await c.post('/keys', { name: 'k', scope: 'ingest', ...b })).d
  const all = await key({ projects: ['*'] }), two = await key({ project: 'red', projects: ['blue'] }), one = await key({ project: 'red' })
  ok('a key can write to several projects', all.projects?.[0] === '*' && two.projects?.[0] === 'blue' && !one.projects, [all, two])
  ok('an unknown project is refused when the key is made', (await c.post('/keys', { name: 'k', scope: 'ingest', projects: ['nope'] })).d.error === 'project_unknown')
  const t0 = new Date(Date.now() - 60e3).toISOString().slice(0, 19)
  const send = (k, rows, h = {}, q = '') => fetch(s.base + '/ingest' + q, { method: 'POST', headers: { 'x-api-key': k.secret, ...h }, body: rows.map((r) => JSON.stringify({ '@t': t0 + '.5Z', service: 'web', ...r })).join('\n') })
  await send(all, [{ '@m': 'r', project: 'red' }, { '@m': 'b', project: 'blue' }, { '@m': 'own' }, { '@m': 'lost', project: 'nope' }])
  await send(two, [{ '@m': 'b2', project: 'blue' }, { '@m': 'g', project: 'green' }])
  await send(one, [{ '@m': 'stays', project: 'blue' }])
  ok('the header chooses the project of the whole request', (await send(all, [{ '@m': 'head' }], { 'x-project': 'green' })).status === 201)
  ok('a project the key may not use is refused', (await send(two, [{ '@m': 'x' }], { 'x-project': 'green' })).status === 400)
  const where = async () => (await sql("SELECT project, message, attrs['project'] FROM several.logs WHERE service = 'web' ORDER BY project, message")).split('\n').map((l) => l.replaceAll('\t', '|')).join(' ')
  const want = 'lost|nope |own| blue|b| blue|b2| green|head| red|g|green red|r| red|stays|blue'
  ok('each line goes to its project, others keep the name they asked for', await until(async () => (await where()) === want), await where())

  // ---- ölçümler ve izler de satır satır ayrılır
  const prom = (body, k = all) => fetch(s.base + '/api/v1/import/prometheus', { method: 'POST', headers: { 'x-api-key': k.secret }, body })
  await prom('load{project="red",service="a"} 1\nload{project="blue",service="a"} 2\nload{service="a"} 4')
  const read = (await c.post('/keys', { name: 'r', scope: 'read' })).d.secret
  const get = async (path) => { const r = await fetch(s.base + path, { headers: { 'x-api-key': read } }); return { s: r.status, d: await r.json() } }
  const ask = async (q, more = '') => (await get('/api/v1/query?query=' + encodeURIComponent(q) + more)).d.data?.result
  ok('metrics go to their project', (await ask('sum by (project) (load)'))?.map((x) => x.metric.project + x.value[1]).sort().join() === 'blue2,default4,red1', await ask('load'))
  const several = await ask('load{project=~"red|blue"}', '&project=red,blue,default')
  ok('several projects in one query', several?.length === 2 && (await ask('sum(load)', '&project=red,blue'))[0].value[1] === '3', several)
  ok('several projects in one search', (await get('/api/search?from=1h&project=red,blue')).d.rows?.length === 5)
  ok('a call that changes something needs one project', (await c.post('/logs/purge?project=red,blue', { query: 'x', from: '1h', to: '1m', expect: 0 })).d.error === 'one_project')
  await fetch(s.base + '/v1/traces', { method: 'POST', headers: { 'content-type': 'application/json', 'x-api-key': all.secret }, body: JSON.stringify({ resourceSpans: [{ resource: { attributes: [{ key: 'service.name', value: { stringValue: 'tr' } }, { key: 'project', value: { stringValue: 'blue' } }] }, scopeSpans: [{ spans: [{ traceId: 'a'.repeat(32), spanId: 'b'.repeat(16), name: 'x', kind: 2, startTimeUnixNano: String(BigInt(Date.now() - 1000) * 1000000n), endTimeUnixNano: String(BigInt(Date.now()) * 1000000n) }] }] }] }) })
  ok('traces go to their project', await until(async () => (await sql("SELECT project FROM several.spans WHERE service = 'tr'")) === 'blue'))

  // ---- kaldığı yer: kuyrukta bekleyen satır da sayılır, zaman nanosaniyedir
  const pod = (p, ns, n = 1) => send(all, Array.from({ length: n }, () => ({ '@t': `${t0}.${ns}Z`, '@m': 'line', service: 'pods', project: 'red', pod: p, container: 'main' })))
  await pod('p1', '123456781'); await pod('p1', '123456789'); await pod('p2', '000000007', 3)
  const last = (await get('/api/groups?fields=pod,container,app&query=service%3Dpods&from=1h&order=last&settle=true&project=red')).d
  ok('last line of each group, to the nanosecond', last.settled === true && last.groups?.length === 2 && last.groups[0].last === `${t0}.123456789Z` && last.groups[1].last === `${t0}.000000007Z` && last.groups[0].lastNs.endsWith('123456789'), last)
  ok('grouped by several fields', last.groups[1].count === 3 && last.groups[1].values.pod === 'p2' && last.groups[1].values.container === 'main' && last.groups[1].values.app === '', last)
  ok('it tells when there are more groups', (await get('/api/groups?fields=pod&query=service%3Dpods&from=1h&limit=1')).d.more === true)
  ok('at most eight fields', (await get('/api/groups?fields=a,b,c,d,e,f,g,h,i&from=1h')).s === 400)

  // ---- günlük seri sınırı
  const put = (b) => c.put('/settings/retention', { days: 30, metricDays: 30, traceDays: 30, maxGb: 0, diskPercent: 0, coldDays: 0, rules: [], ...b })
  ok('the series limit is saved', (await put({ metricSeries: 5 })).s === 204 && (await c.get('/settings/retention')).d.metricSeries === 5)
  await prom(Array.from({ length: 9 }, (_, i) => `many{id="${i}",project="green"} 1`).join('\n'))
  const count = async (w) => Number(await sql(`SELECT count() FROM several.metrics WHERE ${w}`))
  ok('new series over the limit are not stored', (await count("name = 'many'")) === 5, await count("name = 'many'"))
  await prom('many{id="0",project="green"} 2\nmany{id="8",project="green"} 2\nload{project="red",service="a"} 5')
  ok('known series and other projects go on', (await count("name = 'many' AND value = 2")) === 1 && (await count("name = 'load' AND value = 5")) === 1)
  ok('the system page counts them', (await c.get('/system')).d.ingest.rejectedSeries === 5)
  // ---- yalnızca logların sınırı: daha eski ölçümlere dokunmaz
  await sql("INSERT INTO several.logs (id, ts, service, message, duration_ms) SELECT number, now64(9) - INTERVAL (3 + number % 2) DAY, 'fat', randomPrintableASCII(1000), nan FROM numbers(4000)")
  await sql("INSERT INTO several.metrics (ts, name, kind, value) SELECT now() - INTERVAL 20 DAY, 'old', 'gauge', 1 FROM numbers(10)")
  const size = Number(await sql("SELECT sum(bytes_on_disk) FROM system.parts WHERE active AND database = 'several' AND table = 'logs'"))
  await put({ logsGb: (size * 0.7) / 2 ** 30 })
  ok('the limit of logs drops the oldest log day', await until(async () => (await sql("SELECT count() FROM several.logs WHERE service = 'fat'")) === '2000'))
  ok('older metrics stay', (await count("name = 'old'")) === 10)

  // ---- yalnızca izlerin sınırı: en çok iz tutan projenin en eski günü, önce sıradan izler
  const day = (await sql("SELECT toString(today() - 3)")), steps = (project, n, ms, status) => sql(`INSERT INTO several.spans (ts, trace_id, span_id, name, kind, service, duration_ms, status, status_message, project) SELECT toDateTime64('${day} 10:00:00', 9, 'UTC') + number % 3000, lower(hex(randomString(16))), lower(hex(randomString(8))), 'GET /x', 'server', 'sized', ${ms}, '${status}', randomPrintableASCII(300), '${project}' FROM numbers(${n})`)
  await steps('red', 4000, 5, 'ok'); await steps('red', 500, 5, 'error'); await steps('red', 500, 5000, 'ok'); await steps('green', 500, 5, 'ok')
  const kept = async () => (await sql("SELECT concat(project, ' ', multiIf(status = 'error', 'failed', duration_ms > 1000, 'slow', 'ordinary'), ' ', toString(count())) AS x FROM several.spans WHERE service = 'sized' GROUP BY project, status, duration_ms ORDER BY x")).split('\n').join()
  const heavy = Number(await sql("SELECT sum(bytes_on_disk) FROM system.parts WHERE active AND database = 'several' AND table = 'spans'"))
  const [m0, l0] = [await count('1'), await sql('SELECT count() FROM several.logs')]
  ok('the limit of traces is saved', (await put({ tracesGb: (heavy * 0.7) / 2 ** 30 })).s === 204 && (await c.get('/settings/retention')).d.tracesGb > 0)
  ok('ordinary traces of the largest project go first', await until(async () => (await kept()) === 'green ordinary 500,red failed 500,red slow 500'), await kept())
  ok('metrics and logs stay', (await count('1')) === m0 && (await sql('SELECT count() FROM several.logs')) === l0)
  await put({})

  // ---- uzun iz: kesildiği söylenir
  await sql("INSERT INTO several.spans (ts, trace_id, span_id, parent_id, name, kind, service, duration_ms, status, project) SELECT now64(9) - INTERVAL 5 MINUTE + number / 1000, 'long1', toString(number), if(number = 0, '', '0'), 'step', if(number = 0, 'server', 'internal'), 'lng', if(number = 0, 700, 1), 'ok', 'red' FROM numbers(2100)")
  const cut = async (q = '') => { const x = await c.get('/traces/long1/spans' + q); return [x.d.length, x.h.get('x-more')].join() }
  ok('a cut trace says so', (await cut()) === '2000,true' && (await cut('?limit=5000')) === '2100,' && (await cut('?limit=2100')) === '2100,', [await cut(), await cut('?limit=5000')])
  const between = async (q) => (await c.get('/traces?service=lng&from=1h&' + q)).d.length
  ok('traces between two durations', (await between('minMs=600&maxMs=800')) === 1 && (await between('maxMs=600')) === 0)

  // ---- yeniden başlayınca gün içinde görülen seriler veritabanından okunur
  await put({ metricSeries: 5 })
  await s.stop(); await s.start(); await c.login()
  await prom('many{id="1",project="green"} 3\nmany{id="7",project="green"} 3')
  ok('a restart does not reset the limit', (await count("name = 'many' AND value = 3")) === 1, await count("name = 'many' AND value = 3"))
}
