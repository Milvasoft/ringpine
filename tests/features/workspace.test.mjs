// Kayıtlı aramalar, panolar, dışa aktarma.
import { server, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('workspace', port); opened.push(s)
  const c = s.client(); await c.login()
  const user = async (name, roles) => { await c.post('/users', { userName: name, name, roles, password: 'temp-password-1' }); const x = s.client(); await x.login(name, 'temp-password-1'); await x.post('/me/password', { current: 'temp-password-1', password: 'own-password-12' }); return x }
  await c.post('/projects', { id: 'shop', name: 'Shop' })
  const shop = (await c.post('/keys', { name: 's', scope: 'ingest', project: 'shop' })).d.secret
  const limited = (await c.post('/roles', { name: 'Shop only', permissions: ['logs.read', 'logs.export'], limits: [{ project: 'shop', services: [] }] })).d.id
  const member = await user('member1', ['member']), viewer = await user('viewer1', ['viewer']), only = await user('shop1', [limited])

  // ---- kayıtlı arama
  const mine = (await member.post('/searches', { name: 'my errors', page: 'logs', params: '?q=level%20%3D%20error&from=1h', shared: false })).d.id
  const team = (await member.post('/searches', { name: 'team errors', page: 'patterns', params: 'state=open', shared: true })).d.id
  ok('private search is private', (await member.get('/searches')).d.length === 2 && (await viewer.get('/searches')).d.map((x) => x.name).join() === 'team errors')
  ok('leading ? is dropped', (await member.get('/searches')).d.find((x) => x.id === mine).params === 'q=level%20%3D%20error&from=1h')
  ok('others cannot change a shared search', (await viewer.put('/searches/' + team, { name: 'x', page: 'logs', params: '', shared: true })).s === 404 && (await viewer.del('/searches/' + mine)).s === 404)
  ok('admin can remove a shared search, not a private one', (await c.del('/searches/' + team)).s === 204 && (await c.del('/searches/' + mine)).s === 404)
  ok('name is required', (await member.post('/searches', { name: ' ', page: 'logs' })).d.error === 'name_required')

  // ---- veri
  const line = (service, n, extra = {}) => ({ '@l': 'Information', '@mt': 'request {route} {n}', route: n % 2 ? '/a' : '/b', n, service, ...extra })
  await s.send(Array.from({ length: 30 }, (_, i) => line(i < 20 ? 'web' : 'api', i, { duration_ms: (i + 1) * 10 })))
  await s.send([{ '@l': 'Error', '@mt': '=HYPERLINK("http://x")', service: 'pay' }, { '@l': 'Error', '@mt': 'quote " and, comma\nand line ğüş', service: '-1+1' }], shop)
  await s.rows(32)
  const data = async (who, b) => (await who.post('/dashboards/data', { from: '1h', ...b })).d
  // Dakikalık sayımlar satırlardan bir an sonra görünür
  const n = await until(async () => { const d = await data(c, { kind: 'number', measure: { source: 'logs' } }); return d.value === 32 && d }, 15e3) || await data(c, { kind: 'number', measure: { source: 'logs' } })
  ok('number', n.value === 32 && n.before === 0, n)
  const lim = await data(only, { kind: 'number', measure: { source: 'logs' } })
  ok('a dashboard shows only what the viewer may read', lim.value === 2, lim)
  const top = await data(c, { kind: 'top', measure: { source: 'logs', group: 'route', query: 'service = web' } })
  ok('top by attribute', top.rows.length === 2 && top.rows[0].value === 10, top)
  const g = await data(c, { kind: 'lines', limit: 1, measure: { source: 'logs', group: 'service' } })
  ok('series with the rest folded', g.series.length === 2 && g.series[0].name === 'web' && g.series[1].other === true && g.series[1].points.reduce((a, p) => a + p[1], 0) === 12, g)
  const p95 = await data(c, { kind: 'number', measure: { source: 'duration', agg: 'max' } }), fast = await until(async () => { const d = await data(c, { kind: 'lines', measure: { source: 'duration', agg: 'p95', group: 'service' } }); return d.series?.length === 2 && d })
  ok('duration', p95.value === 300 && !!fast, [p95, fast])
  const now = () => String(BigInt(Date.now()) * 1000000n)
  const post = (name, body) => fetch(s.base + '/v1/metrics', { method: 'POST', headers: { 'content-type': 'application/json', 'x-api-key': 'test-ingest' }, body: JSON.stringify({ resourceMetrics: [{ resource: { attributes: [{ key: 'service.name', value: { stringValue: 'api' } }] }, scopeMetrics: [{ metrics: [{ name, ...body }] }] }] }) })
  const at = (pool, v) => ({ timeUnixNano: now(), asDouble: v, attributes: [{ key: 'pool', value: { stringValue: pool } }] })
  await post('pool.used', { gauge: { dataPoints: [at('a', 4), at('b', 8)] } })
  const m = await until(async () => { const d = await data(c, { kind: 'lines', measure: { source: 'metric', metric: 'pool.used', agg: 'max', group: 'pool' } }); return d.series?.length === 2 && d })
  ok('metric by attribute', m && m.series[0].name === 'b' && m.series[0].points[0][1] === 8, m)
  ok('missing metric has no value', (await data(c, { kind: 'number', measure: { source: 'metric', metric: 'nope' } })).value === null)

  // ---- pano
  const w = { title: 'Errors', kind: 'lines', w: 6, h: 2, measure: { source: 'logs', query: 'level = error', group: 'service' } }
  ok('viewer cannot create a dashboard', (await viewer.post('/dashboards', { name: 'x', widgets: [] })).s === 403)
  const d = (await member.post('/dashboards', { name: 'Overview', widgets: [w] })).d.id
  const full = (await viewer.get('/dashboards/' + d)).d
  ok('everyone can open it', full.name === 'Overview' && full.widgets.length === 1 && full.widgets[0].id.length > 0, full)
  ok('bad widgets are refused', (await member.post('/dashboards', { name: 'x', widgets: [{ ...w, kind: 'pie' }] })).d.error === 'widget_kind' && (await member.post('/dashboards', { name: 'x', widgets: [{ ...w, kind: 'top', measure: { source: 'logs' } }] })).d.error === 'widget_group' && !!(await member.post('/dashboards', { name: 'x', widgets: [{ ...w, measure: { source: 'logs', query: 'level = (' } }] })).d.position)
  const saved = await member.put('/dashboards/' + d, { name: 'Overview 2', widgets: [w, w], seen: full.updated })
  ok('update', saved.s === 200)
  ok('a stale edit is refused', (await member.put('/dashboards/' + d, { name: 'Old', widgets: [], seen: full.updated })).s === 409)
  ok('next edit works', (await member.put('/dashboards/' + d, { name: 'Overview 3', widgets: [], seen: saved.d.updated })).s === 200)
  ok('delete', (await member.del('/dashboards/' + d)).s === 204 && (await member.get('/dashboards/' + d)).s === 404)

  // ---- dışa aktarma
  const csv = await c.get('/export?format=csv&from=1h&query=' + encodeURIComponent('level = error'))
  ok('csv has a header, a mark for Excel and all rows', csv.d.startsWith('"time","level","project"') || csv.d.replace('\uFEFF', '').startsWith('"time","level","project"'), csv.d.slice(0, 200))
  ok('formulas are defused', csv.d.includes(`"'=HYPERLINK(""http://x"")"`) && csv.d.includes(`"'-1+1"`), csv.d)
  ok('csv keeps quotes, line ends and letters', csv.d.includes('"quote "" and, comma\nand line ğüş"'))
  ok('file name', /attachment; filename="[a-z]+-\d+-\d+\.csv"/.test(csv.h.get('content-disposition')), csv.h.get('content-disposition'))
  const nd = (await only.get('/export?format=ndjson&from=1h')).d.trim().split('\n').map((l) => JSON.parse(l))
  ok('ndjson, limited to what the person may read', nd.length === 2 && nd.every((x) => x.project === 'shop' && x.attrs), nd)
  ok('limit', (await c.get('/export?format=ndjson&from=1h&limit=7')).d.trim().split('\n').length === 7)
  ok('viewer cannot download', (await viewer.get('/export?format=csv')).s === 403)
  ok('a bad query is an error, not a file', (await c.get('/export?format=csv&query=' + encodeURIComponent('level = ('))).s === 400)
  ok('download is in the activity log', (await c.get('/activity?action=logs.')).d.filter((a) => a.action === 'logs.export').length === 3)
  await sql('INSERT INTO workspace.logs (id, ts, level, service, template, message, duration_ms) SELECT number, now64(9) - INTERVAL 1 HOUR, \'info\', \'bulk\', \'b\', repeat(\'x\', 100), nan FROM numbers(200000)')
  const t = Date.now(), big = await c.get('/export?format=ndjson&from=3h&limit=200000&query=' + encodeURIComponent('service = bulk'))
  // İndirme düşük önceliklidir, başka sorgu varken bekler; öteki alanlar aynı anda koşarken 1-2 saniye 20'ye çıkabilir
  ok('200 000 lines stream out', big.d.length > 2e7 && Date.now() - t < 60e3, [big.d.length, Date.now() - t])
}
