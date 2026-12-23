// Yedek ve geri yükleme: S3 uyumlu depo, ortak klasör, artımlı zincir, temizlik, bozulan geri yükleme, komut satırı.
import { execFileSync } from 'node:child_process'
import { readdirSync, rmSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { CH, P, brand, bucket, dbPassword, root, s3, s3Key, s3Secret, server, sql, tmp, until } from './lib.mjs'

export default async function (ok, { port, opened }) {
  await bucket('backup')
  const s3env = { BACKUP_S3_URL: s3('backup') + '/logs', BACKUP_S3_KEY: s3Key, BACKUP_S3_SECRET: s3Secret, JANITOR_SECONDS: 1 }
  const kinds = [['s3', 'bs3', port, s3env], ['folder', 'bdisk', port + 1, { BACKUP_DIR: join(tmp, 'backups'), JANITOR_SECONDS: 1 }]]
  await Promise.all(kinds.map(async ([kind, db, at, env]) => {
    const t = (name, pass, got) => ok(`${kind}: ${name}`, pass, got)
    const s = await server(db, at, env); opened.push(s)
    const c = s.client(); await c.login()
    const list = async () => (await c.get('/backups')).d
    const wait = () => until(async () => { const l = await list(); return l.job && l.job.status !== 'running' && l })
    const make = async () => { const r = await c.post('/backups'); if (r.s !== 202) throw new Error(JSON.stringify(r)); return wait() }
    t('starts empty', (await list()).configured === true && (await list()).items.length === 0, await list())
    await s.send([{ '@mt': 'first {n}', n: 1, service: 'a' }, { '@mt': 'first {n}', n: 2, service: 'a' }]); await s.rows(2)
    await c.post('/projects', { id: 'kept', name: 'Kept' })
    const one = await make()
    t('backup is ready', one.job.status === 'done' && one.items.length === 1 && one.items[0].base === '' && one.items[0].bytes > 0, one)
    await s.send([{ '@mt': 'second', service: 'a' }]); await s.rows(3)
    const two = await make()
    t('second backup holds only changes', two.items[0].base === one.items[0].name, two)
    t('a backup others need cannot be deleted', (await c.del('/backups/' + one.items[0].name)).d.error === 'backup_needed')

    // Geri yükle: ikinci yedekten sonra gelen log ve ayar gider, öncekiler kalır
    await s.send([{ '@mt': 'after', service: 'a' }]); await s.rows(4)
    await c.post('/projects', { id: 'later', name: 'Later' })
    t('restore is accepted', (await c.post(`/backups/${two.items[0].name}/restore`)).s === 202)
    const back = await until(async () => { const r = await c.get('/backups'); return r.d.job?.kind === 'restore' && r.d.job.status !== 'running' && r.d })
    t('restore finishes', back && back.job.status === 'done', back)
    t('data is as it was', (await sql(`SELECT count() FROM ${db}.logs`)) === '3' && (await sql(`SELECT count() FROM ${db}.logs WHERE message = 'after'`)) === '0')
    t('settings are as they were', (await until(async () => { const p = (await c.get('/projects')).d.map((x) => x.id); return p.includes('kept') && !p.includes('later') })) === true, (await c.get('/projects')).d)
    t('previous data is kept aside', (await sql(`SELECT count() FROM ${db}_before_restore.logs`)) === '4' && back.previousBytes > 0)
    await s.send([{ '@mt': 'new life', service: 'a' }])
    t('new lines are stored and counted after a restore', await s.rows(4) && await until(async () => (await c.get('/patterns')).d.some((p) => p.template === 'new life')))
    t('previous data can be dropped', (await c.del('/backups/previous')).s === 204 && (await sql(`EXISTS DATABASE ${db}_before_restore`)) === '0')

    // Temizlik: en son iki yedek ve dayandıkları kalır
    await c.put('/backups/plan', { enabled: false, hour: 2, keep: 1, fullEvery: 1 })
    const three = await make()
    t('old backups are removed', three.items.length === 1 && three.items[0].base === '', three)
    if (kind === 'folder') {
      t('files are removed too', readdirSync(join(tmp, 'backups/data')).length === 1, readdirSync(join(tmp, 'backups/data')))
      // Bozuk yedek: veri dosyaları eksik. Şu anki veri geri konmalı.
      const dir = join(tmp, 'backups/data', three.items[0].name)
      rmSync(join(dir, 'data'), { recursive: true }); writeFileSync(join(dir, '.metadata.saved'), '')
      const before = await sql(`SELECT count() FROM ${db}.logs`)
      await c.post(`/backups/${three.items[0].name}/restore`)
      const bad = await until(async () => { const r = await c.get('/backups'); return r.d.job?.kind === 'restore' && r.d.job.name === three.items[0].name && r.d.job.status !== 'running' && r.d })
      t('a broken backup is reported', bad && bad.job.status === 'failed' && bad.job.error.length > 0, bad)
      t('and the current data stays', (await sql(`SELECT count() FROM ${db}.logs`)) === before && (await sql(`EXISTS DATABASE ${db}_restoring`)) === '0')
      await s.send([{ '@mt': 'still alive', service: 'a' }])
      t('and new lines are still counted', await until(async () => (await c.get('/patterns')).d.some((p) => p.template === 'still alive')))
    } else {
      t('keys never leave the server', !JSON.stringify(await list()).includes(s3Secret) && !s.out.includes(s3Secret))
      // Zamanlanmış yedek: saat geçti ve bugün yedek yok
      await c.del('/backups/' + three.items[0].name)
      await c.put('/backups/plan', { enabled: true, hour: new Date().getUTCHours(), keep: 5, fullEvery: 3 })
      const auto = await until(async () => { const l = await list(); return l.items.length === 1 && l.job.status === 'done' && l })
      t('scheduled backup runs', auto && auto.items[0].by === 'schedule', auto)
      await new Promise((r) => setTimeout(r, 4500))
      t('and runs once', (await list()).items.length === 1)
      // Her şey kaybolursa: sunucu kapalı, veritabanı yok, komut satırından geri dönülür
      await s.stop(); await sql(`DROP DATABASE ${db} SYNC`)
      const cli = (...a) => execFileSync('dotnet', [join(root, `src/Server/bin/${process.env.CONF ?? 'Debug'}/net10.0/${brand.name}.Server.dll`), ...a], { cwd: join(root, 'src/Server'), encoding: 'utf8', env: { ...process.env, ...Object.fromEntries(Object.entries({ CLICKHOUSE_URL: `http://localhost:${CH}`, CLICKHOUSE_USER: 'logs', CLICKHOUSE_PASSWORD: dbPassword, DATABASE: db, DATA_DIR: join(tmp, db + '-cli'), SECRET_KEY: 'test-secret-key', ...env }).map(([k, v]) => [P + k, String(v)])) } })
      t('command line lists backups', cli('--backups').includes(auto.items[0].name))
      t('command line restores the latest', cli('--restore', 'latest').includes('Restored ' + auto.items[0].name))
      await s.start()
      const got = [await sql(`SELECT count() FROM ${db}.logs`), (await c.login()).s, (await c.get('/projects')).d]
      t('everything is back after a total loss', got[0] === '4' && got[1] === 204 && got[2].some?.((p) => p.id === 'kept'), got)
    }
    const mem = s.client(); await mem.login(); void mem
  }))
  // Yedek yeri yoksa bölüm kapalıdır; ulaşılamayan yer bildirim olur
  const off = await server('boff', port + 2, { BACKUP_S3_URL: 'http://localhost:1/none', BACKUP_S3_KEY: 'k', BACKUP_S3_SECRET: 'a-very-secret-value', JANITOR_SECONDS: 1 }); opened.push(off)
  const c = off.client(); await c.login(); await c.post('/backups')
  ok('an unreachable store is a notice', await until(async () => (await c.get('/notices')).d.some((n) => n.data.problem === 'backup')))
  ok('the error hides the keys', !JSON.stringify((await c.get('/backups')).d).includes('a-very-secret-value') && !off.out.includes('a-very-secret-value'))
}
