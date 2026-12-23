// Sample data of the demo shop (same scenario as tools/demo.mjs), made in the browser or at build time.
import { INCIDENT, PATTERNS } from './facts.js'

export function random(seed) { return () => { let t = (seed = (seed + 0x6d2b79f5) | 0); t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296 } }
const pad = (n, l = 2) => String(n).padStart(l, '0')
export const clock = (ms) => `${pad(Math.floor(ms / 3600e3) % 24)}:${pad(Math.floor(ms / 60e3) % 60)}:${pad(Math.floor(ms / 1000) % 60)}.${pad(Math.floor(ms) % 1000, 3)}`

/** Raw lines, oldest first. `p` is the index of the line's pattern. */
export function lines(count, { seed = 42, errors = 0.18, from = (19 * 60 + 12) * 60e3 } = {}) {
  const rnd = random(seed), pick = (a) => a[Math.floor(rnd() * a.length)], hex = (n) => Array.from({ length: n }, () => Math.floor(rnd() * 16).toString(16)).join('')
  const out = []; let t = from
  const add = (dt, p, m, x) => out.push({ time: clock(t + dt), ms: t + dt, p, svc: PATTERNS[p].svc, lv: PATTERNS[p].lv, m, x })
  while (out.length < count) {
    t += 900 + rnd() * 2600
    const order = 10000 + Math.floor(rnd() * 90000), pay = Math.round(90 + rnd() * 160)
    add(0, 0, 'HTTP POST /checkout started')
    add(8, 1, `Checkout started for order ${order} by <email:${hex(8)}>`)
    if (rnd() < 0.3) add(14, 5, `Cart loaded with ${1 + Math.floor(rnd() * 9)} items`)
    add(25, 2, `Reserved 2 items for order ${order}`)
    if (rnd() < 0.04) add(28, 6, `Stock is low for SKU-${Math.floor(rnd() * 200)}: ${Math.floor(rnd() * 5)} left`)
    if (rnd() < errors) { add(40, 10, `Coupon could not be applied to order ${order}`, 'NullReferenceException'); add(55, 9, `HTTP POST /checkout responded 500 in ${Math.round(55 + rnd() * 20)} ms`); continue }
    if (rnd() < 0.03) { const ms = Math.round(5000 + rnd() * 900); add(ms, 8, `Bank ${pick(['north', 'south'])} did not answer in ${ms} ms`, 'TimeoutException'); add(ms + 20, 7, `HTTP POST /checkout responded 502 in ${ms + 20} ms`); continue }
    add(pay, 3, `Charged ${(rnd() * 300).toFixed(2)} for order ${order} in ${pay} ms`); add(pay + 20, 4, `HTTP POST /checkout responded 200 in ${pay + 20} ms`)
  }
  return out.slice(0, count)
}

/** Lines per ten minutes and pattern over six hours. Every row adds up exactly to the count of its pattern. */
export const BINS = 36, DEPLOY_BIN = 24
export const series = (() => {
  const rnd = random(7)
  return PATTERNS.map((p) => {
    if (p.fresh) return Array.from({ length: BINS }, (_, i) => (i < DEPLOY_BIN ? 0 : INCIDENT.bars[i - DEPLOY_BIN]))
    const w = Array.from({ length: BINS }, (_, i) => (p.n > 1000 ? 1.16 - i * 0.009 + rnd() * 0.05 : 0.5 + rnd())), sum = w.reduce((a, b) => a + b)
    const v = w.map((x) => Math.floor((x / sum) * p.n)); let rest = p.n - v.reduce((a, b) => a + b)
    for (let i = 0; rest > 0; i = (i + 7) % BINS, rest--) v[i]++
    return v
  })
})()
