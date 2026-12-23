// Durum sayfaları: kapalıyken ve taslakken görünmez, yalnızca seçilen adları gösterir, parola, kendi adı, olaylar, abonelik, rozet, JSON ve besleme.
import { request } from 'node:http'
import { createServer } from 'node:net'
import { server, sql, until } from './lib.mjs'

/** Gelen iletileri saklayan küçük posta sunucusu. */
async function postbox() {
  const got = [], s = createServer((c) => {
    let data = null, rest = '', to = ''
    c.on('error', () => {}); c.write('220 test\r\n')
    c.on('data', (x) => {
      rest += x
      for (let i; (i = rest.indexOf('\r\n')) >= 0;) {
        const line = rest.slice(0, i); rest = rest.slice(i + 2)
        if (data !== null) { if (line === '.') { got.push({ to, raw: data, text: plain(data) }); data = null; c.write('250 ok\r\n') } else data += line + '\n'; continue }
        if (/^(EHLO|HELO)/i.test(line)) c.write('250 test\r\n')
        else if (/^RCPT/i.test(line)) { to = /<([^>]*)>/.exec(line)?.[1] ?? ''; c.write('250 ok\r\n') }
        else if (/^DATA/i.test(line)) { data = ''; c.write('354 go\r\n') }
        else if (/^QUIT/i.test(line)) c.end('221 bye\r\n')
        else c.write('250 ok\r\n')
      }
    })
  })
  await new Promise((d) => s.listen(0, '127.0.0.1', d))
  return { got, port: s.address().port, stop: () => s.close() }
}
const unquote = (b) => b.replace(/=\n/g, '').replace(/=([0-9A-F]{2})/g, (_, h) => String.fromCharCode(parseInt(h, 16)))
/** Her parça kendi kodlamasıyla çözülür; düz parçadaki "t=AB" bozulmasın. */
const plain = (raw) => raw.split(/\n--[^\n]+/).map((p) => { const i = p.indexOf('\n\n'), h = p.slice(0, i), b = p.slice(i + 2); return /encoding: base64/i.test(h) ? Buffer.from(b, 'base64').toString() : /encoding: quoted/i.test(h) ? unquote(b) : b }).join('\n')

export default async function (ok, { port, opened }) {
  const s = await server('status', port); opened.push(s)
  const c = s.client(); await c.login()
  const box = await postbox()
  const open = async (path, init = {}) => { const r = await fetch(s.base + path, { redirect: 'manual', ...init }); return { s: r.status, h: r.headers, t: await r.text() } }
  const form = (path, fields, headers = {}) => open(path, { method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded', ...headers }, body: new URLSearchParams(fields) })
  const host = (name, path) => new Promise((d, bad) => request({ port, host: '127.0.0.1', path, headers: { host: name } }, (r) => { let t = ''; r.on('data', (x) => (t += x)); r.on('end', () => d({ s: r.statusCode, t })) }).on('error', bad).end())
  try {
    await c.put('/settings/general', { publicUrl: s.base, passwordLogin: true, language: 'en' })
    const job = await c.post('/heartbeats', { name: 'secret-monitor-name', enabled: true, project: 'default', service: 'hidden-service', env: '', channels: [], writeLog: false, every: 60, cron: '', zone: '', grace: 5, maxRun: 0 })
    const ping = (how) => fetch(`${s.base}/ping/${job.d.token}/${how}`, { method: 'POST', body: 'secret error text' })
    await ping('success')
    const mail = (await c.post('/channels', { name: 'Post', kind: 'email', enabled: true, target: 'ops@example.com', host: '127.0.0.1', port: box.port, from: 'status@example.com', security: 'none' })).d.id
    const body = { name: 'Acme', slug: 'acme', description: 'Shop & <b>pay</b>', published: false, theme: 'auto', language: 'tr', days: 30, groups: [{ name: 'Core', parts: [{ name: 'Checkout', monitor: job.d.id }, { name: 'Office', monitor: '' }] }], password: null, host: '', index: false, autoIncidents: true, autoAfter: 0, mailChannel: mail }

    // ---- kapalı ve taslak
    for (const [what, change, error] of [['address', { slug: '../x' }, 'status_slug'], ['monitor', { groups: [{ name: '', parts: [{ name: 'x', monitor: 'nope' }] }] }, 'status_monitor'], ['domain', { host: '127.0.0.1' }, 'status_host'], ['password', { password: 'abc' }, 'status_password']]) { const r = await c.post('/status-pages', { ...body, ...change }); ok(`a wrong ${what} is refused`, r.s === 400 && r.d.error === error, r) }
    const id = (await c.post('/status-pages', body)).d.id, save = (x) => c.put('/status-pages/' + id, Object.assign(body, x)), page = async () => (await c.get('/status-pages')).d.pages[0]
    ok('a page is created', !!id)
    const none = await open('/status/none'), draft = await open('/status/acme')
    ok('a draft looks like a page that does not exist', none.s === 404 && draft.s === 404 && none.t === draft.t, [none, draft])
    ok('the draft can be seen in the preview', (await fetch(`${s.base}/api/status-pages/${id}/preview`, { headers: { cookie: c.cookie() } }).then((r) => r.text())).includes('Checkout'))
    ok('the preview needs a sign-in', (await open(`/api/status-pages/${id}/preview`)).s === 401)
    await save({ published: true, language: 'en' })
    ok('status pages are off until an administrator switches them on', (await open('/status/acme')).s === 404 && (await c.get('/status-pages')).d.enabled === false)
    ok('they are switched on', (await c.put('/settings/status-pages', { enabled: true })).s === 204)

    // ---- sayfa
    const first = await until(async () => { const r = await open('/status/acme'); return r.s === 200 && r }), secret = /secret|hidden-service|default project/i
    ok('the page is public', first?.t.includes('Everything is working') && first.t.includes('Checkout') && first.t.includes('&lt;b&gt;pay&lt;/b&gt;'), first?.t.slice(-1500))
    ok('its headers are strict', /default-src 'none'/.test(first.h.get('content-security-policy')) && !/unsafe/.test(first.h.get('content-security-policy')) && first.h.get('x-frame-options') === 'DENY' && !first.h.get('set-cookie'), [...first.h])
    ok('an unchanged page is not sent again', (await open('/status/acme', { headers: { 'if-none-match': first.h.get('etag') } })).s === 304)
    const json = await open('/status/acme/status.json'), part = await open('/status/acme/c/checkout/status.json'), badge = await open('/status/acme/badge.svg'), one = await open('/status/acme/c/checkout/badge.svg'), feed = await open('/status/acme/feed.xml')
    ok('data for programs', JSON.parse(json.t).state === 'ok' && JSON.parse(part.t).days.length === 30 && json.h.get('access-control-allow-origin') === '*', [json.t, part.t])
    ok('badges are pictures', [badge, one].every((r) => r.s === 200 && r.h.get('content-type').startsWith('image/svg+xml') && r.t.startsWith('<svg')), badge)
    ok('nothing internal is shown', ![first, json, part, badge, one, feed].some((r) => secret.test(r.t) || r.t.includes(job.d.id) || r.t.includes(id)), [json.t, part.t])
    ok('other methods are refused', (await open('/status/acme', { method: 'DELETE' })).s === 405)

    // ---- logo
    const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64')
    ok('an SVG logo is refused', (await c.put(`/status-pages/${id}/logo`, { data: Buffer.from('<svg xmlns="http://www.w3.org/2000/svg"><script/></svg>').toString('base64') })).d.error === 'status_logo_type')
    ok('a logo is saved', (await c.put(`/status-pages/${id}/logo`, { data: png.toString('base64') })).s === 204 && (await fetch(s.base + '/status/acme/logo').then(async (r) => r.headers.get('content-type') === 'image/png' && Buffer.from(await r.arrayBuffer()).equals(png))))

    // ---- abonelik
    ok('a wrong address is refused', (await form('/status/acme/subscribe', { email: 'nobody' })).s === 400)
    const asked = await form('/status/acme/subscribe', { email: 'reader@example.com' }), letter = await until(() => box.got.find((m) => m.to === 'reader@example.com'))
    const link = /\/status\/acme\/confirm\?t=[\w-]+/.exec(letter?.text ?? '')?.[0]
    ok('a subscriber first gets a link to confirm', asked.s === 200 && !!link, letter)
    ok('nothing is stored before that', (await page()).subscribers === 0)
    ok('opening the link alone does nothing', (await open(link)).s === 200 && (await page()).subscribers === 0)
    ok('the button confirms', (await form(link, {})).s === 200 && (await page()).subscribers === 1)
    ok('a changed link is refused', (await form(link.slice(0, -4) + 'AAAA', {})).s === 400)
    ok('a form of another site is refused', (await form('/status/acme/subscribe', { email: 'x@example.com' }, { 'sec-fetch-site': 'cross-site' })).s === 403)
    ok('the address is not stored in clear text', !(await sql("SELECT key, value FROM status.meta WHERE kind = 'statussub'")).includes('reader@'))

    // ---- kendiliğinden açılan olay
    await ping('fail')
    const down = await until(async () => { const r = await open('/status/acme'); return r.t.includes('Checkout is not available') && r }, 90e3)
    ok('an outage opens an incident', !!down && !secret.test(down.t), (await c.get('/status-pages')).d.pages[0].incidents)
    ok('it stands in the feed', (await open('/status/acme/feed.xml')).t.includes('Checkout is not available'))
    const news = await until(() => box.got.find((m) => /Checkout is not available/.test(m.text) && m.to === 'reader@example.com'))
    ok('the subscriber gets it, with a way out', /List-Unsubscribe-Post: List-Unsubscribe=One-Click/i.test(news?.raw ?? '') && !secret.test(news.text.replace(/t=[\w-]+/g, '')), news)
    await ping('success')
    ok('it closes when the job works again', await until(async () => (await page()).incidents.every((i) => !i.open), 90e3), (await page()).incidents)
    const leave = /\/status\/acme\/unsubscribe\?t=[\w-]+/.exec(news?.text ?? '')?.[0]
    ok('one click ends the subscription', (await form(leave, { 'List-Unsubscribe': 'One-Click' })).s === 200 && (await page()).subscribers === 0)

    // ---- elle yazılan olay ve bakım
    const made = await c.post(`/status-pages/${id}/incidents`, { kind: 'incident', title: 'Slow <payments>', affected: [{ key: 'office', impact: 'degraded' }], state: 'investigating', text: 'We look into it.', notify: false })
    const shows = (x) => until(async () => (await open('/status/acme')).t.includes(x), 45e3)
    ok('a written incident is shown', made.s === 201 && await shows('Slow &lt;payments&gt;'), made)
    ok('an update closes it', (await c.post(`/status-pages/${id}/incidents/${made.d.id}/updates`, { state: 'resolved', text: 'Done.', notify: false })).s === 204 && (await page()).incidents.find((i) => i.id === made.d.id).open === false)
    const at = (h) => new Date(Date.now() + h * 3600e3).toISOString()
    ok('maintenance needs a sensible time', (await c.post(`/status-pages/${id}/incidents`, { kind: 'maintenance', title: 'x', affected: [], from: at(2), to: at(1), text: '', notify: false })).d.error === 'status_time')
    ok('planned maintenance is shown', (await c.post(`/status-pages/${id}/incidents`, { kind: 'maintenance', title: 'Database upgrade', affected: [{ key: 'checkout', impact: 'degraded' }], from: at(1), to: at(2), text: '', notify: false })).s === 201 && await shows('Database upgrade'))
    ok('the writer is not named', !(await open('/status/acme')).t.includes('admin'))

    // ---- kendi adı
    ok('the name of this interface is refused', (await c.put('/status-pages/' + id, { ...body, host: 'localhost' })).s === 400)
    ok('an own domain is saved', (await save({ host: 'status.example.com' })).s === 204)
    const own = await until(async () => { const r = await host('status.example.com', '/'); return r.s === 200 && r })
    ok('the page opens on its own domain', own?.t.includes('Checkout'), own)
    ok('nothing else answers there', (await Promise.all(['/api/auth', '/login', '/index.html', '/health', '/status/acme', '/api/status-pages'].map((p) => host('status.example.com', p)))).every((r) => r.s === 404))
    ok('nor with a dot at the end of the name', (await host('status.example.com.', '/login')).s === 404)

    // ---- parola
    await save({ host: '', password: 'open-sesame' }); body.password = null
    ok('the password is never returned', !JSON.stringify((await c.get('/status-pages')).d).match(/open-sesame|pbkdf|"password"/i))
    const locked = await open('/status/acme')
    ok('a page with a password shows nothing', locked.s === 401 && !/Acme|Checkout/.test(locked.t), locked.t.slice(-600))
    ok('neither do its data, badge, feed and logo', (await Promise.all(['status.json', 'badge.svg', 'feed.xml', 'logo'].map((p) => open('/status/acme/' + p)))).every((r) => r.s === 401))
    ok('a wrong password is refused', (await form('/status/acme/password', { password: 'wrong-one' })).s === 401)
    const inside = await form('/status/acme/password', { password: 'open-sesame' }), cookie = inside.h.get('set-cookie')
    ok('the right one opens it', inside.s === 303 && /httponly/i.test(cookie) && /path=\/status\/acme/i.test(cookie) && (await open('/status/acme', { headers: { cookie: cookie.split(';')[0] } })).t.includes('Checkout'), cookie)
    await save({ password: 'other-sesame' }); body.password = null
    ok('a new password asks again', (await open('/status/acme', { headers: { cookie: cookie.split(';')[0] } })).s === 401)
    let limited = false; for (let i = 0; i < 12 && !limited; i++) limited = (await form('/status/acme/password', { password: 'guess-' + i })).s === 429
    ok('guessing is stopped', limited)

    // ---- kapatma ve silme
    await c.put('/settings/status-pages', { enabled: false })
    ok('switched off, nothing answers', (await open('/status/acme')).s === 404)
    ok('a page is deleted with everything in it', (await c.del('/status-pages/' + id)).s === 204 && (await c.get('/status-pages')).d.pages.length === 0 && Number(await sql("SELECT count() FROM status.meta FINAL WHERE deleted = 0 AND kind IN ('statuspage', 'statusincident', 'statussub', 'statuslogo')")) === 0)
  } finally { box.stop() }
}
