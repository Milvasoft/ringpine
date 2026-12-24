// Kimse bakmazken satırlar bekletilir; biri bakınca bekleyenler hemen yazılır ve canlı akışta görünür.
import { server, sleep, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('quiet', port, { FLUSH_QUIET_MS: 20000 }); opened.push(s)
  const c = s.client(); await c.login()
  await sleep(500)
  const count = async () => Number(await sql('SELECT count() FROM quiet.logs WHERE service = \'web\''))
  await s.send([{ '@mt': 'held line', service: 'web' }])
  await sleep(3000)
  ok('lines wait while nobody reads', (await count()) === 0, await count())
  const stop = new AbortController(), t = Date.now()
  let text = ''
  const live = fetch(s.base + '/api/tail', { headers: { cookie: c.cookie() }, signal: stop.signal }).then(async (r) => { for await (const x of r.body) text += Buffer.from(x) }).catch(() => {})
  ok('the live view shows the line that was waiting', await until(async () => text.includes('held line'), 8000), [Date.now() - t, text.slice(0, 300)])
  await s.send([{ '@mt': 'next line', service: 'web' }])
  const sent = Date.now()
  ok('new lines come at once while somebody looks', await until(async () => text.includes('next line'), 8000) && Date.now() - sent < 6000, Date.now() - sent)
  stop.abort(); await live
  await s.send([{ '@mt': 'last line', service: 'web' }])
  await s.stop()
  await s.start()
  ok('a restart loses nothing', await until(async () => (await count()) === 3), await count())
}
