// Sentry istemcilerinin ve sentry-cli'ın konuştuğu adresler: olaylar, işlemler, oturumlar, haritalar, semboller.
import { createHash } from 'node:crypto'
import { gzipSync } from 'node:zlib'
import { readFileSync } from 'node:fs'
import { server, sql, until } from './lib.mjs'

const sha = (b) => createHash('sha1').update(b).digest('hex')
const MAP = JSON.stringify({ version: 3, sources: ['src/cart.ts'], names: ['total'], sourcesContent: ['one\ntwo\nthree\nfour\n  return items.sum\nsix\nseven'], mappings: ';AAAA,wCAIE,wCAEFA' })

/** Sıkıştırmasız küçük zip: sentry-cli'ın paketi, önünde sekiz baytlık işaretle. */
export function zip(files) {
  const table = Array.from({ length: 256 }, (_, n) => { for (let k = 0; k < 8; k++) n = n & 1 ? 0xedb88320 ^ (n >>> 1) : n >>> 1; return n >>> 0 }), crc = (b) => { let c = ~0; for (const x of b) c = table[(c ^ x) & 255] ^ (c >>> 8); return ~c >>> 0 }
  const out = [Buffer.from('SYSB\x02\0\0\0', 'latin1')], dir = []; let at = 8
  for (const [name, text] of Object.entries(files)) {
    const n = Buffer.from(name), d = Buffer.from(text), h = Buffer.alloc(30), e = Buffer.alloc(46)
    h.writeUInt32LE(0x04034b50, 0); h.writeUInt16LE(20, 4); h.writeUInt32LE(crc(d), 14); h.writeUInt32LE(d.length, 18); h.writeUInt32LE(d.length, 22); h.writeUInt16LE(n.length, 26)
    e.writeUInt32LE(0x02014b50, 0); e.writeUInt16LE(20, 6); h.copy(e, 10, 8, 26); h.copy(e, 28, 26, 28); e.writeUInt32LE(at, 42)
    out.push(h, n, d); dir.push(e, n); at += 30 + n.length + d.length
  }
  const size = dir.reduce((s, b) => s + b.length, 0), end = Buffer.alloc(22), count = Object.keys(files).length
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(count, 8); end.writeUInt16LE(count, 10); end.writeUInt32LE(size, 12); end.writeUInt32LE(at, 16)
  return Buffer.concat([...out, ...dir, end])
}

export default async function (ok, { port, opened }) {
  const s = await server('sentry', port); opened.push(s)
  const c = s.client(); await c.login()
  const now = () => Date.now() / 1000, iso = (d = 0) => new Date(Date.now() + d).toISOString()
  const env = (items, { key = 'test-ingest', head = {}, gzip = false, query = true, headers = {} } = {}) => {
    const text = [JSON.stringify({ sent_at: iso(), ...head }), ...items.flatMap(([type, body, extra]) => { const b = JSON.stringify(body); return [JSON.stringify({ type, ...(extra ?? {}) }), b] })].join('\n')
    return fetch(`${s.base}/api/7/envelope/${query ? `?sentry_version=7&sentry_key=${key}` : ''}`, { method: 'POST', headers: { ...(gzip && { 'content-encoding': 'gzip' }), ...headers }, body: gzip ? gzipSync(text) : text }).then(async (r) => ({ s: r.status, d: await r.json(), h: r.headers }))
  }
  const app = { release: 'com.example.shop@1.4.2+45', environment: 'prod', platform: 'javascript' }
  const crash = (id, more = {}) => ({
    event_id: id, timestamp: now(), level: 'fatal', ...app, dist: '45', user: { id: 'u1' }, tags: { screen: 'Cart' }, transaction: 'CartScreen',
    exception: { values: [{ type: 'TypeError', value: 'items is undefined', mechanism: { type: 'onerror', handled: false }, stacktrace: { frames: [{ filename: 'app:///main.jsbundle', function: 'o', lineno: 2, colno: 85, in_app: true }, { filename: 'app:///main.jsbundle', function: 't', lineno: 2, colno: 45, in_app: true }] } }] },
    contexts: { device: { model: 'iPhone16,1', manufacturer: 'Apple', battery_level: 80, boot_time: iso() }, os: { name: 'iOS', version: '18.2' }, app: { app_version: '1.4.2', in_foreground: true }, trace: { trace_id: 'a'.repeat(32), span_id: 'b'.repeat(16) } },
    breadcrumbs: [{ timestamp: now() - 9, category: 'navigation', data: { from: 'Home', to: 'Cart' } }, { timestamp: now() - 2, category: 'xhr', data: { method: 'GET', url: 'https://api.example.com/cart?token=1', status_code: 500 }, level: 'error' }], ...more,
  })

  // ---- giriş
  ok('an unknown key is refused', (await env([['event', crash('0'.repeat(32))]], { key: 'nope' })).s === 401)
  const pre = await fetch(`${s.base}/api/7/envelope/`, { method: 'OPTIONS', headers: { origin: 'https://x.example', 'access-control-request-method': 'POST' } })
  ok('a browser may send from any site', pre.status === 204 && pre.headers.get('access-control-allow-origin') === '*' && pre.headers.get('access-control-allow-headers').includes('x-sentry-auth'))
  const id = '1'.repeat(32), first = await env([['event', crash(id)], ['attachment', { a: 1 }], ['client_report', {}]], { head: { event_id: id }, gzip: true })
  ok('an event is taken and its id returned', first.s === 200 && first.d.id === id, first)
  ok('the key may come in a header', (await env([['event', crash('2'.repeat(32), { level: 'error' })]], { query: false, headers: { 'x-sentry-auth': 'Sentry sentry_version=7, sentry_key=test-ingest, sentry_client=x/1' } })).s === 200)
  ok('the old address works', (await fetch(`${s.base}/api/7/store/?sentry_key=test-ingest`, { method: 'POST', body: JSON.stringify({ event_id: '3'.repeat(32), message: 'Plain text', ...app, level: 'info' }) })).status === 200)
  ok('broken envelopes are refused', (await fetch(`${s.base}/api/7/envelope/?sentry_key=test-ingest`, { method: 'POST', body: 'hello' })).status === 400)
  ok('other addresses are still closed', (await fetch(`${s.base}/api/7/other/?sentry_key=test-ingest`, { method: 'POST', body: '{}' })).status === 401)
  await s.rows(3)
  const row = JSON.parse(await sql(`SELECT toString(id) AS id, level, service, version, env, message, exception_type, exception, source_file, source_line, attrs, trace_id FROM sentry.logs WHERE attrs['event_id'] = '${id}' FORMAT JSONEachRow`))
  ok('app, version and level are read', row.level === 'fatal' && row.service === 'com.example.shop' && row.version === '1.4.2+45' && row.env === 'prod' && row.trace_id === 'a'.repeat(32), row)
  ok('the stack reads from the crash outwards', row.exception.startsWith('TypeError: items is undefined\n    at t (app:///main.jsbundle:2:45)\n    at o (') && row.source_line === 2, row.exception)
  ok('device, tags and user are attributes', row.attrs['device.model'] === 'iPhone16,1' && row.attrs['app.version'] === '1.4.2' && row.attrs.screen === 'Cart' && row.attrs['user.id'] && row.attrs.handled === 'false' && !row.attrs['device.boot_time'], row.attrs)
  const steps = JSON.parse(row.attrs.breadcrumbs)
  ok('steps before the crash are kept, without query strings', steps.length === 2 && steps[0].d === 'Home → Cart' && steps[1].d === 'GET https://api.example.com/cart 500' && steps[1].l === 'error', steps)
  const again = [['event', crash('4'.repeat(32))]], twice = JSON.stringify(again)
  await env(JSON.parse(twice)); await env(JSON.parse(twice)); await s.rows(4)
  ok('a repeated envelope is stored once', Number(await sql(`SELECT count() FROM sentry.logs WHERE attrs['event_id'] = '${'4'.repeat(32)}'`)) === 1)
  const old = Date.now() - 3 * 3600e3
  await env([['event', { event_id: '5'.repeat(32), message: 'Wrong clock', timestamp: (old - 1000) / 1000, ...app }]], { head: { sent_at: new Date(old).toISOString() } }); await s.rows(5)
  ok('a wrong device clock is corrected', Number(await sql(`SELECT abs(dateDiff('second', ts, now())) FROM sentry.logs WHERE message = 'Wrong clock'`)) < 30)
  await env([['event', crash('6'.repeat(32), { fingerprint: ['checkout'], exception: { values: [{ type: 'A', value: 'one' }] } })], ['event', crash('7'.repeat(32), { fingerprint: ['checkout'], exception: { values: [{ type: 'B', value: 'two' }] } })]]); await s.rows(7)
  ok('a fingerprint groups events', (await sql(`SELECT uniqExact(pattern_id) FROM sentry.logs WHERE message IN ('one', 'two')`)).trim() === '1')

  // ---- loglar ve işlemler
  await env([['log', { items: [{ timestamp: now(), level: 'info', body: 'Order 42 paid', trace_id: 'c'.repeat(32), attributes: { amount: { value: 5, type: 'integer' }, 'sentry.release': { value: 'com.example.shop@1.4.2+45', type: 'string' }, 'sentry.message.template': { value: 'Order %s paid', type: 'string' }, 'sentry.message.parameter.0': { value: 42, type: 'integer' } } }] }, { item_count: 1 }]]); await s.rows(8)
  ok('logs keep their template', (await sql(`SELECT template, attrs['0'], attrs['amount'] FROM sentry.logs WHERE message = 'Order 42 paid'`)).trim() === 'Order {0} paid\t42\t5')
  await env([['transaction', { type: 'transaction', transaction: 'CartScreen', start_timestamp: now() - 1, timestamp: now(), ...app, contexts: { trace: { trace_id: 'd'.repeat(32), span_id: 'e'.repeat(16), op: 'ui.load', status: 'ok' } }, measurements: { app_start_cold: { value: 812, unit: 'millisecond' } }, spans: [{ trace_id: 'd'.repeat(32), span_id: 'f'.repeat(16), parent_span_id: 'e'.repeat(16), op: 'http.client', description: 'GET /cart', start_timestamp: now() - 0.5, timestamp: now(), status: 'internal_error' }] }]])
  const spans = await until(async () => { const r = (await c.get(`/traces/${'d'.repeat(32)}/spans`)).d; return r.length === 2 && r })
  ok('a transaction becomes a trace', spans?.[0].name === 'CartScreen' && spans[0].attrs['measure.app_start_cold'] === '812' && spans[1].status === 'error' && spans[1].kind === 'client' && spans[1].service === 'com.example.shop', spans)

  // ---- oturumlar
  const session = (sid, status, more = {}) => ['session', { sid, did: 'user-' + sid, init: status === 'ok', started: iso(-60e3), timestamp: iso(status === 'ok' ? -60e3 : 0), status, errors: 0, attrs: { release: app.release, environment: 'prod' }, ...more }]
  for (const x of ['s1', 's2', 's3', 's4']) await env([session(x, 'ok')])
  await env([session('s1', 'exited', { duration: 60 })]); await env([session('s2', 'crashed', { errors: 1 })])
  // Android'de çöken uygulama yeniden açılınca aynı oturumu bir de kapanmış olarak gönderir
  await env([session('s2', 'exited', { timestamp: iso(5e3), duration: 45 })])
  await env([['sessions', { attrs: { release: 'api@2.0' }, aggregates: [{ started: iso(-60e3), exited: 10, errored: 2, crashed: 1 }] }]])
  const health = (await c.get('/app-health?from=1h')).d, shop = health.apps.find((a) => a.service === 'com.example.shop'), api = health.apps.find((a) => a.service === 'api')
  ok('sessions are counted once', Number(shop?.sessions) === 4 && Number(shop.crashed) === 1 && Number(shop.users) === 4 && Number(shop.crashed_users) === 1, health)
  ok('server sessions come as totals', Number(api?.sessions) === 13 && Number(api.crashed) === 1 && health.versions.some((v) => v.version === '2.0') && health.series.length > 0, api)
  ok('user ids of sessions are not stored', (await sql(`SELECT count() FROM sentry.app_sessions WHERE user LIKE 'user-%'`)).trim() === '0')
  ok('one app can be asked for', (await c.get('/app-health?from=1h&service=api')).d.apps.length === 1)

  // ---- sentry-cli
  const cli = (path, method = 'GET', body, headers = {}) => fetch(`${s.base}/api/0${path}`, { method, headers: { authorization: 'Bearer test-ingest', ...headers }, body }).then(async (r) => ({ s: r.status, d: await r.json() }))
  const chunk = (b, name = sha(b)) => { const f = new FormData(); f.append('file_gzip', new Blob([gzipSync(b)]), name); return cli('/organizations/o/chunk-upload/', 'POST', f) }
  const opt = await cli('/organizations/o/chunk-upload/')
  ok('the upload address is on this server', opt.d.url === `${s.base}/api/0/organizations/o/chunk-upload/` && opt.d.accept.includes('artifact_bundles'), opt)
  ok('uploads need a key', (await fetch(`${s.base}/api/0/organizations/o/chunk-upload/`)).status === 401)
  const debug = '4879da7a-c1fa-5e8f-aead-9e5027c6a475'
  const pack = (debugId, map = MAP) => zip({ 'files/a.js': 'x', 'files/a.js.map': map, 'manifest.json': JSON.stringify({ files: { 'files/a.js': { type: 'minified_source', url: '~/main.jsbundle', headers: { ...(debugId && { 'debug-id': debugId }), sourcemap: 'main.jsbundle.map' } }, 'files/a.js.map': { type: 'source_map', url: '~/main.jsbundle.map', headers: debugId ? { 'debug-id': debugId } : {} } }, debug_id: debug }) })
  const assemble = (b, more = {}) => cli('/organizations/o/artifactbundle/assemble/', 'POST', JSON.stringify({ checksum: sha(b), chunks: [sha(b)], projects: ['com.example.shop'], ...more }))
  const b1 = pack(debug), ask = await assemble(b1)
  ok('missing parts are asked for', ask.d.state === 'not_found' && ask.d.missingChunks[0] === sha(b1), ask)
  ok('a wrong checksum is refused', (await chunk(b1, 'a'.repeat(40))).s === 400)
  await chunk(b1)
  const done = await assemble(b1)
  ok('the bundle is stored', done.d.state === 'ok', done)
  const read = async (where) => (await c.get(`/logs/${(await sql(`SELECT toString(id) FROM sentry.logs WHERE ${where} LIMIT 1`)).trim()}/stack`)).d
  ok('without a version name another build is not guessed', !(await read(`attrs['event_id'] = '${id}'`)).mapped)
  const debugMeta = { debug_meta: { images: [{ type: 'sourcemap', code_file: 'app:///main.jsbundle', debug_id: debug }] } }
  await env([['event', crash('8'.repeat(32), { ...debugMeta, release: 'com.example.shop@9.9' })]]); await s.rows(9)
  const st = await read(`attrs['event_id'] = '${'8'.repeat(32)}'`), hit = st.frames[st.hit]
  ok('the map is found by its build id', st.mapped && hit.file === 'src/cart.ts' && hit.line === 5 && hit.function === 'total', st)
  ok('the issue is grouped by the original place', (await sql(`SELECT source_file, source_line, source_function FROM sentry.logs WHERE attrs['event_id'] = '${'8'.repeat(32)}'`)).trim() === 'src/cart.ts\t5\ttotal')
  const b2 = pack('', MAP); await chunk(b2); await assemble(b2, { version: app.release, dist: '45' })
  ok('the map is found by the version name', (await read(`attrs['event_id'] = '${id}'`)).mapped)
  const bad = pack('', 'no map'); await chunk(bad)
  ok('a broken map is an error', (await assemble(bad, { version: 'x@1' })).d.state === 'error')
  ok('releases of the command line are answered', (await cli('/organizations/o/releases/', 'POST', JSON.stringify({ version: 'x@1', projects: ['shop'] }))).d.version === 'x@1' && (await cli('/organizations/o/releases/x@1/', 'PUT', '{}')).s === 200)

  // ---- Android
  const uuid = 'ec15bdae-22d8-5850-ab2e-aae42fbe5dcc', mapping = Buffer.from('# compiler: R8\ncom.example.Cart -> a.b:\n# {"id":"sourceFile","fileName":"Cart.kt"}\n    int size -> a\n    1:3:int total():42:44 -> a\n    4:4:void com.example.Prices.check(int):9:9 -> a\n    4:4:int total():50 -> a\ncom.example.CartException -> a.c:\n')
  const dif = (b, name, more = {}) => cli('/projects/o/shop/files/difs/assemble/', 'POST', JSON.stringify({ [sha(b)]: { name, chunks: [sha(b)], ...more } })).then((r) => r.d[sha(b)])
  await chunk(mapping)
  const pg = await dif(mapping, `/proguard/${uuid}.txt`)
  ok('a mapping file is stored', pg.state === 'ok' && pg.dif.uuid === uuid, pg)
  ok('the same file is not asked for again', (await dif(mapping, `/proguard/${uuid}.txt`)).state === 'ok')
  const java = (eid, line) => ({ event_id: eid, timestamp: now(), level: 'fatal', platform: 'java', release: app.release, debug_meta: { images: [{ type: 'proguard', uuid }] }, exception: { values: [{ type: 'c', module: 'a', value: 'empty', stacktrace: { frames: [{ module: 'android.os.Handler', function: 'run', filename: 'Handler.java', lineno: 5, in_app: false }, { module: 'a.b', function: 'a', filename: 'SourceFile', lineno: line, in_app: true }] } }] } })
  await env([['event', java('9'.repeat(32), 4)]]); await s.rows(10)
  const an = await read(`attrs['event_id'] = '${'9'.repeat(32)}'`)
  ok('Android names are read, inlined calls too', an.frames[0].text === 'com.example.CartException: empty' && an.frames[1].function === 'com.example.Prices.check' && an.frames[1].line === 9 && an.frames[2].function === 'com.example.Cart.total' && an.frames[2].file === 'com/example/Cart.kt' && an.frames[2].line === 50, an.frames)
  ok('the exception has its real name', (await sql(`SELECT exception_type FROM sentry.logs WHERE attrs['event_id'] = '${'9'.repeat(32)}'`)).trim() === 'com.example.CartException')

  // ---- iOS ve NDK: clang ile derlenmiş küçük bir kütüphane
  const native = JSON.parse(readFileSync(new URL('./symbols.json', import.meta.url)))
  for (const [i, x] of native.entries()) {
    const file = Buffer.from(x.file, 'base64'); await chunk(file)
    const r = await dif(file, x.name)
    ok(`${x.name}: stored`, r.state === 'ok' && r.dif.uuid === x.id, r)
    const eid = String(i).repeat(31) + 'a', base = 0x100000000n
    await env([['event', { event_id: eid, timestamp: now(), level: 'fatal', platform: 'native', release: app.release, debug_meta: { images: [{ type: x.kind, debug_id: x.id, code_file: '/app/' + x.name, image_addr: '0x100000000', image_size: 1 << 20 }] }, exception: { values: [{ type: 'SIGSEGV', value: 'Segfault', stacktrace: { frames: x.at.slice().reverse().map((a) => ({ instruction_addr: '0x' + (base + BigInt(a) ).toString(16), in_app: true })) } }] } }]])
    await s.rows(11 + i)
    const got = await read(`attrs['event_id'] = '${eid}'`), lines = got.frames.filter((f) => f.file).map((f) => `${f.function} ${f.file.split('/').pop()}:${f.line}`)
    ok(`${x.name}: functions and lines`, JSON.stringify(lines) === JSON.stringify(x.want), got.frames)
  }
  const files = (await c.get('/symbols')).d.files
  ok('stored symbols are listed and removed', files.length === 1 + native.length && (await c.del(`/symbols/${files[0].id}`)).s === 204 && (await c.get('/symbols')).d.files.length === native.length, files)
}
