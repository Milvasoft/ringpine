// Tek anahtarla bağlanan git hesabı: bütün depolar, commit ve ada göre eşleştirme, pipeline'lardan deploy. Git sunucusu sahtedir; dışarı istek çıkmaz.
import { createServer } from 'node:http'
import { server, sql, until } from './lib.mjs'

const KEY = 'org-read-token', C1 = 'a'.repeat(40), C2 = 'b'.repeat(40), C3 = 'c'.repeat(40)

/** Azure DevOps organizasyonu, GitHub kişisi, GitLab grubu ve Bitbucket çalışma alanı. */
async function host(port) {
  const g = { out: '', seen: [], methods: new Set(), key: KEY, builds: [], blind: false }
  const projects = [['Shop', 'Shop.Api'], ['Shop', 'Shop.Web'], ['Billing', 'Ledger'], ['Billing', 'Old', true]]
  g.http = createServer((q, r) => {
    const u = new URL(q.url, 'http://x'), p = decodeURIComponent(u.pathname), s = u.searchParams
    g.seen.push(p + u.search); g.methods.add(q.method)
    const json = (o, code = 200) => { r.writeHead(code, { 'content-type': 'application/json' }); r.end(JSON.stringify(o)) }
    const kind = p.startsWith('/api/v3') ? 'github' : p.startsWith('/api/v4') ? 'gitlab' : p.startsWith('/2.0') ? 'bitbucket' : 'azure', given = q.headers.authorization ?? q.headers['private-token']
    if (given !== { github: 'Bearer ' + g.key, gitlab: g.key, bitbucket: 'Bearer ' + g.key, azure: 'Basic ' + Buffer.from(':' + g.key).toString('base64') }[kind]) { if (kind !== 'azure') return json({}, 401); r.writeHead(203, { 'content-type': 'text/html' }); return r.end('<html>Sign in</html>') }
    if (kind === 'github') {
      if (p === '/api/v3/user/repos') return json(s.get('page') === '1' ? [...Array(98).keys()].map((i) => ({ name: 'r' + i, full_name: 'dev/r' + i, owner: { login: 'dev' }, default_branch: 'main' })).concat([{ name: 'x', full_name: 'other/x', owner: { login: 'other' } }, { name: 'gone', full_name: 'dev/gone', owner: { login: 'dev' }, archived: true }]) : [{ name: 'last', full_name: 'dev/last', owner: { login: 'dev' }, default_branch: 'trunk' }])
      return json({}, 404)
    }
    if (kind === 'gitlab') return p === '/api/v4/groups/team/projects' ? json([{ path_with_namespace: 'team/sub/tool', default_branch: 'main' }]) : json({}, 404)
    if (kind === 'bitbucket') return json({ values: [{ full_name: `space/${s.get('page') ?? 1}`, mainbranch: { name: 'main' } }], next: s.get('page') ? 'http://127.0.0.1:1/2.0/repositories/space?page=3' : `http://127.0.0.1:${port}/2.0/repositories/space?pagelen=100&page=2` })
    if (p === '/org/_apis/git/repositories') return json({ value: projects.map(([project, name, isDisabled]) => ({ id: 'id-' + name, name, project: { name: project }, defaultBranch: 'refs/heads/master', isDisabled: !!isDisabled, webUrl: 'http://evil.example.com/x' })) })
    let m
    if ((m = /^\/org\/(\w+)\/_apis\/git\/repositories\/([\w.]+)(\/commits\/(\w+))?$/.exec(p))) return !m[3] ? json({ id: 'id-' + m[2], name: m[2], defaultBranch: 'refs/heads/master' }) : (m[2] === 'Ledger' && m[4] === C1) ? json({ commitId: C1 }) : json({}, 404)
    if (/^\/org\/\w+\/_apis\/build\/builds$/.test(p)) return g.blind ? json({}, 403) : json({ value: g.builds.filter((b) => 'id-' + b.repo === s.get('repositoryId')) })
    json({}, 404)
  })
  await new Promise((d) => g.http.listen(port, '127.0.0.1', d))
  g.build = (id, repo, name, sha, min, more = {}) => g.builds.unshift({ id, repo, definition: { name }, sourceBranch: 'refs/heads/master', sourceVersion: sha, startTime: new Date(Date.now() - min * 60e3).toISOString(), reason: 'individualCI', triggerInfo: { 'ci.message': 'Change for jane.doe@example.com\nmore' }, _links: { web: { href: `http://127.0.0.1:${port}/org/b/${id}` } }, ...more })
  g.stop = () => new Promise((d) => { g.http.closeAllConnections(); g.http.close(d) })
  return g
}

export default async function (ok, { port, opened }) {
  const s = await server('accounts', port); opened.push(s)
  const g = await host(port + 1); opened.push(g)
  const c = s.client(); await c.login()
  const origin = `http://127.0.0.1:${port + 1}`, org = { kind: 'azure', url: origin + '/org', name: 'Org', token: KEY }, set = '/settings/accounts'

  // Sürümünde commit olan servis adıyla hiçbir depoya benzemiyor; yalnızca commit bulur
  await s.send([{ '@m': 'a', service: 'mystery', env: 'prod', version: '1', commit: C1 }, { '@m': 'b', service: 'shop-api', env: 'prod' }, { '@m': 'c', service: 'shop-web', env: 'prod' }, { '@m': 'd', service: 'shop-jobs', env: 'prod' }, { '@m': 'e', service: 'postgres', env: 'prod' }])
  await s.rows(5)

  // ---- hesap
  ok('a wrong key is refused and nothing is saved', (await c.post(set, { ...org, token: 'wrong' })).d.error === 'code_auth' && (await c.get(set)).d.length === 0)
  const a = (await c.post(set, { ...org, days: 5 })).d
  ok('one key brings the repositories of all projects, without disabled ones', a.repos === 3 && a.linked === 0, a)
  ok('the key never comes back and is not stored in the clear', !JSON.stringify((await c.get(set)).d).includes(KEY) && !(await sql('SELECT value FROM accounts.meta FINAL')).includes(KEY))
  ok('the same account is not connected twice', (await c.post(set, org)).d.error === 'account_twice')
  const more = {}
  for (const [kind, name] of [['github', 'dev'], ['gitlab', 'team'], ['bitbucket', 'space']]) more[kind] = (await c.post(set, { kind, url: `${origin}/${name}`, token: KEY })).d
  ok('GitHub, GitLab and Bitbucket lists are read to the last page', more.github.repos === 99 && more.gitlab.repos === 1 && more.bitbucket.repos === 2, more)
  for (const x of Object.values(more)) await c.del(`${set}/${x.id}`)

  // ---- eşleştirme
  const m = (await c.get('/settings/repos/matches')).d, by = Object.fromEntries(m.services.map((x) => [x.service, x]))
  const url = (project, name) => `${origin}/org/${project}/_git/${name}`
  ok('a service is found by the commit it runs', by.mystery?.by === 'commit' && by.mystery.url === url('Billing', 'Ledger'), by.mystery)
  ok('others are suggested by name', by['shop-api']?.url === url('Shop', 'Shop.Api') && by['shop-web']?.url === url('Shop', 'Shop.Web') && by['shop-api'].by === 'name', by)
  ok('unsure services stay open and show candidates', by['shop-jobs']?.url === '' && by['shop-jobs'].near.length === 2 && by.postgres?.url === '' && by.postgres.near.length === 0, by)
  ok('addresses are built from names, not taken from the answer', !JSON.stringify(m).includes('evil'))
  ok('a repository outside the accounts is refused', (await c.post('/settings/repos/links', { links: [{ service: 'shop-api', url: 'http://127.0.0.1:1/x/y' }] })).d.error === 'link_unknown')
  const linked = (await c.post('/settings/repos/links', { links: [{ service: 'mystery', url: by.mystery.url }, { service: 'shop-api', url: by['shop-api'].url }, { service: 'shop-web', url: by['shop-web'].url }, { service: 'postgres' }] })).d
  const left = (await c.get('/settings/repos/matches')).d.services.map((x) => x.service)
  ok('many services are linked at once; the rest is asked again, except the ignored', linked.linked === 3 && linked.ignored === 1 && left.join() === 'shop-jobs', { linked, left })
  ok('the number of ignored services is told', (await c.get('/settings/repos/matches')).d.ignored === 1)
  await c.del('/settings/repos/ignored')
  ok('ignored services can be brought back', (await c.get('/settings/repos/matches')).d.services.some((x) => x.service === 'postgres'))
  const repo = (await c.get('/settings/repos')).d.find((x) => x.service === 'shop-api')
  ok('the link takes its branch and key from the account, AI stays off', repo.branch === 'master' && repo.hasToken && repo.account === a.id && !repo.ai, repo)
  await c.put('/settings/repos', { ...repo, token: undefined, ai: true })
  ok('editing a link keeps it in the account', (await c.get('/settings/repos')).d.find((x) => x.service === 'shop-api').account === a.id)
  await c.put('/settings/repos', { ...repo, token: undefined, url: by['shop-web'].url, branch: 'main' })
  const other = (await c.get('/settings/repos')).d.find((x) => x.service === 'shop-api')
  ok('another repository of the account can be chosen', other.url === by['shop-web'].url && other.account === a.id && other.hasToken && other.branch === 'main', other)
  await c.put('/settings/repos', { ...repo, token: undefined, url: 'http://127.0.0.1:1/a/_git/b' })
  const moved = (await c.get('/settings/repos')).d.find((x) => x.service === 'shop-api')
  ok('the key of the account does not follow a new address', !moved.hasToken && !moved.account, moved)
  await c.post('/settings/repos/links', { links: [{ service: 'shop-api', url: by['shop-api'].url }] })

  // ---- pipeline'lar
  g.build(1, 'Shop.Api', 'Shop API PROD', C1, 90); g.build(2, 'Shop.Api', 'Shop API PROD', C2, 30); g.build(3, 'Shop.Api', 'Checks', C3, 10); g.build(4, 'Shop.Api', 'Shop API PROD', C3, 5, { reason: 'pullRequest' })
  const lines = (await c.get('/settings/pipelines')).d.pipelines, prod = lines.find((x) => x.pipeline === 'Shop API PROD')
  ok('the pipelines of linked repositories are listed with a suggestion', lines.length === 2 && prod.on && !prod.saved && prod.env === 'prod' && prod.services.join() === 'shop-api' && prod.last.commit === C2 && !lines.find((x) => x.pipeline === 'Checks').on, lines)
  const put = await c.put('/settings/pipelines', { rules: lines.map(({ url, pipeline, project, services, env, branch, on }) => ({ url, pipeline, project, services, env, branch, on })) })
  const deploys = async () => (await c.get('/deploys?service=shop-api&from=2h')).d
  const first = await deploys()
  ok('the version that runs now is recorded at once, the past is not', put.d.deploys === 1 && JSON.stringify(first).includes('bbbbbbb') && !JSON.stringify(first).includes('aaaaaaa'), { put: put.d, first })
  ok('personal data in the commit message is masked', !JSON.stringify(first).includes('jane.doe'), first)
  g.build(5, 'Shop.Api', 'Shop API PROD', C3, 1)
  ok('a later run is recorded by itself', !!(await until(async () => JSON.stringify(await deploys()).includes('ccccccc'), 60e3, 500)), await deploys())
  ok('a pipeline that does not deploy records nothing', !(await sql(`SELECT count() FROM accounts.meta FINAL WHERE kind = 'deploy' AND deleted = 0`)).startsWith('3'))
  g.blind = true
  ok('a key without the right to see builds is told apart from a wrong one', Object.values((await c.get('/settings/pipelines')).d.errors)[0] === 'code_builds')

  // ---- anahtar ve silme
  g.key = 'second-token'
  ok('a dead key is reported and the list stays', (await c.post(`${set}/${a.id}/refresh`)).d.error === 'code_auth' && (await c.get(set)).d[0].repos === 3)
  await c.put(`${set}/${a.id}`, { token: 'second-token', days: 90 })
  const again = (await c.get(set)).d[0]
  ok('one new key is enough for all services', again.error === '' && again.linked === 3 && (await c.post('/settings/repos/test', { ...repo, token: undefined })).d.error !== 'code_auth', again)
  ok('git hosts are only read', [...g.methods].join() === 'GET', [...g.methods])
  await c.del(`${set}/${a.id}`)
  const after = (await c.get('/settings/repos')).d
  ok('disconnecting keeps the addresses but takes the key and AI away', after.length === 3 && after.every((x) => !x.hasToken && !x.ai && !x.account) && (await c.get(set)).d.length === 0, after)

  const u = await c.post('/users', { userName: 'reader', name: 'Reader', password: 'test-password-2', roles: ['viewer'] })
  const v = s.client(); await v.login('reader', 'test-password-2')
  ok('accounts need the settings permission', (await v.get(set)).s === 403 && (await v.post(set, org)).s === 403 && (await v.get('/settings/repos/matches')).s === 403, u.d)
}
