import { BENCH, CHANNELS, CHAOS, CLIENTS, CMD, DASH, ERROR_TYPES, HOSTING, INCIDENT, LIMITS, LOAD, MORE, WATCH, PATTERNS, SHIPPERS, TOOLS, TOTAL, VERSION } from './facts.js'
import { LANGS, REPO, SITE_URL } from './config.js'
import { BINS, DEPLOY_BIN, lines, series } from './demo.js'
import { mask, pattern } from './rules.js'
import { PACKET } from './packet.js'
import en from './i18n/en.js'
import tr from './i18n/tr.js'
import zh from './i18n/zh.js'
import fr from './i18n/fr.js'

// French puts a space before : ; ? ! and inside « »; it must not break the line there.
const typo = (o) => (typeof o === 'string' ? o.replace(/ ([:;?!»%])/g, '\u00a0$1').replace(/« /g, '«\u00a0').replace(/(\d) (h|Go|Mo|ms|millions)\b/g, '$1\u00a0$2') : Array.isArray(o) ? o.map(typo) : Object.fromEntries(Object.entries(o).map(([k, v]) => [k, typo(v)])))
const T = { en, tr, zh, fr: typo(fr) }
// Every language must have exactly the keys of English; a gap stops the build.
const keys = (o, p = '') => Object.entries(o).flatMap(([k, v]) => (v && typeof v === 'object' ? keys(v, p + k + '.') : [p + k]))
for (const [l, t] of Object.entries(T)) { const a = new Set(keys(en)), b = new Set(keys(t)), d = [...[...a].filter((k) => !b.has(k)), ...[...b].filter((k) => !a.has(k))]; if (d.length) throw new Error(`i18n/${l}.js differs from en.js: ${d.join(', ')}`) }
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c])
const fill = (s, v) => s.replace(/\{(\w+)\}/g, (m, k) => v[k] ?? m)
/** Placeholders such as {OrderId} and <email:…> get their own tone. */
const tone = (s) => esc(s).replace(/\{\w+\}|&lt;\*&gt;|&lt;[a-z]+:[0-9a-f]{8}&gt;/g, (m) => `<b class="v">${m}</b>`)
const lv = (l) => `<span class="lv ${l}"><i></i>${l}</span>`
const icon = {
  pause: '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M4 3h3v10H4zM9 3h3v10H9z"/></svg>', play: '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M4.5 2.5v11l9-5.500z"/></svg>',
  copy: '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M5.500 5.500v-3h8v8h-3M2.500 5.500h8v8h-8z"/></svg>',
  menu: '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M1.500 4h13v1.500h-13zM1.500 10.500h13V12h-13z"/></svg>',
  theme: '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M8 1.500a6.500 6.500 0 1 0 0 13zM8 1.500v1.200a5.300 5.300 0 0 1 0 10.600v1.200a6.500 6.500 0 0 0 0-13z"/></svg>',
}

export function pages({ css, js, fonts, dev }) {
  return Object.fromEntries(LANGS.map((l) => [l.path, page(l, { css, js, fonts, dev })]))
}

/** One page for every wrong address, so it speaks all four languages. */
export function lost({ css }) {
  return `<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex"><meta name="color-scheme" content="light dark"><title>404 | Ringpine</title><link rel="icon" href="/favicon.svg" type="image/svg+xml">
<style>${css}</style></head><body><main class="lost wrap"><h1>404</h1><ul>${LANGS.map((l) => `<li lang="${l.hreflang ?? l.code}"><a href="${l.path}">${T[l.code].nav.lost}<b>${l.name}</b></a></li>`).join('')}</ul></main></body></html>`
}

function page(lang, { css, js, fonts, dev }) {
  const t = T[lang.code], nf = (n, o) => new Intl.NumberFormat(lang.code, o).format(n).replace(/\u202f/g, '\u00a0'), ms = (n) => nf(n) + ' ms', url = SITE_URL + lang.path
  const copy = (text, label = t.copy) => `<button type="button" class="copy" data-copy="${esc(text)}" aria-label="${label}">${icon.copy}<span>${label}</span></button>`
  const code = (text, name) => `<div class="code" translate="no" role="group" aria-label="${esc(name)}"><pre tabindex="0"><code>${esc(text)}</code></pre>${copy(text)}</div>`
  const fact = { total: nf(TOTAL), n: PATTERNS.length }
  const ld = { '@context': 'https://schema.org', '@type': 'SoftwareApplication', name: 'Ringpine', description: t.meta.desc, url, applicationCategory: 'DeveloperApplication', operatingSystem: 'Linux, Docker, Kubernetes', softwareVersion: VERSION, license: 'https://www.apache.org/licenses/LICENSE-2.0', isAccessibleForFree: true, offers: { '@type': 'Offer', price: '0', priceCurrency: 'USD' }, downloadUrl: REPO, sameAs: [REPO], inLanguage: lang.hreflang ?? lang.code, image: SITE_URL + '/og.png', publisher: { '@type': 'Organization', name: 'Milvasoft' } }
  const client = { total: TOTAL, core: t.scene.core, copied: t.copied, copyFail: t.copyFail, copy: t.copy, pause: t.scene.pause, play: t.scene.play, lang: lang.code, logs: t.logs, alerts: t.alerts, host: t.host.n }
  const preload = fonts.filter((f) => /\/(mona-latin|mono-latin-400)-/.test(f) && !f.includes('latin-ext')).map((f) => `<link rel="preload" href="${f}" as="font" type="font/woff2" crossorigin>`).join('')

  return `<!doctype html>
<html lang="${lang.hreflang ?? lang.code}">
<head>
<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>${esc(t.meta.title)}</title><meta name="description" content="${esc(t.meta.desc)}">
<link rel="canonical" href="${url}">${LANGS.map((l) => `<link rel="alternate" hreflang="${l.hreflang ?? l.code}" href="${SITE_URL + l.path}">`).join('')}<link rel="alternate" hreflang="x-default" href="${SITE_URL}/">
<meta property="og:type" content="website"><meta property="og:site_name" content="Ringpine"><meta property="og:title" content="${esc(t.meta.title)}"><meta property="og:description" content="${esc(t.meta.desc)}"><meta property="og:url" content="${url}"><meta property="og:locale" content="${lang.og}"><meta property="og:image" content="${SITE_URL}/og.png"><meta property="og:image:width" content="1200"><meta property="og:image:height" content="630"><meta property="og:image:alt" content="${esc(t.meta.ogAlt)}"><meta name="twitter:card" content="summary_large_image">
<meta name="theme-color" content="#f4f5f4" media="(prefers-color-scheme: light)"><meta name="theme-color" content="#0b0d0c" media="(prefers-color-scheme: dark)"><meta name="color-scheme" content="light dark">
<link rel="icon" href="/favicon.svg" type="image/svg+xml">${preload}
<script>document.documentElement.classList.add('js');try{var m=localStorage.getItem('theme');if(m)document.documentElement.dataset.theme=m}catch(e){}</script>
<style>${css}</style>
<script type="application/ld+json">${JSON.stringify(ld).replace(/</g, '\\u003c')}</script>
</head>
<body>
<a class="skip" href="#main">${t.skip}</a>
<header class="top">
  <a class="brand" href="${lang.path}" aria-label="Ringpine"><img class="onlight" src="/symbol.svg" alt="" width="30" height="30"><img class="ondark" src="/symbol-dark.svg" alt="" width="30" height="30"><span translate="no">Ringpine</span></a>
  <nav aria-label="${t.nav.label}">${links(true)}</nav>
  <div class="tools"><details class="langs" data-tour="nav-language"><summary aria-label="${t.nav.lang}: ${lang.name}">${lang.name}</summary><ul>${LANGS.map((l) => `<li><a href="${l.path}" lang="${l.hreflang ?? l.code}" hreflang="${l.hreflang ?? l.code}"${l === lang ? ' aria-current="page"' : ''}>${l.name}</a></li>`).join('')}</ul></details>
  <button type="button" class="round" data-theme-switch data-tour="nav-theme" aria-label="${t.nav.theme}" title="${t.nav.theme}">${icon.theme}</button><a class="btn small" href="${REPO}" data-tour="nav-github">${t.nav.github}</a>
  <details class="langs burger"><summary aria-label="${t.nav.menu}" title="${t.nav.menu}">${icon.menu}</summary><nav aria-label="${t.nav.menu}"><ul>${['how', 'agents', 'inputs', 'host', 'limits'].map((k) => `<li><a href="#${k}">${t.nav[k]}</a></li>`).join('')}<li><a href="${REPO}">${t.nav.github}</a></li></ul></nav></details></div>
</header>
<main id="main" tabindex="-1">
${scene()}${how()}${agents()}${logs()}${trace()}${alerts()}${loss()}${inputs()}${host()}${watch()}${more()}${limits()}${start()}
</main>
<footer class="foot wrap">
  <a class="brand" href="#top"><img class="onlight" src="/symbol.svg" alt="" width="30" height="30"><img class="ondark" src="/symbol-dark.svg" alt="" width="30" height="30"><span translate="no">Ringpine</span></a>
  <ul><li><a href="${REPO}">${t.nav.github}</a></li><li><a href="${REPO}/blob/master/CHANGELOG.md">${t.footer.changes}</a></li><li><a href="${REPO}/blob/master/docs/operations.md">${t.start.open.docs}</a></li><li><a href="${REPO}/blob/master/LICENSE">${t.footer.licence}</a></li></ul>
  <ul class="fl">${LANGS.map((l) => `<li><a href="${l.path}" lang="${l.hreflang ?? l.code}"${l === lang ? ' aria-current="page"' : ''}>${l.name}</a></li>`).join('')}</ul>
  <p>${t.footer.by}. ${t.footer.privacy}</p>
</footer>
<p class="sr" role="status" id="say"></p>
<script type="application/json" id="i18n">${JSON.stringify(client).replace(/</g, '\\u003c')}</script>
<script type="module" src="${js}"></script>${dev ? '<script>new EventSource("/__reload").onmessage=function(){location.reload()}</script>' : ''}
</body></html>`

  function links(tag) { return ['how', 'agents', 'inputs', 'host', 'limits'].map((k) => `<a href="#${k}"${tag ? ` data-tour="nav-${k}"` : ''}>${t.nav[k]}</a>`).join('') }

  function scene() {
    const I = INCIDENT, s = t.scene, p = t.packet
    const packet = `<article class="packet" id="packet" aria-labelledby="pk">
      <header><h3 id="pk">${fill(p.title, { ...I, count: nf(I.count) })}</h3><p>${fill(p.first, I)}</p></header>
      <section class="pnew"><h4>${p.fresh}</h4><div><p class="mono strong">${tone(PATTERNS[10].t)}</p><p class="meta">${lv('error')} <b>${I.service}</b> <span class="mono">${I.type}</span></p></div>
        <div class="bars" id="bars" role="img" aria-label="${p.before} 17:30: ${p.none}. 17:30–19:30: ${I.count}">${Array.from({ length: 12 }, () => '<i class="zero"></i>').join('')}${I.bars.map((b) => `<i style="--h:${(b / 47).toFixed(3)}"></i>`).join('')}<span>${I.to}</span></div></section>
      <section><h4>${p.deploy}</h4><div><p><b>${I.service}</b> <span class="mono">${I.from} → <b>${I.to}</b></span></p><p class="meta">${I.note} <span class="mono">${I.commit}</span></p></div></section>
      <section><h4>${p.line}</h4><div><p class="mono hot">${I.file}:<b>${I.line}</b></p><p class="meta"><span class="mono">${I.fn}</span>, ${p.changed}</p></div></section>
      <section class="preq"><h4>${p.request}</h4><ol>${I.chain.map((c) => `<li class="${c.lv}"><span class="mono n">+${c.ms} ms</span><span class="mono m">${tone(c.m)}</span></li>`).join('')}</ol></section>
      <footer>${fill(p.tokens, { tokens: nf(I.tokens) })}</footer></article>`
    return `<section class="scene" id="top" aria-label="${s.label}"><div class="stage">
      <canvas id="flood" aria-hidden="true"></canvas>
      <div class="caps">
        <div class="cap hero" data-cap="0"><h1>${t.hero.h}</h1><p>${t.hero.p}</p><p class="acts"><a class="btn main" href="#start" data-tour="hero-install">${t.hero.start}</a><a class="btn" href="${REPO}">${t.hero.code}</a></p></div>
        <div class="cap" data-cap="1"><h2>${fill(s.fold.h, fact)}</h2><p>${s.fold.p}</p><p class="sr">${fill(s.ringsAlt, fact)}</p>
          <ul class="pats" id="pats">${PATTERNS.map((x, i) => `<li data-p="${i}" class="${x.lv}"><i></i><span class="mono">${tone(x.t)}</span><b>${nf(x.n)}</b></li>`).join('')}</ul></div>
        <div class="cap" data-cap="2"><h2>${s.compare.h}</h2><p>${s.compare.p}</p></div>
        <div class="cap" data-cap="3"><h2>${s.packet.h}</h2><p>${s.packet.p}</p><p class="meta">${t.sample}</p></div>
      </div>
      <div class="slot">${packet}</div>
      <div class="ctl"><button type="button" class="round" id="pause" aria-label="${s.pause}" aria-pressed="false">${icon.pause}${icon.play}</button><div class="steps">${s.steps.map((x, i) => `<button type="button" data-step="${i}">${x}</button>`).join('')}</div></div>
    </div></section>`
  }

  function how() {
    const h = t.how, m = mask(h.exLines[0])
    return `<section class="how wrap sec" id="how"><div class="head"><h2>${h.h}</h2><p>${h.p}</p></div>
      <div class="bench"><div class="field"><label for="line">${h.input}</label><textarea id="line" data-tour="try-line" rows="2" spellcheck="false" autocomplete="off" name="line">${esc(h.exLines[0])}</textarea><p class="ex"><span>${h.examples}</span>${h.ex.map((x, i) => `<button type="button" class="chip" data-ex="${esc(h.exLines[i])}">${x}</button>`).join('')}</p></div>
      <div class="res"><h3>${h.masked}</h3><output class="mono" for="line" id="masked">${tone(m)}</output><p>${h.maskedNote}</p></div>
      <div class="res"><h3>${h.pattern}</h3><output class="mono" for="line" id="pattern">${tone(pattern(m))}</output><p>${h.patternNote}</p></div></div></section>`
  }

  function agents() {
    const a = t.agents, max = BENCH.arms[0].tokens, method = REPO + '/blob/master/docs/measurements.md'
    const paint = (s) => esc(s).split('\n').map((l) => (/^#/.test(l) ? `<b>${l}</b>` : /NEW|GREW|strong match/.test(l) ? `<mark>${l}</mark>` : l)).join('\n')
    return `<section class="agents" id="agents"><div class="wrap"><div class="head"><h2>${a.h}</h2><p>${fill(a.p, { n: TOOLS.length })}</p></div>
      <div class="agrid"><figure class="raw"><figcaption><b>${a.packetLabel}</b><span>${a.packetNote}</span></figcaption><pre tabindex="0" lang="en">${paint(PACKET)}</pre></figure>
      <div class="side"><h3>${fill(a.benchH, { times: `<span class="nk">${nf(BENCH.times)}</span>` })}</h3><p>${fill(a.benchP, BENCH)}</p>
        <dl class="tok">${BENCH.arms.map((x) => `<div class="arm-${x.id}"><dt>${a[x.id]}</dt><dd><i style="--w:${(x.tokens / max).toFixed(4)}"></i><b>${nf(x.tokens)}</b> <span>${fill(a.right, { a: x.right, b: BENCH.runs })}</span></dd></div>`).join('')}</dl>
        <p class="meta">${a.benchNote} <a href="${method}">${a.method}</a></p></div></div>
      <div class="connect"><h3>${a.connect}</h3>${code(CMD.mcp, a.connect)}<p>${a.ask}</p></div></div></section>`
  }

  function logs() {
    const l = t.logs, rows = lines(9, { seed: 11, errors: 0.5, from: (19 * 60 + 29) * 60e3 + 50e3 }).reverse(), by = (k) => PATTERNS.reduce((m, p) => ({ ...m, [p[k]]: (m[p[k]] ?? 0) + p.n }), {})
    const group = (k, name) => `<fieldset><legend>${name}</legend>${Object.entries(by(k)).sort((x, y) => y[1] - x[1]).map(([v, n]) => `<label><input type="checkbox" name="${k}" value="${v}"><span>${k === 'lv' ? lv(v) : v}</span><b data-n="${k}:${v}">${nf(n)}</b></label>`).join('')}</fieldset>`
    return `<section class="logs sec" id="logs"><div class="wrap"><div class="head"><h2>${l.h}</h2><p>${l.p}</p></div>
      <div data-tabs class="views"><div role="tablist" class="seg" aria-label="${l.view}">${['lines', 'board'].map((x, i) => `<button type="button" role="tab" id="t-${x}" data-tour="logs-tab-${x}" aria-controls="p-${x}" aria-selected="${!i}"${i ? ' tabindex="-1"' : ''}><b>${l.views[i]}</b></button>`).join('')}</div>
      <div class="win" role="tabpanel" id="p-lines" aria-labelledby="t-lines"><form class="filters" aria-label="${l.level}, ${l.service}">${group('lv', l.level)}${group('svc', l.service)}<button type="reset" class="chip">${l.reset}</button></form>
      <div class="panel"><div class="sum"><p aria-live="polite"><b id="sum">${nf(TOTAL)}</b> ${l.lines}</p><ul class="legend"><li class="error"><i></i>${l.errors} <b id="ne">${nf(970)}</b></li><li class="warn"><i></i>${l.warnings} <b id="nw">${nf(295)}</b></li><li class="info"><i></i>${l.other} <b id="no">${nf(TOTAL - 1265)}</b></li></ul></div>
        <div class="chart" id="chart" role="img" aria-label="${l.chart}"></div>
        <ul class="rows" id="rows">${rows.map((r) => row(r)).join('')}</ul></div></div>${board()}</div><p class="meta">${t.sample}</p></div></section>`
  }
  function board() {
    const l = t.logs, d = l.dash, v = (x, m) => nf(x) + (m ? ' ms' : ''), name = { errors: l.errors, ...d }, svc = ['gateway', 'checkout', 'payment'], of = svc.map((s) => series.filter((_, i) => PATTERNS[i].svc === s && PATTERNS[i].lv === 'error')[0]), max = 100, W = 1000, H = 220, bw = W / BINS
    const bars = Array.from({ length: BINS }, (_, i) => { let y = H; const at = `${13 + Math.floor((30 + i * 10) / 60)}:${String((30 + i * 10) % 60).padStart(2, '0')}`; return svc.map((s, k) => { const h = (of[k][i] / max) * H; y -= h; return h ? `<rect class="c${k + 1}" x="${(i * bw + 1.5).toFixed(1)}" width="${(bw - 3).toFixed(1)}" y="${(y + (y + h < H ? 0 : 0)).toFixed(1)}" height="${Math.max(0, h - (y + h < H - 0.1 ? 2 : 0)).toFixed(1)}"/>` : '' }).join('') + `<rect class="hit" data-tip="${at}|${svc.map((s, k) => `${s} ${of[k][i]}`).join('|')}" x="${(i * bw).toFixed(1)}" width="${bw.toFixed(1)}" y="0" height="${H}"/>` }).join('')
    return `<div class="board off" role="tabpanel" id="p-board" aria-labelledby="t-board"><dl class="tiles">${DASH.map((x) => `<div><dt>${name[x.id]}</dt><dd><b>${v(x.now, x.ms)}</b><span>${fill(d.was, { v: v(x.was, x.ms) })}</span></dd></div>`).join('')}</dl>
      <div class="win pad"><div class="sum"><h3>${d.by}</h3><ul class="legend">${svc.map((s, k) => `<li><i class="k${k + 1}"></i>${s} <b>${nf(of[k].reduce((a, b) => a + b))}</b></li>`).join('')}</ul></div><div class="chart" data-tips role="img" aria-label="${d.by}: ${svc.map((s, k) => `${s} ${of[k].reduce((a, b) => a + b)}`).join(', ')}"><svg viewBox="0 0 ${W} ${H}" preserveAspectRatio="none" aria-hidden="true"><line class="grid" x1="0" x2="${W}" y1="0" y2="0" vector-effect="non-scaling-stroke"/><line class="grid" x1="0" x2="${W}" y1="${H}" y2="${H}" vector-effect="non-scaling-stroke"/>${bars}<line class="dep" x1="${DEPLOY_BIN * bw}" x2="${DEPLOY_BIN * bw}" y1="0" y2="${H}" vector-effect="non-scaling-stroke"/></svg><span class="chip2" style="left:${(DEPLOY_BIN / BINS) * 100}%">checkout 1.5.0</span><div class="hours">${[13, 14, 15, 16, 17, 18].map((h, i) => `<span style="left:${(i / 6) * 100}%">${h}:30</span>`).join('')}</div></div></div>
      <div class="win pad"><h3>${d.types}</h3><ul class="types">${ERROR_TYPES.map((e) => `<li style="--w:${(e.n / 418).toFixed(3)}"><span class="mono">${e.name}</span><b>${e.n}</b></li>`).join('')}</ul></div></div>`
  }
  function row(r) { return `<li class="${r.lv}"><span class="mono tm">${r.time}</span>${lv(r.lv)}<span class="sv">${r.svc}</span><span class="mono ms">${esc(r.m)}${r.x ? ` <em>${r.x}</em>` : ''}</span></li>` }

  function trace() {
    const c = t.trace, I = INCIDENT, W = 57
    return `<section class="trace wrap sec" id="trace"><div class="head"><h2>${c.h}</h2><p>${c.p}</p></div>
      <div class="win tr" id="tr" style="--now:1"><div class="trh"><p class="mono"><b>POST /checkout</b></p><p>${c.steps}</p></div>
      <div class="spans"><div class="axis mono" aria-hidden="true">${[0, 14, 29, 43, 57].map((x) => `<span style="--x:${x / W}">${x} ms</span>`).join('')}</div>
        <ul>${I.spans.map((s) => `<li class="${s.bad ? 'bad' : ''}" style="--d:${s.depth}"><span class="nm"><b>${s.name}</b> ${s.svc}</span><span class="tk" style="--x:${(s.at / W).toFixed(4)};--e:${((s.at + s.ms) / W).toFixed(4)}"><i data-at="${s.at}" data-ms="${s.ms}" style="--w:${(s.ms / W).toFixed(4)}"></i><em class="mono">${s.ms} ms</em></span></li>`).join('')}</ul></div>
      <div class="scrub"><button type="button" class="btn small" id="replay" data-tour="trace-replay">${icon.play}${c.play}</button><label class="sr" for="moment">${c.scrub}</label><input type="range" id="moment" min="0" max="57" value="57" step="1"><output class="mono" for="moment" id="momentv">57 ms</output></div>
      <ol class="rows tl">${I.chain.map((r) => `<li class="${r.lv}" data-at="${r.ms}"><span class="mono tm">+${r.ms} ms</span>${lv(r.lv)}<span class="sv">${r.svc}</span><span class="mono ms">${tone(r.m)}</span></li>`).join('')}</ol></div></section>`
  }

  function alerts() {
    const a = t.alerts, rule = (id, q) => `<li data-rule="${id}"><div><b>${a.r[id][0]}</b><span class="tag" hidden>${a.firing}</span><p>${a.r[id][1]}</p>${q ? `<p class="mono">${q}</p>` : ''}</div><label class="switch"><input type="checkbox" role="switch" checked aria-label="${esc(a.r[id][0])}"><i></i></label></li>`
    return `<section class="alerts sec" id="alerts"><div class="wrap"><div class="head"><h2>${a.h}</h2><p>${a.p}</p></div>
      <div class="agrid2"><div class="win"><h3>${a.rules}</h3><ul class="rules">${rule('fresh')}${rule('many', 'level >= error')}${rule('silent', 'level = info')}${rule('server')}</ul></div>
      <div class="bell"><div class="win"><h3>${a.history}</h3><ul id="bell" aria-live="polite"><li class="quiet">${a.quiet}</li></ul></div><p><button type="button" class="btn main" id="ship" data-tour="alerts-deploy">${a.ship}</button></p><p class="meta">${a.hint}</p><p>${fill(a.channels, { list: CHANNELS.join(', ') })}</p></div></div>
      <div class="issue"><div><h3>${a.issue.h}</h3><p>${a.issue.p}</p></div><ol>${a.issue.states.map((s, i) => `<li class="s${i}"><i></i>${s}</li>`).join('')}</ol></div></div></section>`
  }

  function loss() {
    const l = t.loss
    return `<section class="loss wrap sec" id="loss"><div class="head"><h2>${l.h}</h2><p>${l.p}</p></div>
      <div class="lgrid"><dl class="zeros"><div><dt>${l.cols[2]}</dt><dd>0</dd></div><div><dt>${l.cols[3]}</dt><dd>0</dd></div></dl><table><thead><tr>${l.cols.slice(0, 2).map((c) => `<th scope="col">${c}</th>`).join('')}</tr></thead><tbody>${CHAOS.map((c) => `<tr><th scope="row">${l.r[c.id][0]}</th><td>${fill(l.r[c.id][1], { n: nf(c.refused ?? 0) })}</td></tr>`).join('')}</tbody></table></div>
      <p class="big">${fill(l.speed, { peak: `<b>${nf(LOAD.peak)}</b>`, ms: LOAD.medianMs })}</p><p class="meta">${l.note} <a href="${REPO}/blob/master/docs/measurements.md">${t.agents.method}</a></p></section>`
  }

  function inputs() {
    const n = t.inputs
    return `<section class="inputs sec" id="inputs"><div class="wrap"><div class="head"><h2>${n.h}</h2><p>${n.p}</p></div>
      <div class="pick" data-tabs><div role="tablist" aria-label="${n.pick}">${CLIENTS.map((c, i) => `<button type="button" role="tab" id="t-${c.id}" data-tour="tab-${c.id}" aria-controls="p-${c.id}" aria-selected="${!i}"${i ? ' tabindex="-1"' : ''}><b>${c.id === 'browser' ? n.browser : c.name}</b><span>${c.also}</span></button>`).join('')}</div>
      <div class="panes">${CLIENTS.map((c, i) => `<div role="tabpanel" id="p-${c.id}" aria-labelledby="t-${c.id}"${i ? ' class="off"' : ''}><h3 class="njs">${c.id === 'browser' ? n.browser : c.name}</h3><h3>${n.install}</h3>${code(c.install, n.install)}<h3>${n.use}</h3>${code(c.code, n.use)}</div>`).join('')}</div></div>
      <div class="ship"><h3>${n.shipH}</h3><table><thead class="sr"><tr>${n.shipCols.map((c) => `<th scope="col">${c}</th>`).join('')}</tr></thead><tbody>${SHIPPERS.map((s) => `<tr><th scope="row">${s.name}</th><td>${s.from}</td><td class="mono"><span>localhost${s.at.startsWith(':') ? '' : ':8080'}</span>${s.at}</td></tr>`).join('')}</tbody></table><p>${n.version}</p></div></div></section>`
  }

  function host() {
    const h = t.host
    return `<section class="host wrap sec" id="host"><div class="head"><h2>${h.h}</h2><p>${h.p}</p></div>
      <div class="pick wide" data-tabs><div role="tablist" aria-label="${t.nav.host}">${HOSTING.map((c, i) => `<button type="button" role="tab" id="t-${c.id}" data-tour="tab-${c.id}" aria-controls="p-${c.id}" aria-selected="${!i}"${i ? ' tabindex="-1"' : ''}><b>${h.tabs[c.id]}</b></button>`).join('')}</div>
      <div class="panes">${HOSTING.map((c, i) => `<div role="tabpanel" id="p-${c.id}" aria-labelledby="t-${c.id}"${i ? ' class="off"' : ''}><div class="hc">${code(c.cmd, h.tabs[c.id])}<p>${h.d[c.id]}</p>${c.id === 'one' ? '' : `<p class="stop yjs"><button type="button" class="btn small" data-stop>${h.n.stop}</button><span role="status"></span></p>`}</div>${topo(c.id)}</div>`).join('')}</div></div></section>`
  }
  function topo(id) {
    const n = t.host.n, box = (x, y, w, name, sub = '', cls = '') => `<g class="nd ${cls}" transform="translate(${x} ${y})"><rect width="${w}" height="52" rx="10"/><text x="${w / 2}" y="${sub ? 23 : 31}">${name}</text>${sub ? `<text class="s" x="${w / 2}" y="40">${sub}</text>` : ''}</g>`
    const wire = (d, c = '') => `<path class="wr ${c}" d="${d}"/>`
    if (id === 'one') return `<svg class="topo" viewBox="0 0 560 240" role="img" aria-label="${n.apps}, ${n.server}, ${n.db}">${wire('M140 120H215')}${wire('M345 120H420')}${box(20, 94, 120, n.apps, '', 'app')}${box(215, 94, 130, n.server, n.queue, 'sv')}${box(420, 94, 120, n.db, '', 'db')}</svg>`
    const two = id === 'helm', sx = 190, sv = two ? [58, 130] : [94]
    return `<svg class="topo" viewBox="0 0 560 240" role="img" aria-label="${n.server} × ${sv.length}, ${n.db} × 4, ${n.keeper} × 3">${sv.map((y) => wire(`M120 120C155 120 155 ${y + 26} ${sx} ${y + 26}`)).join('')}${[14, 70, 126, 182].map((_, i) => sv.map((y) => wire(`M${sx + 120} ${y + 26}C350 ${y + 26} 350 ${34 + i * 46} 390 ${34 + i * 46}`, 'd' + i)).join('')).join('')}
      ${box(10, 94, 110, n.apps, '', 'app')}${sv.map((y) => box(sx, y, 120, n.server, n.queue, 'sv')).join('')}${[0, 1, 2, 3].map((i) => `<g class="nd db d${i}" transform="translate(390 ${14 + i * 46})"><rect width="150" height="40" rx="9"/><text x="75" y="25">${n.shard} ${i < 2 ? 1 : 2}${'ab'[i % 2]}</text></g>`).join('')}
      ${[0, 1, 2].map((i) => `<g class="nd kp" transform="translate(${390 + i * 52} 204)"><rect width="46" height="26" rx="7"/><text x="23" y="17">${n.keeper}</text></g>`).join('')}</svg>`
  }

  function more() { const m = t.more; return `<section class="more wrap sec" id="more"><h2>${fill(m.h, { v: VERSION })}</h2><dl>${MORE.map((id) => `<div><dt>${m.items[id][0]}</dt><dd>${m.items[id][1]}</dd></div>`).join('')}</dl></section>` }
  /** Parts that are written but not released. Everything drawn here is sample data and says so. */
  function watch() {
    const n = t.watch, pct = (x, d = 1) => nf(x, { style: 'percent', minimumFractionDigits: d, maximumFractionDigits: d }), at = Object.fromEntries(WATCH.nodes.map((x) => [x.id, x])), W = 116, H = 56
    const state = (x) => (x.kind ? x.kind : x.bad ? fill(n.map.bad, { p: pct(x.bad / x.all) }) : n.map.ok)
    const wire = ([a, b]) => { const p = at[a], q = at[b], x1 = p.x + W, y1 = p.y + H / 2, y2 = q.y + H / 2; return `<path class="wr${q.bad ? ' bad' : ''}" d="M${x1} ${y1}C${x1 + 26} ${y1} ${q.x - 26} ${y2} ${q.x} ${y2}"/>` }
    const label = WATCH.calls.map(([a, b]) => `${a} → ${b} (${state(at[b])})`).join(', ')
    const map = `<svg class="topo smap" viewBox="0 0 620 304" role="img" aria-label="${label}">${WATCH.calls.map(wire).join('')}${WATCH.nodes.map((x) => `<g class="nd ${x.kind ? 'dbs' : x.bad ? 'bad' : ''}" transform="translate(${x.x} ${x.y})"><rect width="${W}" height="${H}" rx="11"/><text x="${W / 2}" y="25">${x.id}</text><text class="s" x="${W / 2}" y="43">${state(x)}</text></g>`).join('')}</svg>`
    const T = WATCH.tall, down = ([a, b]) => { const x1 = T[a][0] + 54, y1 = T[a][1] + 54, x2 = T[b][0] + 54, y2 = T[b][1], m = (y1 + y2) / 2; return `<path class="wr${at[b].bad ? ' bad' : ''}" d="M${x1} ${y1}C${x1} ${m} ${x2} ${m} ${x2} ${y2}"/>` }
    const tall = `<svg class="topo smap tall" viewBox="0 0 340 328" role="img" aria-label="${label}">${WATCH.calls.map(down).join('')}${WATCH.nodes.map((x) => `<g class="nd ${x.kind ? 'dbs' : x.bad ? 'bad' : ''}" transform="translate(${T[x.id].join(' ')})"><rect width="108" height="54" rx="11"/><text x="54" y="24">${x.id}</text><text class="s" x="54" y="42">${state(x)}</text></g>`).join('')}</svg>`
    const meter = (v) => `<td><span class="mt${v >= 90 ? ' hot' : ''}"><i style="--v:${v / 100}"></i></span><b>${pct(v / 100, 0)}</b></td>`
    const hosts = `<table class="hosts"><thead><tr>${n.hosts.cols.map((c) => `<th scope="col">${c}</th>`).join('')}</tr></thead><tbody>${WATCH.hosts.map(([name, ...v]) => `<tr><th scope="row">${name}</th>${v.map(meter).join('')}</tr>`).join('')}</tbody><thead><tr><th scope="col">${n.hosts.box}</th><th scope="col">${n.hosts.cols[1]}</th><th scope="col">${n.hosts.cols[2]}</th><th scope="col">${n.hosts.state}</th></tr></thead><tbody>${WATCH.boxes.map(([name, ...v]) => `<tr><th scope="row">${name}</th>${v.map(meter).join('')}<td class="run">${n.hosts.run}</td></tr>`).join('')}</tbody></table>`
    const a = WATCH.alert, d = n.duty, w = { n: a.wait }
    const duty = `<div class="duty" id="duty" data-s="late"><div class="dt"><b>${fill(d.title, { n: a.disk, host: a.host })}</b><span>${fill(d.sub, { n: a.limit })}</span></div><ol><li><i></i>${fill(d.first, { to: a.first })}</li><li class="wait"><i></i><span class="w1">${fill(d.wait, w)}</span><span class="w2">${fill(d.late, w)}</span><span class="w3">${fill(d.taken, { to: a.second })}</span><em></em></li><li class="sec"><i></i>${fill(d.second, { to: a.second })}</li></ol><p class="yjs"><button type="button" class="btn small" id="take" data-tour="next-alert-take" data-again="${d.again}" data-ack="${d.ack}">${d.again}</button><span class="meta">${fill(d.note, w)}</span></p><p class="sr" role="status"></p></div>`
    const up = `<div class="stat"><div class="sh"><b>${n.up.page}</b><span><i></i>${n.up.state}</span></div>${WATCH.parts.map(([id, bad]) => {
      const lost = Object.values(bad).reduce((x, y) => x + y, 0), share = Math.floor(((WATCH.days * 1440 - lost) * 10000) / (WATCH.days * 1440)) / 10000
      const bars = { ok: '', deg: '', down: '' }; for (let i = 0; i < WATCH.days; i++) bars[!bad[i] ? 'ok' : bad[i] * 10 >= 1440 ? 'down' : 'deg'] += `M${i * 4} 0h2.7v30h-2.7z`
      return `<div class="sp"><h4>${n.up.parts[id]}</h4><p>${fill(n.up.share, { p: pct(share, share === 1 ? 0 : 2), n: WATCH.days })}</p><svg viewBox="0 0 358.7 30" preserveAspectRatio="none" aria-hidden="true">${Object.entries(bars).filter(([, v]) => v).map(([k, v]) => `<path class="${k}" d="${v}"/>`).join('')}</svg></div>`
    }).join('')}<p class="se"><span>${fill(n.up.from, { n: WATCH.days })}</span><span>${n.up.to}</span></p></div>`
    const ai = `<div class="chat"><p class="q">${n.ai.q}</p><ol>${WATCH.steps.map((s) => `<li class="mono" translate="no">${s}</li>`).join('')}</ol><p class="an">${fill(n.ai.a, { v: INCIDENT.to, n: INCIDENT.count, file: `<span class="mono">${INCIDENT.file}:${INCIDENT.line}</span>` })}</p><p class="ln">${n.ai.links.map((x, i) => `<a href="#${['how', 'logs', 'trace'][i]}" data-tour="next-ai-${['incident', 'pattern', 'trace'][i]}">${x}</a>`).join('')}</p></div>`
    const part = (id, art, tag = n.sample) => `<article class="nx n-${id}"><div class="nt"><h3>${n[id].h}</h3><p>${n[id].p}</p></div><div class="na">${art}<p class="meta">${tag}</p></div></article>`
    return `<section class="next sec" id="watch"><div class="wrap"><div class="head"><h2>${n.h}</h2><p>${n.p}</p></div><div class="ng">${part('map', map + tall, n.map.cap)}${part('hosts', hosts)}${part('duty', duty)}${part('up', up)}${part('ai', ai, n.ai.eg)}</div></div></section>`
  }
  function limits() { const m = t.limits; return `<section class="limits sec" id="limits"><div class="wrap"><div class="head"><h2>${m.h}</h2><p>${m.p}</p></div><ul>${LIMITS.map((id) => `<li><b>${fill(m.items[id][0], { v: VERSION })}</b> ${m.items[id][1]}</li>`).join('')}</ul></div></section>` }
  function start() {
    const s = t.start, o = s.open
    return `<section class="start" id="start"><div class="wrap"><div class="head"><h2>${s.h}</h2><p>${s.p}</p></div>
      <ol class="qs"><li><h3>${s.s1}</h3>${code(CMD.clone, s.s1)}</li><li><h3>${s.s2}</h3>${code(CMD.curl, s.s2)}</li><li><h3>${s.s3}</h3>${code(CMD.demo, s.s3)}</li></ol>
      <div class="open"><h3>${o.h.replace("Apache-2.0", '<span class="nw">$&</span>')}</h3><p>${o.p}</p><p class="acts"><a class="btn main" href="${REPO}">${t.hero.code}</a><a class="btn" href="${REPO}#readme">${o.readme}</a><a class="btn" href="${REPO}/issues">${o.issues}</a></p></div></div></section>`
  }
}

export const sitemap = () => `<?xml version="1.0" encoding="UTF-8"?>\n<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9" xmlns:xhtml="http://www.w3.org/1999/xhtml">\n${LANGS.map((l) => `<url><loc>${SITE_URL + l.path}</loc>${LANGS.map((x) => `<xhtml:link rel="alternate" hreflang="${x.hreflang ?? x.code}" href="${SITE_URL + x.path}"/>`).join('')}<xhtml:link rel="alternate" hreflang="x-default" href="${SITE_URL}/"/></url>`).join('\n')}\n</urlset>\n`
export const robots = () => `User-agent: *\nAllow: /\n\nSitemap: ${SITE_URL}/sitemap.xml\n`
