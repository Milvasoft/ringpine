// Servis haritası, metrik sayfası, işlem sayfası, karşılaştırma ve pano ekleri.
import { server, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('apm', port); opened.push(s)
  const c = s.client(); await c.login()
  const post = (path, body) => fetch(s.base + path, { method: 'POST', headers: { 'x-api-key': 'test-ingest', 'content-type': 'application/json' }, body: JSON.stringify(body) })
  const attrs = (o) => Object.entries(o).map(([key, v]) => ({ key, value: { stringValue: String(v) } })), hex = (n, l) => n.toString(16).padStart(l, '0')
  const send = (service, version, spans) => post('/v1/traces', { resourceSpans: [{ resource: { attributes: attrs({ 'service.name': service, 'service.version': version, 'deployment.environment.name': 'prod' }) }, scopeSpans: [{ spans }] }] })
  // Harita biten dakikaları sayar; şimdi gönderilen adımlar en geç iki dakika içinde görünür
  // Adımlar dakika sınırına bölünmesin: yarısı sonraki dakikaya kalırsa harita önce yalnızca ilk yarıyı sayar
  const now = Date.now() - 2000, t0 = now - Math.max(0, now % 60_000 - 58_000), ns = (ms) => String(BigInt(Math.round(t0 + ms)) * 1000000n), CLIENT = 3, SERVER = 2, PRODUCER = 4, CONSUMER = 5
  const span = (trace, id, parent, name, kind, start, ms, a = {}, bad = false) => ({ traceId: hex(trace, 32), spanId: hex(trace * 100 + id, 16), ...(parent && { parentSpanId: hex(trace * 100 + parent, 16) }), name, kind, startTimeUnixNano: ns(start), endTimeUnixNano: ns(start + ms), attributes: attrs(a), ...(bad && { status: { code: 2 } }) })
  const web = [], orders = [], mailer = []
  for (let i = 1; i <= 40; i++) {
    const bad = i % 4 === 0, region = bad ? 'eu' : 'us'
    web.push(span(i, 1, 0, 'GET /cart', SERVER, i * 10, bad ? 900 : 100, { region }, bad), span(i, 2, 1, 'POST orders', CLIENT, i * 10 + 5, 80, { 'server.address': 'orders' }, bad), span(i, 5, 1, 'pay', CLIENT, i * 10 + 6, 30, { 'url.full': 'https://pay.example.com/v1/charge' }))
    orders.push(span(i, 3, 2, 'POST /orders', SERVER, i * 10 + 10, 60, {}, bad), span(i, 4, 3, 'SELECT', CLIENT, i * 10 + 20, 20, { 'db.system.name': 'postgresql', 'db.namespace': 'shop' }), span(i, 6, 3, 'send', PRODUCER, i * 10 + 30, 2, { 'messaging.system': 'kafka', 'messaging.destination.name': 'mails' }))
    mailer.push(span(i, 7, 6, 'mail', CONSUMER, i * 10 + 50, 5, { 'messaging.system': 'kafka', 'messaging.destination.name': 'mails' }))
  }
  ok('spans accepted', (await send('web', '2.0', web)).status === 200 && (await send('orders', '1.0', orders)).status === 200 && (await send('mailer', '1.0', mailer)).status === 200)
  await until(async () => (await sql(`SELECT count() FROM ${s.db}.spans`).catch(() => '0')) === '280')

  // ---- harita
  const map = await until(async () => { const d = (await c.get('/map?from=1h')).d; return d.edges?.length >= 5 && d }, 180e3, 2000)
  const node = (n) => map.nodes?.find((x) => x.name === n), edge = (a, b) => map.edges?.find((x) => x.from === node(a)?.id && x.to === node(b)?.id)
  ok('map: service to service', map && Number(edge('web', 'orders')?.count) === 40 && Number(edge('web', 'orders')?.errors) === 10, map)
  ok('map: database, queue, outside service', map && node('shop')?.kind === 'db' && node('mails')?.kind === 'queue' && node('pay.example.com')?.kind === 'external' && !!edge('orders', 'shop') && !!edge('orders', 'mails') && !!edge('mails', 'mailer') && !!edge('web', 'pay.example.com'), map)
  ok('map: numbers of a service', map && node('web')?.count === 40 && node('web')?.errors === 10 && node('web')?.q?.length === 3, node('web'))
  ok('map: environment', (await c.get('/map?from=1h&env=test')).d.nodes.length === 0)
  ok('traces: that call a database', (await c.get('/traces?from=1h&service=orders&calls=shop')).d.length === 40 && (await c.get('/traces?from=1h&calls=nothing')).d.length === 0)
  const role = (await c.post('/roles', { name: 'Web only', permissions: ['logs.read'], limits: [{ project: 'default', services: ['web'] }] })).d.id
  await c.post('/users', { userName: 'web1', name: 'web1', roles: [role], password: 'temp-password-1' })
  const w = s.client(); await w.login('web1', 'temp-password-1'); await w.post('/me/password', { current: 'temp-password-1', password: 'user-password-1' })
  const small = (await w.get('/map?from=1h')).d
  ok('map: other services stay unnamed', small.nodes.some((x) => x.kind === 'hidden') && !JSON.stringify(small).includes('orders') && !JSON.stringify(small).includes('shop'), small)

  // ---- işlem
  const op = (await c.get('/operation?from=1h&service=web&name=' + encodeURIComponent('GET /cart'))).d
  ok('operation: totals', Number(op.total?.n) === 40 && Number(op.total?.f) === 10 && op.total.q[2] > 800, op.total)
  ok('operation: durations over time', op.heat?.reduce((n, x) => n + Number(x.n), 0) === 40 && new Set(op.heat.map((x) => x.b)).size === 2, op.heat)
  const around = (await c.get(`/operation/deploy?service=web&name=${encodeURIComponent('GET /cart')}&at=${new Date(t0 - 60_000).toISOString()}`)).d
  ok('operation: around a deploy', Number(around.before?.n) === 0 && Number(around.after?.n) === 40, around)
  ok('operation: deploy in the future', (await c.get(`/operation/deploy?service=web&name=x&at=${new Date(Date.now() + 9e5).toISOString()}`)).s === 400)
  ok('operation: limited to the role', Number((await w.get('/operation?from=1h&service=orders&name=' + encodeURIComponent('POST /orders'))).d.total.n) === 0)

  // ---- karşılaştırma
  const diff = (await c.post('/compare', { source: 'traces', pick: 'errors', service: 'web', from: '1h' })).d, region = diff.differences?.find((x) => x.field === 'region')
  ok('compare: failed requests', diff.picked === 10 && diff.rest === 30 && region?.values.find((x) => x.value === 'eu')?.picked === 1 && region?.values.find((x) => x.value === 'eu')?.rest === 0, diff)
  const slow = (await c.post('/compare', { source: 'traces', pick: 'slow', slowMs: 500, service: 'web', from: '1h' })).d
  ok('compare: slow requests', slow.picked === 10 && slow.differences[0]?.field === 'region', slow)
  await s.send(Array.from({ length: 60 }, (_, i) => ({ '@mt': 'paid', '@l': i % 3 ? 'Information' : 'Error', service: 'web', tier: i % 3 ? 'free' : 'gold' }))); await s.rows(60, "message = 'paid'")
  const logs = (await c.post('/compare', { source: 'logs', pick: 'errors', query: 'service = web', from: '1h' })).d
  ok('compare: logs', logs.picked === 20 && logs.rest === 40 && logs.differences.find((x) => x.field === 'tier')?.values[0].picked === 1, logs)
  const own = (await c.post('/compare', { source: 'logs', pick: 'query', pickQuery: 'tier = gold', from: '1h' })).d
  ok('compare: own search', own.picked === 20, own)
  ok('compare: wrong input', (await c.post('/compare', { source: 'x', pick: 'errors' })).s === 400 && (await c.post('/compare', { source: 'traces', pick: 'query', pickQuery: 'a = b' })).s === 400 && (await c.post('/compare', { source: 'logs', pick: 'query', pickQuery: 'a = (' })).s === 400)

  // ---- metrikler
  const point = (host, v) => ({ asDouble: v, timeUnixNano: ns(0), attributes: attrs({ host_name: host }) })
  ok('metrics accepted', (await post('/v1/metrics', { resourceMetrics: [{ resource: { attributes: attrs({ 'service.name': 'web' }) }, scopeMetrics: [{ metrics: [{ name: 'queue.length', unit: '{items}', gauge: { dataPoints: [point('a', 4), point('b', 8)] } }] }] }] })).status === 200)
  const names = await until(async () => { const d = (await c.get('/metrics/names?from=1h')).d; return d.length && d })
  ok('metrics: list', names && names[0].name === 'queue.length' && names[0].kind === 'gauge' && names[0].services.join() === 'web', names)
  const labels = (await c.get('/metrics/labels?from=1h&name=queue.length')).d
  ok('metrics: fields', labels.find((x) => x.name === 'host_name')?.values.sort().join() === 'a,b', labels)
  const measure = { source: 'metric', metric: 'queue.length', query: 'host_name = b' }
  const one = await c.post('/dashboards/data', { kind: 'number', measure, from: '1h' })
  ok('metrics: filter', one.d.value === 8, one)
  ok('metrics: log column as filter', (await c.post('/dashboards/data', { kind: 'number', measure: { ...measure, query: 'level = error' }, from: '1h' })).s === 400)

  // ---- pano yazısı
  const board = (await c.post('/dashboards', { name: 'Wall', widgets: [{ kind: 'text', title: 'On call', text: '# Call\n- Ann\n- Bob', w: 4, h: 1 }] })).d.id
  const got = (await c.get('/dashboards/' + board)).d
  ok('dashboard: text', got.widgets?.[0].kind === 'text' && got.widgets[0].text === '# Call\n- Ann\n- Bob', got)
  ok('dashboard: text too long', (await c.post('/dashboards', { name: 'Long', widgets: [{ kind: 'text', text: 'x'.repeat(4001) }] })).s === 400)
}
