// Hata takibi (çözüldü, yok say, ata, geri geldi), kural susturma, metrik uyarısı.
import { server, sleep, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('issues', port); opened.push(s)
  const c = s.client(); await c.login()
  await sql(`INSERT INTO issues.logs (id, ts, level, service, env, version, pattern_id, template, message, duration_ms) VALUES (1, now64(9) - INTERVAL 3 HOUR, 'info', 'api', 'prod', '1.0', 9, 'started', 'started', nan), (2, now64(9) - INTERVAL 3 HOUR, 'info', 'web', 'prod', '1.0', 9, 'started', 'started', nan)`)
  const err = (t, service = 'api', version = '1.0') => ({ '@l': 'Error', '@mt': t, service, env: 'prod', version })
  await s.send([err('Payment failed'), err('Noise'), err('Cart failed', 'web')]); await s.rows(5)
  const find = async (t, state) => (await c.get('/patterns?from=1h' + (state ? '&state=' + state : ''))).d.find((p) => p.template === t)
  const pay = await until(() => find('Payment failed')), noise = await find('Noise'), cart = await find('Cart failed')
  const item = (p) => ({ service: p.service, patternId: p.pattern_id })
  const set = (p, b) => c.put('/issues', { items: [item(p)], ...b })
  ok('patterns start open', !pay.issue && !!(await find('Payment failed', 'open')))
  ok('bad status is refused', (await set(pay, { status: 'gone' })).d.error === 'status_invalid' && (await set(pay, {})).d.error === 'status_invalid')
  ok('unknown pattern is refused', (await c.put('/issues', { items: [{ service: 'api', patternId: '12345' }], status: 'resolved' })).s === 404)

  // ---- yok say
  ok('ignore', (await set(noise, { status: 'ignored', until: new Date(Date.now() + 600e3).toISOString() })).s === 204)
  ok('ignored leaves the open list', !(await find('Noise', 'open')) && (await find('Noise', 'ignored')).issue.status === 'ignored')
  const packet = (await c.get('/incident?from=1h')).d.text
  ok('ignored leaves the packet', !packet.includes('Noise') && packet.includes('Payment failed') && packet.includes('1 pattern'), packet)
  const agent = s.client((await c.post('/keys', { name: 'a', scope: 'read' })).d.secret)
  const mcp = await agent.mcp('list_patterns', { min_level: 'error' })
  ok('ignored leaves the AI list and is counted', !mcp.includes('Noise') && mcp.includes('(1 pattern'), mcp)
  await set(noise, { status: 'ignored', until: new Date(Date.now() + 8000).toISOString() }) // kısa süre ancak burada: yavaş makinede yukarıdakilerden önce dolmasın
  ok('ignore ends by itself', await until(async () => !!(await find('Noise', 'open')), 30e3))

  // ---- ata
  await c.post('/users', { userName: 'elif', name: 'Elif', roles: ['member'], password: 'temp-password-1' })
  await c.post('/projects', { id: 'other', name: 'Other' })
  const far = (await c.post('/roles', { name: 'far', permissions: ['logs.read'], limits: [{ project: 'other', services: [] }] })).d.id
  await c.post('/users', { userName: 'can', name: 'Can', roles: [far], password: 'temp-password-1' })
  const elif = s.client(); await elif.login('elif', 'temp-password-1'); await elif.post('/me/password', { current: 'temp-password-1', password: 'own-password-12' })
  const people = (await c.get('/people')).d, id = (n) => people.find((p) => p.name === n)?.id
  ok('people list has names only', people.length === 3 && Object.keys(people[0]).sort().join() === 'id,me,name', people)
  ok('assign', (await set(pay, { assignee: id('Elif') })).s === 204 && (await find('Payment failed')).issue.assigneeName === 'Elif')
  ok('no assignment to someone who cannot see it', (await set(pay, { assignee: id('Can') })).d.error === 'person_no_access')
  ok('assignee is told, others are not', (await elif.get('/notices')).d.some((n) => n.data.kind === 'assigned' && n.data.patterns[0].template === 'Payment failed') && !(await c.get('/notices')).d.some((n) => n.data.kind === 'assigned'))
  ok('mine', (await elif.get('/patterns?state=mine')).d.length === 1 && (await c.get('/patterns?state=mine')).d.length === 0)

  // ---- çözüldü ve geri geldi
  ok('resolve', (await set(pay, { status: 'resolved' })).s === 204 && !(await find('Payment failed', 'open')) && !!(await find('Payment failed', 'resolved')))
  ok('resolve in the next release', (await set(cart, { status: 'resolved', next: true })).s === 204)
  await sleep(4500)
  ok('stays resolved without new lines', !!(await find('Payment failed', 'resolved')))
  await s.send([err('Payment failed'), err('Cart failed', 'web')])
  const back = await until(async () => { const p = await find('Payment failed', 'open'); return p?.issue.regressed && p })
  ok('a resolved error comes back open, still assigned', back && back.issue.assigneeName === 'Elif', back)
  ok('regression notice', await until(async () => (await c.get('/notices')).d.some((n) => n.data.kind === 'regressed' && n.data.service === 'api')))
  ok('old version does not reopen "next release"', !!(await find('Cart failed', 'resolved')))
  await s.send([err('Cart failed', 'web', '1.1')])
  ok('a new version does', await until(async () => !!(await find('Cart failed', 'open'))))
  ok('AI can set a status', (await agent.mcp('set_issue_status', { pattern_id: pay.pattern_id, service: 'api', status: 'resolved' })) === 'Saved.' && (await find('Payment failed')).issue.status === 'resolved')
  ok('back to open clears the record', (await set(cart, { status: 'open' })).s === 204 && !(await find('Cart failed')).issue)

  // ---- susturma
  const rule = (await c.post('/rules', { name: 'any error', kind: 'above', enabled: true, query: 'level = error and service = quiet', threshold: 0, minutes: 5 })).d.id
  ok('mute', (await c.put(`/rules/${rule}/mute`, { until: new Date(Date.now() + 36e5).toISOString() })).s === 204)
  await s.send([err('Quiet error', 'quiet')]); await sleep(5000)
  const heard = async () => (await c.get('/notices')).d.some((n) => n.data.rule === 'any error')
  ok('muted rule stays silent', !(await heard()))
  ok('editing keeps the mute', (await c.put('/rules/' + rule, { name: 'any error', kind: 'above', enabled: true, query: 'level = error and service = quiet', threshold: 0, minutes: 5 })).s === 204 && !!(await c.get('/rules')).d.find((r) => r.id === rule).mutedUntil)
  await c.put(`/rules/${rule}/mute`, { until: null })
  ok('unmuted rule speaks', await until(heard))

  // ---- süre ve metrik eşiği
  const now = () => String(BigInt(Date.now()) * 1000000n)
  const gauge = (v) => fetch(s.base + '/v1/metrics', { method: 'POST', headers: { 'content-type': 'application/json', 'x-api-key': 'test-ingest' }, body: JSON.stringify({ resourceMetrics: [{ resource: { attributes: [{ key: 'service.name', value: { stringValue: 'api' } }] }, scopeMetrics: [{ metrics: [{ name: 'queue.depth', gauge: { dataPoints: [{ timeUnixNano: now(), asDouble: v }] } }] }] }] }) })
  ok('metric rule needs a metric', (await c.post('/rules', { name: 'm', kind: 'metric_above', enabled: true, threshold: 1, minutes: 5, measure: { source: 'metric' } })).d.error === 'measure_metric')
  const depth = { name: 'queue is long', kind: 'metric_above', enabled: true, threshold: 50.5, minutes: 1, measure: { source: 'metric', metric: 'queue.depth', agg: 'max' } }
  await c.post('/rules', depth); await c.post('/rules', { name: 'slow', kind: 'metric_above', enabled: true, threshold: 900, minutes: 5, service: 'api', measure: { source: 'duration', agg: 'p95' } })
  await gauge(10); await gauge(80.25)
  await s.send([{ '@mt': 'request', service: 'api', '@l': 'Information', duration_ms: 1500 }])
  const fired = (n) => until(async () => (await c.get('/notices')).d.find((x) => x.data.rule === n && x.status === 'firing'))
  const a = await fired('queue is long'), b = await fired('slow')
  ok('metric rule fires', a && a.data.count === 80.25 && a.data.threshold === 50.5 && a.data.metric === 'queue.depth', a)
  ok('duration rule fires', b && b.data.count === 1500, b || (await c.get('/search?query=request')).d.rows)
  const pre = (await c.post('/rules/preview', depth)).d
  ok('metric preview', pre.now === 80.25 && pre.max === 80.25, pre)
}
