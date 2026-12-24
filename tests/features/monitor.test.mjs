// İzleme: işlerin haber vermesi, yoklamalar ve kısıtları, hedefler, olağan dışı değer kuralı, yetkiler, iki sunucuda tek yoklama.
import { createServer } from 'node:http'
import { join } from 'node:path'
import { server, sleep, sql, tmp, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('monitor', port); opened.push(s)
  const c = s.client(); await c.login()
  const site = { status: 200, hits: 0 }, web = createServer((q, r) => {
    site.hits++
    if (q.url === '/meta') { r.writeHead(302, { location: 'http://169.254.169.254/latest/meta-data/' }); return r.end() }
    if (q.url === '/file') { r.writeHead(302, { location: 'file:///etc/passwd' }); return r.end() }
    if (q.url === '/private') { site.auth = q.headers.authorization; site.token = q.headers['x-token']; r.writeHead(site.auth ? 200 : 401); return r.end('{"checks":[{"status":"ok"}]}') }
    r.writeHead(site.status); r.end('all systems go')
  })
  await new Promise((d) => web.listen(0, '127.0.0.1', d))
  const url = `http://127.0.0.1:${web.address().port}`
  const notice = (rule, status) => until(async () => (await c.get('/notices')).d.find((n) => n.data.rule === rule && n.status === status))
  try {
    // ---- işler
    const job = { name: 'Backup', enabled: true, project: 'default', service: 'jobs', env: '', channels: [], writeLog: false, every: 60, cron: '', zone: '', grace: 5, maxRun: 0 }
    ok('a wrong schedule is refused', (await c.post('/heartbeats', { ...job, cron: '61 * * * *' })).d.error === 'cron_invalid')
    ok('the next times of a cron expression are shown', (await c.post('/heartbeats/schedule', { cron: '0 3 * * *', zone: 'Europe/Berlin' })).d.next?.length === 3)
    const made = await c.post('/heartbeats', job), { id, token } = made.d
    const find = async (v = id) => (await c.get('/monitors')).d.heartbeats.find((x) => x.id === v)
    ok('a job gets an address', made.s === 201 && /^[0-9a-f]{40}$/.test(token), made)
    ok('it waits for the first call', (await find()).state === 'waiting', await find())
    ok('the address is never shown again', !JSON.stringify([(await c.get('/monitors')).d, (await c.get('/monitors/' + id)).d]).includes(token) && !(await sql('SELECT value FROM monitor.meta')).includes(token))
    const ping = async (path, body, t = token) => fetch(`${s.base}/ping/${t}${path}`, body === undefined ? {} : { method: 'POST', body })
    ok('an unknown address is refused', (await ping('', undefined, 'f'.repeat(40))).status === 404)
    ok('an unknown signal is refused', (await ping('/perhaps')).status === 400)
    await ping('/start'); await sleep(50)
    ok('a call without sign-in is accepted', (await ping('/success')).status === 200)
    ok('the job is on time', (await until(async () => (await find()).state === 'ok')), await find())
    await ping('/3', 'disk full, mail to someone@example.com')
    const failed = await notice('Backup', 'firing')
    ok('an exit code opens an alert', failed?.data.kind === 'heartbeat' && failed.data.problem === 'failed' && failed.data.count === 3, failed)
    ok('its text is stored and masked', failed?.data.detail?.includes('disk full') && !failed.data.detail.includes('someone@'), failed)
    await ping('')
    ok('a good run closes it', await notice('Backup', 'resolved'))
    const runs = (await c.get('/monitors/' + id)).d.runs
    ok('calls are paired into runs', runs?.map((r) => r.status).join() === 'ok,fail,ok' && runs[2].ms > 0, runs)
    // Zaman beklenmez: son haber geriye alınır, sunucu yeniden açılınca durumu tablodan kurar
    await sql(`ALTER TABLE monitor.checks DELETE WHERE monitor = '${id}' SETTINGS mutations_sync = 2`)
    await sql(`INSERT INTO monitor.checks (ts, monitor, kind, status, project) VALUES (now64(3) - INTERVAL 3 HOUR, '${id}', 'heartbeat', 'ok', '')`)
    await sql(`INSERT INTO monitor.meta (kind, key, value, updated, deleted) SELECT kind, key, replaceRegexpOne(value, '"Since":"[^"]+"', '"Since":"2020-01-01T00:00:00Z"'), now64(6), 0 FROM monitor.meta FINAL WHERE key = '${id}' AND deleted = 0`)
    await s.stop(); await s.start(); await c.login()
    const missing = await until(async () => (await c.get('/notices')).d.find((n) => n.data.rule === 'Backup' && n.data.problem === 'missing' && n.status === 'firing'), 120e3) // önceki sunucunun kirası 45 saniye sürer
    ok('a job that did not run opens an alert', missing && (await find()).state === 'missing', { missing, now: await find() })
    const fresh = await c.post(`/heartbeats/${id}/token`)
    ok('a new address replaces the old one', fresh.d.token && (await ping('')).status === 404 && (await ping('', undefined, fresh.d.token)).status === 200, fresh)

    // ---- yoklamalar
    const check = { name: 'Shop', kind: 'http', enabled: true, project: 'default', service: 'shop', env: '', channels: [], writeLog: true, url, method: 'GET', expect: '200-299', contains: 'systems go', timeout: 5, every: 30, certDays: 0, anyCert: false }
    const test = async (more) => (await c.post('/uptime/test', { ...check, ...more })).d
    ok('a check can be tried before saving', (await test()).up === true, await test())
    ok('missing text is noticed', (await test({ contains: 'nothing' })).error === 'text_missing')
    for (const [name, address] of [['the metadata address', 'http://169.254.169.254/'], ['its mapped form', 'http://[::ffff:169.254.169.254]/'], ['a redirect to it', url + '/meta']]) ok(name + ' is refused', (await test({ url: address })).error === 'address_not_allowed', await test({ url: address }))
    ok('a redirect to a file is refused', (await test({ url: url + '/file' })).error === 'redirect_refused')
    ok('another scheme is refused', (await test({ url: 'file:///etc/passwd' })).error === 'target_invalid')
    ok('too frequent checks are refused', (await c.post('/uptime', { ...check, every: 5 })).d.error === 'check_every_invalid')
    ok('a port can be checked', (await test({ kind: 'tcp', url: url.slice(7) })).up === true && (await test({ kind: 'tcp', url: '127.0.0.1:1' })).up === false)
    const redis = await test({ kind: 'redis', url: url.slice(7) }); ok('a database answers in its own protocol only', redis.error === 'protocol', redis)
    const localPing = await test({ kind: 'ping', url: '127.0.0.1' })
    ok('ping works or says why not', localPing.up || localPing.error === 'ping_forbidden', localPing)

    // sırlar: saklanır, gösterilmez, başka sunucuya gitmez
    const secret = { ...check, name: 'Private', url: url + '/private', contains: '', tags: ['web'], user: 'probe', password: 'hidden-pass-1', headers: 'X-Token: hidden-value-1', jsonPath: 'checks[0].status', jsonValue: 'ok' }
    const priv = (await c.post('/uptime', secret)).d.id, mine = async () => (await c.get('/monitors')).d.uptime.find((x) => x.id === priv)
    ok('headers, sign-in and a JSON value are checked', await until(async () => (await mine())?.state === 'up') && site.token === 'hidden-value-1' && site.auth.startsWith('Basic '), await mine())
    ok('secrets are never shown and stored encrypted', !/hidden-(pass|value)/.test(JSON.stringify((await c.get('/monitors')).d) + await sql('SELECT value FROM monitor.meta')) && (await mine()).target.headers === 'X-Token')
    site.token = ''
    ok('saved secrets are used while editing', (await c.post('/uptime/test', { ...secret, id: priv, password: undefined, headers: 'X-Token:' })).d.up === true && site.token === 'hidden-value-1')
    ok('but not for another server', (await c.put('/uptime/' + priv, { ...secret, url: 'http://127.0.0.2:9/', password: undefined, headers: 'X-Token:' })).d.error === 'secret_again')
    ok('a check can be paused and resumed', (await c.put(`/uptime/${priv}/enabled`, { enabled: false })).s === 204 && (await mine()).state === 'paused' && (await c.put(`/uptime/${priv}/enabled`, { enabled: true })).s === 204 && (await mine()).enabled)
    ok('tags are kept', (await mine()).tags.join() === 'web')
    // kopya: yazılmamış sırlar aslından gelir, başka sunucuya gitmez
    const again = { ...secret, id: priv, name: 'Private (copy)', password: undefined, headers: 'X-Token:' }
    site.token = site.auth = ''
    const clone = (await c.post('/uptime', again)).d.id
    ok('a copy is a check of its own with the saved secrets', clone && clone !== priv && await until(async () => (await c.get('/monitors')).d.uptime.find((x) => x.id === clone)?.state === 'up') && site.token === 'hidden-value-1' && !!(await mine()), clone)
    ok('but not on another server', (await c.post('/uptime', { ...again, url: 'http://127.0.0.2:9/' })).d.error === 'secret_again')
    ok('an unknown check cannot be copied', (await c.post('/uptime', { ...again, id: 'nothing' })).s >= 400)
    await c.del('/uptime/' + clone)
    await c.del('/uptime/' + priv)

    // Uptime Kuma yedeği
    const backup = { version: '1.23.0', monitorList: [{ id: 1, name: 'Group', type: 'group' }, { id: 2, name: 'From Kuma', type: 'http', url: url + '/', method: 'GET', parent: 1, interval: 60, active: false }, { id: 3, name: 'Pushed', type: 'push', interval: 3600, active: true }, { id: 4, name: 'Game', type: 'steam' }] }
    const look = (await c.post('/uptime/import', { backup, project: 'default', apply: false })).d
    ok('an import is shown first', look.added === 2 && look.rows.find((x) => x.name === 'Game').error === 'type' && look.rows.every((x) => !x.token) && !(await c.get('/monitors')).d.uptime.some((x) => x.name === 'From Kuma'), look)
    const moved = (await c.post('/uptime/import', { backup, project: 'default', apply: true })).d, came = (await c.get('/monitors')).d
    ok('then saved', moved.added === 2 && came.uptime.find((x) => x.name === 'From Kuma')?.tags.join() === 'Group' && came.heartbeats.some((x) => x.name === 'Pushed'), moved)
    ok('a push monitor gets a new address', (await ping('', undefined, moved.rows.find((x) => x.name === 'Pushed').token)).status === 200)
    ok('importing twice adds nothing', (await c.post('/uptime/import', { backup, project: 'default', apply: true })).d.added === 0)
    ok('another file is refused', (await c.post('/uptime/import', { backup: { a: 1 }, apply: false })).d.error === 'import_invalid')
    for (const x of came.uptime.filter((v) => v.name === 'From Kuma')) await c.del('/uptime/' + x.id)
    for (const x of came.heartbeats.filter((v) => v.name === 'Pushed')) await c.del('/heartbeats/' + x.id)

    const shop = (await c.post('/uptime', check)).d.id, state = async () => (await c.get('/monitors')).d.uptime.find((x) => x.id === shop)
    ok('a new check runs at once', await until(async () => (await state()).state === 'up'), await state())
    site.status = 500
    const down = await until(async () => (await c.get('/notices')).d.find((n) => n.data.rule === 'Shop' && n.status === 'firing'), 60e3)
    ok('a server that answers with an error opens an alert', down?.data.problem === 'status' && down.data.threshold === 500, down)
    ok('and a log line, because that is switched on', await s.rows(1, `service = 'shop' AND level = 'error'`))
    site.status = 200
    ok('it closes when the server answers again', await until(async () => (await c.get('/notices')).d.find((n) => n.data.rule === 'Shop' && n.status === 'resolved'), 60e3))
    const past = (await c.get(`/monitors/${shop}?from=1h`)).d
    ok('history has response times and failures', past.checks >= 3 && past.failed >= 1 && past.rows.some((r) => r.avg !== null) && past.failures[0]?.code === 500, past)

    ok('outages have a reason and an end', past.outages.length === 1 && past.outages[0].code === 500 && past.outages[0].ended && !past.outages[0].lost, past.outages)
    // 40 gün önceki bir kesinti uzun aralıklarda görünür, kısa olanda görünmez
    await sql(`INSERT INTO monitor.checks (ts, monitor, kind, status, ms, code, detail, project, service) SELECT now64(3) - INTERVAL 40 DAY + toIntervalMinute(number), '${shop}', 'http', if(number < 5, 'down', 'up'), 50, if(number < 5, 503, 200), if(number < 5, 'status', ''), '', 'shop' FROM numbers(20)`)
    const long = (await c.get(`/monitors/${shop}?from=90d`)).d, days = Object.fromEntries(long.windows.map((w) => [w.range, w]))
    ok('availability is given for four periods', days['90d'].checks >= days['30d'].checks + 20 && days['90d'].failed === days['30d'].failed + 5 && long.outages.at(-1).checks === 5, long.windows)
    const strips = (await c.get('/monitors/history?range=90d')).d, line = strips.checks[shop]
    ok('the list has a strip for each check', strips.count === 90 && line.n.length === 90 && line.checks >= days['90d'].checks && line.failed === days['90d'].failed && line.bad.reduce((a, b) => a + b) === line.failed, line)
    ok('an unknown range falls back to a day', (await c.get('/monitors/history?range=5y')).d.range === '24h')
    ok('the list knows the last good answer', Date.parse((await state()).good) > Date.now() - 120e3, await state())

    // ---- yetkiler
    const viewer = s.client()
    const role = (await c.post('/roles', { name: 'Jobs only', permissions: ['logs.read', 'alerts.write'], limits: [{ project: 'default', services: ['jobs'] }] })).d.id
    await c.post('/users', { userName: 'mina', name: 'Mina', roles: [role], password: 'temp-password-1' })
    await viewer.login('mina', 'temp-password-1'); await viewer.post('/me/password', { current: 'temp-password-1', password: 'test-password-2' }); await viewer.login('mina', 'test-password-2')
    const seen = (await viewer.get('/monitors')).d
    ok('people see only the services they may read', seen.heartbeats?.length === 1 && seen.uptime?.length === 0, seen)
    ok('and only their history', Object.keys((await viewer.get('/monitors/history?range=90d')).d.checks).length === 0 && (await viewer.get('/monitors/' + shop)).s === 404)
    ok('checks need the settings permission', (await viewer.post('/uptime', check)).s === 403 && (await viewer.post('/uptime/test', check)).s === 403)
    ok('a job of another service cannot be added', (await viewer.post('/heartbeats', { ...job, service: 'shop' })).d.error === 'out_of_scope')

    // ---- hedefler
    await sql(`INSERT INTO monitor.logs (id, ts, level, service, env, pattern_id, template, message, duration_ms) SELECT number + 1, now64(9) - INTERVAL 1 MINUTE, if(number < 20, 'error', 'info'), 'pay', 'prod', 7, 'request', 'request', 12 FROM numbers(40)`)
    ok('a target needs a service', (await c.post('/slos', { name: 'x', enabled: true, source: 'logs', percent: 99, days: 28 })).d.error === 'slo_service')
    // ---- silinen kanal hiçbir yerde kalmaz
    const gone = (await c.post('/channels', { name: 'Gone', kind: 'webhook', enabled: true, target: 'https://hooks.example.com/x' })).d.id
    const kept = [(await c.post('/heartbeats', { ...job, name: 'Told', channels: [gone] })).d.id, (await c.post('/uptime', { ...check, name: 'Told too', enabled: false, channels: [gone] })).d.id]
    const report = (await c.post('/reports', { name: 'Weekly', enabled: false, weekly: true, day: 1, time: 540, zone: 'UTC', services: [], env: '', channels: [gone], language: 'en' })).d.id
    const channels = async () => { const m = (await c.get('/monitors')).d; return [...[...m.heartbeats, ...m.uptime].filter((x) => kept.includes(x.id)), ...(await c.get('/reports')).d.filter((x) => x.id === report)].map((x) => x.channels.length).join() }
    const had = await channels(); await c.del(`/channels/${gone}`)
    ok('a deleted channel leaves monitors and reports', had === '1,1,1' && await until(async () => (await channels()) === '0,0,0'), [had, await channels()])
    await c.del(`/heartbeats/${kept[0]}`); await c.del(`/uptime/${kept[1]}`); await c.del(`/reports/${report}`)
    const goal = (await c.post('/slos', { name: 'Payments', enabled: true, project: 'default', service: 'pay', env: '', channels: [], source: 'logs', limitMs: 0, percent: 99.9, days: 28, alert: true })).d.id
    const slo = await until(async () => { const x = (await c.get('/monitors')).d.slos.find((v) => v.id === goal); return x?.total ? x : null })
    ok('a target counts good and bad requests', slo?.total === 40 && slo.good === 20 && slo.left < 0 && slo.burning === 'fast', slo)
    ok('using up the budget opens an alert', (await notice('Payments', 'firing'))?.data.problem === 'fast')
    ok('its history is there', (await c.get('/slos/' + goal)).d.rows?.length > 0)

    // ---- olağan dışı değer
    await sql(`INSERT INTO monitor.logs (id, ts, level, service, env, pattern_id, template, message, duration_ms) SELECT number + 1000, now64(9) - INTERVAL 30 MINUTE - INTERVAL intDiv(number, 20) HOUR, 'info', 'steady', 'prod', 8, 'tick', 'tick', nan FROM numbers(9600)`)
    const odd = { name: 'Unusual', kind: 'anomaly', enabled: true, query: '', service: 'steady', threshold: 0, minutes: 60, channels: [], anomaly: { sensitivity: 'medium', direction: 'up', minCount: 10 } }
    const calm = (await c.post('/rules/preview', odd)).d
    ok('steady traffic is not unusual', calm.points?.length > 100 && calm.times === 0 && !calm.learning, { ...calm, points: calm.points?.length })
    ok('a free text search is refused there', (await c.post('/rules', { ...odd, query: 'timeout' })).d.error === 'anomaly_query')
    await c.post('/rules', odd)
    await sql(`INSERT INTO monitor.logs (id, ts, level, service, env, pattern_id, template, message, duration_ms) SELECT number + 100000, now64(9) - INTERVAL 1 MINUTE, 'info', 'steady', 'prod', 8, 'tick', 'tick', nan FROM numbers(900)`)
    const jump = await notice('Unusual', 'firing')
    ok('a jump opens an alert', jump?.data.kind === 'anomaly' && jump.data.count >= 900, jump)

    // ---- iki sunucu: her yoklama bir kez
    const twin = await server('monitor', port + 1, { DATA_DIR: join(tmp, 'monitor-2') }); opened.push(twin)
    await sleep(3000)
    const from = site.hits; await sleep(62e3)
    ok('two servers check once', site.hits - from >= 1 && site.hits - from <= 3, site.hits - from)
    ok('a call to the other server counts too', (await fetch(`${twin.base}/ping/${fresh.d.token}/fail`)).status === 200 && await until(async () => (await find()).state === 'failed'), await find())

    ok('monitors can be deleted', (await c.del('/uptime/' + shop)).s === 204 && (await c.del('/heartbeats/' + id)).s === 204 && (await c.del('/slos/' + goal)).s === 204 && (await c.get('/monitors')).d.heartbeats.length === 0)
    ok('an open alert closes when its target is deleted', (await notice('Payments', 'resolved'))?.data.agg === 'gone')
    const log = JSON.stringify((await c.get('/activity')).d)
    ok('changes are in the activity log', ['monitor.create', 'monitor.token', 'monitor.delete', 'slo.create'].every((a) => log.includes(a)))
  } finally { web.closeAllConnections(); web.close() }
}
