// Yönetim: ayar dosyası, API belgesi, ölçümler, geçiş anahtarları, dizin (SCIM), giriş kuralları, işlem kaydının gönderilmesi ve komut satırı aracı.
import { createHash, createHmac, generateKeyPairSync, randomBytes, sign } from 'node:crypto'
import { readFileSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { join } from 'node:path'
import { main } from '../../tools/ringpine.mjs'
import { brand, server, tmp, until } from './lib.mjs'

const b64 = (b) => Buffer.from(b).toString('base64url'), sha = (b) => createHash('sha256').update(b).digest()

/** Yazılımdan geçiş anahtarı: tarayıcının ve cihazın yaptığını yapar. */
function device(origin) {
  const { publicKey, privateKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' }), jwk = publicKey.export({ format: 'jwk' }), id = randomBytes(32), xy = [jwk.x, jwk.y].map((v) => Buffer.from(v, 'base64url'))
  const client = (type, o, from = origin) => Buffer.from(JSON.stringify({ type, challenge: o.challenge, origin: from, crossOrigin: false }))
  const data = (flags) => Buffer.concat([sha('localhost'), Buffer.from([flags, 0, 0, 0, 0])])
  const wrap = (response) => ({ id: b64(id), rawId: b64(id), type: 'public-key', clientExtensionResults: {}, response })
  return {
    create(o) {
      const cose = Buffer.concat([Buffer.from([0xa5, 1, 2, 3, 0x26, 0x20, 1, 0x21, 0x58, 32]), xy[0], Buffer.from([0x22, 0x58, 32]), xy[1]])
      const d = Buffer.concat([data(0x45), Buffer.alloc(16), Buffer.from([0, 32]), id, cose])
      const made = Buffer.concat([Buffer.from([0xa3, 0x63]), Buffer.from('fmt'), Buffer.from([0x64]), Buffer.from('none'), Buffer.from([0x67]), Buffer.from('attStmt'), Buffer.from([0xa0, 0x68]), Buffer.from('authData'), Buffer.from([0x58, d.length]), d])
      return wrap({ clientDataJSON: b64(client('webauthn.create', o)), attestationObject: b64(made), transports: ['internal'] })
    },
    get(o, user, from) {
      const c = client('webauthn.get', o, from), d = data(0x05)
      return wrap({ clientDataJSON: b64(c), authenticatorData: b64(d), signature: b64(sign('sha256', Buffer.concat([d, sha(c)]), privateKey)), userHandle: b64(user) })
    },
  }
}

export default async function (ok, { port, opened }) {
  const s = await server('admin', port, { METRICS_TOKEN: 'scrape-me' }); opened.push(s)
  const c = s.client(); await c.login()
  const raw = async (path, headers = {}) => { const r = await fetch(s.base + path, { headers }); return { s: r.status, t: await r.text(), h: r.headers } }

  // ---- ayar dosyası
  await c.post('/channels', { name: 'Ops hook', kind: 'webhook', enabled: true, target: 'https://hooks.example.com/very-secret', secret: 'sign-me' })
  const file = (await c.get('/settings/file')).d
  ok('the settings file has every section and no secret', file.version === 1 && ['projects', 'channels', 'roles', 'rules', 'dashboards', 'searches', 'retention'].every((k) => file[k]) && !JSON.stringify(file).includes('very-secret') && !JSON.stringify(file).includes('sign-me') && file.placeholders.length === 2, file)
  const post = (b) => c.post('/settings/file', b)
  const same = (await post({ file })).d
  ok('an exported file changes nothing', same.errors === 0 && same.added + same.changed + same.removed === 0, same)
  // Projeye ait kanal, kendi gövdesi ve başlıkları olan webhook: dosya gizlileri taşımaz ama aynen geri kurar
  await c.post('/projects', { id: 'shop', name: 'Shop' })
  const sms = (await c.post('/channels', { name: 'Shop SMS', kind: 'notifike', enabled: true, target: 'https://api.example.com', secret: 'nfk_hidden', via: 'sms', to: '+905551112233', project: 'shop' })).d.id
  const own = (await c.post('/channels', { name: 'Own', kind: 'webhook', enabled: true, target: 'https://own.example.com/hidden', headers: 'X-Key: hidden', body: '{"a":"{{title}} hidden"}' })).d.id
  const full = (await c.get('/settings/file')).d, twice = (await post({ file: full })).d
  ok('the new channels are in the file without their secrets', !JSON.stringify(full).includes('hidden') && full.channels.find((x) => x.id === sms)?.project === 'shop' && full.channels.find((x) => x.id === sms).via === 'sms' && full.placeholders.length === 6, full)
  ok('and it changes nothing', twice.errors === 0 && twice.added + twice.changed + twice.removed === 0, twice)
  await c.del(`/channels/${sms}`); await c.del(`/channels/${own}`)
  const again = { file: full, secrets: { [`channel.${sms}.secret`]: 'nfk_new', [`channel.${own}.target`]: 'https://own.example.com/new', [`channel.${own}.headers`]: 'X-Key: new', [`channel.${own}.body`]: '{{title}} new' } }
  const back = await post({ ...again, apply: true, seen: (await post(again)).d.stamp }), rebuilt = (await c.get('/channels')).d
  ok('and sets them up again', back.d.applied && rebuilt.find((x) => x.id === sms)?.to === '+905551112233' && rebuilt.find((x) => x.id === own)?.headers === 'X-Key:' && rebuilt.find((x) => x.id === own).body === '{{title}} new', { back, rebuilt })
  await c.del(`/channels/${sms}`); await c.del(`/channels/${own}`); await c.del('/projects/shop')
  const next = structuredClone(file)
  next.roles.push({ id: 'readers', name: 'Readers', permissions: ['logs.read'] })
  next.dashboards = [{ id: 'main', name: 'Main', widgets: [] }]; next.rules = []
  const dry = (await post({ file: next, remove: true })).d
  ok('the comparison lists what would change', dry.applied === false && dry.added === 2 && dry.removed === file.rules.length + file.dashboards.length && !(await c.get('/roles')).d.roles.some((r) => r.id === 'readers'), dry)
  const old = await post({ file: next, remove: true, apply: true, seen: 'something-else' })
  ok('a file that was compared with other settings is not applied', old.s === 409 && old.d.error === 'file_changed', old)
  const done = await post({ file: next, remove: true, apply: true, seen: dry.stamp })
  ok('the file is applied', done.s === 200 && done.d.applied && (await c.get('/roles')).d.roles.some((r) => r.id === 'readers'), done)
  const wrong = await post({ file: { version: 1, roles: [{ id: 'x', name: 'X', permissions: ['nope'] }, { id: 'y', name: 'Y', permissions: ['logs.read'] }] }, apply: true })
  ok('one wrong entry stops the whole file', wrong.s === 422 && wrong.d.plan.errors === 1 && !(await c.get('/roles')).d.roles.some((r) => r.id === 'y'), wrong)

  // ---- anahtarlar ve komut satırı
  const config = (await c.post('/settings/file/key', { name: 'CI', days: 1 })).d.secret, reader = (await c.post('/keys', { name: 'read', scope: 'read' })).d.secret
  ok('a settings key opens the settings file and nothing else', (await s.client(config).get('/settings/file')).s === 200 && (await s.client(config).get('/search')).s === 401 && (await s.client(config).get('/users')).s === 401 && (await s.client(config)('/mcp', 'POST', {})).s === 401)
  ok('a reading key does not open the settings file', (await s.client(reader).get('/settings/file')).s === 403)
  const run = async (...args) => { const out = []; let code; try { code = await main(args, { RINGPINE_URL: s.base, RINGPINE_KEY: reader, RINGPINE_SETTINGS_KEY: config }, (x) => out.push(x), (x) => out.push(x)) } catch (e) { out.push(e.message); code = -1 } return { code, text: out.join('\n') } }
  const path = join(tmp, 'settings.json')
  const saved = await run('settings', 'export', '--out', path)
  ok('the command line tool writes the file and finds no difference', saved.code === 0 && JSON.parse(readFileSync(path, 'utf8')).version === 1 && (await run('settings', 'diff', '--file', path)).code === 0, saved)
  writeFileSync(path, JSON.stringify({ version: 1, dashboards: [{ id: 'second', name: 'Second', widgets: [] }] }))
  const diff = await run('settings', 'diff', '--file', path), applied = await run('settings', 'import', '--file', path)
  ok('it shows and applies a change', diff.code === 3 && diff.text.includes('+ dashboards second') && applied.code === 0 && applied.text.includes('Applied'), { diff, applied })
  await s.send([{ '@m': 'hello from the \u001b[31mshell', service: 'cli' }]); await s.rows(1)
  const found = await until(async () => { const r = await run('search', 'service = "cli"'); return r.text.includes('hello') && r })
  ok('it searches and prints no control characters', found?.code === 0 && !found.text.includes('\u001b'), found)
  ok('it records a deploy', (await run('deploy', '--service', 'cli', '--version', '1.0')).text.includes('Recorded'))

  // ---- belge ve ölçümler
  ok('the API description needs a sign-in', (await raw('/api/openapi.json')).s === 401)
  const doc = (await s.client(reader).get('/openapi.json')).d
  ok('the API description lists the real endpoints', doc.openapi?.startsWith('3.1') && doc.paths['/api/search']?.get?.summary && doc.paths['/api/settings/file']?.post && !Object.keys(doc.paths).some((p) => p.startsWith('/scim')), Object.keys(doc.paths ?? {}).slice(0, 5))
  ok('metrics need the token', (await raw('/metrics')).s === 401 && (await raw('/metrics', { authorization: 'Bearer wrong' })).s === 401)
  const m = await raw('/metrics', { authorization: 'Bearer scrape-me' }), name = brand.name.toLowerCase()
  ok('metrics are in Prometheus format', m.s === 200 && m.h.get('content-type').startsWith('text/plain') && new RegExp(`^${name}_lines_accepted_total\\{[^}]*\\} [1-9]`, 'm').test(m.t) && m.t.includes(`${name}_queue_bytes`) && m.t.includes(`${name}_query_seconds_bucket`), m.t.slice(0, 600))

  // ---- geçiş anahtarları
  const session = c.cookie(), key = device(s.base), me = (path, method, body, more = '') => c('/api/me/passkeys' + path, method, body, { cookie: session + more })
  ok('adding a passkey needs the password', (await me('/options', 'POST', { password: 'wrong-password' })).s === 400)
  const q = await me('/options', 'POST', { password: 'test-password-1' }), made = await me('', 'POST', { name: 'Laptop', credential: key.create(q.d) }, '; ' + q.h.getSetCookie()[0].split(';')[0])
  ok('a passkey is added', q.s === 200 && made.s === 201, { q, made })
  const user = (await me('', 'GET')).d, enter = async (k, from) => { const a = s.client(), o = (await a.post('/auth/passkey/options')).d; return { r: await a.post('/auth/passkey', { credential: k.get(o, 'admin', from) }), a } }
  ok('the list shows no key material', user.length === 1 && user[0].name === 'Laptop' && !user[0].key, user)
  const inside = await enter(key)
  ok('it signs in', inside.r.s === 204 && (await inside.a.get('/users')).s === 200, inside.r)
  const evil = await enter(key, 'https://evil.example.com'), unknown = await enter(device(s.base))
  ok('another site and an unknown passkey get the same refusal', evil.r.s === 401 && unknown.r.s === 401 && JSON.stringify(evil.r.d) === JSON.stringify(unknown.r.d), { evil: evil.r, unknown: unknown.r })
  const a = inside.a // geçiş anahtarıyla açılan oturum

  // ---- dizin
  const dir = await a.post('/scim', { name: 'Directory', enabled: true, defaultRole: 'viewer', map: [{ group: 'Operators', role: 'member' }], sso: '' }), scim = s.client(dir.d.secret)
  const call = (path, method = 'GET', body) => scim('/scim/v2' + path, method, body)
  ok('SCIM needs its token', dir.s === 201 && (await raw('/scim/v2/Users')).s === 401 && (await s.client(reader)('/scim/v2/Users')).s === 401 && (await scim.get('/users')).s === 401)
  const jane = await call('/Users', 'POST', { schemas: ['urn:ietf:params:scim:schemas:core:2.0:User'], userName: 'jane@example.com', externalId: 'ext-1', name: { givenName: 'Jane', familyName: 'Doe' }, emails: [{ value: 'jane@example.com', type: 'work', primary: true }], active: true })
  ok('a person is created', jane.s === 201 && jane.d.id && jane.d.externalId === 'ext-1' && jane.d.active === true, jane)
  ok('the same person twice is a conflict', (await call('/Users', 'POST', { userName: 'JANE@example.com' })).s === 409)
  const some = await call('/Users?filter=' + encodeURIComponent('userName eq "Jane@example.com"')), none = await call('/Users?filter=' + encodeURIComponent('userName eq "nobody"'))
  ok('filters find people and the first account stays hidden', some.d.totalResults === 1 && none.d.totalResults === 0 && (await call('/Users')).d.totalResults === 1 && (await call('/Users/admin')).s === 404, { some, none })
  const group = await call('/Groups', 'POST', { displayName: 'Operators', members: [{ value: jane.d.id }] }), roles = async () => (await a.get('/users')).d.find((u) => u.userName === 'jane@example.com')?.roles
  ok('a group gives its role', group.s === 201 && (await roles())?.join() === 'member', await roles())
  await call('/Groups/' + group.d.id, 'PATCH', { Operations: [{ op: 'remove', path: `members[value eq "${jane.d.id}"]` }] })
  ok('leaving the group takes it away', (await roles())?.join() === 'viewer', await roles())
  await a.post(`/users/${jane.d.id}/password`, { password: 'jane-password-1' })
  const j = s.client(); await j.login('jane@example.com', 'jane-password-1'); await j.post('/me/password', { current: 'jane-password-1', password: 'jane-password-2' })
  const before = (await j.get('/me/passkeys')).s
  await call('/Users/' + jane.d.id, 'PATCH', { Operations: [{ op: 'Replace', path: 'active', value: 'False' }] })
  ok('switching a person off ends the session at once', before === 200 && (await j.get('/me/passkeys')).s === 401, before)

  // ---- giriş kuralları
  const now = (await a.get('/settings/security')).d, policy = (b) => a.put('/settings/security', { secondStep: '', roles: [], minPassword: 10, sessionHours: 336, networks: [], forward: false, ...b })
  ok('nobody can lock themselves out', (await policy({ networks: ['192.0.2.0/24'] })).d.error === 'network_lockout')
  // localhost bir istekte IPv4'e, ötekinde IPv6'ya gidebilir; ikisi de bu bilgisayardır
  const home = await policy({ networks: [now.ip, '127.0.0.1', '::1'] }), people = await a.get('/users')
  ok('the own network is accepted', home.s === 204 && people.s === 200, [now.ip, home, people.s])
  await call('/Users/' + jane.d.id, 'PATCH', { Operations: [{ op: 'replace', value: { active: true } }] })
  await policy({ secondStep: 'everyone', minPassword: 14 })
  const w = s.client(); await w.login('jane@example.com', 'jane-password-2')
  ok('without a second step only the own account is open', (await w.get('/auth')).d.user.secondStepMissing === true && (await w.get('/search')).d.error === 'second_step_missing' && (await w.get('/me/passkeys')).s === 200)
  ok('a short password is refused', (await a.post('/users', { userName: 'bob', name: 'Bob', roles: ['viewer'], password: 'only-12-long' })).d.error === 'password_short')
  const plain = s.client()
  ok('a password alone is not enough for an account with a passkey', (await plain.login()).d.error === 'passkey_needed' && (await plain.get('/users')).s === 401)
  const list = (await me('', 'GET')).d[0]
  ok('the last second step cannot be removed', (await a.post(`/me/passkeys/${list.id}/remove`, { password: 'test-password-1' })).d.error === 'second_step_last')

  // ---- işlem kaydı
  const got = [], hook = createServer((q, r) => { let t = ''; q.on('data', (x) => (t += x)); q.on('end', () => { got.push({ h: q.headers, t }); r.end() }) }).listen(port + 1)
  try {
    await policy({ forward: true, forwardUrl: `http://localhost:${port + 1}/`, forwardSecret: 'shared' })
    await a.post('/keys', { name: 'forwarded', scope: 'read' })
    const seen = await until(() => got.find((x) => x.t.includes('forwarded')), 60e3), h = brand.name.toLowerCase()
    ok('new entries reach the webhook, signed', !!seen && seen.h[`x-${h}-signature`] === 'sha256=' + createHmac('sha256', 'shared').update(seen.h[`x-${h}-timestamp`] + '.' + seen.t).digest('hex'), seen)
  } finally { hook.close() }
  const csv = await a.get('/activity/export?format=csv')
  ok('the activity log is downloaded', csv.s === 200 && csv.d.includes('settings.import') && csv.h.get('content-disposition').includes('.csv'), String(csv.d).slice(0, 200))
  await policy({})
}
