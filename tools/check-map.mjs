// klavoz.map.json ile koddaki data-tour adlarını karşılaştırır. Klavoz kurulu olmadığından denetim burada yapılır.
import { readFileSync, readdirSync } from 'node:fs'
const ui = new URL('../ui/', import.meta.url), src = new URL('src/', ui)
const code = readdirSync(src, { recursive: true }).filter((f) => /\.tsx?$/.test(f)).map((f) => readFileSync(new URL(f.replaceAll('\\', '/'), src), 'utf8')).join('\n')
const { places } = JSON.parse(readFileSync(new URL('klavoz.map.json', ui)))
const tags = new Set([...code.matchAll(/(?:data-tour=|'data-tour': |\btour=|\btour: )["'{`]*([a-z][a-z0-9-]+)["'`]/g)].map((m) => m[1]))
for (const m of code.matchAll(/to: '[^']+', k: '([a-z]+)'/g)) if (code.includes('data-tour={`nav-${n.k}`}')) tags.add('nav-' + m[1])
for (const m of code.matchAll(/id: '([a-z-]+)', k: '[^']+', perm:/g)) if (code.includes('data-tour={`settings-${p.id}`}')) tags.add('settings-' + m[1])
// Kodda sabit bir listeden üretilen adlar
for (const [part, list] of [['patterns-state-', code.match(/const STATES = \[([^\]]+)\]/)?.[1].match(/[a-z]+/g) ?? []], ...['monitor-tab-', 'monitor-new-'].map((p) => [p, code.match(/const TABS: Tab\[\] = \[('heartbeats'[^\]]+)\]/)?.[1].match(/[a-z]+/g) ?? []])])if (code.includes('`' + part + '${')) for (const x of list) tags.add(part + x)
if (code.includes('`${page}-saved`')) for (const m of code.matchAll(/<Saved\w* page="([a-z]+)"/g)) tags.add(m[1] + '-saved')
const names = new Set(places.map((p) => p.tour)), bad = []
for (const p of places) { if (!tags.has(p.tour)) bad.push(`tag not in code: ${p.tour}`); for (const o of p.open ?? []) if (!names.has(o)) bad.push(`${p.tour}: open step ${o} is not in the map`) }
for (const t of tags) if (!names.has(t)) console.log('not in map (form field or detail?):', t)
if (bad.length) { console.error(bad.join('\n')); process.exit(1) }
console.log(`map ok: ${places.length} places`)
