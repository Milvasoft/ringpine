// Elasticsearch, Loki, GELF ve iz verisi: elle yazılmış gövdeler ve gerçek bir toplayıcı (Fluent Bit).
import dgram from 'node:dgram'
import { writeFileSync } from 'node:fs'
import net from 'node:net'
import { join } from 'node:path'
import { gzipSync } from 'node:zlib'
import { N, docker, server, sql, tmp, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const gelf = port + 1
  const s = await server('formats', port, { GELF_PORT: gelf, GELF_PROJECT: 'shop' }); opened.push(s)
  const c = s.client(); await c.login()
  await c.post('/projects', { id: 'shop', name: 'Shop' })
  const H = { 'x-api-key': 'test-ingest' }, one = async (where) => { await s.rows(1, where); return JSON.parse((await sql(`SELECT level, project, service, env, host, message, exception, exception_type, trace_id, attrs, toString(ts) AS t FROM formats.logs WHERE ${where} LIMIT 1 FORMAT JSONEachRow`)) || '{}') }
  const raw = (path, body, headers = {}, method = 'POST') => fetch(s.base + path, { method, body, headers: { ...H, ...headers } })

  // ---- Elasticsearch
  const basic = { authorization: 'Basic ' + Buffer.from('elastic:test-ingest').toString('base64') }, api = { authorization: 'ApiKey ' + Buffer.from('id:test-ingest').toString('base64') }
  const info = await fetch(s.base + '/elastic', { headers: basic })
  ok('elastic: version', info.headers.get('x-elastic-product') === 'Elasticsearch' && (await info.json()).version.number.startsWith('8.'))
  ok('elastic: key is required', (await fetch(s.base + '/elastic/')).status === 401 && (await fetch(s.base + '/elastic/_bulk', { method: 'POST', body: '{}' })).status === 401)
  ok('elastic: api key', (await fetch(s.base + '/elastic/_license', { headers: api })).status === 200)
  ok('elastic: setup requests pass', (await raw('/elastic/_index_template/filebeat', '{}', {}, 'PUT')).status === 200 && (await fetch(s.base + '/elastic/', { method: 'HEAD', headers: H })).status === 200)
  const t = new Date(Date.now() - 60000).toISOString()
  const bulk = (rows) => rows.map((r) => JSON.stringify(r)).join('\n') + '\n'
  const r = await (await raw('/elastic/logs-app/_bulk', bulk([
    { create: { _index: 'filebeat' } }, { '@timestamp': t, message: 'payment failed', log: { level: 'error', logger: 'pay' }, service: { name: 'pay', environment: 'prod', version: '1.2' }, host: { name: 'h1' }, error: { type: 'IOException', stack_trace: 'IOException: x\n  at A.b(A.java:12)' }, trace: { id: 'abc123' } },
    { index: {} }, { '@timestamp': 'not a date', message: 'broken' },
    { index: {} }, { '@timestamp': t, message: '2026-01-01 10:00:00 WARN slow query', kubernetes: { namespace_name: 'staging', container_name: 'db', labels: { app: 'orders' } } },
    { create: {} }, { '@timestamp': t, message: JSON.stringify({ level: 'error', msg: 'inner json line', user: 7 }), container: { name: '/checkout' } },
    { delete: { _id: '1' } },
  ]), { 'content-type': 'application/x-ndjson' })).json()
  ok('elastic: one bad row does not drop the others', r.errors === true && r.items.length === 5 && r.items.map((x) => Object.values(x)[0].status).join() === '201,400,201,201,400', r)
  const pay = await one("message = 'payment failed'")
  ok('elastic: ECS fields', pay.level === 'error' && pay.service === 'pay' && pay.env === 'prod' && pay.host === 'h1' && pay.exception_type === 'IOException' && pay.trace_id === 'abc123' && pay.exception.includes('A.java:12'), pay)
  const k8s = await one("message LIKE '%slow query'")
  ok('elastic: level from the text, service from the label', k8s.level === 'warn' && k8s.service === 'orders' && k8s.env === 'staging', k8s)
  const inner = await one("message = 'inner json line'")
  ok('elastic: JSON inside the line is opened', inner.level === 'error' && inner.service === 'checkout' && inner.attrs.user === '7', inner)
  ok('elastic: gzip', (await raw('/elastic/_bulk', gzipSync(bulk([{ create: {} }, { message: 'zipped' }])), { 'content-encoding': 'gzip' })).status === 200 && (await one("message = 'zipped'")).level === 'info')
  ok('elastic: invalid action', (await raw('/elastic/_bulk', '{"foo":{}}\n{}\n')).status === 400)

  // ---- Loki
  const ns = String(BigInt(Date.now() - 30000) * 1000000n)
  ok('loki: json', (await raw('/loki/api/v1/push', JSON.stringify({ streams: [{ stream: { app: 'web', env: 'prod', level: 'warning' }, values: [[ns, 'from loki'], [ns, 'GET /x', { trace_id: 'ffee', status: '200' }]] }] }), { 'content-type': 'application/json' })).status === 204)
  const lk = await one("message = 'from loki'"), l2 = await one("message = 'GET /x'")
  ok('loki: labels and metadata', lk.level === 'warn' && lk.service === 'web' && lk.env === 'prod' && l2.trace_id === 'ffee' && l2.attrs.status === '200', [lk, l2])
  // protobuf: PushRequest{streams{labels, entries{timestamp{seconds}, line}}} ve sıkıştırmasız tek parçalı snappy
  const varint = (n) => { const b = []; while (n > 127) { b.push((n & 127) | 128); n = Math.floor(n / 128) } b.push(n); return Buffer.from(b) }
  const f = (n, b) => Buffer.concat([varint((n << 3) | 2), varint(b.length), b]), num = (n, v) => Buffer.concat([varint(n << 3), varint(v)])
  const pb = f(1, Buffer.concat([f(1, Buffer.from('{job="cron", q="a\\"b"}')), f(2, Buffer.concat([f(1, num(1, Math.floor(Date.now() / 1000))), f(2, Buffer.from('ERROR from protobuf'))]))]))
  const snappy = Buffer.concat([varint(pb.length), Buffer.from([60 << 2, pb.length - 1]), pb])
  ok('loki: protobuf', (await raw('/loki/api/v1/push', snappy, { 'content-type': 'application/x-protobuf' })).status === 204)
  const lp = await one("message = 'ERROR from protobuf'")
  ok('loki: protobuf fields', lp.level === 'error' && lp.service === 'cron' && lp.attrs.q === 'a"b', lp)
  ok('loki: broken body', (await raw('/loki/api/v1/push', Buffer.from([200, 1, 5]), { 'content-type': 'application/x-protobuf' })).status === 400)

  // ---- GELF
  const g = (o) => Buffer.from(JSON.stringify({ version: '1.1', host: 'box', timestamp: Date.now() / 1000, ...o }))
  ok('gelf: http', (await raw('/gelf', g({ short_message: 'gelf http', level: 3, _service: 'mail', _user_id: 5 }))).status === 202)
  const gh = await one("message = 'gelf http'")
  ok('gelf: fields', gh.level === 'error' && gh.service === 'mail' && gh.host === 'box' && gh.attrs.user_id === '5' && gh.project === '', gh)
  const u = dgram.createSocket('udp4'), udp = (b) => new Promise((res) => u.send(b, gelf, '127.0.0.1', res))
  await udp(gzipSync(g({ short_message: 'gelf udp', level: 4, _container_name: 'nginx' })))
  const big = g({ short_message: 'gelf chunked', _blob: 'x'.repeat(3000), _tag: 'chunky' }), id = Buffer.from('12345678')
  for (const i of [1, 0]) await udp(Buffer.concat([Buffer.from([0x1e, 0x0f]), id, Buffer.from([i, 2]), big.subarray(i * 1600, i ? big.length : 1600)]))
  await udp(Buffer.from('garbage'))
  u.close()
  const gu = await one("message = 'gelf udp'"), gc = await one("message = 'gelf chunked'")
  ok('gelf: udp, gzip, project', gu.level === 'warn' && gu.service === 'nginx' && gu.project === 'shop', gu)
  ok('gelf: chunks out of order', gc.service === 'chunky' && gc.attrs.blob?.length === 3000, gc.service)
  await new Promise((res) => { const x = net.connect(gelf, '127.0.0.1', () => { x.write(Buffer.concat([g({ short_message: 'tcp 1' }), Buffer.from([0]), g({ short_message: 'tcp 2' })])); x.end(); x.on('close', res); x.resume() }) })
  ok('gelf: tcp', !!(await s.rows(2, "message LIKE 'tcp _'")))

  // ---- iz verisi
  const at = (ms) => String(BigInt(Date.now() - 5000 + ms) * 1000000n), T = '0af7651916cd43dd8448eb211c80319c'
  const span = (id, parent, name, a, b, more = {}) => ({ traceId: T, spanId: id.repeat(8), ...(parent && { parentSpanId: parent.repeat(8) }), name, kind: 1, startTimeUnixNano: at(a), endTimeUnixNano: at(b), ...more })
  const send = (service, spans, h = {}) => raw('/v1/traces', JSON.stringify({ resourceSpans: [{ resource: { attributes: [{ key: 'service.name', value: { stringValue: service } }] }, scopeSpans: [{ spans }] }] }), { 'content-type': 'application/json', ...h })
  ok('traces: accepted', (await send('web', [span('a1', '', 'GET /cart', 0, 400, { kind: 2, attributes: [{ key: 'http.route', value: { stringValue: '/cart' } }, { key: 'user', value: { stringValue: 'ann@example.com' } }] }), span('a2', 'a1', 'render', 300, 390)])).status === 200
    && (await send('db', [span('b1', 'a1', 'SELECT cart', 10, 290, { kind: 3, status: { code: 2, message: 'timeout' }, events: [{ timeUnixNano: at(280), name: 'exception', attributes: [{ key: 'exception.type', value: { stringValue: 'Timeout' } }] }] })])).status === 200)
  await s.send([{ '@mt': 'cart opened', '@tr': T, service: 'web' }]); await s.rows(1, "message = 'cart opened'")
  const list = await until(async () => { const d = (await c.get('/traces?from=1h')).d; return d.length && Number(d[0].spans) === 3 && d })
  ok('traces: list', list && list.length === 1 && list[0].name === 'GET /cart' && Number(list[0].errors) === 1 && Math.round(list[0].duration_ms) === 400 && [...list[0].services].sort().join() === 'db,web', list)
  ok('traces: filters', (await c.get('/traces?from=1h&minMs=500')).d.length === 0 && (await c.get('/traces?from=1h&operation=GET%20%2Fcart&service=web&query=%2Fcart&sort=slow')).d.length === 1 && (await c.get('/traces?from=1h&query=' + T)).d.length === 1 && (await c.get('/traces?from=1h&errors=true')).d.length === 0)
  const spans = (await c.get(`/traces/${T}/spans`)).d
  ok('traces: steps', spans.length === 3 && spans[0].parent_id === '' && spans.find((x) => x.service === 'db').status_message === 'timeout' && JSON.parse(spans.find((x) => x.service === 'db').events)[0].name === 'exception', spans)
  ok('traces: personal data is masked', !JSON.stringify(spans).includes('ann@example.com'), spans[0].attrs)
  ok('traces: operations', (await c.get('/operations?from=1h')).d.some((x) => x.name === 'GET /cart' && Number(x.count) === 1))
  const agent = s.client((await c.post('/keys', { name: 'agent', scope: 'read' })).d.secret), mcp = await agent.mcp('get_trace', { trace_id: T }), text = JSON.stringify(mcp)
  ok('traces: agent sees the tree', text.includes('GET /cart') && text.includes('ERROR timeout') && text.includes('cart opened'), text)
  const lim = (await c.post('/roles', { name: 'Shop only', permissions: ['logs.read'], limits: [{ project: 'shop', services: [] }] })).d.id
  await c.post('/users', { userName: 'shop1', name: 'shop1', roles: [lim], password: 'temp-password-1' })
  const x = s.client(); await x.login('shop1', 'temp-password-1'); await x.post('/me/password', { current: 'temp-password-1', password: 'user-password-1' })
  ok('traces: limited to the role', (await x.get('/traces?from=1h')).d.length === 0 && (await x.get(`/traces/${T}/spans`)).d.length === 0 && (await x.get('/operations?from=1h')).d.length === 0, (await x.get('/traces?from=1h')))
  ok('traces: broken body', (await raw('/v1/traces', '{"resourceSpans":[{"scopeSpans":[{"spans":[{"name":"x"}]}]}]}', { 'content-type': 'application/json' })).status === 400)

  // ---- gerçek toplayıcı
  const conf = join(tmp, 'fluent-bit.yaml')
  const out = (name, more) => ({ name, match: '*', host: 'host.docker.internal', port, ...more })
  writeFileSync(conf, JSON.stringify({
    service: { flush: 1, log_level: 'warn' },
    pipeline: {
      inputs: [{ name: 'dummy', tag: 'app', samples: 1, dummy: JSON.stringify({ message: 'ERROR from fluent bit', container_name: 'fb' }) }],
      outputs: [
        out('es', { path: '/elastic', http_user: 'x', http_passwd: 'test-ingest', suppress_type_name: 'on', alias: 'es', trace_error: 'on' }),
        out('loki', { labels: 'job=fbloki', http_user: 'x', http_passwd: 'test-ingest', alias: 'loki' }),
        out('gelf', { port: gelf, mode: 'tcp', gelf_short_message_key: 'message', gelf_host_key: 'container_name' }),
        out('opentelemetry', { logs_uri: '/v1/logs', logs_body_key: 'message', header: ['x-api-key test-ingest'] }),
      ],
    },
  }))
  docker('run', '-d', '--name', `${N}-fb`, '--add-host', 'host.docker.internal:host-gateway', '-v', `${conf}:/fluent-bit/etc/c.yaml:ro`, 'fluent/fluent-bit:4.2.0', '-c', '/fluent-bit/etc/c.yaml')
  const got = await until(async () => { const n = Number(await sql("SELECT count() FROM formats.logs WHERE message = 'ERROR from fluent bit'")); return n >= 4 && n }, 25e3)
  ok('fluent bit: elastic, loki, gelf, otlp', got === 4, [await sql("SELECT service, host, level, message, attrs FROM formats.logs WHERE message LIKE '%fluent bit%' FORMAT JSONEachRow"), docker('logs', `${N}-fb`)])
  const sys = (await c.get('/system')).d
  ok('rejected rows are counted', sys.ingest.rejectedBad >= 4 && sys.ingest.spans === 3, sys.ingest)
}
