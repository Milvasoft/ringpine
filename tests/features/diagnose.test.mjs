// Teşhis: bütün verilerin birleşmesi, dört git sunucusundan kod okuma, önerilen kodun denetimi, yetki. Git sunucuları ve model sahtedir; dışarı istek çıkmaz.
import { execFileSync } from 'node:child_process'
import { createServer } from 'node:http'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { server, sql, tmp } from './lib.mjs'

const RUN = '1'.repeat(40), HEAD = '2'.repeat(40), OLD = '0'.repeat(40), KEY = 'read-only-token-1'
const cart = (body) => ['namespace Shop;', '', 'public class Cart(Coupons coupons)', '{', '    public decimal Total(Order o)', '    {', '        var sum = o.Lines.Sum(l => l.Price);', ...body, '    }', '}'].join('\n') + '\n'
const BEFORE = cart(['        return sum;']), BROKEN = cart(['        var c = coupons.Find(o.Code);', '        return sum - c.Amount;'])
const FILES = { 'src/Shop/Cart.cs': BROKEN, 'src/Shop/Coupons.cs': 'public class Coupons { public Coupon? Find(string code) => null; }\n', 'README.md': 'Shop\n', '.env': 'PASSWORD=hunter2\n', 'a/Same.cs': 'a\n', 'b/Same.cs': 'b\n' }
const MOVED = { ...FILES, 'src/Shop/Cart.cs': '// Totals\n' + BROKEN }

/** GitHub, GitLab, Bitbucket ve Azure DevOps'un okuma arayüzleri tek sunucuda. */
async function git(port) {
  const g = { out: '', drop: 0, seen: [], methods: new Set(), auth: new Set() }
  const at = (ref) => ({ [RUN]: FILES, [HEAD]: MOVED, main: MOVED, [OLD]: { 'src/Shop/Cart.cs': BEFORE } })[ref]
  const patch = `@@ -5,5 +5,6 @@\n     public decimal Total(Order o)\n     {\n         var sum = o.Lines.Sum(l => l.Price);\n-        return sum;\n+        var c = coupons.Find(o.Code);\n+        return sum - c.Amount;\n     }\n }`
  const time = new Date(Date.now() - 3600e3).toISOString()
  g.http = createServer((q, r) => {
    const u = new URL(q.url, 'http://x'), p = decodeURIComponent(u.pathname), s = u.searchParams
    if (g.drop-- > 0) return q.socket.destroy()
    g.seen.push(q.url); g.methods.add(q.method); g.auth.add(q.headers.authorization ?? q.headers['private-token'] ?? '')
    const json = (o, code = 200) => { r.writeHead(code, { 'content-type': 'application/json' }); r.end(JSON.stringify(o)) }, raw = (t) => { r.writeHead(t === undefined ? 404 : 200, { 'content-type': 'text/plain' }); r.end(t ?? '') }
    const kind = p.startsWith('/api/v3') ? 'github' : p.startsWith('/api/v4') ? 'gitlab' : p.startsWith('/2.0') ? 'bitbucket' : 'azure', want = { github: 'Bearer ' + KEY, gitlab: KEY, bitbucket: 'Bearer ' + KEY, azure: 'Basic ' + Buffer.from(':' + KEY).toString('base64') }[kind]
    if ((q.headers.authorization ?? q.headers['private-token']) !== want) { if (kind !== 'azure') return json({ message: 'Not Found' }, 404); r.writeHead(203, { 'content-type': 'text/html' }); return r.end('<html>Sign in</html>') }
    if (kind === 'github') {
      const x = p.slice('/api/v3/repos/a/shop'.length)
      if (!p.startsWith('/api/v3/repos/a/shop')) return json({}, 404)
      if (x === '') return json({ full_name: 'a/shop', default_branch: 'main' })
      if (x.startsWith('/git/trees/')) { const f = at(x.slice(11)); return f ? json({ tree: [{ path: 'src', type: 'tree' }, ...Object.keys(f).map((path) => ({ path, type: 'blob' }))], truncated: false }) : json({}, 404) }
      if (x.startsWith('/contents/')) return raw(at(s.get('ref'))?.[x.slice(10)])
      if (x === '/commits') return json([{ sha: RUN, commit: { message: 'Use coupons', author: { name: 'Dev', date: time } } }])
      return json({ sha: RUN, commit: { message: 'Use coupons', author: { name: 'Dev', date: time } }, files: [{ filename: 'src/Shop/Cart.cs', status: 'modified', patch }, { filename: '.env', status: 'modified', patch: '+PASSWORD=hunter2' }] })
    }
    if (kind === 'gitlab') {
      const x = p.slice('/api/v4/projects/a/shop'.length)
      if (x === '') return json({ path_with_namespace: 'a/shop', default_branch: 'main' })
      if (x === '/repository/tree') return json(s.get('page') === '1' ? Object.keys(at(s.get('ref')) ?? {}).map((path) => ({ path, type: 'blob' })) : [])
      if (x.startsWith('/repository/files/')) return raw(at(s.get('ref'))?.[x.slice(18, -4)])
      if (x.endsWith('/diff')) return json([{ new_path: 'src/Shop/Cart.cs', diff: patch }])
      const c = { id: RUN, author_name: 'Dev', message: 'Use coupons', authored_date: time }
      return json(x === '/repository/commits' ? [c] : c)
    }
    if (kind === 'bitbucket') {
      const x = p.slice('/2.0/repositories/a/shop'.length), c = { hash: RUN, author: { raw: 'Dev <dev@example.com>' }, message: 'Use coupons', date: time }
      if (x === '') return json({ full_name: 'a/shop', mainbranch: { name: 'main' } })
      if (x === '/refs/branches/main') return json({ target: { hash: HEAD } })
      if (x === `/src/${HEAD}/` || x === `/src/${RUN}/`) { const all = Object.keys(at(x.slice(5, -1))).map((path) => ({ path, type: 'commit_file' })), two = s.get('page') === '2'; return json({ values: two ? all.slice(3) : all.slice(0, 3), ...(two ? {} : { next: `http://127.0.0.1:${port}/2.0/repositories/a/shop${x}?page=2` }) }) }
      if (x.startsWith('/src/')) return raw(at(x.slice(5, 45))?.[x.slice(46)])
      if (x.startsWith('/diff/')) return raw(`diff --git a/src/Shop/Cart.cs b/src/Shop/Cart.cs\nindex 1..2 100644\n--- a/src/Shop/Cart.cs\n+++ b/src/Shop/Cart.cs\n${patch}\n`)
      return json(x.startsWith('/commits/') ? { values: [c] } : c)
    }
    const x = p.slice('/org/proj/_apis/git/repositories/shop'.length), ref = s.get('versionDescriptor.version'), c = { commitId: RUN, author: { name: 'Dev', date: time }, comment: 'Use coupons', parents: [OLD] }
    if (x === '') return json({ name: 'shop', defaultBranch: 'refs/heads/main' })
    if (x === '/items') return s.get('path') ? raw(at(ref)?.[s.get('path').slice(1)]) : at(ref) ? json({ value: Object.keys(at(ref)).map((f) => ({ path: '/' + f, gitObjectType: 'blob' })) }) : json({}, 404)
    if (x.endsWith('/changes')) return json({ changes: [{ item: { path: '/src/Shop/Cart.cs', gitObjectType: 'blob' }, changeType: 'edit' }] })
    json(x === '/commits' ? { value: [c] } : c)
  })
  await new Promise((d) => g.http.listen(port, '127.0.0.1', d))
  g.stop = () => new Promise((d) => { g.http.closeAllConnections(); g.http.close(d) })
  return g
}

/** Teşhis isteyen sisteme sırayla: kod okur, yanlış kopyalanmış bir düzeltme verir, sonra doğrusunu. */
async function model(port) {
  const f = { out: '', seen: [], text: false }
  f.http = createServer(async (q, r) => {
    let b = ''; for await (const c of q) b += c
    if (q.method !== 'POST') { r.writeHead(405); return r.end() }
    const x = JSON.parse(b); f.seen.push(x)
    r.writeHead(200, { 'content-type': 'text/event-stream' })
    const send = (delta, finish_reason = null) => r.write(`data: ${JSON.stringify({ choices: [{ index: 0, delta, finish_reason }] })}\n\n`)
    const end = () => { r.write(`data: ${JSON.stringify({ choices: [], usage: { prompt_tokens: 100, completion_tokens: 10 } })}\n\ndata: [DONE]\n\n`); r.end() }
    const call = (name, args) => { send({ tool_calls: [{ index: 0, id: 'c' + f.seen.length, function: { name, arguments: JSON.stringify(args) } }] }); send({}, 'tool_calls'); end() }
    if (!x.messages[0].content.includes('You find the root cause') || f.text) { send({ content: 'The coupon is **missing**.' }); send({}, 'stop'); return end() }
    const n = x.messages.filter((m) => m.role === 'tool').length, log = /log id (\d+)/.exec(x.messages[1].content)?.[1]
    if (n === 0) return x.tools.some((t) => t.function.name === 'read_code') ? call('read_code', { service: 'api', path: 'src/Shop/Coupons.cs' }) : call('get_log', { id: log })
    const old = '        return sum - c.Amount;'
    call('submit_diagnosis', {
      summary: 'Orders with an unknown coupon fail.', cause: 'Find returns null and Total reads Amount of it.', confidence: 'high',
      evidence: [{ time: '2030-01-31T14:05', source: 'log', text: 'The error', ref: 'log:' + log }, { time: '2030-01-31 14:02', source: 'deploy', text: 'Version 1.1 came first', ref: 'commit:' + RUN }, { source: 'log', text: 'Made up', ref: 'log:99999999999' }, { source: 'code', text: 'No null check', ref: 'file:src/Shop/Cart.cs:9' }],
      now: ['Roll back to 1.0'], later: ['Test an unknown coupon'], ruled_out: ['The disk: it has space'], missing: ['Metrics'],
      fixes: [{ path: 'src/Shop/Cart.cs', why: 'The coupon may not exist', old: n === 1 ? 'return sum -  c.Amount' : ' 9| ' + old, new: '        return sum - (c?.Amount ?? 0);' }],
    })
  })
  await new Promise((d) => f.http.listen(port, '127.0.0.1', d))
  f.stop = () => new Promise((d) => { f.http.closeAllConnections(); f.http.close(d) })
  return f
}
const events = (r) => (typeof r.d === 'string' ? r.d.split('\n\n').filter((x) => x.startsWith('data: ')).map((x) => JSON.parse(x.slice(6))) : [r.d])

export default async function (ok, { port, opened }) {
  const s = await server('diagnose', port); opened.push(s)
  const g = await git(port + 1); opened.push(g)
  const f = await model(port + 2); opened.push(f)
  const c = s.client(); await c.login()
  const boss = s.client((await c.post('/keys', { name: 'boss', scope: 'control' })).d.secret); c.mcp = boss.mcp // MCP anahtarla konuşur
  const origin = `http://127.0.0.1:${port + 1}`, repo = { service: 'api', kind: 'github', url: origin + '/a/shop', branch: '', token: KEY, ai: true }

  // ---- veriler: sürüm 1.1 çıkar, disk dolar, hata başlar
  const trace = 'ab'.repeat(16), now = Date.now(), at = (min) => new Date(now - min * 60e3).toISOString().slice(0, 23).replace('T', ' ')
  await sql(`INSERT INTO diagnose.logs (id, ts, level, service, env, version, commit, pattern_id, template, message, duration_ms, host) VALUES (1, '${at(300)}', 'info', 'api', 'prod', '1.0', '${OLD}', 9, 'started', 'started', nan, 'web-1')`)
  await sql(`INSERT INTO diagnose.spans (ts, trace_id, span_id, parent_id, name, kind, service, env, host, version, duration_ms, status, status_message, attrs, events, project) VALUES ('${at(1)}', '${trace}', 'aaaaaaaaaaaaaaaa', '', 'POST /orders', 'server', 'web', 'prod', 'web-1', '1', 900, 'error', '', {}, '', ''), ('${at(1)}', '${trace}', 'bbbbbbbbbbbbbbbb', 'aaaaaaaaaaaaaaaa', 'GET /total', 'server', 'api', 'prod', 'web-1', '1.1', 850, 'error', 'NullReference', {}, '', '')`)
  const metric = (name, min, value, attrs) => `('${at(min)}', '${name}', 'agent', '', 'web-1', 'gauge', '', ${value}, 0, ${attrs}, '')`
  await sql(`INSERT INTO diagnose.metrics (ts, name, service, env, host, kind, unit, value, count, attrs, project) VALUES ${[120, 90, 60, 30, 5, 2, 0].flatMap((m) => [metric('system.cpu.utilization', m, m < 10 ? 0.97 : 0.2, '{}'), metric('system.uptime', m, 90000, "{'ringpine.agent.version': '1'}"), metric('system.filesystem.utilization', m, m < 10 ? 0.99 : 0.5, "{'mountpoint': '/'}")]).join(', ')}`)
  for (const [ago, n, bad, ms] of [[60, 100, 0, 40], [2, 100, 60, 800]]) await sql(`INSERT INTO diagnose.call_minutes (minute, made, project, env, service, dir, kind, peer, peer_project, system, count, errors, q) SELECT toStartOfMinute(toDateTime('${at(ago).slice(0, 19)}', 'UTC')), 1, '', 'prod', 'web', 'out', 'service', 'api', '', '', ${n}, ${bad}, quantilesTDigestState(0.5, 0.95, 0.99)(toFloat64(${ms}))`)
  await s.send([{ '@l': 'Error', '@mt': 'Total failed for {Email}', Email: 'jane.doe@example.com', '@x': 'System.NullReferenceException: Total failed\n   at Shop.Cart.Total(Order o) in /build/src/Shop/Cart.cs:line 9\n   at Shop.Api.Post() in /build/src/Shop/Gone.cs:line 3', service: 'api', env: 'prod', version: '1.1', commit: RUN, host: 'web-1', '@tr': trace }]); await s.rows(2)
  const [id, pattern] = (await sql(`SELECT toString(id), toString(pattern_id) FROM diagnose.logs WHERE level = 'error'`)).split('\t')
  await c.put('/ai/settings', { provider: 'compatible', url: `http://127.0.0.1:${port + 2}/v1`, key: 'k', model: 'tiny', userLimit: 0, totalLimit: 0 })

  // ---- depo ayarı
  ok('a wrong key is reported', (await c.post('/settings/repos/test', { ...repo, token: 'wrong' })).d.error === 'code_missing')
  const tried = (await c.post('/settings/repos/test', repo)).d
  ok('the repository can be tried before saving', tried.ok && tried.name === 'a/shop' && tried.branch === 'main' && tried.files === 6 && (await c.get('/settings/repos')).d.length === 0, tried)
  await c.put('/settings/repos', { ...repo, ai: undefined })
  const kept = (await c.get('/settings/repos')).d[0]
  ok('reading code is off at first and the key never comes back', kept.ai === false && kept.hasToken === true && !JSON.stringify(kept).includes(KEY), kept)
  ok('the key is not stored in the clear', !(await sql(`SELECT value FROM diagnose.meta FINAL WHERE kind = 'repo'`)).includes(KEY))
  ok('a saved key does not follow a new address', (await c.put('/settings/repos', { ...repo, token: undefined, url: 'http://127.0.0.1:1/a/shop' })).d.error === 'repo_token_again')
  const closed = await c.mcp('get_full_evidence', { pattern_id: pattern })
  ok('code stays closed until it is switched on', closed.includes('switched off') && !closed.includes('coupons.Find') && (await c.mcp('read_code', { service: 'api', path: 'src/Shop/Cart.cs' })).includes('switched off'), closed.slice(-600))
  ok('the switch keeps the saved key', (await c.put('/settings/repos', { ...repo, token: undefined })).s === 204 && (await c.get('/settings/repos')).d[0].hasToken)

  // ---- birleşik kanıt
  const all = await c.mcp('get_full_evidence', { pattern_id: pattern, max_tokens: 20000 })
  const has = (name, ...t) => ok(name, t.every((x) => all.includes(x)), all)
  has('evidence: the error with its stack', `log id ${id}`, 'NullReferenceException')
  has('evidence: the failing request', `trace ${trace}`, 'POST /orders', 'GET /total')
  has('evidence: the call that got worse', 'web -> api', '60% errors', 'WORSE')
  has('evidence: the server', 'server web-1', 'disk / 99% full', 'CPU 20% before')
  has('evidence: the deploy', '1.0 -> 1.1')
  has('evidence: the code at the running commit', 'src/Shop/Cart.cs at the running commit', '>9|', 'coupons.Find(o.Code)')
  has('evidence: what the commit changed', 'Use coupons', '-        return sum;')
  has('evidence: what is missing is said', 'Nothing is monitored from outside', 'sends no metrics of its own')
  ok('personal data and secret files stay out', !all.includes('jane.doe@example.com') && !all.includes('hunter2'))

  // ---- dört git sunucusu
  for (const [kind, url] of [['github', '/a/shop'], ['gitlab', '/a/shop'], ['bitbucket', '/a/shop'], ['azure', '/org/proj/_git/shop']]) {
    await c.put('/settings/repos', { ...repo, kind, url: origin + url })
    const code = await c.mcp('read_code', { service: 'api', path: '/build/src/Shop/Cart.cs', commit: RUN }), head = await c.mcp('read_code', { service: 'api', path: 'Cart.cs', from_line: 1, to_line: 1 }), diff = await c.mcp('read_commit', { service: 'api', commit: RUN }), past = await c.mcp('code_history', { service: 'api', path: 'src/Shop/Cart.cs' })
    ok(`${kind}: file, branch, commit and history are read`, code.includes(' 9|         return sum - c.Amount;') && code.includes(RUN) && head.includes('// Totals') && diff.includes('+        return sum - c.Amount;') && diff.includes('Dev') && past.includes('Use coupons'), { code, head, diff, past })
  }
  await c.put('/settings/repos', repo)
  ok('files that hold secrets are not read', (await c.mcp('read_code', { service: 'api', path: '.env' })).includes('code_hidden') && !(await c.mcp('read_commit', { service: 'api', commit: RUN })).includes('hunter2') && !g.seen.some((u) => /\.env/.test(u)))
  ok('a name that fits two files is not guessed', (await c.mcp('read_code', { service: 'api', path: 'Same.cs' })).includes('a/Same.cs'))
  ok('files are found by name', (await c.mcp('find_code_files', { service: 'api', name: 'coupons' })) === 'src/Shop/Coupons.cs')
  await c.put('/settings/repos', { ...repo, branch: 'main' }); g.drop = 1
  ok('a dropped connection is tried once more', (await c.mcp('read_code', { service: 'api', path: 'src/Shop/Coupons.cs' })).includes('public Coupon? Find') && g.drop < 0, g.drop)
  await c.put('/settings/repos', repo)
  ok('the repository is only read', [...g.methods].join() === 'GET', [...g.methods])

  // ---- teşhis
  const run = events(await c.post('/ai/diagnose', { pattern, language: 'tr' })), end = run.at(-1), d = end.diagnosis?.result
  ok('a diagnosis is made', end.done && d?.summary.startsWith('Orders') && d.confidence === 'high' && d.now.length === 1, run)
  const look = Object.fromEntries((run.find((x) => x.looked)?.looked ?? []).map((x) => [x.id, x.state]))
  ok('it says what was looked at', ['logs', 'trace', 'calls', 'servers', 'deploys', 'code'].every((k) => look[k] === 'found') && look.monitors === 'missing', run.find((x) => x.looked)?.looked)
  ok('its steps are shown', run.some((x) => x.step?.tool === 'read_code' && x.step.ok), run)
  ok('evidence is put in order of time', d.evidence.map((x) => x.text).join() === 'Version 1.1 came first,The error,Made up,No null check', d.evidence)
  ok('only sources that were seen are linked', d.evidence[0].url.endsWith('/commit/' + RUN) && d.evidence[1].ref === 'log:' + id && d.evidence[2].ref === '' && d.evidence[3].url.endsWith(`/blob/${RUN}/src/Shop/Cart.cs#L9`), d.evidence)
  ok('the model is told when its code does not match', f.seen.at(-1).messages.some((m) => m.role === 'tool' && m.content.includes('does not occur in the file')))
  const fix = d.fixes[0], dir = join(tmp, 'apply')
  ok('the fix fits the newest code', d.fixes.length === 1 && fix.state === 'ready' && fix.at === 'main', fix)
  mkdirSync(join(dir, 'src/Shop'), { recursive: true }); writeFileSync(join(dir, 'src/Shop/Cart.cs'), MOVED['src/Shop/Cart.cs']); writeFileSync(join(dir, 'fix.patch'), fix.patch)
  execFileSync('git', ['init', '-q'], { cwd: dir }); execFileSync('git', ['-c', 'core.autocrlf=false', 'apply', 'fix.patch'], { cwd: dir })
  ok('git can apply it', readFileSync(join(dir, 'src/Shop/Cart.cs'), 'utf8') === MOVED['src/Shop/Cart.cs'].replace('c.Amount', '(c?.Amount ?? 0)'))
  ok('the same list of tools goes with every step', new Set(f.seen.filter((x) => x.tools).map((x) => JSON.stringify(x.tools))).size === 1)
  ok('it can be started from a log line and a request', events(await c.post('/ai/diagnose', { log: id })).at(-1).done && events(await c.post('/ai/diagnose', { trace })).at(-1).done && events(await c.post('/ai/diagnose', { from: '1h' })).at(-1).done)
  ok('what does not exist is said', events(await c.post('/ai/diagnose', { log: '5' })).at(-1).error === 'diagnose_gone')
  const list = (await c.get('/ai/diagnoses?pattern=' + pattern)).d
  ok('diagnoses are kept', list.length === 4 && (await c.get('/ai/diagnoses/' + end.diagnosis.id)).d.result.fixes[0].patch === fix.patch, list)
  f.text = true
  ok('a model without tools still answers', events(await c.post('/ai/diagnose', { pattern })).at(-1).diagnosis?.result.text === 'The coupon is **missing**.')

  // ---- yetki
  await c.post('/projects', { id: 'other', name: 'Other' })
  const role = (await c.post('/roles', { name: 'far', permissions: ['logs.read', 'ai.use'], limits: [{ project: 'other', services: [] }] })).d.id
  await c.post('/users', { userName: 'can', name: 'Can', roles: [role], password: 'temp-password-1' })
  const can = s.client(); await can.login('can', 'temp-password-1'); await can.post('/me/password', { current: 'temp-password-1', password: 'own-password-12' })
  ok('others cannot diagnose or read what they may not see', events(await can.post('/ai/diagnose', { log: id })).at(-1).error === 'diagnose_gone' && (await can.get('/ai/diagnoses')).d.length === 0 && (await can.get('/ai/diagnoses/' + end.diagnosis.id)).s === 404)
  ok('repository settings need the settings permission', (await can.post('/settings/repos/test', repo)).s === 403)
  const key = (await c.post('/keys', { name: 'agent', scope: 'read' })).d, agent = s.client(key.secret), told = await agent.mcp('get_full_evidence', { pattern_id: pattern })
  ok('a reading key gets no code', (await agent.mcp('read_code', { service: 'api', path: 'src/Shop/Cart.cs' })).match(/unknown|may not/i) !== null && told.includes('NullReferenceException') && !told.includes('coupons.Find'), [await agent.mcp('read_code', { service: 'api', path: 'src/Shop/Cart.cs' }), told])
}
