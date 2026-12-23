// Sık kullanılan sorguların süresi (ms). node queries.mjs URL PAROLA [tekrar=7]
const [url, password, times = '7'] = process.argv.slice(2)
const cookie = (await fetch(url + '/api/auth/login', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ password }) })).headers.get('set-cookie').split(';')[0]
const q = (s) => encodeURIComponent(s), sample = (await (await fetch(url + '/api/search?from=6h&limit=1', { headers: { cookie } })).json()).rows[0]
const cases = {
  'son 100 satır': '/search?from=6h&limit=100', 'son 100 hata': `/search?from=6h&limit=100&query=${q('level >= error')}`, 'zaman grafiği': '/histogram?from=6h&buckets=60', 'grafik, hatalar': `/histogram?from=6h&buckets=60&query=${q('level >= error')}`,
  'mesajda sözcük (nadir)': `/search?from=6h&limit=100&query=${q('999983')}`, 'mesajda sözcük (hiç yok)': `/search?from=6h&limit=100&query=${q('zxqwv')}`, 'özellik = tek değer': `/search?from=6h&limit=100&query=${q('OrderId = 123456')}`, 'özellik karşılaştırma': `/search?from=6h&limit=100&query=${q('Elapsed > 898 and service = payment')}`, 'grafik, özellik karşılaştırma': `/histogram?from=6h&buckets=60&query=${q('StatusCode >= 500')}`,
  'istek zinciri': `/traces/${sample.trace_id}`, 'kalıplar': '/patterns?from=6h', 'servisler': '/services?from=6h', 'olay paketi': '/incident?from=1h',
}
for (const [name, path] of Object.entries(cases)) {
  const t = []; let n = 0, status = 200
  for (let i = 0; i < +times; i++) { const s = performance.now(), r = await fetch(url + '/api' + path, { headers: { cookie } }); const b = await r.text(); status = r.status; n = b.length; t.push(performance.now() - s) }
  t.sort((a, b) => a - b); console.log(`${name.padEnd(32)} ortanca ${t[t.length >> 1].toFixed(0).padStart(6)}  en çok ${t.at(-1).toFixed(0).padStart(6)}  ${status === 200 ? (n / 1024).toFixed(0) + ' KB' : 'HTTP ' + status}`)
}
