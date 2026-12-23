// Bildirim: yeni kanallar, iş takip kaydı ve kapanınca çözülme, bakım zamanı, üstlenme ve ikinci kanal, özet.
import { createServer } from 'node:http'
import { server, sleep, sql, until } from './lib.mjs'

/** Gelen istekleri saklayan, istenen cevabı veren küçük sunucu. */
async function fake(answer = () => ({})) {
  const got = [], s = createServer((q, r) => { let b = ''; q.on('data', (x) => (b += x)); q.on('end', () => { let d; try { d = JSON.parse(b) } catch { d = b } const x = { path: q.url, method: q.method, h: q.headers, d }; got.push(x); const a = answer(x) ?? {}; r.writeHead(a.status ?? 200, { 'content-type': 'application/json' }); r.end(JSON.stringify(a.body ?? a)) }) })
  await new Promise((f) => s.listen(0, '127.0.0.1', f))
  return { got, url: `http://127.0.0.1:${s.address().port}`, stop: () => s.close() }
}

export default async function (ok, { port, opened }) {
  const s = await server('notify', port); opened.push(s)
  const c = s.client(); await c.login()
  const issues = new Map(), hook = await fake(), second = await fake(), hub = await fake((x) => {
    if (x.h.authorization !== 'Bearer good') return { status: 401, body: { message: 'Bad credentials' } }
    if (x.method === 'POST') { const n = issues.size + 1; issues.set(n, 'open'); return { status: 201, body: { number: n, html_url: `https://git.example.com/acme/shop/issues/${n}` } } }
    const m = /issues\/(\d+)$/.exec(x.path)
    return m ? { state: issues.get(Number(m[1])) } : { full_name: 'acme/shop', has_issues: true }
  })
  try {
    await c.put('/settings/general', { publicUrl: s.base, passwordLogin: true, language: 'en' })

    // ---- kanallar
    const make = async (body) => (await c.post('/channels', { enabled: true, ...body })).d.id
    ok('a wrong discord address is refused', (await c.post('/channels', { name: 'd', kind: 'discord', enabled: true, target: 'https://example.com/x' })).d.error === 'notify_discord_url')
    const pager = await make({ name: 'pager', kind: 'pagerduty', target: hook.url + '/v2/enqueue', secret: 'a'.repeat(32) }), topic = await make({ name: 'phone', kind: 'ntfy', target: second.url + '/alerts', secret: 'tk_hidden' })
    ok('channels are saved without showing secrets', pager && topic && !JSON.stringify((await c.get('/channels')).d).match(/tk_hidden|a{32}/), (await c.get('/channels')).d)
    const test = await c.post(`/channels/test?id=${pager}`, { name: 'pager', kind: 'pagerduty', enabled: true, target: hook.url + '/v2/enqueue' })
    ok('a test opens and closes', test.d.error === '' && hook.got.map((x) => x.d.event_action).join() === 'trigger,resolve', { test, got: hook.got })
    hook.got.length = 0

    // ---- bakım zamanı
    const window = { name: 'Update', enabled: true, rules: [], services: ['quiet'], weekly: false, from: new Date(Date.now() - 60e3).toISOString(), to: new Date(Date.now() + 3600e3).toISOString(), zone: 'UTC' }
    const quiet = (await c.post('/silences', window)).d.id
    const rule = (more) => c.post('/rules', { kind: 'above', enabled: true, query: 'level >= error', threshold: 1, minutes: 5, channels: [pager], ...more })
    await rule({ name: 'Quiet one', service: 'quiet' })
    await s.send([1, 2, 3].map((n) => ({ '@mt': 'quiet failure {n}', '@l': 'Error', n, service: 'quiet' })))
    const silent = await until(async () => (await c.get('/notices')).d.find((n) => n.data.rule === 'Quiet one'))
    ok('an alert in a maintenance is recorded as silenced', silent?.data.silenced === 'Update' && !silent.data.channels?.length, silent)
    await sleep(3000)
    ok('and not sent', hook.got.length === 0, hook.got)
    await c.put(`/silences/${quiet}`, { ...window, enabled: false })
    ok('it is sent when the maintenance ends', await until(async () => hook.got.some((x) => x.d.event_action === 'trigger' && x.d.payload.source === 'quiet')), hook.got)
    ok('a weekly maintenance needs a day', (await c.post('/silences', { ...window, weekly: true, days: [], start: 60, minutes: 60 })).d.error === 'notify_week')

    // ---- üstlenme ve ikinci kanal
    await rule({ name: 'Loud one', service: 'loud', escalate: { minutes: 1, channels: [topic] } })
    await rule({ name: 'Taken one', service: 'taken', escalate: { minutes: 1, channels: [topic] } })
    await s.send(['loud', 'taken'].flatMap((service) => [1, 2, 3].map((n) => ({ '@mt': 'failure {n}', '@l': 'Error', n, service }))))
    const sent = await until(async () => hook.got.find((x) => x.d.payload?.source === 'taken'))
    const link = sent?.d.links.find((l) => l.href.includes('/ack?t='))?.href
    ok('the message has a signed link', !!link, sent)
    const page = await (await fetch(link)).text(), find = async (name) => (await c.get('/notices')).d.find((n) => n.data.rule === name)
    ok('opening the link does not acknowledge yet', page.includes('<form') && !(await find('Taken one')).ack && (await find('Taken one')).waits === true)
    ok('a changed link is refused', !(await (await fetch(link.slice(0, -4) + 'AAAA')).text()).includes('<form'))
    await fetch(link, { method: 'POST' })
    ok('the button in the page acknowledges', !!(await find('Taken one')).ack?.at, await find('Taken one'))
    ok('an alert nobody acknowledged goes to the second channel', await until(async () => second.got.some((x) => JSON.stringify(x.d).includes('Loud one')), 90e3), second.got)
    await sleep(3000)
    ok('the acknowledged one does not', !second.got.some((x) => JSON.stringify(x.d).includes('Taken one')) && second.got.length === 1, second.got)
    ok('history shows where it went', (await find('Loud one')).ack?.escalated?.join() === 'phone', await find('Loud one'))
    const loud = await c.post(`/notices/${(await find('Loud one')).id}/ack`)
    ok('it can be acknowledged from the interface', loud.s === 200 && loud.d.by.length > 0, loud)

    // ---- iş takip araçları
    const tracker = { name: 'Hub', kind: 'github', enabled: true, url: hub.url, project: 'acme/shop', secret: 'bad', labels: ['bug'], sync: true }
    ok('a wrong token is reported', (await c.post('/trackers/test', tracker)).d.error === 'notify_tracker_auth')
    ok('the test names the repository', (await c.post('/trackers/test', { ...tracker, secret: 'good' })).d.name === 'acme/shop')
    const tid = (await c.post('/trackers', { ...tracker, secret: 'good' })).d.id
    ok('the token is never returned', !JSON.stringify((await c.get('/trackers')).d).includes('good'))
    ok('a new address needs the token again', (await c.put(`/trackers/${tid}`, { ...tracker, secret: null, url: 'https://other.example.com' })).d.error === 'secret_again')
    const p = await until(async () => (await c.get('/patterns?service=loud')).d.find((x) => x.service === 'loud')), draft = (await c.get(`/trackers/draft?pattern=${p.pattern_id}&service=loud&project=default`)).d
    ok('the draft is filled in', draft.title.startsWith('[loud]') && draft.body.includes(`/patterns/${p.pattern_id}`), draft)
    const ask = { project: 'default', service: 'loud', patternId: p.pattern_id, ...draft }, made = await c.post(`/trackers/${tid}/issues`, ask)
    ok('an issue is created', made.s === 201 && made.d.label === '#1' && hub.got.find((x) => x.method === 'POST').d.labels[0] === 'bug', made)
    ok('a second one for the same error is refused', (await c.post(`/trackers/${tid}/issues`, ask)).d.error === 'notify_linked' && issues.size === 1)
    const links = async () => (await c.get(`/trackers/links?pattern=${p.pattern_id}`)).d
    ok('the link is kept', (await links())[0]?.url.endsWith('/issues/1'), await links())
    issues.set(1, 'closed')
    ok('closing the issue resolves the error', await until(async () => (await links())[0].state === 'closed' && (await c.get('/patterns?service=loud&state=resolved')).d.some((x) => x.pattern_id === p.pattern_id), 60e3), await links())

    // ---- özet
    const report = { name: 'Daily', enabled: true, weekly: false, day: 0, time: 540, zone: 'UTC', project: null, services: [], env: '', channels: [topic], language: 'tr' }
    const seen = (await c.post('/reports/preview', report)).d
    ok('a young server does not claim that nothing is new', seen.totals?.[2].value === '–' && seen.sections[0].empty.includes('geçmiş'), seen.sections?.[0])
    await s.send([{ '@t': new Date(Date.now() - 3 * 864e5).toISOString(), '@mt': 'old news', service: 'loud' }]); await s.rows(1, "message = 'old news'")
    const later = (await c.post('/reports/preview', report)).d
    ok('new errors are listed once there is history', later.sections?.[0].rows.length > 0, later.sections?.[0])
    ok('the preview counts and lists errors', seen.totals?.[1].value !== '0' && seen.sections[1].rows.length > 0 && seen.title.startsWith('Günlük özet'), seen)
    ok('a report needs a channel', (await c.post('/reports', { ...report, channels: [] })).d.error === 'notify_report_to')
    const rid = (await c.post('/reports', report)).d.id; second.got.length = 0
    const now = (await c.post(`/reports/${rid}/send`)).d
    ok('it can be sent at once', now.sent?.join() === 'phone' && second.got.length === 1 && second.got[0].d.title.includes('Günlük özet'), { now, got: second.got })
    const at = new Date(Date.now() - 60e3)
    await sql(`INSERT INTO notify.meta (kind, key, value, updated, deleted) SELECT kind, key, replaceRegexpOne(replaceRegexpOne(value, '"Time":[0-9]+', '"Time":${at.getUTCHours() * 60 + at.getUTCMinutes()}'), '"Since":"[^"]+"', '"Since":"2020-01-01T00:00:00Z"'), now64(3) + 1, 0 FROM notify.meta FINAL WHERE kind = 'report'`)
    ok('it is sent on time, once', await until(async () => second.got.length === 2, 20e3) && (await sleep(5000), second.got.length === 2), second.got.length)
    ok('changes are in the activity log', await until(async () => { const a = (await c.get('/activity?limit=100')).d.map((x) => x.action); return ['silence.create', 'notice.ack', 'tracker.create', 'issue.create', 'issue.update', 'report.send'].every((x) => a.includes(x)) }))
  } finally { hook.stop(); second.stop(); hub.stop() }
}
