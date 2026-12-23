// Ürün özelliklerinin uçtan uca denemesi.
//   dotnet build src/Server && node tests/features/run.mjs [bölüm …]        Docker ister. Kendi açtığı her şeyi sonunda kaldırır.
import { readdirSync } from 'node:fs'
import { CH, N, cleanup, dbPassword, docker, report, sql, until } from './lib.mjs'

const all = readdirSync(new URL('.', import.meta.url)).filter((f) => f.endsWith('.test.mjs')).map((f) => f.slice(0, -9))
const want = process.argv.slice(2).length ? process.argv.slice(2) : all
const clean = () => { try { docker('rm', '-fv', `${N}-ch`) } catch { /* yoktu */ } }
let bad = 0, n = 0
clean()
try {
  docker('run', '-d', '--name', `${N}-ch`, '-p', `${CH}:8123`, '-e', 'CLICKHOUSE_USER=logs', '-e', `CLICKHOUSE_PASSWORD=${dbPassword}`, '--ulimit', 'nofile=262144', 'clickhouse/clickhouse-server:26.8')
  if (!(await until(async () => (await sql('SELECT 1')) === '1'))) throw new Error('database did not start')
  // Bölümler ayrı veritabanı ve ayrı kapıda çalışır, o yüzden aynı anda yürür
  await Promise.all(want.map(async (name) => {
    const r = report(name), opened = []
    try { await (await import(`./${name}.test.mjs`)).default(r.ok, { port: 18150 + all.indexOf(name) * 3, opened }) } catch (e) { r.bad++; r.lines.push(`FAIL ${name}: ${e.stack}`) }
    for (const s of opened) { if (r.bad) r.lines.push(...s.out.split('\n').filter((l) => /warn|fail|crit|Exception/.test(l)).slice(-12).map((l) => `     ${name} server: ${l}`)); await s.stop() }
    console.log(r.lines.join('\n')); bad += r.bad; n += r.n
  }))
} finally { clean(); cleanup() }
console.log(bad ? `\n${bad} of ${n} checks failed` : `\nall ${n} checks passed`)
process.exit(bad ? 1 : 0)
