import { PATTERNS } from './facts.js'
import { BINS, DEPLOY_BIN, lines, series } from './demo.js'
import { mask, pattern } from './rules.js'
import { scene } from './scene.js'

// ---- the first paint skips the layout of everything below; it is then done section by section while the page is idle.
// A jump to a section needs the true heights, so it finishes the rest at once.
{
  const rest = [...document.querySelectorAll('main > .sec')], lay = (all) => { do rest.shift()?.classList.add('laid'); while (all && rest.length) }
  const next = () => { if (rest.length) { lay(); (window.requestIdleCallback ?? setTimeout)(next) } }
  if (location.hash) { lay(true); document.getElementById(location.hash.slice(1))?.scrollIntoView() } else addEventListener('load', () => setTimeout(next, 200))
  document.addEventListener('click', (e) => { if (e.target.closest?.('a[href^="#"]')) lay(true) }, true)
  addEventListener('beforeprint', () => lay(true))
}

const $ = (s, r = document) => r.querySelector(s), $$ = (s, r = document) => [...r.querySelectorAll(s)]
const t = JSON.parse($('#i18n').textContent), nf = (n) => new Intl.NumberFormat(t.lang).format(n).replace(/\u202f/g, '\u00a0'), calm = matchMedia('(prefers-reduced-motion: reduce)')
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]), tone = (s) => esc(s).replace(/\{\w+\}|&lt;\*&gt;|&lt;[a-z]+:[0-9a-f]{8}&gt;/g, (m) => `<b class="v">${m}</b>`)
const say = (s) => { $('#say').textContent = s }

scene($('#top'), t)

// ---- theme, language menu, copy
$('[data-theme-switch]').addEventListener('click', () => { const r = document.documentElement, dark = r.dataset.theme ? r.dataset.theme === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches; r.dataset.theme = dark ? 'light' : 'dark'; try { localStorage.setItem('theme', r.dataset.theme) } catch {} dispatchEvent(new Event('themechange')); paintBar() })
function paintBar() { const c = getComputedStyle(document.documentElement).getPropertyValue('--bg').trim(); for (const m of $$('meta[name=theme-color]')) { m.content = c; m.removeAttribute('media') } }
if (document.documentElement.dataset.theme) paintBar()
for (const menu of $$('.langs')) { document.addEventListener('click', (e) => { if (!menu.contains(e.target)) menu.open = false }); menu.addEventListener('keydown', (e) => { if (e.key === 'Escape') { menu.open = false; $('summary', menu).focus() } }); menu.addEventListener('click', (e) => { if (e.target.closest('a')) menu.open = false }) }
for (const b of $$('[data-copy]')) b.addEventListener('click', async () => { let ok = true; try { await navigator.clipboard.writeText(b.dataset.copy) } catch { ok = false; getSelection().selectAllChildren(b.parentNode.querySelector('code')) } const s = $('span', b); s.textContent = ok ? t.copied : t.copyFail; b.classList.add('done'); say(s.textContent); clearTimeout(b.t); b.t = setTimeout(() => { s.textContent = t.copy; b.classList.remove('done') }, 2000) })

// ---- paste a line
const line = $('#line'), run = () => { const m = mask(line.value); $('#masked').innerHTML = tone(m); $('#pattern').innerHTML = tone(pattern(m)) }
line.addEventListener('input', run); for (const b of $$('[data-ex]')) b.addEventListener('click', () => { line.value = b.dataset.ex; run() })

// ---- tabs
for (const box of $$('[data-tabs]')) {
  const tabs = $$('[role=tab]', box), pick = (i, focus) => tabs.forEach((x, k) => { const on = k === i; x.setAttribute('aria-selected', on); x.tabIndex = on ? 0 : -1; $('#' + x.getAttribute('aria-controls')).classList.toggle('off', !on); if (on && focus) x.focus() })
  tabs.forEach((x, i) => { x.addEventListener('click', () => pick(i)); x.addEventListener('keydown', (e) => { const n = tabs.length, to = { ArrowDown: i + 1, ArrowRight: i + 1, ArrowUp: i - 1, ArrowLeft: i - 1, Home: 0, End: n - 1 }[e.key]; if (to !== undefined) { e.preventDefault(); pick((to + n) % n, true) } }) })
}

// ---- log window
{
  const form = $('#p-lines form'), chart = $('#chart'), L = t.logs, pool = lines(900, { seed: 11, errors: 0.3, from: (19 * 60 + 8) * 60e3 }).reverse()
  const X = 1000, eH = 130, oY = 158, oH = 36, bw = X / BINS, id = (k, i) => `${k}${i}`; let bins = []
  chart.innerHTML = `<svg viewBox="0 0 ${X} 210" preserveAspectRatio="none" aria-hidden="true"><line class="grid" x1="0" x2="${X}" y1="0" y2="0" vector-effect="non-scaling-stroke"/><line class="grid" x1="0" x2="${X}" y1="${eH}" y2="${eH}" vector-effect="non-scaling-stroke"/>${Array.from({ length: BINS }, (_, i) => ['w', 'e', 'o'].map((k) => `<rect class="${k}" data-b="${id(k, i)}" x="${i * bw + 1.5}" width="${bw - 3}" y="${k === 'o' ? oY + oH : eH}" height="0"/>`).join('')).join('')}<line class="dep" x1="${DEPLOY_BIN * bw}" x2="${DEPLOY_BIN * bw}" y1="0" y2="${oY + oH}" vector-effect="non-scaling-stroke"/>${Array.from({ length: BINS }, (_, i) => `<rect class="hit" data-i="${i}" x="${i * bw}" width="${bw}" y="0" height="${oY + oH}"/>`).join('')}</svg><span class="chip2" style="left:${(DEPLOY_BIN / BINS) * 100}%">checkout 1.5.0</span><div class="hours">${[13, 14, 15, 16, 17, 18].map((h, i) => `<span style="left:${(i / 6) * 100}%">${h}:30</span>`).join('')}</div><div class="tipb"></div>`
  const tip = $('.tipb', chart), rect = Object.fromEntries($$('[data-b]', chart).map((r) => [r.dataset.b, r])), put = (r, y, h) => { r.style.y = y + 'px'; r.style.height = h + 'px' }
  const update = () => {
    const on = (k) => $$(`[name=${k}]:checked`, form).map((x) => x.value), lv = on('lv'), svc = on('svc'), ok = (p) => (!lv.length || lv.includes(p.lv)) && (!svc.length || svc.includes(p.svc))
    bins = Array.from({ length: BINS }, () => ({ e: 0, w: 0, o: 0 })); PATTERNS.forEach((p, i) => { if (ok(p)) series[i].forEach((n, b) => (bins[b][p.lv === 'error' ? 'e' : p.lv === 'warn' ? 'w' : 'o'] += n)) })
    const sum = (k) => bins.reduce((a, b) => a + b[k], 0), me = Math.max(1, ...bins.map((b) => b.e + b.w)), mo = Math.max(1, ...bins.map((b) => b.o)), s = eH / Math.max(me * 1.05, 10)
    bins.forEach((b, i) => { put(rect['e' + i], eH - b.e * s, b.e * s); put(rect['w' + i], eH - (b.e + b.w) * s, b.w * s); put(rect['o' + i], oY + oH - (b.o / mo) * oH, (b.o / mo) * oH) })
    $('#sum').textContent = nf(sum('e') + sum('w') + sum('o')); $('#ne').textContent = nf(sum('e')); $('#nw').textContent = nf(sum('w')); $('#no').textContent = nf(sum('o'))
    for (const b of $$('[data-n]', form)) { const [k, v] = b.dataset.n.split(':'), other = k === 'lv' ? svc : lv, o = k === 'lv' ? 'svc' : 'lv'; b.textContent = nf(PATTERNS.reduce((a, p) => a + (p[k] === v && (!other.length || other.includes(p[o])) ? p.n : 0), 0)) }
    const found = pool.filter((l) => ok(PATTERNS[l.p])).slice(0, 9)
    $('#rows').innerHTML = found.length ? found.map((r) => `<li class="${r.lv}"><span class="mono tm">${r.time}</span><span class="lv ${r.lv}"><i></i>${r.lv}</span><span class="sv">${r.svc}</span><span class="mono ms">${esc(r.m)}${r.x ? ` <em>${r.x}</em>` : ''}</span></li>`).join('') : `<li class="none">${L.empty}</li>`
  }
  form.addEventListener('change', update); form.addEventListener('reset', () => setTimeout(update)); form.addEventListener('submit', (e) => e.preventDefault())
  chart.addEventListener('pointermove', (e) => { const i = e.target.dataset?.i; if (i === undefined) return tip.classList.remove('on'); const b = bins[i], m = 13 * 60 + 30 + i * 10; tip.innerHTML = `<b>${Math.floor(m / 60)}:${String(m % 60).padStart(2, '0')}</b><br>${L.errors} ${nf(b.e)}<br>${L.warnings} ${nf(b.w)}<br>${L.other} ${nf(b.o)}`; tip.style.left = Math.min(92, Math.max(8, ((+i + 0.5) / BINS) * 100)) + '%'; tip.style.top = '40px'; tip.classList.add('on') })
  chart.addEventListener('pointerleave', () => tip.classList.remove('on')); update()
}

// ---- tooltips of charts made at build time
for (const box of $$('[data-tips]')) {
  const tip = document.createElement('div'); tip.className = 'tipb'; box.append(tip)
  box.addEventListener('pointermove', (e) => { const d = e.target.dataset?.tip; if (!d) return tip.classList.remove('on'); const [h, ...r] = d.split('|'), b = box.getBoundingClientRect(); tip.innerHTML = `<b>${h}</b><br>${r.join('<br>')}`; tip.style.left = Math.min(92, Math.max(8, ((e.clientX - b.left) / b.width) * 100)) + '%'; tip.style.top = '40px'; tip.classList.add('on') })
  box.addEventListener('pointerleave', () => tip.classList.remove('on'))
}

for (const s of $$('.topo')) new IntersectionObserver(([e]) => s.classList.toggle('run', e.isIntersecting)).observe(s)

// ---- stop a database of the cluster
for (const b of $$('[data-stop]')) b.addEventListener('click', () => { const svg = b.closest('[role=tabpanel]').querySelector('.topo'), off = svg.classList.toggle('down'); b.textContent = off ? t.host.back : t.host.stop; b.nextElementSibling.textContent = off ? t.host.took : '' })

// ---- trace replay
{
  const r = $('#moment'), box = $('#tr'), bars = $$('[data-ms]', box), rows = $$('.tl li', box); let raf = 0
  const set = (v) => { r.value = v; r.style.setProperty('--v', v / 57); $('#momentv').textContent = Math.round(v) + ' ms'; for (const b of bars) { const a = +b.dataset.at, m = +b.dataset.ms, w = Math.max(0, Math.min(m, v - a)); b.style.setProperty('--w', w / 57); b.nextElementSibling.style.opacity = v >= a + m ? 1 : 0 } for (const x of rows) x.classList.toggle('later', +x.dataset.at > v) }
  const play = () => { cancelAnimationFrame(raf); if (calm.matches) return set(57); const s = performance.now(), go = (n) => { const v = Math.min(57, ((n - s) / 3200) * 57); set(v); if (v < 57) raf = requestAnimationFrame(go) }; raf = requestAnimationFrame(go) }
  r.addEventListener('input', () => { cancelAnimationFrame(raf); set(+r.value) }); $('#replay').addEventListener('click', play)
  once(box, play)
}
function once(el, fn, threshold = 0.45) { new IntersectionObserver(([e], o) => { if (e.isIntersecting) { o.disconnect(); fn() } }, { threshold }).observe(el) }

// ---- alerts
{
  const A = t.alerts, b = $('#ship'), bell = $('#bell'), quiet = bell.innerHTML; let done = false, timers = []
  const tag = (id, v) => { $(`[data-rule=${id}] .tag`).hidden = !v }, on = (id) => $(`[data-rule=${id}] input`).checked
  const ring = (id, html) => { if (!on(id)) return; $('.quiet', bell)?.remove(); tag(id, true); bell.insertAdjacentHTML('afterbegin', html) }
  b.addEventListener('click', () => {
    timers.forEach(clearTimeout); done = !done; b.textContent = done ? A.again : A.ship
    if (!done) { bell.innerHTML = quiet; tag('fresh', false); tag('many', false); return }
    const wait = calm.matches ? [0, 0] : [500, 1700]
    timers = [setTimeout(() => ring('fresh', `<li><b><i></i>${A.e.fresh}</b><p class="mono">Coupon could not be applied to order {OrderId}</p></li>`), wait[0]), setTimeout(() => ring('many', `<li><b class="warn"><i></i>${A.r.many[0]}</b><p>${A.e.many}</p></li>`), wait[1])]
  })
}

// ---- an alert that is acknowledged, or passed on
{
  const box = $('#duty'), b = $('#take'), say = $('[role=status]', box); let timer
  const to = (s) => { box.dataset.s = s; b.textContent = s === 'wait' ? b.dataset.ack : b.dataset.again; say.textContent = s === 'wait' ? '' : $(s === 'late' ? '.sec' : '.w3', box).textContent }
  b.addEventListener('click', () => { clearTimeout(timer); if (box.dataset.s === 'wait') return to('taken'); to('wait'); timer = setTimeout(() => to('late'), 6000) })
}
