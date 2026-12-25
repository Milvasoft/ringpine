// Prometheus biçiminde ölçüm alma ve PromQL ile okuma.
import { server, until } from './lib.mjs'

const varint = (n) => { const b = []; let v = BigInt(n); do { let x = Number(v & 0x7fn); v >>= 7n; if (v) x |= 0x80; b.push(x) } while (v); return Buffer.from(b) }
const field = (n, body) => Buffer.concat([varint(n << 3 | 2), varint(body.length), body])
const text = (n, s) => field(n, Buffer.from(s))
const sample = (v, ms) => { const d = Buffer.alloc(9); d[0] = 1 << 3 | 1; d.writeDoubleLE(v, 1); return field(2, Buffer.concat([d, Buffer.from([2 << 3]), varint(ms)])) }
const series = (labels, points) => field(1, Buffer.concat([...Object.entries(labels).map(([k, v]) => field(1, Buffer.concat([text(1, k), text(2, v)]))), ...points.map(([v, ms]) => sample(v, ms))]))
// Sıkıştırmadan da geçerli snappy: boy, sonra düz parçalar
const snappy = (b) => { const out = [varint(b.length)]; for (let i = 0; i < b.length; i += 60) { const p = b.subarray(i, i + 60); out.push(Buffer.from([(p.length - 1) << 2]), p) } return Buffer.concat(out) }

export default async function (ok, { port, opened }) {
  const s = await server('prometheus', port); opened.push(s)
  const c = s.client(); await c.login()
  const key = async (b) => (await c.post('/keys', b)).d.secret
  await c.post('/projects', { id: 'room-a', name: 'A' }); await c.post('/projects', { id: 'room-b', name: 'B' })
  const [wa, wb, read, ra] = [await key({ name: 'wa', scope: 'ingest', project: 'room-a' }), await key({ name: 'wb', scope: 'ingest', project: 'room-b' }), await key({ name: 'r', scope: 'read' }), await key({ name: 'ra', scope: 'read', project: 'room-a' })]
  const send = (path, body, k, h = {}) => fetch(s.base + path, { method: 'POST', headers: { authorization: 'Bearer ' + k, ...h }, body })
  const get = async (path, args, k = read, post = false, h = {}) => {
    const q = new URLSearchParams(args), r = await fetch(s.base + '/api/v1' + path + (post ? '' : '?' + q), { method: post ? 'POST' : 'GET', body: post ? q : undefined, headers: { authorization: 'Bearer ' + k, ...h } })
    return { s: r.status, d: await r.json().catch(() => null) }
  }
  const one = async (query, k = ra, time = end / 1000) => (await get('/query', { query, time }, k)).d

  const end = Math.floor(Date.now() / 60000) * 60000, at = (i) => end - (10 - i) * 60000
  const lines = ['# TYPE hits_total counter', '# TYPE mem gauge']
  for (let i = 0; i <= 10; i++) {
    lines.push(`hits_total{app="shop",class="2xx",job="web",instance="n1"} ${i * 60} ${at(i)}`, `hits_total{app="shop",class="5xx",job="web",instance="n1"} ${i * 6} ${at(i)}`)
    lines.push(`mem{app="shop"} ${i * 10} ${at(i)}`, `mem{app="blog"} 5 ${at(i)}`, `lat_bucket{le="0.1"} ${i * 50} ${at(i)}`, `lat_bucket{le="0.5"} ${i * 90} ${at(i)}`, `lat_bucket{le="+Inf"} ${i * 100} ${at(i)}`)
  }
  const first = await send('/api/v1/import/prometheus', lines.join('\n') + '\n', wa)
  ok('text format is accepted', first.status === 204, first.status)
  ok('own path works too', (await send('/ingest/prometheus', `mem{app="other"} 77 ${end}\n`, wb)).status === 204)
  const bad = await send('/ingest/prometheus', 'fine 1\nbroken{ 1\n', wa)
  ok('a broken line is named', bad.status === 400 && (await bad.text()).includes('line 2'))
  ok('no key, no write', (await send('/api/v1/import/prometheus', 'a 1', 'nope')).status === 401 && (await send('/api/v1/write', 'a', 'nope')).status === 401)
  ok('a read key cannot write', (await send('/api/v1/import/prometheus', 'a 1', read)).status === 401)
  const rw = await send('/api/v1/write', snappy(series({ __name__: 'rw_total', app: 'shop' }, [[1, at(9)], [61, at(10)]])), wa, { 'content-type': 'application/x-protobuf', 'content-encoding': 'snappy', 'x-prometheus-remote-write-version': '0.1.0' })
  ok('remote write is accepted', rw.status === 204, rw.status)

  const mem = await until(async () => { const d = await one('mem'); return d.data?.result.length === 2 && d }, 20e3)
  ok('instant query', mem && mem.data.resultType === 'vector' && JSON.stringify(mem.data.result.map((r) => [r.metric, r.value])) === JSON.stringify([[{ __name__: 'mem', app: 'blog' }, [end / 1000, '5']], [{ __name__: 'mem', app: 'shop' }, [end / 1000, '100']]].sort()) || mem.data.result.map((r) => r.value[1]).sort().join() === '100,5', mem)
  const v = async (q, k) => (await one(q, k)).data?.result.map((r) => [Object.entries(r.metric).map((x) => x.join('=')).join(), Math.round(r.value[1] * 1e6) / 1e6].join(' ')).sort().join('; ')
  const same = async (name, q, want, k) => { const got = await v(q, k); ok(name, got === want, { q, got, want }) }
  await same('labels come back as sent', 'hits_total{class="5xx"}', '__name__=hits_total,app=shop,class=5xx,instance=n1,job=web 60')
  await same('rate', 'sum(rate(hits_total{app!="",class!="1xx"}[5m])) by (app)', 'app=shop 1.1')
  await same('increase by two labels', 'sum(increase(hits_total[5m])) by (app, class)', 'app=shop,class=2xx 300; app=shop,class=5xx 30')
  await same('last over time', 'sum(last_over_time(mem[3m]))', ' 105')
  await same('count by name', 'count(last_over_time({app="shop"}[60s])) by (__name__)', '__name__=hits_total 2; __name__=mem 1; __name__=rw_total 1')
  await same('and', 'deriv(mem[8m]) * 60 and (count_over_time(mem[8m]) > 7)', 'app=blog 0; app=shop 10')
  await same('minus of two metrics', 'sum(mem) - sum(rw_total)', ' 44')
  await same('regular expression', '{__name__=~"rw_.*|mem", app=~"sh.p"}', '__name__=mem,app=shop 100; __name__=rw_total,app=shop 61')
  await same('histogram quantile', 'histogram_quantile(0.7, sum(rate(lat_bucket[5m])) by (le))', ' 0.3')
  await same('disk full forecast', 'predict_linear(mem{app="shop"}[8m], 600)', 'app=shop 200')

  // ---- oda ayrımı
  ok('a project key sees only its project', (await v('mem', ra)) === '__name__=mem,app=blog 5; __name__=mem,app=shop 100')
  ok('a key for all projects tells them apart', (await v('mem{app="other"}', read)) === '__name__=mem,app=other,project=room-b 77', await v('mem{app="other"}', read))
  ok('the header narrows', (await get('/query', { query: 'count(mem)', time: end / 1000 }, read, false, { 'x-project': 'room-b' })).d.data.result[0].value[1] === '1')
  ok('it cannot widen', (await get('/query', { query: 'mem', time: end / 1000 }, ra, false, { 'x-project': 'room-b' })).d.data.result.length === 0)
  ok('other lists are separate too', !(await get('/label/app/values', {}, ra)).d.data.includes('other') && (await get('/series', { 'match[]': 'mem{app="other"}' }, ra)).d.data.length === 0)

  // ---- aralık
  const range = (await get('/query_range', { query: 'mem{app="shop"}', start: at(0) / 1000, end: end / 1000, step: '60' }, ra, true)).d
  ok('range query by POST', range.data?.resultType === 'matrix' && range.data.result[0].values.map((x) => x[1]).join() === '0,10,20,30,40,50,60,70,80,90,100', range)
  // Kısaltılmış okuma ile tam okuma aynı sonucu vermeli: alt sorgu kısaltmayı kapatır
  const p = { start: at(0) / 1000 + 17, end: end / 1000 + 400, step: '45' }
  const quick = (await get('/query_range', { query: 'mem', ...p }, ra)).d, full = (await get('/query_range', { query: 'last_over_time(mem[1s:1s])', ...p }, ra)).d
  ok('thinned reading changes nothing', quick.data.result.length === 2 && JSON.stringify(quick) === JSON.stringify(full), [quick, full])
  ok('a series ends five minutes after its last value', quick.data.result[0].values.at(-1)[0] < end / 1000 + 300)

  ok('labels', JSON.stringify((await get('/labels', {}, ra)).d.data) === '["__name__","app","class","instance","job","le"]', (await get('/labels', {}, ra)).d)
  ok('label values', (await get('/label/__name__/values', {}, ra)).d.data.join() === 'hits_total,lat_bucket,mem,rw_total')
  ok('series', (await get('/series', { 'match[]': 'hits_total' }, ra)).d.data.length === 2)
  ok('metadata', (await get('/metadata', {}, ra)).d.data.hits_total[0].type === 'counter')
  ok('number', JSON.stringify((await get('/query', { query: '1+1', time: '5' })).d) === '{"status":"success","data":{"resultType":"scalar","result":[5,"2"]}}')
  const wrong = await get('/query', { query: 'rate(mem)' })
  ok('an error looks like Prometheus', wrong.s === 400 && wrong.d.status === 'error' && wrong.d.errorType === 'bad_data' && wrong.d.error.includes('range'), wrong)
  ok('quotes in a value stay a value', (await get('/query', { query: `mem{app="x' OR 1=1 --"}` })).d.data.result.length === 0)
  ok('too many points are refused', (await get('/query_range', { query: 'mem', start: 0, end: end / 1000, step: 1 })).s === 400)
  ok('no key, no read', (await get('/query', { query: '1' }, 'nope')).s === 401)

  // ---- OpenTelemetry ölçümü de aynı yerden okunur
  const dp = { timeUnixNano: String(BigInt(end) * 1000000n), attributes: [{ key: 'http.route', value: { stringValue: '/a' } }] }
  await fetch(s.base + '/v1/metrics', { method: 'POST', headers: { 'content-type': 'application/json', authorization: 'Bearer ' + wa }, body: JSON.stringify({ resourceMetrics: [{ resource: { attributes: [{ key: 'service.name', value: { stringValue: 'api' } }] }, scopeMetrics: [{ metrics: [
    { name: 'pool.used', gauge: { dataPoints: [{ ...dp, asDouble: 4 }] } }, { name: 'http.time', histogram: { aggregationTemporality: 2, dataPoints: [{ ...dp, count: '10', sum: 2.5, bucketCounts: [], explicitBounds: [] }] } }] }] }] }) })
  const otel = await until(async () => (await v('{"pool.used", "http.route"="/a", service="api"}', ra)) || null, 20e3)
  ok('OpenTelemetry gauge', otel === '__name__=pool.used,http.route=/a,service=api 4', otel)
  await same('OpenTelemetry histogram', '{"http.time_sum"} / ignoring(x) {"http.time_count"}', 'http.route=/a,service=api 0.25')
  ok('the metric screen sees them', (await c.get('/metrics?from=1h')).d.some((m) => m.name === 'hits_total' && m.service === 'web'))

  // ---- alarmların dayandığı kesin artış ve sınırlar
  const now = Math.floor(Date.now() / 60000) * 60000, m = (name, values, l = '') => values.map((x, i) => `${name}{app="a",room="r1"${l}} ${x} ${now - (values.length - 1 - i) * 60000}`).join('\n')
  await send('/api/v1/import/prometheus', [m('born_total', [3, 5, 5, 9]), m('one_total', [4]), m('late_total', [5000, 5002, 5002, 5009]), m('run_total', [104, 110, 110, 111, 115, 120]), m('reset_total', [100, 110, 2, 4, 4, 6]), m('usage', [1, 1, 1, 1, 1, 1, 1], ',SOURCE="app"')].join('\n'), wa)
  const exact = async (q) => (await one(q, ra, now / 1000)).data?.result?.map((x) => x.value[1]).join()
  const got = []; for (const x of ['born', 'one', 'late', 'run', 'reset']) got.push(await exact(`sum(increase_exact(${x}_total{app!=""}[5m])) by (app, class)`))
  ok('exact increase counts whole events', got.join(' ') === '9 4 9 16 16', got)
  ok('the start of a range is outside it', (await exact('sum(sum_over_time(usage{room=~"r1|r2"}[300s])) by (app, room) / 5')) === '1')
  const names = (await one('count(last_over_time({app="a",room="r1",SOURCE="app"}[600s])) by (__name__)', ra, now / 1000)).data.result
  ok('a selector without a name keeps the names', names.length === 1 && names[0].metric.__name__ === 'usage', names)
  ok('two metrics with the same labels', (await exact('last_over_time(run_total[10m]) - last_over_time(reset_total[10m])')) === '114')
  const odd = await get('/query_range', { query: 'usage', start: now / 1000 - 100, end: now / 1000 - 7, step: 31, nocache: 1 }, ra)
  ok('start is not rounded, unknown arguments are ignored', odd.s === 200 && odd.d.data.result[0].values.map((x) => x[0] - (now / 1000 - 100)).join() === '0,31,62,93', odd.d)

  // ---- uzun pencere veritabanında toplanır; alt sorgu içindeki aynı soru ölçüm ölçüm okunur, sonuç aynı olmalı
  const hour = Math.floor(Date.now() / 3600000) * 3600000, long = []
  for (let i = 0; i < 480; i++) {
    const t = hour - i * 45000
    long.push(`lv{app="a"} ${(i * 37 % 101) / 10} ${t}`, `lv{app="b"} ${i % 60 === 7 ? 'NaN' : -i} ${t}`)
    if (i % 90 === 0) long.push(`lv{app="c"} ${i === 90 ? '+Inf' : i} ${t}`)
    if (i > 100 && i < 200) long.push(`lv{app="d"} NaN ${t}`)
  }
  await send('/api/v1/import/prometheus', long.join('\n') + '\n', wa)
  const point = (i) => ({ startTimeUnixNano: String(BigInt(hour - 1200000 * (i + 1)) * 1000000n), timeUnixNano: String(BigInt(hour - 1200000 * i) * 1000000n), attributes: [{ key: 'app', value: { stringValue: 'otel' } }] })
  await fetch(s.base + '/v1/metrics', { method: 'POST', headers: { 'content-type': 'application/json', authorization: 'Bearer ' + wa }, body: JSON.stringify({ resourceMetrics: [{ resource: { attributes: [] }, scopeMetrics: [{ metrics: [
    { name: 'ld', sum: { aggregationTemporality: 1, isMonotonic: true, dataPoints: [0, 1, 2, 3, 4, 5, 6].map((i) => ({ ...point(i), asDouble: i + 1 })) } },
    { name: 'lh', histogram: { aggregationTemporality: 1, dataPoints: [0, 1, 2, 3, 4, 5, 6].map((i) => ({ ...point(i), count: String(i + 2), sum: i + 0.5, bucketCounts: [], explicitBounds: [] })) } }] }] }] }) })
  await until(async () => (await v('count_over_time(lh_count[6h])', ra)) || null, 20e3)
  const rows = (r) => (r.data?.result ?? []).map((x) => [Object.entries(x.metric).sort().join(), (x.values ?? [x.value]).map(([t, y]) => [t, Number.isFinite(+y) ? Math.round(y * 1e6) / 1e6 : y])]).sort((a, b) => a[0] < b[0] ? -1 : 1)
  const bad2 = []; let asked = 0
  for (const m of ['lv', 'ld', 'lh_sum', 'lh_count']) for (const f of ['sum', 'count', 'avg', 'min', 'max', 'present']) {
    const x = (w, tail = '') => `${f}_over_time(${m}[${w}]${tail})`, raw = (q) => `last_over_time(${q}[1s:1s])`
    for (const [q, h] of [[x('5h'), 0], [x('2h', ' offset 1h'), 0], [x('1h', ` @ ${hour / 1000 - 3600}`), 3600], [x('2h'), 3600], [x('1h'), 7200], [x('90m', ' offset 10m'), 1800], [x('3h', ' @ end()'), 3600], [`sum(${x('4h')}) by (app)`, 0]]) {
      const ask = async (e) => rows(h ? (await get('/query_range', { query: e, start: hour / 1000 - 14400, end: hour / 1000, step: h }, ra)).d : await one(e, ra, hour / 1000))
      const [a, b] = await Promise.all([ask(q), ask(raw(q))]); asked++
      if (!a.length || JSON.stringify(a) !== JSON.stringify(b)) bad2.push({ q, h, a: JSON.stringify(a).slice(0, 300), b: JSON.stringify(b).slice(0, 300) })
    }
  }
  ok(`${asked} long windows added up in the database equal reading every sample`, bad2.length === 0, bad2.slice(0, 3))

  // ---- aynı istek kimliği ikinci kez yazılmaz
  const twice = (n = 0) => `once{app="x"} 1 ${now - n}\nonce{app="x"} 1 ${now - 86400000 - n}\n`, id = { 'x-batch-id': 'batch-1' }
  const sent = []; for (const [k, h, n] of [[wa, id], [wa, id], [wb, id], [wa, { 'x-batch-id': 'batch-2' }], [wa, {}, 1], [wa, {}, 2]]) sent.push((await send('/api/v1/import/prometheus', twice(n), k, h)).status)
  ok('a repeated batch is accepted', sent.every((x) => x === 204), sent)
  const stored = async (k) => (await v('sum(count_over_time(once[2d]))', k))
  ok('but written once; other ids, other keys and requests without an id are written', (await stored(ra)) === ' 8' && (await v('sum(count_over_time(once{project="room-b"}[2d]))', read)) === ' 2', [await stored(ra), await stored(read)])
}
