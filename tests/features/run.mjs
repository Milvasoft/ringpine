// Ürün özelliklerinin uçtan uca denemesi.
//   dotnet build src/Server && node tests/features/run.mjs [bölüm …]        Docker ister. Kendi açtığı her şeyi sonunda kaldırır.
import { readdirSync } from 'node:fs'
import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { CH, N, S3, cleanup, cold, dbPassword, docker, report, root, s3Key, s3Secret, sql, tmp, until } from './lib.mjs'

const all = readdirSync(new URL('.', import.meta.url)).filter((f) => f.endsWith('.test.mjs')).map((f) => f.slice(0, -9))
const want = process.argv.slice(2).length ? process.argv.slice(2) : all
const clean = () => { for (const c of ['ch', 's3', 'cold', 'fb']) try { docker('rm', '-fv', `${N}-${c}`) } catch { /* yoktu */ } }
let bad = 0, n = 0
clean()
try {
  // S3 uyumlu depo; hem bu bilgisayardan hem kapsayıcıdan aynı adla ulaşılır
  docker('run', '-d', '--name', `${N}-s3`, '-p', `${S3}:8333`, '-e', `AWS_ACCESS_KEY_ID=${s3Key}`, '-e', `AWS_SECRET_ACCESS_KEY=${s3Secret}`, 'chrislusf/seaweedfs:4.54', 'server', '-dir=/data', '-s3', '-volume.max=50', '-master.volumeSizeLimitMB=128')
  mkdirSync(join(tmp, 'backups'))
  // Linux'ta yedek klasörüne iki taraf da yazsın diye veritabanı testle aynı kullanıcıda çalışır
  const user = process.getuid ? ['--user', `${process.getuid()}:${process.getgid()}`] : []
  docker('run', '-d', '--name', `${N}-ch`, ...user, '--add-host', 'host.docker.internal:host-gateway', '-v', `${join(tmp, 'backups')}:/backups`, '-v', `${join(root, 'deploy/clickhouse-backup.xml')}:/etc/clickhouse-server/config.d/backup.xml:ro`, '-v', `${join(root, 'tests/features/clickhouse.xml')}:/etc/clickhouse-server/config.d/tests.xml:ro`, '-p', `${CH}:8123`, '-e', 'CLICKHOUSE_USER=logs', '-e', `CLICKHOUSE_PASSWORD=${dbPassword}`, '--ulimit', 'nofile=262144', process.env.CLICKHOUSE_IMAGE ?? 'clickhouse/clickhouse-server:26.12.13.5-alpine')
  if (!(await until(async () => (await sql('SELECT 1')) === '1'))) throw new Error('database did not start')
  if (want.includes('cold')) cold()
  // Bölümler ayrı veritabanı ve ayrı kapıda çalışır, o yüzden yan yana yürür. Hepsi birden makineyi boğar ve süreli denetimler boş yere düşer
  const left = [...want], run = async (name) => {
    const r = report(name), opened = []
    try { await (await import(`./${name}.test.mjs`)).default(r.ok, { port: 18150 + all.indexOf(name) * 3, opened }) } catch (e) { r.bad++; console.log(`FAIL ${name}: ${e.stack}`) }
    for (const s of opened) { if (r.bad) console.log(s.out.split('\n').filter((l) => /warn|fail|crit|Exception/.test(l)).slice(-12).map((l) => `     ${name} server: ${l}`).join('\n')); await s.stop() }
    bad += r.bad; n += r.n
  }
  await Promise.all(Array.from({ length: 8 }, async () => { while (left.length) await run(left.shift()) }))
} finally { clean(); cleanup() }
console.log(bad ? `\n${bad} of ${n} checks failed` : `\nall ${n} checks passed`)
process.exit(bad ? 1 : 0)
