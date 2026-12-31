// Projeler, servisle sınırlı roller, bağlı anahtarlar, kotalar ve 0.2'den geçiş.
import { readFileSync } from 'node:fs'
import { server, sleep, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  // ---- 0.2 veritabanı: eski satırlar hazır projede kalmalı
  await sql('CREATE DATABASE projects')
  for (const q of readFileSync(new URL('schema-0.2.sql', import.meta.url), 'utf8').replaceAll('\r', '').replaceAll('{db}', 'projects').split(';\n').filter((x) => x.trim())) await sql(q)
  const old = (service, message, level = 'error') => `(${1000 + Math.floor(Math.random() * 1e9)}, now64(9), '${level}', '${service}', 'prod', 'h1', '1.0', 77, '${message}', '${message}', 'tr-old', nan)`
  await sql(`INSERT INTO projects.logs (id, ts, level, service, env, host, version, pattern_id, template, message, trace_id, duration_ms) VALUES ${old('checkout', 'old failure')}, ${old('checkout', 'old failure')}`)
  const s = await server('projects', port); opened.push(s)
  const admin = s.client(); await admin.login()
  const count = async (c, q = '', extra = '') => { const r = await c.get(`/search?limit=200&query=${encodeURIComponent(q)}${extra}`); return r.d.rows?.length ?? r }
  ok('upgrade: old lines are in the default project', (await count(admin, 'project = default')) === 2)
  ok('upgrade: new lines get compressed text indexes', (await sql('SHOW CREATE TABLE projects.logs')).includes('text_index_posting_list_codec = \\\'bitpacking'), await sql('SHOW CREATE TABLE projects.logs'))
  ok('upgrade: old patterns survive', (await admin.get('/patterns')).d.find?.((p) => p.pattern_id === '77')?.total === '2', (await admin.get('/patterns')).d)

  // ---- proje ve anahtar
  ok('project is created', (await admin.post('/projects', { id: 'shop', name: 'Shop' })).s === 201)
  ok('second project', (await admin.post('/projects', { id: 'bank', name: 'Bank' })).s === 201)
  ok('project id is checked', (await admin.post('/projects', { id: 'Kötü Ad', name: 'x' })).d.error === 'project_id_invalid')
  ok('project id is unique', (await admin.post('/projects', { id: 'shop', name: 'x' })).d.error === 'project_exists')
  const key = async (b) => (await admin.post('/keys', b)).d
  const shop = await key({ name: 'shop', scope: 'ingest', project: 'shop' }), bank = await key({ name: 'bank', scope: 'ingest', project: 'bank' }), web = await key({ name: 'web', scope: 'ingest', project: 'shop', service: 'web' })
  ok('unknown project is refused', (await key({ name: 'x', scope: 'ingest', project: 'nope' })).error === 'project_unknown')
  // Servislerin üç saatlik geçmişi olsun ki yeni hata "yeni" sayılsın
  await sql(`INSERT INTO projects.logs (id, ts, level, service, env, pattern_id, template, message, project, duration_ms) VALUES ${[['checkout', 'shop'], ['ledger', 'bank'], ['checkout', 'bank'], ['checkout', '']].map(([sv, p], i) => `(${i + 1}, now64(9) - INTERVAL 3 HOUR, 'info', '${sv}', 'prod', ${900 + i}, 'started', 'started', '${p}', nan)`)}`)
  const err = (service, text, extra = {}) => ({ '@l': 'Error', '@mt': text, service, env: 'prod', version: '2.0', ...extra })
  await s.send([err('checkout', 'Payment failed', { project: 'bank' }), err('admin', 'Admin failed'), err('web-1', 'x')], shop.secret)
  await s.send([err('checkout', 'Payment failed'), err('ledger', 'Ledger failed')], bank.secret)
  await s.send([err('pretend', 'Browser failed')], web.secret)
  await s.send([err('checkout', 'Payment failed')])
  await s.rows(9, 'ts > now() - 3600')
  ok('lines go to the key\'s project, not where they claim', (await count(admin, 'project = shop')) === 4 && (await count(admin, 'project = bank')) === 2, [await count(admin, 'project = shop'), await count(admin, 'project = bank')])
  ok('a bound key writes only as its service', (await count(admin, 'service = web')) === 1 && (await count(admin, 'service = pretend')) === 0)
  ok('project parameter narrows', (await count(admin, '', '&project=shop')) === 4 && (await count(admin, '', '&project=default')) === 3)
  const pay = await until(async () => { const r = (await admin.get('/patterns')).d.filter((p) => p.template === 'Payment failed'); return r.length === 3 && r })
  ok('the same pattern is counted per project', pay && pay.every((p) => p.count === '1'), pay)

  // ---- servisle sınırlı rol
  const role = async (b) => admin.post('/roles', b)
  ok('server-wide permission cannot be limited', (await role({ name: 'x', permissions: ['logs.read', 'system.read'], limits: [{ project: 'shop', services: [] }] })).d.error === 'limit_whole')
  ok('an empty limit is refused', (await role({ name: 'x', permissions: ['logs.read'], limits: [] })).d.error === 'limit_required')
  const team = (await role({ name: 'Shop team', permissions: ['logs.read', 'fixes.write', 'alerts.write', 'keys.manage', 'deploys.write'], limits: [{ project: 'shop', services: ['checkout', 'web*'] }] })).d.id
  await admin.post('/users', { userName: 'elif', name: 'Elif', roles: [team], password: 'temp-password-1' })
  const elif = s.client(); await elif.login('elif', 'temp-password-1'); await elif.post('/me/password', { current: 'temp-password-1', password: 'own-password-12' })
  const seen = (await elif.get('/search?limit=200')).d.rows
  ok('limited user sees only their services', seen?.length === 3 && seen.every((r) => r.project === 'shop' && /^(checkout|web)/.test(r.service)), seen)
  ok('another project cannot be opened by parameter', (await count(elif, '', '&project=bank')) === 0 && (await count(elif, 'project = bank')) === 0)
  const other = (await admin.get('/search?query=' + encodeURIComponent('service = ledger'))).d.rows[0]
  ok('a line cannot be opened by id', (await elif.get('/logs/' + other.id)).s === 404 && (await elif.get(`/logs/${other.id}/context`)).s === 404)
  for (const [name, path, pick] of [['histogram', '/histogram', (d) => d.rows.reduce((a, r) => a + Number(r.n), 0) === 3], ['group', '/group?field=service', (d) => d.length === 3 || d.length === 2, 1], ['patterns', '/patterns', (d) => d.every((p) => p.project === 'shop' && p.service !== 'admin')], ['services', '/services', (d) => d.every((p) => p.project === 'shop' && p.service !== 'admin')], ['deploys', '/deploys', (d) => d.every((p) => p.project === 'shop' && p.service !== 'admin')], ['trace', '/traces/tr-old', (d) => d.length === 0], ['fields', '/fields', (d) => Array.isArray(d)]]) {
    const r = await elif.get(path); ok(`limited: ${name}`, r.s === 200 && pick(r.d), r.d)
  }
  ok('limited: pattern page', (await elif.get('/patterns/' + other.pattern_id)).s === 404)
  const packet = (await elif.get('/incident?from=1h')).d.text
  ok('limited: incident packet', packet.includes('shop/checkout') && !/ledger|Admin failed|old failure/i.test(packet), packet)
  ok('limited: system page is closed', (await elif.get('/system')).s === 403)
  ok('limited: only own project is listed', (await elif.get('/projects')).d.map((p) => p.id).join() === 'shop')
  ok('limited: cannot create a wider key', (await elif.post('/keys', { name: 'w', scope: 'read' })).d.error === 'out_of_scope' && (await elif.post('/keys', { name: 'w', scope: 'ingest' })).d.error === 'out_of_scope')
  const mine = await elif.post('/keys', { name: 'mine', scope: 'read', project: 'shop', service: 'checkout' })
  ok('limited: can create a key inside the limit', mine.s === 201, mine.d)
  ok('limited: sees only keys inside the limit', (await elif.get('/keys')).d.map((k) => k.name).sort().join() === 'mine,web', (await elif.get('/keys')).d)
  ok('limited: cannot delete another key', (await elif.del('/keys/' + bank.id)).s === 404)
  ok('limited: cannot watch other projects', (await elif.post('/rules', { name: 'r', kind: 'above', enabled: true, query: '', threshold: 1, minutes: 5 })).d.error === 'out_of_scope')
  ok('limited: can watch own service', (await elif.post('/rules', { name: 'r', kind: 'above', enabled: true, query: 'level >= error', threshold: 0, minutes: 5, project: 'shop', service: 'checkout' })).s === 201)
  ok('limited: deploy of another service is refused', (await elif.post('/deploys', { service: 'admin', version: '9' })).d.error === 'out_of_scope' && (await elif.post('/deploys', { service: 'checkout', version: '9' })).d.project === 'shop')
  ok('limited: fix of another project is refused', (await elif.post('/resolutions', { patternId: other.pattern_id, cause: 'a', fix: 'b' })).d.error === 'no such pattern')

  // ---- bildirim: herkes yalnızca kendi yerini duyar
  const bell = await until(async () => { const r = (await elif.get('/notices')).d; return r.some?.((x) => x.data.kind === 'above') && r.some((x) => x.data.kind === 'new_error') && r })
  ok('bell shows own errors only', bell && bell.every((x) => x.data.project === 'shop' && /^(checkout|web)/.test(x.data.service)), bell || (await elif.get('/notices')).d)
  ok('admin hears every project', new Set((await admin.get('/notices')).d.map((x) => x.data.project)).size >= 3)

  // ---- okuma anahtarı ve MCP
  const agent = s.client(mine.d.secret)
  const list = await agent.mcp('list_projects')
  ok('mcp: projects', list.startsWith('shop (Shop): checkout'), list)
  const p = await agent.mcp('list_patterns', { min_level: 'error' })
  ok('mcp: only the key\'s service', p.includes('Payment failed') && !/Admin failed|Browser failed|Ledger/.test(p), p)
  ok('mcp: system page is closed to a limited key', (await agent.get('/system')).s === 403)
  const viewer = s.client((await key({ name: 'all', scope: 'read' })).secret)
  ok('mcp: a full key reads everything', (await viewer.mcp('aggregate_logs', { group_by: 'project' })).includes('bank,2'), await viewer.mcp('aggregate_logs', { group_by: 'project' }))
  ok('mcp: project parameter', !(await viewer.mcp('list_patterns', { project: 'bank' })).includes('shop/'))

  // ---- kota
  const small = await key({ name: 'small', scope: 'ingest', project: 'shop', perMinute: 5 })
  const first = await s.send(Array(6).fill({ '@mt': 'quota line', '@l': 'Information', service: 'q' }), small.secret), second = await s.send([{ '@mt': 'quota line', service: 'q' }], small.secret)
  ok('minute quota answers 429 with a wait', first.status === 201 && second.status === 429 && Number(second.headers.get('retry-after')) > 0, [first.status, second.status])
  await admin.put('/keys/' + small.id, { name: 'small', perMinute: 0, dailyMb: 1 })
  ok('raising the quota opens it again', await until(async () => (await s.send([{ '@mt': 'quota line', service: 'q' }], small.secret)).status === 201))
  const big = 'x'.repeat(30_000)
  let last; for (let i = 0; i < 8; i++) last = await s.send(Array(10).fill({ '@mt': '{v}', v: big, service: 'q' }), small.secret)
  ok('daily quota answers 429', last.status === 429 && (await last.json()).error.includes('1 MB per day'), last.status)
  ok('other keys go on', (await s.send([{ '@mt': 'fine', service: 'q' }], shop.secret)).status === 201)
  ok('quota notice', await until(async () => (await admin.get('/notices')).d.some((x) => x.data.problem === 'quota' && x.data.detail === 'small')))
  const use = await until(async () => { const k = (await admin.get('/keys')).d.find((x) => x.name === 'small'); return k.bytes > 1e6 && k }, 20e3)
  ok('usage is stored', !!use, (await admin.get('/keys')).d)
  await s.stop(); await s.start(); await sleep(500)
  ok('daily quota survives a restart', await until(async () => (await s.send([{ '@mt': 'x', service: 'q' }], small.secret)).status === 429, 15e3))

  // ---- silme korumaları
  const boss = s.client(); await boss.login()
  ok('a used project cannot be deleted', (await boss.del('/projects/shop')).d.error === 'project_used')
  await boss.del('/keys/' + bank.id)
  ok('a project with logs cannot be deleted', (await boss.del('/projects/bank')).d.error === 'project_has_logs')
  await boss.post('/projects', { id: 'empty', name: 'Empty' })
  ok('an empty project can be deleted', (await boss.del('/projects/empty')).s === 204)
  ok('the default project stays', (await boss.del('/projects/default')).d.error === 'project_default')
  ok('the default project can be renamed', (await boss.put('/projects/default', { name: 'Main' })).s === 204 && (await boss.get('/projects')).d[0].name === 'Main')
}
