// The opening scene. Log lines stream past; scrolling folds them into rings (one ring per pattern, one turn is six hours),
// compares before and after the deploy, and drops the new errors into the bar chart of the incident page.
import { INCIDENT, PATTERNS } from './facts.js'
import { lines, random } from './demo.js'

const TAU = Math.PI * 2, TOP = -Math.PI / 2, DEPLOY = 4 / 6, N = PATTERNS.length
const clamp = (x, a = 0, b = 1) => (x < a ? a : x > b ? b : x), span = (x, a, b) => clamp((x - a) / (b - a)), ease = (x) => (x < 0.5 ? 4 * x * x * x : 1 - (-2 * x + 2) ** 3 / 2), mix = (a, b, t) => a + (b - a) * t
/** Where each step is at rest, as a share of the scroll distance. */
export const STOPS = [0, 0.36, 0.62, 1]

const idle = (f) => (window.requestIdleCallback ? requestIdleCallback(f, { timeout: 1500 }) : setTimeout(f, 200))

export function scene(root, words) {
  const stage = root.querySelector('.stage'), cv = root.querySelector('#flood'), g = cv.getContext('2d'), packet = root.querySelector('#packet'), barsBox = root.querySelector('#bars')
  const caps = [...root.querySelectorAll('.cap')], steps = [...root.querySelectorAll('[data-step]')], pauseBtn = root.querySelector('#pause'), pats = root.querySelector('#pats')
  const num = new Intl.NumberFormat(words.lang), still = matchMedia('(prefers-reduced-motion: reduce)')
  let W, H, dpr, small, C, pal, rows = [], dashes = [], bars = [], RH, CW, cols, zoom = 1, drift = 0, p = 0, target = 0, last = 0, raf = 0, seen = true, paused = still.matches, hot = -1, cap = -9, clear = 0, ready = false, due = 0

  // ---- raw lines, drawn once each into small bitmaps
  const data = lines(150, { errors: 0.3 })
  function sprite(l) {
    const c = document.createElement('canvas'), f = 13 * zoom; c.width = Math.ceil(CW * dpr); c.height = Math.ceil(RH * dpr)
    const x = c.getContext('2d'); x.scale(dpr, dpr); x.textBaseline = 'middle'; const y = RH / 2, k = f / 13
    x.font = `400 ${f}px Cascadia, Consolas, monospace`; x.fillStyle = pal.faint; x.fillText(l.time, 0, y)
    x.fillStyle = l.lv === 'error' ? pal.red : l.lv === 'warn' ? pal.amber : pal.grey; x.beginPath(); x.roundRect(104 * k, y - 4, 8, 8, 2); x.fill()
    x.fillStyle = l.lv === 'error' ? pal.redText : pal.soft; x.fillText(l.svc, 122 * k, y)
    x.font = `${l.lv === 'error' ? 600 : 400} ${f}px Cascadia, Consolas, monospace`; x.fillStyle = l.lv === 'error' ? pal.ink : pal.soft; x.fillText(l.m, 206 * k, y)
    return c
  }

  function palette() { const s = getComputedStyle(document.documentElement), v = (n) => s.getPropertyValue(n).trim(); pal = { ink: v('--ink'), soft: v('--soft'), faint: v('--faint'), grey: v('--grey'), red: v('--red'), redText: v('--red-text'), amberText: v('--amber-text'), amber: v('--amber'), accent: v('--accent'), bg: v('--bg'), line: v('--line') } }

  function size() {
    W = stage.clientWidth; H = stage.clientHeight; small = W <= 820; dpr = Math.min(devicePixelRatio || 1, 2); cv.width = W * dpr; cv.height = H * dpr; palette()
    zoom = small ? 0.885 : clamp(W / 1440, 1, 1.4); RH = small ? 21 : 25 * zoom; CW = small ? 470 : 610 * zoom; cols = Math.max(1, Math.ceil(W / CW) + (small ? 0 : 1))
    const R = small ? Math.min(W * 0.4, H * 0.3) : Math.min(W * 0.248, H * 0.405, 620)
    C = small ? { x: W / 2, y: H * 0.615, R } : { x: Math.min(W * 0.722, W / 2 + 620), y: H * 0.525, R }
    const hero = caps[0].querySelector('h1'), hr = document.createRange(); hr.selectNodeContents(hero); const o = stage.getBoundingClientRect(); clear = small ? caps[0].getBoundingClientRect().bottom - o.top + 6 : Math.max(...[...hr.getClientRects()].map((r) => r.right)) - o.left + 24
    if (small) { const low = Math.max(caps[1].offsetTop + caps[1].offsetHeight, caps[2].offsetTop + caps[2].offsetHeight), room = H - 64 - low; C.R = Math.min(R, (room - 60) / 2); C.y = Math.min(H - 64 - C.R - 26, Math.max(C.y, low + C.R + 32)) }
    const per = Math.ceil(H / RH) + 2
    rows = []; for (let c = 0; c < cols; c++) for (let r = 0; r < per; r++) { const l = data[(c * 41 + r) % data.length]; rows.push({ l, c, r, per, s: sprite(l), speed: [1, 0.72, 1.24, 0.85, 1.1][c % 5] }) }
    make(); layers = null
  }

  // ---- dashes: every word of the flood becomes one; each belongs to a pattern and a moment
  function make() {
    const rnd = random(3); dashes = []; const total = small ? 1100 : 2100, w = PATTERNS.map((x) => (x.fresh ? 5.2 : x.n > 1000 ? 9 : x.n > 200 ? 7 : 3)), sum = w.reduce((a, b) => a + b)
    PATTERNS.forEach((pt, i) => {
      const n = Math.round((w[i] / sum) * total)
      for (let k = 0; k < n; k++) {
        let time
        if (pt.fresh) { let u = rnd() * 418, b = 0; while (b < 11 && u > INCIDENT.bars[b]) u -= INCIDENT.bars[b++]; time = DEPLOY + ((b + rnd()) / 12) * (1 - DEPLOY); dashes.push(dash(i, time, b)) }
        else dashes.push(dash(i, pt.n > 1000 ? (k + rnd() * 0.7) / n : rnd(), -1))
      }
    })
    function dash(i, time, bin) {
      let row, ox, k = 0; do { row = rows[Math.floor(rnd() * rows.length)]; ox = 206 + rnd() * 300 } while (k++ < 20 && (small ? rowAt(row).y < clear + 40 : rowAt(row).x + ox < clear + 150))
      const ring = 0.26 + (i / (N - 1)) * 0.74
      return { i, time, bin, row, ox, len: 14 + rnd() * 40, rr: ring + (rnd() - 0.5) * 0.022, delay: rnd() * 0.45, bend: (rnd() - 0.5) * 0.9, lv: PATTERNS[i].lv, bx: rnd(), by: rnd() }
    }
  }
  /** Rings are not perfect circles; the same slow wave for all, so they never cross. */
  const wob = (a) => 1 + 0.018 * Math.sin(a * 2 + 0.7) + 0.011 * Math.sin(a * 3 + 2.1) + 0.005 * Math.sin(a * 7)

  // ---- at rest every ring is written out: real lines of its pattern, set along the circle
  let layers = null
  function glyphs(x, i, color, weight) {
    const R = C.R, rad = R * ringOf(i), f = Math.max(7.5, R * (small ? 0.052 : 0.036)), q = PATTERNS[i]; x.font = `${weight} ${f}px Cascadia, Consolas, monospace`; x.fillStyle = color; x.textAlign = 'center'; x.textBaseline = 'middle'
    const step = (x.measureText('M').width * 1.02) / rad, set = pool[i], turn = (q.fresh ? 1 - DEPLOY : 1) * TAU, from = q.fresh ? TOP + DEPLOY * TAU : TOP
    const room = Math.floor(turn / step), rare = q.n < 200, list = []; let used = 0, a = from
    for (let k = 0; ; k++) { const m = set[k % set.length], need = m.length + (rare ? 14 : 3); if (used + need > room) break; list.push(m); used += need }
    const gap = ((room - used) / list.length + (rare ? 14 : 3)) * step
    const word = (text) => { for (const ch of text) { if (ch !== ' ') { const r = rad * wob(a); x.save(); x.translate(C.x + Math.cos(a) * r, C.y + Math.sin(a) * r); x.rotate(a + Math.PI / 2); x.fillText(ch, 0, 0); x.restore() } a += step } }
    a += gap * (rare ? 0.3 + (i % 3) * 0.2 : 0.5); for (const m of list) { word(m); a += gap }
  }
  const ringOf = (i) => 0.26 + (i / (N - 1)) * 0.74, tint = (i) => { const q = PATTERNS[i]; return q.fresh ? pal.redText : q.lv === 'error' ? pal.redText : q.lv === 'warn' ? pal.amberText : q.lv === 'debug' ? pal.faint : pal.soft }
  let pool
  function fill() { const more = lines(4000, { seed: 5 }); pool = PATTERNS.map((_, i) => { const own = data.filter((l) => l.p === i).slice(0, 12); return (own.length < 6 ? more.filter((l) => l.p === i).slice(0, 8) : own).map((l) => l.m) }) }
  function write() { if (!pool) fill(); layers = [0, 1].map((k) => { const c = document.createElement('canvas'), x = c.getContext('2d'); c.width = cv.width; c.height = cv.height; x.scale(dpr, dpr); PATTERNS.forEach((q, i) => { if (!!q.fresh === !!k) glyphs(x, i, tint(i), q.lv === 'error' ? 600 : 400) }); return c }) }

  function measure() { const o = stage.getBoundingClientRect(); bars = [...barsBox.querySelectorAll('i:not(.zero)')].map((b) => { const r = b.getBoundingClientRect(); return { x: r.left - o.left, y: r.top - o.top, w: r.width, h: r.height } }) }

  function frame(now) {
    raf = 0; const dt = Math.min(50, now - last || 16); last = now
    const max = root.offsetHeight - innerHeight; target = clamp(-root.getBoundingClientRect().top / max)
    p = still.matches ? STOPS[nearest(target)] : Math.abs(target - p) < 0.0004 ? target : p + (target - p) * (1 - Math.exp(-dt / 90))
    if (!paused) drift += dt * 0.022
    draw(now); ui()
    if (seen && (!paused || p !== target)) raf = requestAnimationFrame(frame)
  }
  const kick = () => { if (!raf && seen && ready) { last = performance.now(); raf = requestAnimationFrame(frame) } }
  const nearest = (x) => STOPS.reduce((b, s, i) => (Math.abs(s - x) < Math.abs(STOPS[b] - x) ? i : b), 0)

  function rowAt(r) { const h = r.per * RH; let y = (r.r * RH - drift * r.speed) % h; if (y < -RH) y += h; return { x: small ? 14 + r.c * CW : W - (cols - r.c) * CW + 60 - (cols > 2 ? 0 : 20), y } }

  function draw() {
    const fold = span(p, 0.05, 0.31), cmp = span(p, 0.44, 0.56), out = span(p, 0.71, 0.92), gone = span(p, 0.655, 0.74)
    g.setTransform(dpr, 0, 0, dpr, 0, 0); g.clearRect(0, 0, W, H)
    const textA = 1 - span(fold, 0.02, 0.3)
    if (textA > 0) for (const r of rows) {
      const { x, y } = rowAt(r); if (y > H) continue
      if (x + CW < clear) continue
      g.globalAlpha = textA * (r.l.lv === 'error' ? 1 : 0.86); g.drawImage(r.s, x, y, CW, RH)
    }
    // The flood fades out before it reaches the headline.
    if (textA > 0) { const m = small ? g.createLinearGradient(0, clear, 0, clear + 90) : g.createLinearGradient(clear, 0, clear + 260, 0); m.addColorStop(0, '#0000'); m.addColorStop(1, '#000'); g.globalCompositeOperation = 'destination-in'; g.globalAlpha = 1; g.fillStyle = m; g.fillRect(0, 0, W, H); g.globalCompositeOperation = 'source-over' }
    // rings
    const wrote = span(fold, 0.8, 1), show = span(fold, 0.06, 0.24)
    if (show > 0) {
      const spin = still.matches ? 0 : (1 - ease(fold)) * -0.9, R = C.R
      const paint = (test, color, alpha, width) => {
        g.strokeStyle = color; g.globalAlpha = alpha; g.lineWidth = width; g.lineCap = 'round'; g.beginPath()
        for (const d of dashes) {
          if (!test(d)) continue
          const u = ease(clamp((fold - 0.08 - d.delay * 0.7) / 0.6)), a = TOP + d.time * TAU + spin * (1 - u), rad = R * d.rr * wob(TOP + d.time * TAU)
          const tx = C.x + Math.cos(a) * rad, ty = C.y + Math.sin(a) * rad, half = Math.min(9, (R * d.rr * 0.055))
          let x, y, dx, dy, l
          if (u < 1) {
            const s = rowAt(d.row), sx = s.x + d.ox * zoom, sy = s.y + RH / 2, arc = Math.sin(u * Math.PI) * d.bend * R * 0.8
            const mx = mix(sx, tx, u), my = mix(sy, ty, u), nx = ty - sy, ny = -(tx - sx), nl = Math.hypot(nx, ny) || 1
            x = mx + (nx / nl) * arc; y = my + (ny / nl) * arc; const th = mix(0, a + Math.PI / 2 - TAU, u); dx = Math.cos(th); dy = Math.sin(th); l = mix(d.len / 2, half, u)
          } else { x = tx; y = ty; dx = -Math.sin(a); dy = Math.cos(a); l = half }
          if (d.bin >= 0 && out > 0 && bars.length) {
            const b = bars[d.bin], q = ease(clamp((out - d.bx * 0.35) / 0.65)), ex = b.x + 2 + d.by * (b.w - 4), ey = b.y + b.h * (0.06 + 0.9 * ((d.bx * 7.3) % 1))
            const arc = Math.sin(q * Math.PI) * -60 * (0.5 + d.by); x = mix(x, ex, q); y = mix(y, ey, q) + arc; const th = Math.atan2(dy, dx) * (1 - q); dx = Math.cos(th); dy = Math.sin(th); l = mix(l, Math.min(3, b.w / 3), q)
          }
          g.moveTo(x - dx * l, y - dy * l); g.lineTo(x + dx * l, y + dy * l)
        }
        g.stroke()
      }
      const dim = mix(1, 0.3, cmp) * (1 - gone), ghost = 1 - wrote, lw = small ? 1.5 : 2
      if (dim * ghost > 0) for (let i = 0; i < N; i++) { const q = PATTERNS[i]; if (q.fresh) continue; const on = hot === i; paint((d) => d.i === i, q.lv === 'warn' ? pal.amber : q.lv === 'error' ? pal.red : on ? pal.accent : pal.grey, show * (hot >= 0 && !on ? 0.22 : q.lv === 'debug' ? 0.55 : 0.95) * dim * ghost, on ? lw + 1.6 : lw) }
      const loose = span(p, 0.66, 0.71), fresh = (1 - span(out, 0.86, 1)) * Math.max(ghost, loose)
      if (fresh > 0) for (let i = 0; i < N; i++) if (PATTERNS[i].fresh) paint((d) => d.i === i, pal.red, show * fresh * (hot >= 0 && hot !== i ? 0.3 : 1), lw + 0.4 + cmp * 0.9 + (hot === i ? 1.4 : 0))
      if (wrote > 0) {
        if (!layers) write()
        g.globalAlpha = wrote * dim * (hot >= 0 ? 0.25 : 1); if (dim > 0) g.drawImage(layers[0], 0, 0, W, H)
        g.globalAlpha = wrote * (1 - loose) * (hot >= 0 ? 0.25 : 1); if (loose < 1) g.drawImage(layers[1], 0, 0, W, H)
        if (hot >= 0 && gone < 1) { g.globalAlpha = 1 - gone; glyphs(g, hot, tint(hot) === pal.soft ? pal.accent : tint(hot), 600) }
      }
      labels(span(fold, 0.86, 1) * (1 - gone), cmp); core(show * (1 - gone), fold, cmp)
    }
    g.globalAlpha = 1
    const pk = ease(span(p, 0.72, 0.84)); packet.style.setProperty('--pk', pk.toFixed(3)); packet.style.setProperty('--fill-bars', span(out, 0.8, 1).toFixed(3)); packet.classList.toggle('on', pk > 0)
  }

  /** The number in the middle: lines, then patterns, then the ones that are new. */
  function core(a, fold, cmp) {
    const u = 1 - (1 - span(fold, 0.05, 0.9)) ** 3, n = cmp > 0.5 ? 2 : Math.round(Math.exp(mix(Math.log(words.total), Math.log(N), u))), f = Math.abs(cmp - 0.5) * 2, k = C.R * 0.17
    if (fold < 1) { g.globalAlpha = a * 0.8; g.fillStyle = pal.bg; g.beginPath(); g.arc(C.x, C.y, C.R * 0.2, 0, TAU); g.fill() }
    g.globalAlpha = a * f; g.textAlign = 'center'; g.textBaseline = 'middle'; g.fillStyle = cmp > 0.5 ? pal.redText : pal.ink; g.font = `660 ${n > 9999 ? k * 0.72 : k}px Mona, system-ui, sans-serif`; g.fillText(num.format(n), C.x, C.y - k * 0.2)
    g.fillStyle = pal.faint; g.font = `500 ${Math.max(10, k * 0.23)}px Mona, "PingFang SC", "Microsoft YaHei", system-ui, sans-serif`; g.fillText(cmp > 0.5 ? words.core[2] : n === N ? words.core[1] : words.core[0], C.x, C.y + k * 0.48)
  }

  /** Clock around the rings and the deploy as a ray from the centre. */
  function labels(a, cmp) {
    if (a <= 0) return
    const R = C.R; g.font = `500 ${small ? 11 : 13 * zoom}px Mona, system-ui, sans-serif`; g.textBaseline = 'middle'
    for (let h = 0; h < 6; h++) { const th = TOP + (h / 6) * TAU, r = R * wob(th) + (small ? 15 : 22), x = C.x + Math.cos(th) * r, y = C.y + Math.sin(th) * r; if (h === 4) continue; g.globalAlpha = a; g.fillStyle = pal.faint; g.textAlign = Math.abs(Math.cos(th)) < 0.1 ? 'center' : Math.cos(th) > 0 ? 'left' : 'right'; g.fillText(`${13 + h}:30`, x, y) }
    const th = TOP + DEPLOY * TAU, r0 = R * 0.2, r1 = mix(r0, R * wob(th) + (small ? 12 : 26), ease(Math.max(cmp, 0.0))), txt = 'checkout 1.5.0', cx = Math.cos(th), sy = Math.sin(th)
    if (cmp > 0) {
      g.globalAlpha = a; g.strokeStyle = pal.ink; g.lineWidth = 1.5; g.beginPath(); g.moveTo(C.x + cx * r0, C.y + sy * r0); g.lineTo(C.x + cx * r1, C.y + sy * r1); g.stroke()
      const k = span(cmp, 0.6, 1); g.globalAlpha = a * k; g.font = `640 ${small ? 11.5 : 14 * zoom}px Mona, system-ui, sans-serif`; const w = g.measureText(txt).width + 18, x = Math.max(8, C.x + cx * r1 - w * 0.8), y = C.y + sy * r1 + 12; g.fillStyle = pal.ink; g.beginPath(); g.roundRect(x, y - 12, w, 25, 7); g.fill(); g.fillStyle = pal.bg; g.textAlign = 'left'; g.fillText(txt, x + 9, y + 1)
    }
  }

  function ui() {
    const at = p < 0.075 ? 0 : p < 0.17 ? -1 : p < 0.46 ? 1 : p < 0.72 ? 2 : 3
    if (at !== cap) { cap = at; caps.forEach((c, i) => { c.classList.toggle('on', i === at); c.inert = i !== at }); packet.inert = at !== 3; steps.forEach((b, i) => (i === Math.max(0, at) ? b.setAttribute('aria-current', 'step') : b.removeAttribute('aria-current'))) }
    steps.forEach((b, i) => b.style.setProperty('--f', i === Math.max(0, at) ? 1 : 0))
  }

  steps.forEach((b, i) => b.addEventListener('click', () => { const max = root.offsetHeight - innerHeight; scrollTo({ top: root.offsetTop + STOPS[i] * max, behavior: still.matches ? 'instant' : 'smooth' }) }))
  const setPause = (v) => { paused = v; pauseBtn.setAttribute('aria-pressed', v); pauseBtn.setAttribute('aria-label', v ? words.play : words.pause); kick() }
  pauseBtn.addEventListener('click', () => setPause(!paused)); if (paused) setPause(true)
  pats.addEventListener('pointerover', (e) => { const li = e.target.closest('[data-p]'); hot = li ? +li.dataset.p : -1; kick() }); pats.addEventListener('pointerleave', () => { hot = -1; kick() })
  addEventListener('scroll', kick, { passive: true })
  // Several causes in one frame (fonts, size, theme) rebuild the scene once, and it is drawn in the same frame.
  const again = () => { if (ready && !due) due = requestAnimationFrame((now) => { due = 0; size(); measure(); cancelAnimationFrame(raf); frame(now); cv.classList.add('in'); idle(() => { if (!layers) write() }) }) }
  new ResizeObserver(again).observe(stage); new IntersectionObserver(([e]) => { seen = e.isIntersecting; kick() }).observe(stage)
  still.addEventListener('change', () => setPause(still.matches)); addEventListener('themechange', again); matchMedia('(prefers-color-scheme: dark)').addEventListener('change', again)
  ui()
  // The text is readable at once; the scene is built when its fonts are there, or after a moment without them.
  const fonts = Promise.all(['400 13px Cascadia', '600 13px Cascadia', '600 13px Mona'].map((f) => document.fonts.load(f))), start = () => { ready = true; again() }
  Promise.race([fonts, new Promise((r) => setTimeout(r, 1200))]).then(start, start); fonts.then(again, () => {})
}
