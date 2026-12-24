// MCP araçları: sunucunun bütün uçları bulunur ve çağrılır, yetki anahtarın sahibinden fazlası olamaz.
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { root, server } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('mcp', port); opened.push(s)
  const admin = s.client(); await admin.login()
  const key = async (who, scope, more = {}) => { const r = await who.post('/keys', { name: `${scope} key`, scope, ...more }); if (r.s !== 201) throw new Error(JSON.stringify(r)); return s.client(r.d.secret) }
  const tools = async (c) => { const r = await c('/mcp', 'POST', { jsonrpc: '2.0', id: 1, method: 'tools/list', params: {} }, { accept: 'application/json, text/event-stream' }); const x = typeof r.d === 'string' ? JSON.parse(r.d.split('\n').find((l) => l.startsWith('data:')).slice(5)) : r.d; return x.result.tools.map((t) => t.name) }

  // ---- belge: her ucun bir satırı var, olmayan ucun satırı yok
  const doc = (await admin.get('/openapi.json')).d, real = new Set(Object.entries(doc.paths).flatMap(([p, ops]) => Object.keys(ops).map((m) => `${m.toUpperCase()} ${p}`)))
  const written = new Set(readFileSync(join(root, 'src/Server/ApiDoc.txt'), 'utf8').split(/\r?\n/).filter((l) => l && !l.startsWith('#')).map((l) => l.split(' | ')[0].trim()))
  const missing = [...real].filter((x) => !written.has(x)), extra = [...written].filter((x) => !real.has(x))
  ok('every call is described in ApiDoc.txt', missing.length === 0, missing)
  ok('ApiDoc.txt describes only real calls', extra.length === 0, extra)

  // ---- hangi anahtar neyi görür
  const control = await key(admin, 'control'), read = await key(admin, 'read')
  const all = await tools(control), few = await tools(read)
  ok('a control key gets the changing tools', ['get_overview', 'find_calls', 'call_read', 'call_change', 'call_delete', 'search_logs'].every((t) => all.includes(t)), all)
  ok('a reading key does not', few.includes('call_read') && !few.includes('call_change') && !few.includes('call_delete'), few)
  ok('a sending key cannot use MCP', (await s.client('test-ingest')('/mcp', 'POST', { jsonrpc: '2.0', id: 1, method: 'tools/list', params: {} }, { accept: 'application/json, text/event-stream' })).s >= 401)

  // ---- bulma
  const find = (search, c = control) => c.mcp('find_calls', { search })
  ok('it finds a call in plain words', (await find('create an uptime check')).includes('POST /api/uptime') && (await find('add a notification channel')).includes('POST /api/channels'))
  const fields = await find('POST /api/uptime')
  ok('an exact call shows its fields and its tool', fields.includes('body: {') && fields.includes('url: string') && fields.includes('tool: call_change'), fields)
  ok('calls only a person may make are not offered', !(await find('change my password')).includes('/api/me/password'))
  ok('it says what the key lacks', (await find('GET /api/users', read)).includes('this key lacks'))
  const lost = []; for (const call of real) if (!/\/api\/(auth|0)\b/.test(call) && !written.has(call)) lost.push(call)
  ok('no call is out of reach', lost.length === 0, lost)

  // ---- okuma, değiştirme, silme
  const change = (method, path, body, c = control) => c.mcp('call_change', { method, path, body })
  const check = { name: 'Example', kind: 'tcp', enabled: false, url: 'localhost:1', every: 60, timeout: 5, channels: [] }
  const made = await change('POST', '/api/uptime', check), id = (() => { try { return JSON.parse(made).id } catch { return '' } })()
  ok('it creates a monitor', !!id, made)
  const list = await control.mcp('call_read', { path: '/api/monitors', fields: 'id,name' })
  ok('it reads only the wanted fields', list.includes('Example') && !list.includes('timeout'), list)
  ok('a wrong value gets a reason and a hint', /400.*[\s\S]*find_calls/.test(await change('POST', '/api/uptime', { ...check, kind: 'zzz' })))
  ok('changing does not delete', (await change('DELETE', `/api/uptime/${id}`)).includes('call_delete') && (await change('PUT', '/api/settings/retention', {})).includes('call_delete'))
  ok('deleting deletes only with its own tool', !(await control.mcp('call_delete', { path: `/api/uptime/${id}` })).includes('error') && !(await control.mcp('call_read', { path: '/api/monitors' })).includes('Example'))
  ok('there is no way out of the API', /no GET/.test(await control.mcp('call_read', { path: '/api/../health' })) && /cannot be called|no GET/.test(await control.mcp('call_read', { path: '/api/auth' })))
  const log = (await admin.get('/activity?limit=50')).d, rows = JSON.stringify(log)
  ok('the activity log names the person and the key', rows.includes('(control key)'), rows.slice(0, 500))
  ok('the overview reads the whole server', /Services[\s\S]*Servers[\s\S]*Deploys/.test(await control.mcp('get_overview')))
  ok('a reading key changes nothing', !(await change('POST', '/api/uptime', check, read)).includes('"id"') && !(await admin.get('/monitors')).d.uptime?.length)

  // ---- anahtar sahibinden güçlü olamaz
  ok('a key makes no control key', (await control.post('/keys', { name: 'x', scope: 'control' })).s === 400 || (await control.post('/keys', { name: 'x', scope: 'control' })).s === 403)
  ok('a key cannot touch the sign-in of its owner', (await control.post('/me/password', { password: 'x' })).s === 403 && (await control.get('/me/sessions')).s !== 200)
  const user = { userName: 'second', name: 'Second', email: 'second@example.com' }
  const u = await admin.post('/users', { ...user, password: 'second-password-1', roles: ['admin'] })
  const second = s.client(); await second.login('second', 'second-password-1')
  await second.post('/me/password', { current: 'second-password-1', password: 'second-password-2' })
  const theirs = await key(second, 'control')
  ok('the key of an administrator reads users', (await theirs.get('/users')).s === 200, u)
  const uid = u.d.id ?? (await admin.get('/users')).d.find((x) => x.userName === 'second').id
  const down = await admin.put(`/users/${uid}`, { roles: ['viewer'] })
  ok('it loses what its owner loses', down.s < 300 && (await theirs.get('/users')).s === 403 && (await theirs.get('/services')).s === 200, down)
  const off = await admin.put(`/users/${uid}`, { active: false, roles: ['viewer'] })
  ok('it stops with the account', off.s < 300 && (await theirs.get('/services')).s === 401, off)
}
