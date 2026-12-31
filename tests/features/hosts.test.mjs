// Sunucular: ajanın ölçümleri, liste, grafikler, loglardan makineye geçiş, uyarılar, rol sınırı.
import { server, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('hosts', port); opened.push(s)
  const c = s.client(); await c.login()
  const attrs = (o) => Object.entries(o).map(([key, v]) => ({ key, value: { stringValue: String(v) } }))
  const now = Date.now(), at = (minutes) => String(BigInt(now + minutes * 60_000) * 1_000_000n)
  const gauge = (name, value, o = {}, m = 0) => ({ name, gauge: { dataPoints: [{ asDouble: value, timeUnixNano: at(m), attributes: attrs(o) }] } })
  const counter = (name, value, o = {}, m = 0) => ({ name, sum: { isMonotonic: true, aggregationTemporality: 2, dataPoints: [{ asInt: String(value), timeUnixNano: at(m), attributes: attrs(o) }] } })
  const metrics = async (resource, list, key = 'test-ingest') => (await fetch(s.base + '/v1/metrics', { method: 'POST', headers: { 'x-api-key': key, 'content-type': 'application/json' }, body: JSON.stringify({ resourceMetrics: [{ resource: { attributes: attrs(resource) }, scopeMetrics: [{ metrics: list }] }] }) })).status
  const machine = (name) => ({ 'service.name': 'host', 'host.name': name, 'host.arch': 'amd64', 'os.type': 'linux', 'os.description': 'Debian GNU/Linux 13', 'ringpine.agent.version': '1.0.0' })
  const box = { 'service.name': 'shop-api', 'host.name': 'web-1', 'container.name': 'shop-api-1', 'container.id': 'abcdef123456', 'container.image.name': 'shop/api:2', 'ringpine.agent.version': '1.0.0' }
  const disk = (used) => [gauge('system.filesystem.utilization', used, { mountpoint: '/', device: '/dev/sda1' }), gauge('system.filesystem.usage', used * 1000, { mountpoint: '/', device: '/dev/sda1', state: 'used' }), gauge('system.filesystem.usage', (1 - used) * 1000, { mountpoint: '/', device: '/dev/sda1', state: 'free' })]
  const alive = (name) => { const g = gauge('system.uptime', 7200); g.gauge.dataPoints[0].timeUnixNano = String(BigInt(Date.now()) * 1_000_000n); return metrics(machine(name), [g]) } // "açık" için ölçüm taze olmalı

  ok('empty at first', (await c.get('/hosts')).d.length === 0)
  // Ağ sayacı dakikada 6 MB artar; son dakikada kart sıfırlanmıştır
  const net = [[-3, 6e6], [-2, 12e6], [-1, 18e6], [0, 6e6]].flatMap(([m, v]) => [counter('system.network.io', v, { device: 'eth0', direction: 'receive' }, m), counter('system.network.io', v * 9, { device: 'veth1a2b', direction: 'receive' }, m)])
  ok('machine accepted', (await metrics(machine('web-1'), [...net, ...[-2, -1, 0].map((m) => gauge('system.cpu.utilization', 0.25, {}, m)), gauge('system.cpu.logical.count', 4), gauge('system.cpu.load_average.1m', 1.5), gauge('system.memory.utilization', 0.5), gauge('system.memory.usage', 4000, { state: 'used' }), gauge('system.memory.limit', 8000), gauge('hw.temperature', 61, { name: 'cpu' }), gauge('system.uptime', 7200), ...disk(0.97)])) === 200)
  ok('container accepted', (await metrics(box, [gauge('container.cpu.utilization', 1.5), gauge('container.memory.usage', 300), gauge('container.memory.limit', 400), gauge('container.restarts', 0, {}, -1), gauge('container.restarts', 1), gauge('container.state', 1, { state: 'running', health: 'healthy' })])) === 200)

  // ---- liste
  const near = (v, x, d = 0.02) => Math.abs(v - x) <= Math.abs(x) * d
  const host = await until(async () => { const h = (await c.get('/hosts')).d.find((x) => x.name === 'web-1'); return h?.containers === 1 && h.receive && h.disks.length && h })
  ok('list: state and values', host && host.up && near(host.cpu, 0.25) && near(host.memory, 0.5) && host.cores === 4 && host.load === 1.5 && host.temperature === 61 && host.uptime === 7200, host)
  ok('list: fullest disk', host && host.disks[0].item === '/' && near(host.disks[0].used, 0.97), host?.disks)
  ok('list: speed after a reset, without virtual cards', host && near(host.receive, 1e5), host?.receive)
  ok('list: facts of the machine', host && host.agent === '1.0.0' && host.os.startsWith('Debian') && host.arch === 'amd64', host)
  ok('a machine name with a dot opens after a refresh', (await fetch(s.base + '/hosts/web-1.example.com')).headers.get('content-type')?.startsWith('text/html'))
  ok('the page is asked for again on every visit', (await Promise.all(['/', '/index.html', '/logs', '/hosts/web-1.example.com'].map((p) => fetch(s.base + p)))).every((r) => r.status === 200 && r.headers.get('cache-control') === 'no-cache'))
  // CI'da arayüz derlenmeden denenir, sayfada dosya olmayabilir
  const file = (await (await fetch(s.base + '/')).text()).match(/\/assets\/[^"]+\.js/)?.[0]
  if (file) ok('its files are kept, a missing one is not', (await fetch(s.base + file)).headers.get('cache-control')?.includes('immutable') && !(await fetch(s.base + '/assets/gone.js')).ok)
  ok('one machine', (await c.get('/hosts/one?host=web-1')).d.name === 'web-1' && (await c.get('/hosts/one?host=nope')).s === 404)
  const boxes = (await c.get('/hosts/containers?host=web-1')).d
  ok('containers', boxes.length === 1 && boxes[0].name === 'shop-api-1' && boxes[0].service === 'shop-api' && boxes[0].image === 'shop/api:2' && boxes[0].state === 'running' && boxes[0].health === 'healthy' && near(boxes[0].cpu, 1.5) && boxes[0].memoryLimit === 400 && boxes[0].restarts === 1, boxes)

  // ---- grafikler
  const series = (await c.get('/hosts/series?host=web-1&from=1h')).d, line = (d, m, item = '', part = '') => d.series?.find((x) => x.metric === m && x.item === item && x.part === part)?.points ?? []
  const speed = line(series, 'system.network.io', 'eth0', 'receive').map((p) => p[1]).filter((v) => v !== null)
  ok('chart: speed per second, never negative', series.step === 60 && speed.length === 3 && speed.every((v) => near(v, 1e5)), line(series, 'system.network.io', 'eth0', 'receive'))
  ok('chart: gauges', near(line(series, 'system.cpu.utilization').at(-1)?.[1], 0.25) && near(line(series, 'system.filesystem.utilization', '/').at(-1)?.[1], 0.97) && !series.series.some((x) => x.item === 'veth1a2b'), series.series?.map((x) => [x.metric, x.item, x.part]))
  const week = await c.get('/hosts/series?host=web-1&from=7d')
  ok('chart: long range uses ten-minute averages', week.s === 200 && week.d.step >= 600 && near(line(week.d, 'system.cpu.utilization').at(-1)?.[1], 0.25), week.d.step)
  const inner = (await c.get('/hosts/series?host=web-1&container=shop-api-1&from=1h')).d
  ok('chart: container', near(line(inner, 'container.memory.usage').at(-1)?.[1], 300) && !inner.series.some((x) => x.metric.startsWith('system.')), inner.series?.map((x) => x.metric))

  // ---- loglardan makineye
  await s.send([{ '@mt': 'Write failed', '@l': 'Error', service: 'shop-api', 'host.name': 'web-1' }, { '@mt': 'Inside', service: 'shop-api', 'host.name': 'abcdef123456' }]); await s.rows(2)
  const services = (await c.get('/hosts/services?host=web-1&from=1h')).d
  ok('services with logs from here, also from its container', services.length === 1 && services[0].service === 'shop-api' && Number(services[0].lines) === 2 && Number(services[0].errors) === 1, services)
  const moment = encodeURIComponent(new Date(now).toISOString())
  const odd = (await c.get(`/hosts/at?host=web-1&at=${moment}`)).d, kinds = odd[0]?.items.map((x) => x.kind) ?? []
  ok('unusual state at that moment', odd.length === 1 && kinds.includes('disk') && kinds.includes('container_restarted') && !kinds.includes('cpu'), odd)
  ok('found by the container id too', (await c.get(`/hosts/at?host=abcdef123456&at=${moment}`)).d[0]?.host === 'web-1')
  ok('nothing for an unknown machine', (await c.get(`/hosts/at?host=other&at=${moment}`)).d.length === 0)
  const packet = (await c.get('/incident?from=1h')).d.text
  ok('incident packet names the full disk', packet.includes('web-1: disk / 97% full'), packet)

  // ---- uyarılar
  const rule = (name, what, more = {}) => c.post('/rules', { name, kind: 'host', enabled: true, query: '', service: '', env: '', threshold: 0, minutes: 1, channels: [], host: { what, hosts: [] }, ...more })
  const notice = (name, status, ms = 40e3) => until(async () => (await c.get('/notices')).d.find((n) => n.data.rule === name && n.status === status), ms)
  ok('rule: wrong input', (await rule('x', 'nothing')).d.error === 'host_what' && (await rule('x', 'disk', { threshold: 100 })).d.error === 'host_percent' && (await rule('x', 'down', { minutes: 0 })).d.error === 'host_minutes')
  const seen = (await c.post('/rules/preview', { kind: 'host', enabled: true, threshold: 90, minutes: 1, host: { what: 'disk' } })).d
  ok('rule: preview', seen.total === 1 && seen.bad.join() === 'web-1' && near(seen.max, 97), seen)
  // Kapalı uyarısı sunucu yeni başladığında iki dakika bekler; en sonda bakılır
  await alive('db-1'); await rule('Down', 'down', { host: { what: 'down', hosts: ['db-1'] } })
  ok('rule: disk', (await rule('Disk', 'disk', { threshold: 90 })).s === 201)
  const full = await notice('Disk', 'firing')
  ok('alert: full disk', full && full.data.host === 'web-1' && full.data.detail === '/' && near(full.data.count, 97), full)
  await rule('Boxes', 'container')
  const again = await notice('Boxes', 'firing')
  ok('alert: container restarted', again && again.data.detail === 'shop-api-1' && again.data.agg === 'restarting', again)
  await metrics(machine('web-2'), [gauge('system.uptime', 60), ...disk(0.95)])
  ok('alert: the second machine has its own', !!(await until(async () => (await c.get('/notices')).d.find((n) => n.data.rule === 'Disk' && n.status === 'firing' && n.data.host === 'web-2'))))
  await metrics(machine('web-1'), [gauge('system.uptime', 7260, {}, 1), ...disk(0.4).map((m) => { m.gauge.dataPoints[0].timeUnixNano = at(1); return m })])
  const over = await notice('Disk', 'resolved')
  ok('alert: closes when there is space', over && over.data.host === 'web-1', over)
  const fired = (await c.get('/notices')).d.filter((n) => n.data.rule === 'Disk')
  ok('alert: told once per machine', fired.filter((n) => n.status === 'firing').length === 2 && fired.filter((n) => n.status === 'resolved').length === 1, fired.map((n) => [n.status, n.data.host]))

  // ---- rol sınırı
  const role = (await c.post('/roles', { name: 'Web only', permissions: ['logs.read'], limits: [{ project: 'default', services: ['web'] }] })).d.id
  await c.post('/users', { userName: 'web1', name: 'web1', roles: [role], password: 'temp-password-1' })
  const w = s.client(); await w.login('web1', 'temp-password-1'); await w.post('/me/password', { current: 'temp-password-1', password: 'user-password-1' })
  ok('limited role sees no machine', (await w.get('/hosts')).d.length === 0 && (await w.get('/hosts/one?host=web-1')).s === 404 && (await w.get('/hosts/containers?host=web-1')).d.length === 0 && (await w.get('/hosts/series?host=web-1&from=1h')).d.series.length === 0 && (await w.get(`/hosts/at?host=web-1&at=${moment}`)).d.length === 0)
  ok('limited role cannot remove', (await w.del('/hosts?host=web-1')).s === 403)

  // ---- kapandı, kaldırıldı, geri geldi
  await alive('web-1')
  ok('a machine that reports stays in the list', (await c.del('/hosts?host=web-1')).d.error === 'host_up')
  const down = await notice('Down', 'firing', 240e3)
  ok('alert: server down', down && down.data.host === 'db-1' && down.data.metric === 'down', down)
  const gone = (await c.get('/hosts')).d.find((h) => h.name === 'db-1')
  ok('list: down', gone && !gone.up, gone)
  await alive('db-1')
  ok('alert: server up again', !!(await notice('Down', 'resolved')))
  await sql(`INSERT INTO ${s.db}.host_now SELECT '', 'host', 'old-1', '', 'system.uptime', '', '', now64(3, 'UTC') - INTERVAL 1 HOUR, argMaxState(toFloat64(60), now64(3, 'UTC')), argMaxState('{}', now64(3, 'UTC'))`)
  ok('remove a machine that is gone', (await c.get('/hosts')).d.some((h) => h.name === 'old-1' && !h.up) && (await c.del('/hosts?host=old-1')).s === 204 && !(await c.get('/hosts')).d.some((h) => h.name === 'old-1'))
  ok('it comes back when it reports', !!(await until(async () => (await alive('old-1')) && (await c.get('/hosts')).d.some((h) => h.name === 'old-1' && h.up))))
  ok('removal is in the activity log', JSON.stringify((await c.get('/activity')).d).includes('host.remove'))
}
