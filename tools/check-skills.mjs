// Skill dosyaları depoyla uyumlu mu: başlık, bağlantılar, MCP araç adları, paket adları. CI'da çalışır.
import { existsSync, readFileSync, readdirSync } from 'node:fs'
import { dirname, join } from 'node:path'

const root = 'plugin/skills', bad = [], read = (f) => readFileSync(f, 'utf8').replaceAll('\r', '')
const files = (d) => readdirSync(d, { withFileTypes: true }).flatMap((x) => (x.isDirectory() ? files(join(d, x.name)) : [join(d, x.name)]))
const tools = new Set([...readdirSync('src/Server/Ai').filter((f) => f.endsWith('.cs')).map((f) => read(join('src/Server/Ai', f))).join('\n').matchAll(/McpServerTool\(Name = "(\w+)"/g)].map((m) => m[1]))
const readme = read('README.md'), all = files(root).filter((f) => f.endsWith('.md'))
for (const s of readdirSync(root)) {
  const m = read(join(root, s, 'SKILL.md')).match(/^---\nname: (.+)\ndescription: (.+)\n(?:.+\n)*?---\n/)
  if (!m) { bad.push(`${s}: no name and description at the top`); continue }
  if (m[1] !== s) bad.push(`${s}: the name is "${m[1]}"`)
  if (m[2].length > 1024 || /: | #/.test(m[2])) bad.push(`${s}: the description is too long or needs quotes`)
}
for (const f of all) {
  const x = read(f)
  for (const [, to] of x.matchAll(/\]\(([^)]+)\)/g)) {
    const here = to.match(/^https:\/\/github\.com\/Milvasoft\/ringpine\/blob\/master\/(.+)$/)
    if (here ? !existsSync(here[1]) : !to.startsWith('https://') && !existsSync(join(dirname(f), to))) bad.push(`${f}: ${to} does not exist`)
  }
  for (const [, name] of x.matchAll(/`((?:get|list|search|compare|aggregate|record|set|find|call)_[a-z_]+)`/g)) if (!tools.has(name)) bad.push(`${f}: there is no MCP tool ${name}`)
}
// README'deki kurulum komutları skill'de de aynı olmalı
const sdks = read(join(root, 'ringpine-connect/references/sdks.md'))
for (const [, cmd] of readme.matchAll(/^\| [^|]+ \| `([^`]+)`[^|]*\| \[sdks\//gm)) if (!sdks.includes(cmd)) bad.push(`sdks.md: "${cmd}" from README.md is missing`)
if (bad.length) { console.error(bad.join('\n')); process.exit(1) }
console.log(`skills ok: ${readdirSync(root).length} skills, ${all.length} files, ${tools.size} MCP tools`)
