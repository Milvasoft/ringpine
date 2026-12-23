// Ürünün adını her yerde değiştirir: paketler, ad alanları, ortam değişkeni öneki, arayüz.
//   node tools/rename.mjs "Yeni Ad" [--dry]
// Araştırma notları ve logo çizimleri değişmez; logodaki yazı brand/build.py ile yeniden üretilir.
import { readFileSync, writeFileSync, readdirSync, renameSync, statSync, existsSync } from 'node:fs'
import { join, basename, dirname } from 'node:path'
import { fileURLToPath } from 'node:url'
const root = fileURLToPath(new URL('..', import.meta.url)), name = process.argv[2], dry = process.argv.includes('--dry')
if (!/^[A-Z][A-Za-z0-9]{1,30}$/.test(name ?? '')) { console.error('Ad büyük harfle başlamalı, yalnızca harf ve rakam içermeli: node tools/rename.mjs Kutuk'); process.exit(1) }
const old = JSON.parse(readFileSync(join(root, 'brand.json'))).name
const pairs = [[old.toUpperCase(), name.toUpperCase()], [old, name], [old.toLowerCase(), name.toLowerCase()]]
// Java dünyasındaki QOS.ch kütüphanesinin kendi adları: ürün adıyla aynı olsalar da değişmez
const KEEP = ['ch.qos.logback', 'logback-classic', 'logback-core', 'logback.xml', 'logback.qos.ch', 'Java (Logback', 'Logback appender', `equals("logback")`, `e2e.Main', 'logback'`]
const SKIP = new Set(['node_modules', 'bin', 'obj', '.git', '.dev', 'target', 'vendor', 'wwwroot', 'research', 'concepts', '__pycache__', 'data', 'LICENSE'])
const swap = (s) => { KEEP.forEach((k, i) => (s = s.replaceAll(k, `\u0001${i}\u0001`))); for (const [a, b] of pairs) s = s.replaceAll(a, b); KEEP.forEach((k, i) => (s = s.replaceAll(`\u0001${i}\u0001`, k))); return s }
let files = 0, moved = 0
;(function walk(dir) {
  for (const f of readdirSync(dir)) {
    if (SKIP.has(f)) continue
    let p = join(dir, f)
    if (statSync(p).isDirectory()) walk(p)
    else {
      const b = readFileSync(p)
      if (!b.includes(0)) { const s = b.toString('utf8'), n = swap(s); if (n !== s) { files++; if (!dry) writeFileSync(p, n) } }
    }
    const to = join(dirname(p), swap(basename(p)))
    if (to !== p) { moved++; console.log(`${p.slice(root.length)} → ${basename(to)}`); if (!dry) { if (existsSync(to)) throw new Error(to + ' already exists'); renameSync(p, to) } }
  }
})(root)
console.log(`${files} dosya değişti, ${moved} dosya/klasör taşındı${dry ? ' (deneme, yazılmadı)' : ''}. Kurulu bir sunucuda eski ${old.toUpperCase()}_* ayarlarını da yeniden adlandır.`)
