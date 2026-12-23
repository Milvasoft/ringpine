// Syslog, Splunk HEC, Fluent forward, düz JSON ve Firehose: elle yazılmış iletiler ve gerçek bir Fluent Bit.
import dgram from 'node:dgram'
import { writeFileSync } from 'node:fs'
import net from 'node:net'
import { join } from 'node:path'
import { gzipSync } from 'node:zlib'
import { N, docker, server, sql, tmp, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const syslog = port + 1, forward = port + 2, FB = `${N}-ingest-fb`
  const s = await server('ingest', port, { SYSLOG_PORT: syslog, SYSLOG_PROJECT: 'shop', SYSLOG_TIMEZONE: process.platform === 'win32' ? 'Turkey Standard Time' : 'Europe/Istanbul', FORWARD_PORT: forward, FORWARD_KEY: 'test-ingest' }); opened.push(s)
  const c = s.client(); await c.login()
  await c.post('/projects', { id: 'shop', name: 'Shop' })
  const one = async (where) => { await s.rows(1, where); return JSON.parse((await sql(`SELECT level, project, service, env, host, message, exception, trace_id, attrs, toUnixTimestamp64Milli(ts) AS t FROM ingest.logs WHERE ${where} LIMIT 1 FORMAT JSONEachRow`)) || '{}') }
  const count = async (where) => Number(await sql(`SELECT count() FROM ingest.logs WHERE ${where}`))
  const post = async (path, body, headers = {}) => { const r = await fetch(s.base + path, { method: 'POST', body, headers }), t = await r.text(); let d; try { d = JSON.parse(t) } catch { d = t } return { s: r.status, d, h: r.headers } }
  const tcp = (to, ...parts) => new Promise((res, rej) => { const x = net.connect(to, '127.0.0.1', async () => { for (const p of parts) { x.write(p); await new Promise((r) => setTimeout(r, 30)) } x.end() }); x.on('close', res); x.on('error', rej); x.resume() })

  // ---- syslog
  const u = dgram.createSocket('udp4'), udp = (b) => new Promise((res) => u.send(b, syslog, '127.0.0.1', res)), now = new Date().toISOString()
  await udp(`<11>1 ${now} web-1 checkout 812 ID1 [order@32473 id="4412" password="hunter22"] udp refused`)
  const three = new Intl.DateTimeFormat('en-US', { timeZone: 'Europe/Istanbul', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' }).formatToParts(new Date()), part = (t) => three.find((x) => x.type === t).value
  await udp(`<28>${part('month')} ${part('day').padStart(2, ' ')} ${part('hour')}:${part('minute')}:${part('second')} box sshd[77]: old format`)
  u.close()
  const a = await one("message = 'udp refused'"), b = await one("message = 'old format'")
  ok('syslog: rfc 5424 over udp', a.level === 'error' && a.service === 'checkout' && a.host === 'web-1' && a.project === 'shop' && a.attrs['order.id'] === '4412' && a.attrs.pid === '812' && Number(a.t) === Date.parse(now), a)
  ok('syslog: secrets are masked', a.attrs['order.password']?.startsWith('<secret:'), a.attrs)
  ok('syslog: rfc 3164 in the configured zone', b.level === 'warn' && b.service === 'sshd' && b.host === 'box' && Math.abs(Number(b.t) - Date.now()) < 120e3, b)
  const framed = (m) => `${Buffer.byteLength(m)} ${m}`
  await tcp(syslog, framed('<14>1 - h app - - - tcp counted ç') + framed('<14>1 - h app - - - tcp two\nlines').slice(0, 20), framed('<14>1 - h app - - - tcp two\nlines').slice(20), '<14>1 - h app - - - tcp newline\n<14>1 - h app - - - tcp last')
  ok('syslog: both tcp framings', await s.rows(4, "message LIKE 'tcp %'") && (await count("message = 'tcp counted ç'")) === 1 && (await count("message = 'tcp two\\nlines'")) === 1, await sql("SELECT message FROM ingest.logs WHERE message LIKE 'tcp%'"))

  // ---- Splunk HEC
  const S = { authorization: 'Splunk test-ingest' }, hec = '/services/collector'
  const health = await fetch(s.base + hec + '/health')
  ok('hec: health', health.status === 200 && (await health.json()).code === 17 && (await fetch(s.base + hec + '/event/1.0', { method: 'OPTIONS' })).status === 200)
  const no = await post(hec, '{"event":"x"}'), wrong = await post(hec, '{"event":"x"}', { authorization: 'Splunk nope' })
  ok('hec: key is required', no.s === 401 && no.d.code === 2 && wrong.s === 403 && wrong.d.code === 4, [no, wrong])
  const e1 = await post(hec + '/event', gzipSync(`{"time":${Date.now() / 1000 - 60},"host":"h1","source":"/var/log/pay.log","event":"ERROR hec text"}{"event":{"message":"hec object","level":"warn","user":7},"fields":{"service":"pay"}}`), { ...S, 'content-encoding': 'gzip' })
  ok('hec: accepted', e1.s === 200 && e1.d.code === 0 && e1.d.text === 'Success' && !('ackId' in e1.d), e1)
  const h1 = await one("message = 'ERROR hec text'"), h2 = await one("message = 'hec object'")
  ok('hec: fields', h1.level === 'error' && h1.host === 'h1' && h1.service === 'pay.log' && Date.now() - Number(h1.t) > 50e3 && h2.level === 'warn' && h2.service === 'pay' && h2.attrs.user === '7', [h1, h2])
  const partial = await post(hec, '{"event":"hec before"}{"time":1}', S), empty = await post(hec, '', S)
  ok('hec: error codes', partial.s === 400 && partial.d.code === 12 && partial.d['invalid-event-number'] === 1 && empty.s === 400 && empty.d.code === 5 && !!(await s.rows(1, "message = 'hec before'")), [partial, empty])
  const acked = await post(hec + '/raw?source=nginx&host=h2', 'hec raw 1\nhec raw 2\n', { ...S, 'x-splunk-request-channel': 'c1' })
  const acks = await post(hec + '/ack?channel=c1', JSON.stringify({ acks: [acked.d.ackId] }), S)
  ok('hec: raw lines and acknowledgement', acked.s === 200 && acks.d.acks?.[acked.d.ackId] === true && !!(await s.rows(2, "message LIKE 'hec raw _' AND service = 'nginx' AND host = 'h2'")), [acked, acks])
  const small = (await c.post('/keys', { name: 'small', scope: 'ingest', project: 'default', perMinute: 1 })).d.secret
  await post(hec, '{"event":"hec quota"}', { authorization: 'Splunk ' + small })
  const over = await post(hec, '{"event":"hec quota"}', { authorization: 'Splunk ' + small })
  ok('hec: a reached limit asks to wait', over.s === 503 && over.d.code === 9 && Number(over.h.get('retry-after')) > 0, over)

  // ---- düz JSON
  const K = { 'x-api-key': 'test-ingest', 'content-type': 'application/json' }
  const j = await post('/ingest/json', JSON.stringify([{ ts: Date.now(), severity: 'ERROR', msg: 'json array', serviceName: 'jobs', traceId: 'abc1', card: { last: 4 } }, { action: 'login', authorization: 'topsecret1' }]), K)
  const j1 = await one("message = 'json array'"), j2 = await one("message LIKE 'action=login%'")
  ok('json: array', j.s === 200 && j.d.accepted === 2 && j1.level === 'error' && j1.service === 'jobs' && j1.trace_id === 'abc1' && j1.attrs['card.last'] === '4', [j, j1])
  ok('json: a line without a message shows its fields, not its secrets', j2.message === 'action=login' && !JSON.stringify(j2).includes('topsecret1'), j2)
  ok('json: ndjson, single object, errors', (await post('/ingest/json', '{"msg":"json nd"}\n{"msg":"json nd"}\n', K)).d.accepted === 2 && (await post('/ingest/json', '{"msg":"json one"}', K)).d.accepted === 1 && (await post('/ingest/json', '{bad', K)).s === 400 && (await post('/ingest/json', '{"msg":"x"}')).s === 401)

  // ---- Firehose
  const cw = { messageType: 'DATA_MESSAGE', owner: '1', logGroup: '/aws/lambda/resize', logStream: 'x', subscriptionFilters: [], logEvents: [{ id: '1', timestamp: Date.now(), message: 'ERROR firehose line\n' }] }
  const fire = (id, key = 'test-ingest') => post('/firehose', gzipSync(JSON.stringify({ requestId: id, timestamp: Date.now(), records: [{ data: gzipSync(JSON.stringify(cw)).toString('base64') }] })), { 'content-type': 'application/json', 'content-encoding': 'gzip', 'x-amz-firehose-request-id': id, 'x-amz-firehose-access-key': key, 'x-amz-firehose-common-attributes': '{"commonAttributes":{"env":"prod"}}' })
  const f1 = await fire('req-1'), f2 = await fire('req-1'), f3 = await fire('req-2', 'nope'), fl = await one("message = 'ERROR firehose line'")
  ok('firehose: reply', f1.s === 200 && f1.d.requestId === 'req-1' && f1.d.timestamp > 0 && f1.h.get('content-type') === 'application/json' && f3.s === 401 && !!f3.d.errorMessage, [f1, f3])
  ok('firehose: cloudwatch fields', fl.level === 'error' && fl.service === 'resize' && fl.env === 'prod' && fl.attrs['aws.log_group'] === '/aws/lambda/resize', fl)
  ok('firehose: a repeated request is stored once', f2.s === 200 && (await count("message = 'ERROR firehose line'")) === 1, f2)

  // ---- Bağlan sayfasının bilgisi ve yanlış anahtar
  const inputs = (await c.get('/inputs')).d
  ok('ports are shown to signed-in people only', inputs.syslog === syslog && inputs.forward === forward && inputs.forwardKey === true && (await fetch(s.base + '/api/inputs')).status === 401, inputs)

  // ---- gerçek toplayıcı: dört yoldan aynı satır; yanlış anahtarlı beşinci yol yazamaz
  const conf = join(tmp, 'ingest-fluent-bit.yaml'), out = (name, more) => ({ name, match: 'app', host: 'host.docker.internal', port, ...more })
  writeFileSync(conf, JSON.stringify({
    service: { flush: 1, log_level: 'warn' },
    pipeline: {
      inputs: [{ name: 'dummy', tag: 'app', samples: 1, dummy: JSON.stringify({ message: 'WARN from fluent bit', app: 'fb' }) }],
      outputs: [
        out('forward', { port: forward, shared_key: 'test-ingest', self_hostname: 'fb', require_ack_response: 'on', compress: 'gzip', alias: 'good' }),
        out('forward', { port: forward, shared_key: 'wrong', self_hostname: 'fb', require_ack_response: 'on', alias: 'wrong', retry_limit: 1 }),
        out('splunk', { splunk_token: 'test-ingest', splunk_send_raw: 'off' }),
        out('http', { uri: '/ingest/json', format: 'json', header: ['X-Api-Key test-ingest'] }),
        out('syslog', { port: syslog, mode: 'tcp', syslog_format: 'rfc5424', syslog_message_key: 'message', syslog_appname_key: 'app' }),
      ],
    },
  }))
  try {
    docker('run', '-d', '--name', FB, '--add-host', 'host.docker.internal:host-gateway', '-v', `${conf}:/fluent-bit/etc/c.yaml:ro`, 'fluent/fluent-bit:4.2.0', '-c', '/fluent-bit/etc/c.yaml')
    const got = await until(async () => { const n = await count("message = 'WARN from fluent bit' AND service = 'fb'"); return n >= 4 && n }, 30e3)
    ok('fluent bit: forward, splunk, http, syslog', got === 4, [await sql("SELECT service, host, level, message, attrs FROM ingest.logs WHERE message LIKE '%fluent bit%' FORMAT JSONEachRow"), docker('logs', FB)])
    const sys = await until(async () => { const x = (await c.get('/system')).d.ingest; return x.rejectedAuth >= 5 && x })
    ok('refused senders are counted', !!sys && sys.rejectedBad >= 2, (await c.get('/system')).d.ingest)
  } finally { try { docker('rm', '-fv', FB) } catch { /* açılmamış olabilir */ } }
}
