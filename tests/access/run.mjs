// Kullanıcı, rol, iki adımlı giriş, SSO (gerçek Keycloak), LDAP (gerçek OpenLDAP) ve bildirimlerin uçtan uca denemesi.
//   dotnet build src/Server && node tests/access/run.mjs        Docker ister. Kendi açtığı her şeyi sonunda kaldırır.
import { execFileSync, spawn } from 'node:child_process'
import { createHmac, randomBytes } from 'node:crypto'
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../../', import.meta.url)), brand = JSON.parse(readFileSync(join(root, 'brand.json')))
const P = brand.envPrefix + '_', N = brand.slug + '-access', tmp = mkdtempSync(join(tmpdir(), N)), rnd = () => randomBytes(12).toString('hex')
const CH = 18124, KC = 18085, LD = 18389, MP = 18026, SMTP = 18025, HOOK = 18096, PORT = 18095, B = `http://localhost:${PORT}`
const pw = { first: rnd(), ayse: rnd(), ldapAdmin: rnd(), db: rnd(), client: rnd(), key: rnd() }
const docker = (...a) => execFileSync('docker', a, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] })
const sleep = (ms) => new Promise((r) => setTimeout(r, ms))
let bad = 0, n = 0
const ok = (name, pass, got) => { n++; if (!pass) bad++; console.log(`${pass ? 'ok  ' : 'FAIL'} ${name}${pass ? '' : '   → ' + JSON.stringify(got)?.slice(0, 400)}`) }
const until = async (f, ms = 60e3, every = 500) => { const end = Date.now() + ms; for (;;) { try { const v = await f(); if (v) return v } catch { /* henüz hazır değil */ } if (Date.now() > end) return null; await sleep(every) } }
const sql = async (q) => { const r = await fetch(`http://localhost:${CH}/`, { method: 'POST', headers: { 'X-ClickHouse-User': 'logs', 'X-ClickHouse-Key': pw.db }, body: q }), t = await r.text(); if (!r.ok) throw new Error(t); return t }

/** Çerez tutan küçük istemci; yönlendirmeleri kendisi izler. */
class Browser {
  jar = {}
  async go(url, init = {}) {
    const o = new URL(url, B).origin, c = Object.entries(this.jar[o] ?? {}).map(([k, v]) => `${k}=${v}`).join('; ')
    const r = await fetch(new URL(url, B), { redirect: 'manual', ...init, headers: { ...(c && { cookie: c }), ...init.headers } })
    for (const s of r.headers.getSetCookie()) { const [k, ...v] = s.split(';')[0].split('='); if (/expires=Thu, 01 Jan 1970|max-age=0/i.test(s) || !v.join('=')) delete this.jar[o]?.[k]; else (this.jar[o] ??= {})[k] = v.join('=') }
    return r
  }
  async api(path, method = 'GET', body) { const r = await this.go('/api' + path, { method, headers: body ? { 'content-type': 'application/json' } : {}, body: body && JSON.stringify(body) }), t = await r.text(); let d; try { d = JSON.parse(t) } catch { d = t } return { s: r.status, d } }
  login(userName, password, code) { return this.api('/auth/login', 'POST', { userName, password, code }) }
  /** SSO düğmesine basar, sağlayıcının formunu doldurur, dönüş adresini verir. */
  async sso(id, user, password, q = '') {
    let r = await this.go(`/api/auth/sso/${id}${q}`)
    for (let i = 0; i < 8; i++) {
      const to = r.headers.get('location')
      if (to) { const u = new URL(to, r.url || B); if (u.origin === B && !u.pathname.startsWith('/api/')) return to; r = await this.go(u); continue }
      const html = await r.text(), action = html.match(/action="([^"]+)"/)?.[1]?.replaceAll('&amp;', '&')
      const hidden = [...html.matchAll(/<input[^>]+name="([^"]+)"[^>]+value="([^"]*)"/gi)].map((m) => [m[1], m[2].replaceAll('&#x3D;', '=').replaceAll('&#x2B;', '+').replaceAll('&#43;', '+').replaceAll('&#61;', '=')])
      if (hidden.some(([k]) => k === 'SAMLResponse')) {
        // Tarayıcı, başka siteden gelen POST isteğine Lax çerezleri eklemez
        const own = this.jar[B]; this.jar[B] = {}; this.saml = { url: action, body: new URLSearchParams(hidden) }
        if (this.hold) return 'held'
        r = await this.go(action, { method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded', 'sec-fetch-site': 'cross-site' }, body: this.saml.body })
        this.jar[B] = { ...own, ...this.jar[B] }
        continue
      }
      if (!action) return `stopped: ${r.status} ${html.slice(0, 200)}`
      r = await this.go(action, { method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: new URLSearchParams({ username: user, password }) })
    }
  }
}
const totp = (secret, at = Date.now()) => { let bits = ''; for (const c of secret) bits += 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'.indexOf(c).toString(2).padStart(5, '0'); const m = Buffer.alloc(8); m.writeBigInt64BE(BigInt(Math.floor(at / 30e3))); const h = createHmac('sha1', Buffer.from(bits.match(/.{8}/g).map((b) => parseInt(b, 2)))).update(m).digest(), o = h[19] & 15; return String((h.readUInt32BE(o) & 0x7fffffff) % 1e6).padStart(6, '0') }

const hooks = [], hookServer = createServer((q, r) => { let b = ''; q.on('data', (x) => (b += x)).on('end', () => { if (q.method !== 'POST') return r.writeHead(405).end(); hooks.push({ url: q.url, headers: q.headers, body: b }); r.writeHead(q.url === '/broken' ? 500 : 200).end() }) }).listen(HOOK)
let srv, out = ''
const start = async (db, env = {}) => {
  out = ''
  srv = spawn('dotnet', [join(root, `src/Server/bin/${process.env.CONF ?? 'Debug'}/net10.0/${brand.name}.Server.dll`), '--contentRoot', join(root, 'src/Server')], { env: { ...process.env, ...Object.fromEntries(Object.entries({ CLICKHOUSE_URL: `http://localhost:${CH}`, CLICKHOUSE_USER: 'logs', CLICKHOUSE_PASSWORD: pw.db, DATABASE: db, DATA_DIR: join(tmp, db), PORT, GRPC_PORT: 0, INGEST_KEY: 'test-ingest', ALERT_SECONDS: 3, SECRET_KEY: pw.key, MIN_FREE_DISK_MB: 1, ADMIN_PASSWORD: '', ...env }).map(([k, v]) => [P + k, String(v)])) } })
  srv.stdout.on('data', (x) => (out += x)); srv.stderr.on('data', (x) => (out += x))
  if (!(await until(async () => (await (await fetch(B + '/api/auth')).json()).ready))) throw new Error('server did not start\n' + out)
}
const stop = () => new Promise((r) => { if (!srv || srv.exitCode !== null) return r(); srv.once('exit', r); srv.kill() })
const send = (lines) => fetch(B + '/api/events/raw?clef', { method: 'POST', headers: { 'X-Seq-ApiKey': 'test-ingest', 'content-type': 'application/vnd.serilog.clef' }, body: lines.map((l) => JSON.stringify(l)).join('\n') }).then((r) => { if (!r.ok) throw new Error('ingest ' + r.status) })

const clean = () => { for (const c of ['ch', 'kc', 'ld', 'mp']) try { docker('rm', '-fv', `${N}-${c}`) } catch { /* yoktu */ } }
try {
  clean()
  const kcUser = (username, email, groups, verified = true) => ({ username, email, emailVerified: verified, enabled: true, firstName: username, lastName: 'Test', groups, credentials: [{ type: 'password', value: pw.ayse, temporary: false }] })
  writeFileSync(join(tmp, 'realm.json'), JSON.stringify({
    realm: 'test', enabled: true, sslRequired: 'none', groups: [{ name: 'log-admins' }, { name: 'others' }],
    clients: [{
      clientId: `${B}/api/auth/saml/metadata`, protocol: 'saml', enabled: true, redirectUris: [`${B}/api/auth/saml/acs`], fullScopeAllowed: true, defaultClientScopes: [],
      attributes: { 'saml.assertion.signature': 'true', 'saml.server.signature': 'true', 'saml.client.signature': 'false', 'saml.authnstatement': 'true', 'saml_name_id_format': 'persistent', 'saml.force.post.binding': 'true', 'saml.signature.algorithm': 'RSA_SHA256' },
      protocolMappers: [...['email', 'firstName', 'lastName'].map((a) => ({ name: a, protocol: 'saml', protocolMapper: 'saml-user-property-mapper', config: { 'user.attribute': a, 'attribute.name': a, 'attribute.nameformat': 'Basic' } })), { name: 'groups', protocol: 'saml', protocolMapper: 'saml-group-membership-mapper', config: { 'attribute.name': 'groups', 'attribute.nameformat': 'Basic', single: 'true', 'full.path': 'false' } }],
    }, { clientId: 'logs', secret: pw.client, enabled: true, standardFlowEnabled: true, redirectUris: [`${B}/api/auth/sso/callback`], attributes: { 'pkce.code.challenge.method': 'S256' }, protocolMappers: [{ name: 'groups', protocol: 'openid-connect', protocolMapper: 'oidc-group-membership-mapper', config: { 'claim.name': 'groups', 'full.path': 'false', 'id.token.claim': 'true', 'userinfo.token.claim': 'true' } }] }],
    users: [kcUser('ayse', 'ayse@example.com', ['/log-admins']), kcUser('mehmet', 'mehmet@example.com', ['/others']), kcUser('dis', 'dis@elsewhere.test', []), kcUser('deniz', 'deniz@example.com', []), kcUser('sahte', 'kurban@example.com', [], false)],
  }))
  docker('run', '-d', '--name', `${N}-ch`, '-p', `${CH}:8123`, '-e', 'CLICKHOUSE_USER=logs', '-e', `CLICKHOUSE_PASSWORD=${pw.db}`, '--ulimit', 'nofile=262144', process.env.CLICKHOUSE_IMAGE ?? 'clickhouse/clickhouse-server:26.12.13.5-alpine')
  docker('run', '-d', '--name', `${N}-kc`, '-p', `${KC}:8080`, '-e', 'KC_BOOTSTRAP_ADMIN_USERNAME=admin', '-e', `KC_BOOTSTRAP_ADMIN_PASSWORD=${pw.first}`, '-v', `${tmp.replaceAll('\\', '/')}/realm.json:/opt/keycloak/data/import/realm.json:ro`, 'quay.io/keycloak/keycloak:26.8.4', 'start-dev', '--import-realm')
  docker('run', '-d', '--name', `${N}-ld`, '-p', `${LD}:389`, '-e', 'LDAP_DOMAIN=example.org', '-e', `LDAP_ADMIN_PASSWORD=${pw.ldapAdmin}`, '-e', 'LDAP_TLS=false', 'osixia/openldap:1.5.0')
  docker('run', '-d', '--name', `${N}-mp`, '-p', `${MP}:8025`, '-p', `${SMTP}:1025`, 'axllent/mailpit:latest')
  if (!(await until(async () => (await sql('SELECT 1')).trim() === '1'))) throw new Error('database did not start')

  // ---- eski sürümden geçiş: yalnızca parola kaydı olan veritabanı
  const { pbkdf2Sync } = await import('node:crypto'), salt = randomBytes(16)
  await sql('CREATE DATABASE old')
  await sql("CREATE TABLE old.meta (kind LowCardinality(String), key String, value String, deleted UInt8 DEFAULT 0, updated DateTime64(6, 'UTC') DEFAULT now64(6)) ENGINE = ReplacingMergeTree(updated) ORDER BY (kind, key)")
  await sql(`INSERT INTO old.meta (kind, key, value) VALUES ('secret', 'password', '${salt.toString('hex')}.${pbkdf2Sync(pw.first, salt, 210000, 32, 'sha512').toString('hex')}')`)
  await start('old')
  const old = new Browser()
  ok('upgrade: setup page is not offered', (await old.api('/auth')).d.setup === false)
  ok('upgrade: old password signs in as admin', (await old.api('/auth/login', 'POST', { password: pw.first })).s === 204 && (await old.api('/auth')).d.user?.userName === 'admin')
  await stop()
  await start('fixed', { ADMIN_PASSWORD: pw.first })
  const fixed = new Browser()
  ok('password from the environment works', (await fixed.login('admin', pw.first)).s === 204)
  ok('and cannot be changed in the interface', (await fixed.api('/me/password', 'POST', { current: pw.first, password: rnd() })).d.error === 'password_fixed')
  await stop()

  // ---- kurulum, kullanıcı, rol
  await start('main')
  const admin = new Browser(), anon = new Browser()
  ok('anonymous is refused', (await anon.api('/search')).s === 401 && (await anon.api('/users')).s === 401 && (await anon.api('/notices')).s === 401)
  ok('short password is refused', (await admin.api('/auth/setup', 'POST', { userName: 'selin', password: 'short' })).d.error === 'password_short')
  ok('first account', (await admin.api('/auth/setup', 'POST', { userName: 'selin', name: 'Selin', password: pw.first })).s === 204 && (await admin.api('/users')).s === 200)
  ok('setup works only once', (await anon.api('/auth/setup', 'POST', { userName: 'x1', password: rnd() })).s === 409)
  ok('default rules are there', (await admin.api('/rules')).d.length === 2)
  const temp = rnd(), made = await admin.api('/users', 'POST', { userName: 'veli', name: 'Veli', email: 'veli@example.com', roles: ['viewer'], password: temp })
  ok('user is created', made.s === 201, made); const veliId = made.d.id
  ok('same name is refused', (await admin.api('/users', 'POST', { userName: 'VELI', roles: ['viewer'], password: temp })).d.error === 'user_exists')
  const veli = new Browser()
  ok('new user signs in, with e-mail too', (await veli.login('veli@example.com', temp)).s === 204)
  ok('and must choose a password first', (await veli.api('/search')).d.error === 'must_change')
  const veliPw = rnd()
  ok('wrong current password is refused', (await veli.api('/me/password', 'POST', { current: 'wrong-password', password: veliPw })).d.error === 'bad_password')
  ok('password change keeps the session', (await veli.api('/me/password', 'POST', { current: temp, password: veliPw })).s === 204 && (await veli.api('/search')).s === 200)
  const denied = {}
  for (const [m, p, b] of [['GET', '/users'], ['GET', '/roles'], ['GET', '/sso'], ['GET', '/keys'], ['POST', '/keys', { name: 'a', scope: 'read' }], ['GET', '/activity'], ['GET', '/system'], ['GET', '/settings/general'], ['PUT', '/ai/settings', {}], ['POST', '/ai/explain', {}], ['POST', '/deploys', { service: 'a', version: '1' }], ['POST', '/resolutions', {}], ['POST', '/rules', {}], ['GET', '/channels'], ['POST', '/channels', {}]]) { const r = await veli.api(p, m, b); if (r.s !== 403) denied[m + p] = r.s }
  ok('viewer is refused everywhere else', Object.keys(denied).length === 0, denied)
  const role = await admin.api('/roles', 'POST', { name: 'Helpdesk', permissions: ['logs.read', 'users.manage'] })
  await admin.api(`/users/${veliId}`, 'PUT', { roles: [role.d.id] })
  ok('role change works at once', (await veli.api('/users')).s === 200)
  ok('nobody grants more than they have', (await veli.api('/users', 'POST', { userName: 'can', roles: ['admin'], password: temp })).d.error === 'more_than_you' && (await veli.api('/roles', 'POST', { name: 'X', permissions: ['settings.manage'] })).d.error === 'more_than_you')
  ok('nor changes a stronger user', (await veli.api('/users/admin/password', 'POST', { password: temp })).d.error === 'more_than_you' && (await veli.api('/users/admin', 'DELETE')).d.error === 'more_than_you')
  ok('role in use cannot be deleted', (await admin.api(`/roles/${role.d.id}`, 'DELETE')).d.error === 'role_used')
  ok('first account cannot be switched off', (await admin.api('/users/admin', 'PUT', { active: false })).d.error === 'first_user' && (await admin.api('/users/admin', 'DELETE')).d.error === 'first_user')
  ok('switching off ends the session', (await admin.api(`/users/${veliId}`, 'PUT', { active: false })).s === 204 && (await veli.api('/search')).s === 401 && (await veli.login('veli', veliPw)).s === 401)
  await admin.api(`/users/${veliId}`, 'PUT', { active: true, roles: ['viewer'] })
  await veli.login('veli', veliPw)
  const cross = await veli.go('/api/me/sign-out-everywhere', { method: 'POST', headers: { 'sec-fetch-site': 'cross-site' } })
  ok('write from another site is refused', cross.status === 403)
  const tampered = new Browser(), cookie = veli.jar[B].session; tampered.jar[B] = { session: cookie.replace(veliId, 'admin') }
  ok('changed cookie is refused', (await tampered.api('/search')).s === 401)
  const other = new Browser(); await other.login('veli', veliPw)
  await veli.api('/me/sign-out-everywhere', 'POST')
  ok('sign out everywhere', (await other.api('/search')).s === 401 && (await veli.api('/search')).s === 200)

  // ---- anahtarlar
  const rk = (await admin.api('/keys', 'POST', { name: 'agent', scope: 'read', days: 30 })).d, byKey = (k, p, m = 'GET', b) => fetch(B + '/api' + p, { method: m, headers: { 'x-api-key': k, 'content-type': 'application/json' }, body: b && JSON.stringify(b) }).then((r) => r.status)
  ok('key carries owner and expiry', rk.by === 'Selin' && !!rk.expires, rk)
  ok('read key reads, nothing more', (await byKey(rk.secret, '/search')) === 200 && (await byKey(rk.secret, '/users')) === 403 && (await byKey(rk.secret, '/keys')) === 403 && (await byKey(rk.secret, '/ai/settings')) === 403 && (await byKey(rk.secret, '/me', 'PUT', { name: 'x' })) === 400)
  ok('ingest key reports a deploy, reads nothing', (await byKey('test-ingest', '/deploys', 'POST', { service: 'a', version: '1' })) === 201 && (await byKey('test-ingest', '/search')) === 403)

  // ---- iki adımlı giriş
  const two = await veli.api('/me/two-step', 'POST', { password: veliPw })
  ok('two-step: wrong code is refused', (await veli.api('/me/two-step/confirm', 'POST', { code: '000000' })).d.error === 'bad_code')
  const now = totp(two.d.secret), codes = (await veli.api('/me/two-step/confirm', 'POST', { code: now })).d.codes
  ok('two-step: turned on with 10 recovery codes', codes?.length === 10)
  const v2 = new Browser()
  ok('two-step: code is asked', (await v2.login('veli', veliPw)).d.error === 'code_needed')
  ok('two-step: used code is refused', (await v2.login('veli', veliPw, now)).d.error === 'bad_code')
  ok('two-step: next code works', (await v2.login('veli', veliPw, totp(two.d.secret, Date.now() + 30e3))).s === 204)
  ok('two-step: recovery code works once', (await new Browser().login('veli', veliPw, codes[0])).s === 204 && (await new Browser().login('veli', veliPw, codes[0])).d.error === 'bad_code')
  ok('two-step: administrator can reset it', (await admin.api(`/users/${veliId}/two-step`, 'DELETE')).s === 204 && (await new Browser().login('veli', veliPw)).s === 204)

  // ---- OIDC
  if (!(await until(async () => (await fetch(`http://localhost:${KC}/realms/test/.well-known/openid-configuration`)).ok, 120e3))) throw new Error('keycloak did not start\n' + docker('logs', `${N}-kc`).slice(-1500))
  const idp = { kind: 'oidc', name: 'Keycloak', enabled: true, authority: `http://localhost:${KC}/realms/test`, clientId: 'logs', secret: pw.client, autoCreate: true, defaultRole: 'viewer', domains: ['example.com'], map: [{ group: 'log-admins', role: 'admin' }] }
  ok('sso: test accepts right settings', (await admin.api('/sso/test', 'POST', idp)).d.error === '')
  ok('sso: test finds a wrong secret', (await admin.api('/sso/test', 'POST', { ...idp, secret: 'wrong' })).d.error === 'invalid_client')
  ok('sso: test finds a wrong address', (await admin.api('/sso/test', 'POST', { ...idp, authority: `http://localhost:${KC}/realms/none` })).d.error !== '')
  ok('sso: Google needs a domain list', (await admin.api('/sso', 'POST', { ...idp, authority: 'https://accounts.google.com', domains: [] })).d.error === 'domain_required')
  const sid = (await admin.api('/sso', 'POST', idp)).d.id
  ok('sso: secret is never returned', !JSON.stringify((await admin.api('/sso')).d).includes(pw.client))
  ok('sso: secret is encrypted in the database', !(await sql("SELECT value FROM main.meta FINAL WHERE kind = 'sso'")).includes(pw.client))
  ok('sso: a new address needs the secret again', (await admin.api(`/sso/${sid}`, 'PUT', { ...idp, secret: '', authority: `http://localhost:${HOOK}` })).d.error === 'secret_again')
  const ayse = new Browser(), back = await ayse.sso(sid, 'ayse', pw.ayse, '?to=/patterns?service=a')
  const me = (await ayse.api('/auth')).d.user
  ok('sso: signs in, returns to the page, group gives the role', back === '/patterns?service=a' && me?.email === 'ayse@example.com' && me.roles[0].id === 'admin', { back, me })
  const mehmet = new Browser(); await mehmet.sso(sid, 'mehmet', pw.ayse, '?to=//evil.test')
  ok('sso: others get the default role', (await mehmet.api('/auth')).d.user?.roles[0].id === 'viewer' && (await mehmet.api('/users')).s === 403)
  ok('sso: never returns to another site', (await new Browser().sso(sid, 'mehmet', pw.ayse, '?to=//evil.test')) === '/' && (await new Browser().sso(sid, 'mehmet', pw.ayse, '?to=/%5Cevil.test')) === '/')
  ok('sso: other domain is refused', (await new Browser().sso(sid, 'dis', pw.ayse)) === '/?sso=sso_domain')
  const kurban = (await admin.api('/users', 'POST', { userName: 'kurban', email: 'kurban@example.com', roles: ['member'], password: temp })).d.id
  await admin.api(`/sso/${sid}`, 'PUT', { ...idp, secret: '', domains: [] })
  const sahte = new Browser(); await sahte.sso(sid, 'sahte', pw.ayse)
  ok('sso: unverified e-mail does not open the existing account', (await sahte.api('/auth')).d.user && (await sahte.api('/auth')).d.user.id !== kurban)
  const deniz = (await admin.api('/users', 'POST', { userName: 'deniz', email: 'deniz@example.com', roles: ['member'] })).d.id
  await admin.api(`/sso/${sid}`, 'PUT', { ...idp, secret: '', map: [], autoCreate: false })
  const dz = new Browser(); await dz.sso(sid, 'deniz', pw.ayse)
  ok('sso: verified e-mail opens the prepared account', (await dz.api('/auth')).d.user?.id === deniz && (await dz.api('/auth')).d.user.roles[0].id === 'member')
  await admin.api(`/users/${deniz}`, 'PUT', { active: false })
  ok('sso: switched-off account stays out', (await new Browser().sso(sid, 'deniz', pw.ayse)) === '/?sso=sso_disabled')
  const st = new Browser(), r1 = await st.go(`/api/auth/sso/${sid}`), forged = await st.go(`/api/auth/sso/callback?code=x&state=forged`)
  ok('sso: forged state is refused', r1.status === 302 && forged.headers.get('location') === '/?sso=sso_expired')
  ok('sso: PKCE, state and nonce are sent', ['code_challenge=', 'state=', 'nonce=', 'code_challenge_method=S256'].every((x) => r1.headers.get('location').includes(x)))
  const lb = new Browser(); await lb.login('veli', veliPw); await lb.sso(sid, 'mehmet', pw.ayse, '?link=1')
  ok('sso: an identity is not linked twice', (await lb.api('/auth')).d.user.links.length === 0)
  await admin.api(`/users/${(await mehmet.api('/auth')).d.user.id}`, 'DELETE')
  await lb.sso(sid, 'mehmet', pw.ayse, '?link=1&to=/profile')
  const viaLink = new Browser(); await viaLink.sso(sid, 'mehmet', pw.ayse)
  ok('sso: own account can be linked from the profile', (await viaLink.api('/auth')).d.user?.userName === 'veli')
  ok('password sign-in can be turned off', (await admin.api('/settings/general', 'PUT', { passwordLogin: false, publicUrl: B, language: 'tr' })).s === 204 && (await new Browser().login('veli', veliPw)).s === 401)
  ok('the first account still gets in', (await new Browser().login('selin', pw.first)).s === 204)
  ok('the last way in cannot be removed', (await admin.api(`/sso/${sid}`, 'DELETE')).d.error === 'sso_last')
  await admin.api('/settings/general', 'PUT', { passwordLogin: true, publicUrl: B, language: 'tr' })
  const page = async () => (await new Browser().api('/auth')).d?.loginPage, general = { passwordLogin: true, publicUrl: B, language: 'tr' }, first = await page()
  await admin.api('/settings/general', 'PUT', { ...general, loginPage: 'classic' })
  const chosen = await page()
  await admin.api('/settings/general', 'PUT', general)
  const kept = await page(), wrong = (await admin.api('/settings/general', 'PUT', { ...general, loginPage: 'x' })).s
  ok('sign-in screen: forest at first, the choice is public and stays when it is left out', first === 'forest' && chosen === 'classic' && kept === 'classic' && await page() === 'classic', JSON.stringify({ first, chosen, kept, wrong }))
  await admin.api('/settings/general', 'PUT', { ...general, loginPage: 'forest' })

  // ---- SAML
  const meta = `http://localhost:${KC}/realms/test/protocol/saml/descriptor`, sm = { kind: 'saml', name: 'Company SAML', enabled: true, authority: meta, autoCreate: true, defaultRole: 'viewer', domains: ['example.com'], map: [{ group: 'log-admins', role: 'admin' }] }
  ok('saml: test accepts right settings', (await admin.api('/sso/test', 'POST', sm)).d.error === '', (await admin.api('/sso/test', 'POST', sm)).d)
  ok('saml: test finds a wrong address', (await admin.api('/sso/test', 'POST', { ...sm, authority: `http://localhost:${KC}/realms/none` })).d.error !== '')
  ok('saml: an address or a file is needed', (await admin.api('/sso', 'POST', { ...sm, authority: '' })).d.error === 'metadata_required')
  ok('saml: a document type is not read', (await admin.api('/sso/test', 'POST', { ...sm, authority: '', metadata: '<!DOCTYPE a [<!ENTITY x SYSTEM "file:///etc/passwd">]><a>&x;</a>' })).d.error.includes('DTD'))
  const smId = (await admin.api('/sso', 'POST', sm)).d.id, spec = await (await new Browser().go('/api/auth/saml/metadata')).text()
  ok('saml: own metadata', spec.startsWith('<?xml') && spec.includes(`entityID="${B}/api/auth/saml/metadata"`) && spec.includes(`${B}/api/auth/saml/acs`))
  const s1 = new Browser(), sBack = await s1.sso(smId, 'ayse', pw.ayse, '?to=/patterns'), s1me = (await s1.api('/auth')).d.user
  ok('saml: signs in, group gives the role', sBack === '/patterns' && s1me?.email === 'ayse@example.com' && s1me.name === 'ayse Test', { sBack, s1me, out: out.slice(-600) })
  ok('saml: other domain is refused', (await new Browser().sso(smId, 'dis', pw.ayse)) === '/?sso=sso_domain')
  const post = (b, body) => b.go('/api/auth/saml/acs', { method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded' }, body }).then((r) => r.headers.get('location'))
  // Saldırgan kendi cevabını başkasının tarayıcısına yollar: istek o tarayıcıdan başlamadığı için girilmez
  const stolen = new Browser(); ok('saml: an answer does not work in another browser', (await post(stolen, s1.saml.body)) === '/api/auth/saml/finish' && (await stolen.go('/api/auth/saml/finish')).headers.get('location') === '/?sso=sso_expired' && !(await stolen.api('/auth')).d.signedIn)
  const held = new Browser(); held.hold = true; await held.sso(smId, 'mehmet', pw.ayse)
  const xml = Buffer.from(held.saml.body.get('SAMLResponse'), 'base64').toString(), forge = (x) => new URLSearchParams({ SAMLResponse: Buffer.from(x).toString('base64'), RelayState: smId })
  ok('saml: a changed answer is refused', xml.includes('mehmet@example.com') && (await post(new Browser(), forge(xml.replaceAll('mehmet@example.com', 'ayse@example.com')))) === '/?sso=sso_failed')
  ok('saml: an unsigned answer is refused', (await post(new Browser(), forge(xml.replace(/<dsig:Signature[\s\S]*?<\/dsig:Signature>/g, '')))) === '/?sso=sso_failed')
  ok('saml: broken input is refused', (await post(new Browser(), forge('<a/>'))) === '/?sso=sso_failed' && (await post(new Browser(), new URLSearchParams({ SAMLResponse: '%%%', RelayState: smId }))) === '/?sso=sso_failed' && (await post(new Browser(), new URLSearchParams({ RelayState: 'x' }))) === '/?sso=sso_expired')
  ok('saml: the file can be given instead of the address', (await admin.api(`/sso/${smId}`, 'PUT', { ...sm, authority: '', metadata: await (await fetch(meta)).text() })).s === 204 && (await new Browser().sso(smId, 'ayse', pw.ayse)) === '/')
  ok('saml: the file stays when it is not sent again', (await admin.api(`/sso/${smId}`, 'PUT', { ...sm, authority: '', name: 'SAML 2' })).s === 204 && (await admin.api('/sso')).d.providers.find((x) => x.id === smId).hasMetadata === true && (await new Browser().sso(smId, 'ayse', pw.ayse)) === '/')
  // Sağlayıcı bildirimi, sunucunun kendi sertifikasıyla şifreler
  const cert = spec.match(/use="encryption"[\s\S]*?<ds:X509Certificate>([^<]+)/)?.[1], pem = await (await new Browser().go('/api/auth/saml/certificate')).text()
  ok('saml: metadata carries the encryption certificate', cert && pem.replace(/-----[^-]+-----|\s/g, '') === cert, spec.slice(0, 300))
  const kcToken = (await (await fetch(`http://localhost:${KC}/realms/master/protocol/openid-connect/token`, { method: 'POST', body: new URLSearchParams({ grant_type: 'password', client_id: 'admin-cli', username: 'admin', password: pw.first }) })).json()).access_token
  const kc = (path, method = 'GET', body) => fetch(`http://localhost:${KC}/admin/realms/test${path}`, { method, headers: { authorization: `Bearer ${kcToken}`, 'content-type': 'application/json' }, body: body && JSON.stringify(body) })
  const client = (await (await kc('/clients?clientId=' + encodeURIComponent(`${B}/api/auth/saml/metadata`))).json())[0]
  ok('saml: encryption is switched on at the provider', (await kc('/clients/' + client.id, 'PUT', { ...client, attributes: { ...client.attributes, 'saml.encrypt': 'true', 'saml.encryption.certificate': cert } })).status === 204)
  const s2 = new Browser(), eBack = await s2.sso(smId, 'ayse', pw.ayse), eXml = Buffer.from(s2.saml.body.get('SAMLResponse'), 'base64').toString()
  ok('saml: an encrypted assertion signs in', eXml.includes('EncryptedAssertion') && !eXml.includes('ayse@example.com') && eBack === '/' && (await s2.api('/auth')).d.user?.email === 'ayse@example.com', { eBack, methods: eXml.match(/Algorithm="[^"]+"/g), out: out.slice(-600) })
  await admin.api(`/sso/${smId}`, 'DELETE')

  // ---- açık oturumlar
  const o1 = new Browser(), o2 = new Browser(); await o1.login('selin', pw.first); await o2.login('selin', pw.first)
  const mine = (await o1.api('/me/sessions')).d, second = (await o2.api('/me/sessions')).d.find((x) => x.current)
  ok('sessions: listed, the current one is marked', mine.length >= 2 && mine.filter((x) => x.current).length === 1 && second && second.id !== mine.find((x) => x.current).id && mine[0].how === 'password' && mine[0].ip.length > 0, mine)
  ok('sessions: one can be closed', (await o1.api(`/me/sessions/${second.id}`, 'DELETE')).s === 204 && (await o2.api('/me/sessions')).s === 401 && (await o1.api('/me/sessions')).s === 200)
  ok("sessions: another user's session is out of reach", (await viaLink.api(`/me/sessions/${(await o1.api('/me/sessions')).d[0].id}`, 'DELETE')).s === 404)
  ok('sessions: an administrator can close them', (await admin.api(`/users/${veliId}/sessions`)).d.length > 0 && (await (async () => { for (const x of (await admin.api(`/users/${veliId}/sessions`)).d) if ((await admin.api(`/users/${veliId}/sessions/${x.id}`, 'DELETE')).s !== 204) return false; return true })()) && (await v2.api('/me/sessions')).s === 401)
  await veli.login('veli', veliPw)
  const copy = { ...o1.jar[B] }; await o1.api('/auth/logout', 'POST'); o1.jar[B] = copy
  ok('sessions: signing out ends the cookie', (await o1.api('/me/sessions')).s === 401)
  await sleep(6500)
  ok('sessions: kept in the database', Number(await sql("SELECT count() FROM main.meta FINAL WHERE kind = 'session' AND deleted = 0")) > 0 && (await admin.api('/me/sessions')).s === 200)

  // ---- LDAP
  const ldif = `dn: uid=zeynep,dc=example,dc=org\nobjectClass: inetOrgPerson\nuid: zeynep\ncn: Zeynep Kaya\nsn: Kaya\ndisplayName: Zeynep Kaya\nmail: zeynep@example.com\nuserPassword: ${pw.ayse}\n`
  if (!(await until(() => { execFileSync('docker', ['exec', '-i', `${N}-ld`, 'ldapadd', '-x', '-D', 'cn=admin,dc=example,dc=org', '-w', pw.ldapAdmin], { input: ldif, stdio: ['pipe', 'pipe', 'pipe'] }); return true }, 40e3))) throw new Error('ldap did not start')
  const ld = { kind: 'ldap', name: 'Company LDAP', enabled: true, authority: `ldap://localhost:${LD}`, clientId: 'cn=admin,dc=example,dc=org', secret: pw.ldapAdmin, baseDn: 'dc=example,dc=org', userFilter: '', autoCreate: true, defaultRole: 'member', domains: [], map: [] }
  ok('ldap: test accepts right settings', (await admin.api('/sso/test', 'POST', ld)).d.error === '', (await admin.api('/sso/test', 'POST', ld)).d)
  ok('ldap: test finds a wrong password', (await admin.api('/sso/test', 'POST', { ...ld, secret: 'wrong' })).d.error !== '')
  await admin.api('/sso', 'POST', ld)
  const zeynep = new Browser(), zr = await zeynep.login('zeynep', pw.ayse)
  ok('ldap: signs in with the normal form', zr.s === 204 && (await zeynep.api('/auth')).d.user?.name === 'Zeynep Kaya', zr)
  ok('ldap: wrong, empty and wildcard are refused', (await new Browser().login('zeynep', 'wrong-one')).s === 401 && (await new Browser().login('zeynep', '')).s === 401 && (await new Browser().login('zey*', pw.ayse)).s === 401)
  ok('ldap: second sign-in is the same account', (await (async () => { const b = new Browser(); await b.login('zeynep', pw.ayse); return (await b.api('/auth')).d.user.id })()) === (await zeynep.api('/auth')).d.user.id)

  // ---- uyarılar
  const secret = rnd(), hook = (await admin.api('/channels', 'POST', { kind: 'webhook', name: 'Hook', enabled: true, target: `http://localhost:${HOOK}/hook`, secret })).d.id
  const mail = { kind: 'email', name: 'Mail', enabled: true, target: 'ops@example.com, dev@example.com', host: 'localhost', port: SMTP, from: 'logs@example.com', security: 'none' }
  ok('channel: password never goes over plain SMTP', (await admin.api('/channels', 'POST', { ...mail, userName: 'a', secret: 'b' })).d.error === 'smtp_plain')
  const mid = (await admin.api('/channels', 'POST', mail)).d.id
  ok('channel: test message', (await admin.api(`/channels/test?id=${hook}`, 'POST', { name: 'Hook', enabled: true })).d.error === '' && hooks.at(-1)?.url === '/hook')
  ok('channel: test reports a failure', (await admin.api('/channels/test', 'POST', { kind: 'webhook', name: 'x', enabled: true, target: `http://localhost:${HOOK}/broken` })).d.error.startsWith('HTTP 500'))
  ok('channel: cloud metadata address is refused', (await admin.api('/channels/test', 'POST', { kind: 'webhook', name: 'x', enabled: true, target: 'http://169.254.169.254/latest' })).d.error.includes('address_not_allowed'))
  ok('channel: address is not returned', !JSON.stringify((await admin.api('/channels')).d).includes('/hook'))
  await admin.api('/rules/new-errors', 'PUT', { name: 'Yeni hatalar', kind: 'new_error', enabled: true, channels: [hook, mid] })
  const at = (min) => new Date(Date.now() - min * 60e3).toISOString()
  await send(Array.from({ length: 20 }, (_, i) => ({ '@t': at(60), '@mt': 'Order {Id} accepted', Id: i, Service: 'shop', '@l': 'Information', 'service.name': 'shop' })))
  await sleep(2500); hooks.length = 0
  await send([{ '@t': at(0), '@mt': 'Payment {Id} failed <script>', Id: 7, 'service.name': 'shop', '@l': 'Error', '@x': 'System.TimeoutException: bank did not answer\n   at Pay.Run() in Pay.cs:line 9' }])
  const h = await until(() => hooks[0], 30e3), hb = h && JSON.parse(h.body)
  ok('alert: new error reaches the webhook', hb?.title.includes('Yeni hata: shop') && hb.url.startsWith(B + '/patterns/'), h)
  ok('alert: signature is right', h && h.headers[`x-${brand.slug}-signature`] === 'sha256=' + createHmac('sha256', secret).update(h.headers[`x-${brand.slug}-timestamp`] + '.' + h.body).digest('hex'))
  const mails = await until(async () => { const d = await (await fetch(`http://localhost:${MP}/api/v1/messages`)).json(); return d.messages.length && d.messages }, 20e3)
  ok('alert: e-mail arrives at both addresses', mails?.[0].To.length === 2 && mails[0].Subject.includes('Yeni hata: shop'), mails)
  if (mails) { const html = (await (await fetch(`http://localhost:${MP}/api/v1/message/${mails[0].ID}`)).json()).HTML; ok('alert: log text is escaped in the e-mail', html.includes('&lt;script&gt;') && !html.includes('<script>'), html) }
  ok('bell: unread and content', (await admin.api('/notices/unread')).d.count >= 1 && (await admin.api('/notices')).d[0].data.patterns[0].template.includes('Payment'))
  await veli.api('/me', 'PUT', { hide: ['alert'] })
  ok('bell: hidden kind is not shown', (await veli.api('/notices')).d.length === 0 && (await veli.api('/notices/unread')).d.count === 0)
  const bell = async (x) => (await x.api('/notices?mine=true')).d, one = (await bell(admin))[0]
  await admin.api(`/notices/${one.id}/read`, 'POST')
  ok('bell: one notice is read on its own', one.fresh && (await bell(admin)).find((n) => n.id === one.id).fresh === false && (await admin.api('/notices/none/read', 'POST')).s === 404)
  await admin.api('/notices/read?until=2020-01-01T00:00:00Z', 'POST')
  await admin.api('/notices/read', 'POST')
  ok('bell: marked as read', (await admin.api('/notices/unread')).d.count === 0 && (await bell(admin)).every((n) => !n.fresh))
  await admin.api('/notices?until=2020-01-01T00:00:00Z', 'DELETE')
  ok('bell: only what was on the screen is cleared', (await bell(admin)).some((n) => n.id === one.id))
  await admin.api('/notices', 'DELETE'); await veli.api('/me', 'PUT', { hide: [] })
  ok('bell: clearing empties the own list, history and others stay', (await bell(admin)).length === 0 && (await admin.api('/notices')).d.some((n) => n.id === one.id) && (await bell(veli)).some((n) => n.id === one.id), [await bell(admin), await bell(veli)])
  await veli.api('/me', 'PUT', { hide: ['alert'] })
  await send([{ '@t': at(0), '@mt': 'Payment {Id} failed <script>', Id: 8, 'service.name': 'shop', '@l': 'Error', '@x': 'System.TimeoutException: bank did not answer\n   at Pay.Run() in Pay.cs:line 9' }]); await sleep(8000)
  ok('alert: same error is not told twice', hooks.length === 1, hooks.length)

  ok('rule: bad search is refused with its position', (await admin.api('/rules', 'POST', { name: 'x', kind: 'above', enabled: true, query: 'level >=', threshold: 1, minutes: 5 })).s === 400)
  await admin.api('/rules', 'POST', { name: 'Çok hata', kind: 'above', enabled: true, query: 'service = burst and level >= error', threshold: 5, minutes: 1, channels: [hook] })
  await admin.api('/rules', 'POST', { name: 'Sessiz servis', kind: 'below', enabled: true, query: 'service = quiet', threshold: 1, minutes: 1, channels: [hook] })
  await send(Array.from({ length: 9 }, (_, i) => ({ '@t': at(0), '@mt': 'Boom {Id}', Id: i, 'service.name': 'burst', '@l': 'Error' })))
  const named = (s) => (x) => { const b = JSON.parse(x.body); return b.data.rule === s && b }
  const up = await until(() => hooks.map(named('Çok hata')).find(Boolean), 20e3), low = await until(() => hooks.map(named('Sessiz servis')).find(Boolean), 20e3)
  ok('alert: threshold fires with count', up?.status === 'firing' && up.data.count === 9, up)
  ok('alert: silence fires', low?.status === 'firing' && low.data.count === 0, low)
  ok('rule: preview shows the last day', (await admin.api('/rules/preview', 'POST', { kind: 'above', query: 'service = burst', threshold: 1, minutes: 5 })).d.max === 9)
  const down = await until(() => hooks.map(named('Çok hata')).find((b) => b && b.status === 'resolved'), 80e3)
  ok('alert: tells when it is over', !!down && hooks.map(named('Çok hata')).filter(Boolean).length === 2)

  // ---- girişle bağlanan uygulama (OAuth)
  {
    const { createHash } = await import('node:crypto'), b64 = (x) => x.toString('base64url'), CB = 'https://agent.example/cb'
    const raw = (path, init) => fetch(B + path, { redirect: 'manual', ...init }), post = async (path, body) => { const r = await raw(path, { method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: new URLSearchParams(body) }), x = await r.text(); return { s: r.status, d: x ? JSON.parse(x) : null } }
    const reg = async (body) => { const r = await raw('/oauth/register', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) }); return { s: r.status, d: await r.json() } }
    const mcp = async (token, method, params = {}, path = '/mcp') => { const r = await raw(path, { method: 'POST', headers: { 'content-type': 'application/json', accept: 'application/json, text/event-stream', ...(token && { authorization: 'Bearer ' + token }) }, body: JSON.stringify({ jsonrpc: '2.0', id: 1, method, params }) }), x = await r.text(); return { s: r.status, h: r.headers.get('www-authenticate') ?? '', d: r.ok ? JSON.parse(x.split('\n').find((l) => l.startsWith('data:'))?.slice(5) ?? x) : x } }
    const tools = async (token) => (await mcp(token, 'tools/list')).d.result?.tools.map((x) => x.name) ?? []

    const no = await mcp('', 'tools/list'), root = await mcp('', 'tools/list', {}, '/'), meta = no.h.match(/resource_metadata="([^"]+)"/)?.[1], res = await (await fetch(meta)).json(), as = await (await fetch(res.authorization_servers[0] + '/.well-known/oauth-authorization-server')).json()
    ok('app: 401 leads to the sign-in address', no.s === 401 && res.resource === B + '/mcp' && as.issuer === B && as.code_challenge_methods_supported.join() === 'S256', { no, res, as })
    ok('app: the bare address works too', root.s === 401 && (await (await fetch(root.h.match(/resource_metadata="([^"]+)"/)[1])).json()).resource === B, root)
    ok('app: an unknown well-known file is 404, not a page', (await raw('/.well-known/openid-configuration')).status === 404)
    const client = (await reg({ client_name: 'Agent\u202e', redirect_uris: [CB, 'http://127.0.0.1/cb'] })).d
    ok('app: registers', !!client.client_id && client.client_name === 'Agent' && client.token_endpoint_auth_method === 'none', client)
    for (const u of ['javascript:alert(1)', 'data:text/html,x', 'http://agent.example/cb', 'https://a@agent.example/cb', 'https://agent.example/cb#x', '']) ok(`app: address refused: ${u || 'empty'}`, (await reg({ redirect_uris: [u] })).s === 400)

    const who = new Browser(), pass = rnd() + 'aA1'
    await admin.api('/users', 'POST', { userName: 'linker', name: 'Linker', email: '', roles: ['admin'], password: pass })
    await who.login('linker', pass); if ((await who.api('/keys')).s === 403) { await who.api('/me/password', 'POST', { current: pass, password: pass + 'x' }) }
    const verifier = b64(randomBytes(32)), ask = { clientId: client.client_id, redirectUri: CB, responseType: 'code', challenge: b64(createHash('sha256').update(verifier).digest()), method: 'S256', state: 'a b&c', resource: B + '/mcp' }
    const check = async (x) => (await who.api('/oauth/check', 'POST', { ...ask, ...x })), allow = async (access = 'read', x = {}) => { const r = await who.api('/oauth/answer', 'POST', { ...ask, access, allow: true, ...x }); return r.d.to ? new URL(r.d.to).searchParams : r }
    const trade = (code, x = {}) => post('/oauth/token', { grant_type: 'authorization_code', code, client_id: client.client_id, redirect_uri: CB, code_verifier: verifier, resource: B + '/mcp', ...x }), renew = (t, x = {}) => post('/oauth/token', { grant_type: 'refresh_token', refresh_token: t, client_id: client.client_id, ...x })
    ok('app: the page learns who asks', (await check({})).d.host === 'agent.example' && (await check({ redirectUri: 'http://127.0.0.1:5123/cb' })).d.local === true, await check({}))
    ok('app: another return address is refused', (await check({ redirectUri: 'https://evil.example/cb' })).s === 400 && (await check({ redirectUri: CB + '/x' })).s === 400)
    ok('app: a changed client is refused', (await check({ clientId: b64(Buffer.from(JSON.stringify({ N: 'x', R: ['https://evil.example/cb'] }))) + '.' + client.client_id.split('.')[1] })).s === 400)
    ok('app: PKCE is required', (await check({ challenge: null })).s === 400 && (await check({ method: 'plain' })).s === 400)
    ok('app: another server as target is refused', (await check({ resource: 'https://other.example/mcp' })).s === 400)
    ok('app: only a signed-in person can allow', (await new Browser().api('/oauth/answer', 'POST', { ...ask, access: 'read', allow: true })).s === 401)
    const refused = new URL((await who.api('/oauth/answer', 'POST', { ...ask, access: 'read', allow: false })).d.to).searchParams
    ok('app: refusing gives no code', refused.get('error') === 'access_denied' && !refused.get('code') && refused.get('state') === 'a b&c')

    const back = await allow(), got = await trade(back.get('code')), t1 = got.d
    ok('app: code becomes tokens', got.s === 200 && t1.scope === 'read' && back.get('state') === 'a b&c' && back.get('iss') === B, got)
    ok('app: a code works once', (await trade(back.get('code'))).d.error === 'invalid_grant')
    ok('app: a wrong verifier spends the code', await (async () => { const c = (await allow()).get('code'); return (await trade(c, { code_verifier: b64(randomBytes(32)) })).s === 400 && (await trade(c)).s === 400 })())
    ok('app: a code is bound to its address and client', (await trade((await allow()).get('code'), { redirect_uri: 'http://127.0.0.1/cb' })).s === 400 && (await trade((await allow()).get('code'), { client_id: (await reg({ redirect_uris: [CB] })).d.client_id })).s === 400)
    const seen1 = await tools(t1.access_token), read = await mcp(t1.access_token, 'tools/call', { name: 'call_read', arguments: { path: '/api/services' } })
    ok('app: a looking app reads', seen1.includes('call_read') && !read.d.result?.isError, { seen1, read })
    ok('app: a looking app has no changing tool', !seen1.includes('call_change') && !seen1.includes('call_delete'))
    ok('app: the bare address answers with a token', (await mcp(t1.access_token, 'tools/list', {}, '/')).s === 200)
    ok('app: the token is only for MCP', (await raw('/api/keys', { headers: { authorization: 'Bearer ' + t1.access_token } })).status === 401 && (await raw('/api/services', { headers: { authorization: 'Bearer ' + t1.access_token } })).status === 401)
    ok('app: a refresh token is not an access token', (await mcp(t1.refresh_token, 'tools/list')).s === 401 && (await renew(t1.access_token)).s === 400)

    const t2 = (await renew(t1.refresh_token)).d, again = (await renew(t1.refresh_token)).d
    ok('app: renews, also when the answer was lost', (await tools(t2.access_token)).length > 0 && again.refresh_token === t2.refresh_token, { t2, again })
    ok('app: another client cannot renew', (await renew(t2.refresh_token, { client_id: 'x' })).s === 400)
    const t3 = (await renew(t2.refresh_token)).d
    ok('app: an old refresh token closes the connection', !!t3.access_token && (await renew(t1.refresh_token)).s === 400 && (await mcp(t3.access_token, 'tools/list')).s === 401 && (await renew(t3.refresh_token)).s === 400)

    const c1 = (await trade((await allow('control')).get('code'))).d, seen2 = await tools(c1.access_token)
    const made = await mcp(c1.access_token, 'tools/call', { name: 'call_change', arguments: { method: 'POST', path: '/api/rules', body: { name: 'from the app', kind: 'above', enabled: false, query: 'service = app', threshold: 5, minutes: 5 } } })
    ok('app: a managing app changes things in the name of the person', c1.scope === 'control' && seen2.includes('call_change') && !made.d.result?.isError && (await admin.api('/activity?limit=20')).d.some((a) => a.action === 'rule.create' && a.actor_name === 'Linker (Agent)'), made)
    ok('app: it cannot allow another app', (await mcp(c1.access_token, 'tools/call', { name: 'call_change', arguments: { method: 'POST', path: '/api/oauth/answer', body: { ...ask, access: 'control', allow: true } } })).d.result?.isError === true)
    const list = (await who.api('/me/apps')).d
    ok('app: the person sees it, others do not', list.some((x) => x.access === 'control' && x.host === 'agent.example') && (await admin.api('/me/apps')).d.length === 0 && (await admin.api('/me/apps/' + list[0].id, 'DELETE')).s === 404, list)
    for (const x of list) await who.api('/me/apps/' + x.id, 'DELETE')
    ok('app: disconnecting ends it at once', (await mcp(c1.access_token, 'tools/list')).s === 401 && (await renew(c1.refresh_token)).s === 400)
    const r1 = (await trade((await allow()).get('code'))).d; await post('/oauth/revoke', { token: r1.refresh_token })
    ok('app: the application can end it itself', (await mcp(r1.access_token, 'tools/list')).s === 401)
    const s1 = (await trade((await allow('control')).get('code'))).d; await who.api('/me/sign-out-everywhere', 'POST')
    ok('app: signing out everywhere ends it', (await mcp(s1.access_token, 'tools/list')).s === 401)
    const l1 = (await trade((await allow('control')).get('code'))).d, me = (await admin.api('/users')).d.find((x) => x.userName === 'linker')
    await admin.api('/users/' + me.id, 'PUT', { ...me, active: false })
    ok('app: it ends with the account', (await mcp(l1.access_token, 'tools/list')).s === 401 && (await renew(l1.refresh_token)).s === 400)
    ok('app: stored without tokens', !(await sql("SELECT value FROM main.meta WHERE kind IN ('app', 'app_code')")).includes('ri_ap_') && ![t1, c1].some((x) => out.includes(x.access_token) || out.includes(x.refresh_token)))
  }

  // ---- yeniden başlatma, kilit, kayıt
  await stop(); hooks.length = 0; await start('main')
  ok('restart: session goes on, no alert is repeated', (await admin.api('/users')).s === 200 && (await sleep(9000), hooks.filter((x) => JSON.parse(x.body).data.rule === 'Sessiz servis').length === 0), hooks.map((x) => x.body))
  const guess = new Browser(); for (let i = 0; i < 5; i++) await guess.login('veli', 'wrong-guess-' + i)
  ok('five wrong passwords lock that name', (await guess.login('veli', veliPw)).s === 429 && (await new Browser().login('selin', pw.first)).s === 204)
  const act = (await admin.api('/activity?limit=500')).d, seen = new Set(act.map((a) => a.action))
  ok('activity: everything is recorded', ['auth.login', 'auth.failed', 'user.create', 'user.disable', 'user.password', 'role.create', 'sso.create', 'rule.create', 'channel.create', 'key.create', 'settings.general'].every((x) => seen.has(x)), [...seen])
  ok('activity: holds no secret', ![pw.first, pw.client, pw.ldapAdmin, veliPw, secret].some((x) => JSON.stringify(act).includes(x)))
  ok('server log holds no secret or unexpected error', ![pw.first, pw.client, pw.ldapAdmin, veliPw].some((x) => out.includes(x)) && !/Unhandled|fail:/.test(out), out.slice(-600))
} catch (e) { bad++; console.error('FAIL', e.message); console.error(out.slice(-1500)) } finally {
  await stop(); hookServer.close(); clean(); rmSync(tmp, { recursive: true, force: true })
}
console.log(bad ? `${bad} of ${n} failed` : `all ${n} checks passed`)
process.exit(bad ? 1 : 0)
