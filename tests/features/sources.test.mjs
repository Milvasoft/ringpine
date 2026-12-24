// Source map, koda bağlantı, hata ayrıntısı, birleştirme, deploy webhook'u, paylaşım bağlantısı.
import { createHmac } from 'node:crypto'
import { gzipSync } from 'node:zlib'
import { server, sleep, sql, until } from './lib.mjs'

const SHA = '0123456789abcdef0123456789abcdef01234567', OLD = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
// 2. satırın 40. sütunu cart.ts 5:3'e gider; 80. sütun onu çağıran yerdir (7:1), işlevin gerçek adı ("total") orada yazar
const MAP = JSON.stringify({ version: 3, sources: ['webpack://shop/./src/cart.ts'], names: ['total'], sourcesContent: ['one\ntwo\nthree\nfour\n  return items.sum\nsix\nseven'], mappings: ';AAAA,wCAIE,wCAEFA' })

export default async function (ok, { port, opened }) {
  const s = await server('sources', port); opened.push(s)
  const c = s.client(); await c.login()
  const upload = (q, body, headers = {}) => fetch(`${s.base}/api/sourcemaps?${new URLSearchParams(q)}`, { method: 'POST', headers: { authorization: 'Bearer test-ingest', ...headers }, body }).then(async (r) => ({ s: r.status, d: await r.json() }))

  // ---- source map
  const rel = { service: 'web', version: '1.0', file: 'assets/a.js.map' }
  ok('a sending key uploads a map', (await upload(rel, gzipSync(MAP), { 'content-encoding': 'gzip' })).s === 201)
  ok('what is not a map is refused', (await upload(rel, 'var a')).d.error === 'sourcemap_invalid' && (await upload({ ...rel, version: '' }, MAP)).d.error === 'version_required')
  ok('no upload without a key', (await fetch(`${s.base}/api/sourcemaps?service=web&version=1.0&file=a`, { method: 'POST', body: MAP })).status === 401)
  ok('a sending key cannot see or remove maps', (await fetch(`${s.base}/api/sourcemaps`, { headers: { authorization: 'Bearer test-ingest' } })).status === 403 && (await fetch(`${s.base}/api/sourcemaps?service=web&version=1.0`, { method: 'DELETE', headers: { authorization: 'Bearer test-ingest' } })).status === 403)
  const list = (await c.get('/sourcemaps')).d
  ok('versions are listed', list.releases.length === 1 && list.releases[0].version === '1.0' && Number(list.releases[0].files) === 1, list)
  const js = (version, message) => ({ '@l': 'Error', '@mt': message, '@x': `TypeError: ${message}\n    at t (https://shop.example.com/assets/a.js:2:45)\n    at o (https://shop.example.com/assets/a.js:2:85)`, service: 'web', version, UserId: 'u' + version, SessionId: 's1' })
  await s.send([js('1.0', 'Cart broke'), js('2.0', 'Cart broke')]); await s.rows(2)
  const idOf = (where) => sql(`SELECT toString(id) FROM sources.logs WHERE ${where} LIMIT 1`).then((x) => x.trim())
  const one = await idOf(`version = '1.0'`), two = await idOf(`version = '2.0'`)
  const stack = (await c.get(`/logs/${one}/stack`)).d, hit = stack.frames[stack.hit]
  ok('the stack shows the original line', stack.mapped && hit.file.endsWith('src/cart.ts') && hit.line === 5 && hit.function === 'total' && hit.context.includes('  return items.sum'), stack)
  ok('another version is not guessed', !(await c.get(`/logs/${two}/stack`)).d.mapped)
  const packet = (await c.get('/incident?from=1h')).d.text
  ok('the packet has the original line', packet.includes('src/cart.ts:5') && packet.includes('return items.sum'), packet)

  // ---- koda bağlantı
  ok('javascript: template is refused', (await c.put('/settings/repos', { service: 'web', kind: 'custom', template: 'javascript:alert(1)//{path}' })).d.error === 'repo_template')
  ok('repository is saved', (await c.put('/settings/repos', { service: 'web', kind: 'github', url: 'https://github.com/a/shop.git', branch: 'main' })).s === 204 && (await c.get('/settings/repos')).d.length === 1)
  const linked = (await c.get(`/logs/${one}/stack`)).d
  ok('the frame links to the line', linked.frames[linked.hit].url === 'https://github.com/a/shop/blob/main/src/cart.ts#L5', linked)

  // ---- deploy webhook'u
  const made = (await c.post('/settings/hooks', { name: 'shop', kind: 'github', services: ['api'], env: 'prod' })).d
  const hook = (event, body, secret = made.secret, id = made.id) => { const b = JSON.stringify(body); return fetch(`${s.base}/hooks/deploy/${id}`, { method: 'POST', headers: { 'content-type': 'application/json', 'x-github-event': event, 'x-hub-signature-256': 'sha256=' + createHmac('sha256', secret).update(b).digest('hex') }, body: b }) }
  ok('secret is given once', made.secret?.length > 30 && !JSON.stringify((await c.get('/settings/hooks')).d).includes(made.secret))
  ok('wrong signature is refused', (await hook('ping', {}, 'wrong')).status === 401 && (await hook('ping', {}, made.secret, '0'.repeat(24))).status === 404)
  const commit = (id, message, file) => ({ id, message, timestamp: new Date().toISOString(), url: `https://github.com/a/shop/commit/${id}`, author: { name: 'Dev' }, added: [], modified: [file], removed: [] })
  const deployed = (sha, tag) => hook('deployment_status', { deployment_status: { state: 'success', created_at: new Date().toISOString() }, deployment: { sha, ref: tag, environment: 'x' } })
  ok('push is taken', (await hook('push', { ref: 'refs/heads/main', commits: [commit(OLD, 'Old', 'src/Old.cs')] })).status === 200)
  ok('deploy is taken', (await deployed(OLD, 'v1.0.0')).status === 200); await sleep(1100)
  await hook('push', { ref: 'refs/heads/main', commits: [commit('b'.repeat(40), 'Docs', 'README.md'), commit(SHA, 'Change the cart', 'src/Cart.cs')] }); await deployed(SHA, 'v1.1.0')
  const deploy = await until(async () => (await c.get('/deploys?from=1h')).d.find((d) => d.version === '1.1.0'))
  ok('deploy has version, environment and files', deploy?.env === 'prod' && deploy.previousVersion === '1.0.0' && [...deploy.files].sort().join() === 'README.md,src/Cart.cs', deploy)
  const cs = (t) => ({ '@l': 'Error', '@mt': t, '@x': `System.InvalidOperationException: ${t}\n   at Shop.Cart.Total() in /app/src/Cart.cs:line 42`, service: 'api', env: 'prod', version: '1.1.0' })
  await s.send([cs('Total failed'), cs('Sum failed'), cs('Sum failed')]); await s.rows(5)
  const find = async (t) => (await c.get('/patterns?from=1h')).d.find((p) => p.template === t)
  const total = await until(() => find('Total failed')), sum = await until(() => find('Sum failed'))
  const detail = async (p) => (await c.get(`/issues/${p.pattern_id}/detail?from=1h`)).d
  const d = await detail(total)
  ok('the commit that changed the file is suspected', d.suspects?.length === 1 && d.suspects[0].sha === SHA, d)
  ok('timeline has first seen and the deploy', ['first_seen', 'deploy'].every((k) => d.timeline.some((e) => e.kind === k)), d.timeline)
  const web = await detail(await find('Cart broke'))
  ok('versions and distinct users are counted', web.versions.length === 2 && web.users === 2 && web.sessions === 1, web)

  // ---- Azure DevOps ve sürümünü yazmayan servis
  ok('an azure webhook needs its pipelines', (await c.post('/settings/hooks', { name: 'az', kind: 'azure', services: ['x'] })).s === 400 && (await c.post('/settings/hooks', { name: 'az', kind: 'azure', pipelines: { A: [] } })).s === 400)
  const az = (await c.post('/settings/hooks', { name: 'az', kind: 'azure', env: 'prod', pipelines: { 'Deploy shop': ['cart', 'mailer'] } })).d
  const built = async (name, sha, password = az.secret) => { const r = await fetch(`${s.base}/hooks/deploy/${az.id}`, { method: 'POST', headers: { 'content-type': 'application/json', authorization: 'Basic ' + Buffer.from('azure:' + password).toString('base64') }, body: JSON.stringify({ eventType: 'build.complete', resource: { result: 'succeeded', status: 'completed', definition: { name }, sourceBranch: 'refs/heads/main', sourceVersion: sha, startTime: new Date().toISOString() } }) }); return { status: r.status, d: await r.json() } }
  ok('azure: wrong password is refused', (await built('Deploy shop', SHA, 'no')).status === 401)
  ok('azure: other pipelines are ignored', (await built('Tests', SHA)).d.result === 'pipeline not listed' && (await c.get('/settings/hooks')).d.find((h) => h.id === az.id).last.pipeline === 'Tests')
  const say = async (text, more = {}) => { await s.send([{ '@l': 'Info', '@mt': text, service: 'mailer', env: 'prod', ...more }]); return until(async () => (await c.get('/search?from=1h&query=' + encodeURIComponent(`message = "${text}"`))).d.rows?.[0]) }
  ok('without a deploy the version stays empty', (await say('Before'))?.version === '')
  const taken = (await built('deploy shop', SHA)).d
  ok('azure: a build is a deploy of each service', taken.services?.join() === 'cart,mailer' && (await c.get('/deploys?from=1h')).d.filter((d) => d.version === SHA.slice(0, 7) && d.source === 'azure').length === 2, taken)
  const line = await say('After')
  ok('a line without a version gets the deployed one', line?.version === SHA.slice(0, 7) && line.commit === SHA, line)
  ok('its own version wins, another environment stays empty', (await say('Own', { version: '9' }))?.version === '9' && (await say('Elsewhere', { env: 'test' }))?.version === '')
  await built('Deploy shop', OLD); const newer = await say('Second'); await built('Deploy shop', SHA)
  ok('going back to an older version counts', newer?.version === OLD.slice(0, 7) && (await say('Rolled back'))?.version === SHA.slice(0, 7), newer)
  await c.post('/deploys', { service: 'mailer', env: 'prod', version: 'old', time: '2020-01-01T00:00:00Z' })
  ok('a deploy from the past does not change what runs', (await say('Still'))?.version === SHA.slice(0, 7))

  // ---- yorum
  await c.post('/users', { userName: 'elif', name: 'Elif', roles: ['member'], password: 'temp-password-1' })
  const elif = s.client(); await elif.login('elif', 'temp-password-1'); await elif.post('/me/password', { current: 'temp-password-1', password: 'own-password-12' })
  const person = (await c.get('/people')).d.find((p) => p.name === 'Elif').id, item = (p) => ({ service: p.service, patternId: p.pattern_id })
  ok('comment', (await c.post('/issues/comments', { ...item(total), text: '@Elif look at this', mentions: [person] })).s === 201 && (await c.post('/issues/comments', { ...item(total), text: ' ' })).d.error === 'comment_invalid')
  ok('the mentioned person is told', (await elif.get('/notices')).d.some((n) => n.data.kind === 'mentioned') && !(await c.get('/notices')).d.some((n) => n.data.kind === 'mentioned'))
  const said = (await detail(total)).timeline.find((e) => e.kind === 'comment')
  ok('only the writer deletes a comment', (await elif.del(`/issues/comments/${said.id}?pattern=${total.pattern_id}`)).d.error === 'comment_not_yours' && (await c.del(`/issues/comments/${said.id}?pattern=${total.pattern_id}`)).s === 204 && !(await detail(total)).timeline.some((e) => e.kind === 'comment'))

  // ---- birleştir, ayır
  ok('merge', (await c.post('/issues/merge', { into: item(total), items: [item(sum)] })).s === 204)
  const merged = await find('Total failed')
  ok('merged errors are one row', merged.merged === 2 && Number(merged.count) === 3 && !(await find('Sum failed')), merged)
  await c.put('/issues', { items: [item(total)], status: 'resolved' })
  ok('state goes to all of them', (await c.get('/patterns?from=1h&state=resolved')).d.length === 1 && Number(await sql(`SELECT count() FROM sources.meta FINAL WHERE kind = 'issue' AND deleted = 0`)) === 2)
  ok('split', (await c.post('/issues/split', item(sum))).s === 204 && !!(await find('Sum failed')) && (await c.post('/issues/split', item(sum))).d.error === 'merge_none')

  // ---- paylaş
  ok('sharing is off until it is switched on', (await c.post('/shares', { kind: 'log', id: one, days: 1 })).d.error === 'share_off')
  await c.put('/settings/sharing', { enabled: true, maxDays: 30 })
  const share = (await c.post('/shares', { kind: 'log', id: one, days: 1 })).d, page = await fetch(s.base + new URL(share.url).pathname), html = await page.text()
  ok('the link opens without signing in', page.status === 200 && html.includes('Cart broke') && html.includes('src/cart.ts:5') && !html.includes('<script'), html)
  ok('the page is closed to search engines and scripts', page.headers.get('x-robots-tag')?.includes('noindex') && page.headers.get('content-security-policy')?.includes("default-src 'none'") && page.headers.get('cache-control') === 'no-store')
  ok('the token is not stored', Number(await sql(`SELECT count() FROM sources.shares WHERE position(concat(hash, data, id), '${share.url.split('/').pop()}') > 0`)) === 0)
  const inc = (await c.post('/shares', { kind: 'incident', from: '1h', days: 1 })).d
  ok('incident is shared', (await (await fetch(s.base + new URL(inc.url).pathname)).text()).includes('Cart broke'), inc)
  const viewer = (await c.post('/roles', { name: 'look', permissions: ['logs.read'], limits: null })).d.id
  await c.post('/users', { userName: 'can', name: 'Can', roles: [viewer], password: 'temp-password-1' })
  const can = s.client(); await can.login('can', 'temp-password-1'); await can.post('/me/password', { current: 'temp-password-1', password: 'own-password-12' })
  ok('sharing needs the permission', (await can.post('/shares', { kind: 'log', id: one, days: 1 })).s === 403)
  ok('too long is refused', (await c.post('/shares', { kind: 'log', id: one, days: 400 })).d.error === 'share_days')
  await c.put('/settings/sharing', { enabled: false, maxDays: 30 })
  ok('switched off for everyone', (await fetch(s.base + new URL(share.url).pathname)).status === 404 && (await c.post('/shares', { kind: 'log', id: one, days: 1 })).d.error === 'share_off')
  await c.put('/settings/sharing', { enabled: true, maxDays: 30 })
  ok('a deleted link stops working', (await c.del(`/shares/${share.id}`)).s === 204 && (await fetch(s.base + new URL(share.url).pathname)).status === 404 && (await fetch(s.base + new URL(inc.url).pathname)).status === 200)

  ok('maps of a version are deleted', (await c.del('/sourcemaps?project=default&service=web&version=1.0')).s === 204 && (await c.get('/sourcemaps')).d.releases.length === 0)
}
