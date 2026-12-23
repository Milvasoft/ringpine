// İşleme kuralları: alan çıkarma, atma, gizleme, metriğe sayma, sıra, önizleme ve yetki.
import { server, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('processing', port); opened.push(s)
  const c = s.client(); await c.login()
  const q = async (x) => JSON.parse((await sql(x + ' FORMAT JSON'))).data
  const list = async () => (await c.get('/processing')).d
  const rule = (b) => ({ name: 'rule', enabled: true, keep: 0, ...b })
  const add = async (b) => { const r = await c.post('/processing', rule(b)); if (r.s !== 201) throw new Error(JSON.stringify(r.d)); return r.d.id }

  const empty = await list()
  ok('starts without rules and names the patterns', empty.rules.length === 0 && empty.patterns.some((p) => p.name === 'IP'), empty)

  // ---- önizleme: kural kaydedilmeden gerçek satırlarda denenir
  await s.send([{ '@m': '10.0.0.7 GET /orders 500', '@l': 'Information', service: 'web' }, { '@m': 'nothing here', '@l': 'Information', service: 'web' }])
  await s.rows(2)
  const grok = { name: 'Access', kind: 'extract', method: 'grok', pattern: '%{IP:client_ip} %{METHOD:verb} %{PATH:path} %{INT:status}', service: 'web' }
  const seen = (await c.post('/processing/preview', rule(grok))).d
  ok('preview shows before and after', seen.scanned === 2 && seen.matched === 1 && seen.rows.some((r) => r.outcome === 'matched' && r.changes.some((x) => x.field === 'status' && x.before === null && x.after === '500')), seen)
  ok('preview saves nothing', (await list()).rules.length === 0 && (await q("SELECT count() AS n FROM processing.logs WHERE mapContains(attrs, 'status')"))[0].n == 0)
  const wrong = await c.post('/processing/preview', rule({ kind: 'drop', query: 'level = ' }))
  ok('a wrong search is refused with its place', wrong.s === 400 && wrong.d.position !== undefined, wrong)
  ok('a wrong pattern is refused', (await c.post('/processing', rule({ kind: 'extract', method: 'grok', pattern: '%{NOPE:x}' }))).s === 400)
  ok('an unknown project is refused', (await c.post('/processing', rule({ kind: 'drop', project: 'nope' }))).d.error === 'project_unknown')

  // ---- kurallar gelen satırlara uygulanır
  const ids = [await add(grok), await add({ name: 'Count', kind: 'metric', to: 'web.requests', fields: ['status'], query: 'has(status)' }), await add({ name: 'Health', kind: 'drop', query: 'path = "/health"' }), await add({ name: 'Customer', kind: 'mask', pattern: 'CUST-[0-9]{6}', to: 'cust' }), await add({ name: 'Level', kind: 'field', method: 'rename', field: 'sev', to: 'level' })]
  const before = Number(await sql('SELECT count() FROM processing.logs'))
  await s.send([
    { '@m': '10.0.0.8 GET /health 200', service: 'web' }, { '@m': '10.0.0.8 GET /health 200', service: 'web' }, { '@m': '10.0.0.9 POST /pay 503', service: 'web' },
    { '@m': 'order of CUST-123456', service: 'crm', sev: 'WARNING' },
  ])
  ok('lines that are left arrive', await s.rows(before + 2))
  const [pay] = await q("SELECT attrs['status'] AS status, attrs['client_ip'] AS ip, attrs['verb'] AS verb FROM processing.logs WHERE message LIKE '%/pay%'")
  ok('fields are extracted, and masked like any other field', pay?.status === '503' && pay.verb === 'POST' && pay.ip.length > 0, pay)
  const [crm] = await q("SELECT message, level, mapContains(attrs, 'sev') AS has FROM processing.logs WHERE service = 'crm'")
  ok('values are hidden and the level comes from a field', /^order of <cust:[0-9a-f]{8}>$/.test(crm?.message) && crm.level === 'warn' && !Number(crm.has), crm)
  ok('dropped lines are not stored', (await sql("SELECT count() FROM processing.logs WHERE message LIKE '%/health%'")) === '0')
  const counted = await until(async () => { const r = (await list()).rules.find((x) => x.id === ids[2]); return r.dropped > 0 && r })
  ok('dropped lines are counted for the rule', counted?.dropped === 2 && counted.matched === 2, counted)
  const metric = await until(async () => { const r = await q("SELECT attrs['status'] AS status, sum(value) AS n FROM processing.metrics WHERE name = 'web.requests' GROUP BY status ORDER BY status"); return r.length === 2 && r })
  ok('the metric counts lines that were dropped later', metric && Number(metric[0].n) === 2 && Number(metric[1].n) === 1, metric)

  // ---- sıra, açma kapama, silme
  const next = [ids[4], ...ids.slice(0, 4)]
  ok('order is saved', (await c.put('/processing/order', { ids: next })).s === 204 && (await list()).rules.map((r) => r.id).join() === next.join())
  ok('a stale order is refused', (await c.put('/processing/order', { ids: next.slice(1) })).s === 409)
  await c.put(`/processing/${ids[2]}/enabled`, { enabled: false })
  await s.send([{ '@m': '10.0.0.8 GET /health 200', service: 'web' }])
  ok('a rule that is off does nothing', await until(async () => (await sql("SELECT count() FROM processing.logs WHERE message LIKE '%/health%'")) === '1'))
  ok('change keeps the place', (await c.put(`/processing/${ids[0]}`, rule({ ...grok, name: 'Access log' }))).s === 204 && (await list()).rules[1].name === 'Access log')
  ok('delete', (await c.del(`/processing/${ids[3]}`)).s === 204 && (await list()).rules.length === 4 && (await c.del(`/processing/${ids[3]}`)).s === 404)
  const log = (await c.get('/activity?action=processing.')).d.map((a) => a.action)
  ok('changes are in the activity log', ['create', 'update', 'disable', 'order', 'delete'].every((a) => log.includes('processing.' + a)), log)

  await c.post('/users', { userName: 'mem', roles: ['member'], password: 'temp-password-1' })
  const mem = s.client(); await mem.login('mem', 'temp-password-1'); await mem.post('/me/password', { current: 'temp-password-1', password: 'own-password-12' })
  ok('members cannot see or change rules', (await mem.get('/processing')).s === 403 && (await mem.post('/processing', rule({ kind: 'drop' }))).s === 403 && (await mem.post('/processing/preview', rule({ kind: 'drop' }))).s === 403)
}
