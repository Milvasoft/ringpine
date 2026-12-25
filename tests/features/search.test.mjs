// Kelime ve sayı araması: rakamlı kelimeler ayrı dizindedir, sonuç tek dizinle aynı olmalıdır.
import { server, sql, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  const s = await server('search', port); opened.push(s)
  const c = s.client(); await c.login()
  const line = (m, extra = {}) => ({ '@l': 'Information', '@m': m, service: 'web', ...extra })
  await s.send([
    line('Order A4711 shipped after 12 ms'), line('order a4711 shipped after 120 ms'), line('Order B9 lost'),
    line('plain words only', { OrderId: 'A4711', path: '/api/v2/orders' }), line('broken', { '@l': 'Error', '@x': 'System.Exception: code 0x80070005\n   at Shop.Pay() in Pay.cs:line 42' }),
    line('retry 12 of order'), line('order of 12 retry'), line('Çay 3çay İ7x done'), line('ip=10.0.0.7 req=deadbeef00112233'),
    ...Array.from({ length: 300 }, (_, i) => line(`filler ${i + 5000} ok`)),
    line('opened a file', { target: 'C:\\data\\new%_1' }), line('opened another file', { target: 'C:\\\\data' }),
  ])
  await s.rows(311)
  const find = async (q) => (await c.get('/search?from=1h&limit=200&query=' + encodeURIComponent(q))).d
  const n = async (name, q, want) => { const r = await find(q); ok(name, r.rows?.length === want, { q, want, got: r.rows?.map((x) => x.message) ?? r }) }
  const all = async () => {
    await n('a number', 'A4711', 3)
    await n('a backslash is itself in ~', 'target ~ "data\\\\new%_1"', 1)
    await n('two backslashes', 'target ~ "\\\\\\\\data"', 1)
    await n('a backslash before a star', 'target = "*\\\\new*"', 1)
    await n('any case', 'a4711', 2)
    await n('a number is a whole word', '12', 3)
    await n('word and number', 'shipped 12', 1)
    await n('word and number, any order', 'order and 12', 3)
    await n('quoted text keeps the order', '"retry 12"', 1)
    await n('the last number is a whole word too', '"after 12"', 1)
    await n('quoted text without spaces', '10.0.0.7', 1)
    await n('a long id', 'deadbeef00112233', 1)
    await n('an id that is not there', 'deadbeef00112234', 0)
    await n('in the exception', '0x80070005', 1)
    await n('line number in the exception', '"line 42"', 1)
    await n('attribute with digits', 'OrderId = A4711', 1)
    await n('attribute that differs', 'OrderId = A4712', 0)
    await n('attribute with words and digits', 'path = "/api/v2/orders"', 1)
    await n('not', 'order and not 12', 2)
    await n('not an attribute', 'plain and not OrderId = A4711', 0)
    await n('or', 'B9 or 5001 or 5002', 3)
    await n('letters outside ASCII', '3çay', 1)
    await n('words still work', 'filler', 200)
    await n('wildcard', '*eadbeef*', 1)
  }
  await all()
  // Sorgunun kendisi denenir: ifade ile dizin birbirini tutmazsa arama yine doğru ama yavaş olurdu
  await sql('SYSTEM FLUSH LOGS')
  const asked = (await sql("SELECT query FROM system.query_log WHERE type = 'QueryFinish' AND has(databases, 'search') AND query LIKE '%indexHint%' AND query NOT LIKE '%query_log%' ORDER BY event_time_microseconds LIMIT 1 FORMAT TSVRaw"))
  const plan = await sql('EXPLAIN indexes = 1 ' + asked.replace(/ FORMAT JSON\s*$/, ''))
  ok('the number index is used', plan.includes('i_numbers'), plan)

  // ---- 0.10'dan geçiş: eski dizinle yazılmış satırlar
  await s.stop()
  for (const i of ['words', 'exception_words', 'attr_words', 'numbers']) await sql(`ALTER TABLE search.logs DROP INDEX i_${i}`)
  await sql('ALTER TABLE search.logs ADD INDEX i_message message TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower(message)), ADD INDEX i_exception exception TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower(exception)), ADD INDEX i_attrs mapValues(attrs) TYPE text(tokenizer = splitByNonAlpha)')
  for (const i of ['message', 'exception', 'attrs']) await sql(`ALTER TABLE search.logs MATERIALIZE INDEX i_${i} SETTINGS mutations_sync = 1`)
  await sql('SYSTEM STOP MERGES search.logs') // geçişin ortası: eski satırların yeni dizini henüz yok
  await s.start(); await c.login()
  await all()
  await sql('SYSTEM START MERGES search.logs')
  const names = () => sql("SELECT arrayStringConcat(arraySort(groupArray(name)), ',') FROM system.data_skipping_indices WHERE database = 'search' AND table = 'logs'")
  ok('upgrade: only the new indexes are left', await until(async () => (await names()) === 'i_attr_words,i_exception_words,i_id,i_numbers,i_pattern,i_project,i_trace,i_words'), await names())
  ok('upgrade: old lines get the new indexes', await until(async () => (await sql("SELECT count() FROM system.mutations WHERE database = 'search' AND NOT is_done")) === '0' && Number(await sql("SELECT sum(data_compressed_bytes) FROM system.data_skipping_indices WHERE database = 'search' AND name = 'i_numbers'")) > 0))
  await all()
}
