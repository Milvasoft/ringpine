import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { ago, fine, num, percent, short, t, tf } from '../i18n'
import { BOX, layers } from '../layers'
import { qs, quote, setParams, useApi, useLocation, useProjects, useRange, useScope } from '../lib'
import { RangePicker } from '../range'
import { Bar, Drawer, Empty, Err, Head, Icon, InfoTip, Link, ProjectTag, Segments } from '../ui'
import { dur } from '../units'
import { ServiceFilter } from './Patterns'

type Kind = 'service' | 'db' | 'queue' | 'external' | 'hidden'
interface Node { id: string; kind: Kind; name: string; project: string; system: string; count: number; errors: number; q: number[] | null }
interface Edge { from: string; to: string; count: number; errors: number; q: number[] | null }
interface MapData { from: string; to: string; until: string; since: string; seconds: number; nodes: Node[]; edges: Edge[]; more: number }

const ICON: Record<Kind, string> = { service: 'services', db: 'disk', queue: 'list', external: 'lang', hidden: 'shield' }
const share = (x: { count: number; errors: number }) => x.errors / Math.max(1, x.count)
/** Tek tük hata resmi kızartmaz; işaret, isteklerin yüzde birinden sonra çıkar. */
const bad = (x: { count: number; errors: number }) => share(x) >= 0.01
const edgeId = (e: Edge) => `${e.from}>${e.to}`

export function ServiceMap() {
  const { params } = useLocation(), range = useRange('1h'), r = useApi<MapData>('/map' + qs({ ...range, env: params.get('env') }), 60_000), only = params.get('service') ?? '', view = params.get('view') === 'table' ? 'table' : 'map', [sel, setSel] = useState<string | null>(null)
  const d = useMemo(() => {
    if (!r.data || !only) return r.data
    // Bir servis seçiliyse o ve doğrudan komşuları
    const mine = new Set(r.data.nodes.filter((n) => n.kind === 'service' && n.name === only).map((n) => n.id)), edges = r.data.edges.filter((e) => mine.has(e.from) || mine.has(e.to)), ids = new Set([...mine, ...edges.flatMap((e) => [e.from, e.to])])
    return { ...r.data, nodes: r.data.nodes.filter((n) => ids.has(n.id)), edges }
  }, [r.data, only])
  const behind = d && Date.parse(d.to) - Date.parse(d.until) > 5 * 60_000 && Date.parse(d.until) < Date.now() - 5 * 60_000
  return (
    <div className="page">
      <Head title={t('map')} tip={t('apmMapTip')}><ServiceFilter /><RangePicker fallback="1h" tour="map-range" /><Segments label={t('apmView')} tour="map-view" value={view} onChange={(v) => setParams({ view: v === 'table' ? v : null })} items={[{ id: 'map', label: t('apmMapView'), icon: 'map' }, { id: 'table', label: t('tableView'), icon: 'table' }]} /></Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      {behind && d.nodes.length > 0 && <div className="note" role="status">{tf('apmMapBehind', { when: ago(d.until) })}</div>}
      {d && d.more > 0 && <div className="note" role="status">{tf('apmMapMore', { n: num(d.more) })}</div>}
      <div className="card"><Bar on={r.loading} />{d && (d.nodes.length ? (view === 'map' ? <Graph d={d} sel={sel} onPick={setSel} /> : <Table d={d} onPick={setSel} />) : <Empty title={t('apmNoMap')} text={t('apmNoMapText')}><Link className="btn" to="/connect?group=traces">{t('connectTraces')}</Link></Empty>)}</div>
      {d && sel && <Detail d={d} sel={sel} range={range} onPick={setSel} onClose={() => setSel(null)} />}
    </div>
  )
}
const nameOf = (n?: Node) => (!n ? '' : n.kind === 'hidden' ? t('apmHidden') : n.name || n.system || t('apmUnknown'))
const kindOf = (n: Node) => t(`apmKind.${n.kind}`) + (n.system && n.system !== n.name ? ` · ${n.system}` : '')
const perMin = (n: number, d: MapData) => (n * 60) / d.seconds
const rate = (n: number, d: MapData) => { const v = perMin(n, d); return `${v >= 10_000 ? short(v) : fine(v)}${t('apmPerMin')}` }

function Graph({ d, sel, onPick }: { d: MapData; sel: string | null; onPick: (id: string) => void }) {
  // Yerleşim yalnızca kutu ya da ok kümesi değişince yeniden hesaplanır; sayılar yenilenirken resim oynamaz
  const shape = JSON.stringify([d.nodes.map((n) => n.id).sort(), d.edges.map(edgeId).sort()])
  const { at, w, h } = useMemo(() => layers(d.nodes.map((n) => n.id), d.edges), [shape]) // eslint-disable-line
  const box = useRef<SVGSVGElement>(null), [v, setV] = useState({ x: 24, y: 24, k: 1 }), drag = useRef<{ x: number; y: number; moved: boolean } | null>(null), [over, setOver] = useState<string | null>(null), [glides, setGlides] = useState(false)
  const zoom = (f: number, cx?: number, cy?: number) => setV((o) => { const r = box.current!.getBoundingClientRect(), k = Math.max(0.2, Math.min(2.5, o.k * f)), px = cx ?? r.width / 2, py = cy ?? r.height / 2; return { k, x: px - ((px - o.x) * k) / o.k, y: py - ((py - o.y) * k) / o.k } })
  const fit = () => { const r = box.current?.getBoundingClientRect(); if (!r) return; const k = Math.max(0.2, Math.min(1, (r.width - 48) / w, (r.height - 48) / h)); setV({ k, x: (r.width - w * k) / 2, y: (r.height - h * k) / 2 }) }
  useEffect(fit, [w, h]) // eslint-disable-line
  useEffect(() => {
    const el = box.current!, wheel = (e: WheelEvent) => { if (!e.ctrlKey && !e.metaKey) return; e.preventDefault(); const r = el.getBoundingClientRect(); zoom(Math.exp(-e.deltaY / 300), e.clientX - r.left, e.clientY - r.top) }
    el.addEventListener('wheel', wheel, { passive: false }); return () => el.removeEventListener('wheel', wheel)
  }, [])
  const most = Math.max(1, ...d.edges.map((e) => e.count)), node = new Map(d.nodes.map((n) => [n.id, n])), focus = over ?? sel
  const near = focus !== null && new Set(d.edges.filter((e) => edgeId(e) === focus || e.from === focus || e.to === focus).flatMap((e) => [edgeId(e), e.from, e.to]).concat(focus))
  const press = (id: string) => ({ tabIndex: 0, role: 'button', onClick: () => { if (!drag.current?.moved) onPick(id) }, onKeyDown: (e: React.KeyboardEvent) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); onPick(id) } }, onMouseEnter: () => setOver(id), onMouseLeave: () => setOver(null), onFocus: () => setOver(id), onBlur: () => setOver(null) })
  const keys = (e: React.KeyboardEvent) => {
    const m: Record<string, [number, number]> = { ArrowLeft: [60, 0], ArrowRight: [-60, 0], ArrowUp: [0, 60], ArrowDown: [0, -60] }
    if (m[e.key]) { e.preventDefault(); setV((o) => ({ ...o, x: o.x + m[e.key][0], y: o.y + m[e.key][1] })) } else if (e.key === '+' || e.key === '=') zoom(1.25); else if (e.key === '-') zoom(0.8); else if (e.key === '0') fit()
  }
  useEffect(() => { if (!glides) return; const x = setTimeout(() => setGlides(false), 260); return () => clearTimeout(x) }, [glides, v])
  // Akan noktalar çağrı yönünü ve göreli yoğunluğu gösterir; kalabalık haritada çizilmez
  const flows = d.edges.length <= 60
  return (
    <div className="callmap">
      <svg ref={box} role="group" aria-label={t('apmMapKeys')} tabIndex={0} onKeyDown={keys}
        onPointerDown={(e) => { if (e.button) return; drag.current = { x: e.clientX, y: e.clientY, moved: false } }}
        onPointerMove={(e) => { const s = drag.current; if (!s || !e.buttons) return; const dx = e.clientX - s.x, dy = e.clientY - s.y; if (!s.moved && Math.hypot(dx, dy) < 4) return; if (!s.moved) e.currentTarget.setPointerCapture(e.pointerId); drag.current = { x: e.clientX, y: e.clientY, moved: true }; setV((o) => ({ ...o, x: o.x + dx, y: o.y + dy })) }}
        onPointerUp={() => setTimeout(() => (drag.current = null))}>
        <defs>{['', 'bad'].map((c) => <marker key={c} id={`arrow${c}`} viewBox="0 0 8 8" refX="7" refY="4" markerWidth="8" markerHeight="8" markerUnits="userSpaceOnUse" orient="auto"><path className={c} d="M0 .5 8 4 0 7.5z" /></marker>)}</defs>
        <g className={glides ? 'glides' : undefined} style={{ transform: `translate(${v.x}px, ${v.y}px) scale(${v.k})` }}>
          {d.edges.map((e) => {
            const a = at.get(e.from), b = at.get(e.to), id = edgeId(e); if (!a || !b) return null
            const x1 = a.x + BOX.w, y1 = a.y + BOX.h / 2, x2 = b.x - 3, y2 = b.y + BOX.h / 2, back = x2 < x1, c = back ? 70 : Math.max(36, (x2 - x1) / 2)
            // Geri giden çağrı kutuların üstünden dolaşır
            const path = a === b ? `M${a.x + 130} ${a.y}C${a.x + 126} ${a.y - 40},${a.x + 184} ${a.y - 40},${a.x + 180} ${a.y - 3}` : back ? `M${a.x + BOX.w / 2} ${a.y}C${a.x + BOX.w / 2} ${a.y - c},${b.x + BOX.w / 2} ${b.y - c},${b.x + BOX.w / 2} ${b.y - 3}` : `M${x1} ${y1}C${x1 + c} ${y1},${x2 - c} ${y2},${x2} ${y2}`
            const mx = back ? (a.x + b.x + BOX.w) / 2 : (x1 + x2) / 2, my = back ? Math.min(a.y, b.y) - c * 0.6 : (y1 + y2) / 2
            const text = `${nameOf(node.get(e.from))} → ${nameOf(node.get(e.to))}: ${rate(e.count, d)}, ${t('errors')} ${percent(share(e))}${e.q ? `, p95 ${dur(e.q[1])}` : ''}`
            return <g key={id} className={`edge${bad(e) ? ' bad' : ''}${near && !near.has(id) ? ' dim' : ''}${focus === id ? ' on' : ''}`} aria-label={text} {...press(id)}><title>{text}</title><path className="hit" d={path} /><path className="line" d={path} strokeWidth={1.2 + 3.3 * Math.sqrt(e.count / most)} markerEnd={`url(#arrow${bad(e) ? 'bad' : ''})`} />{flows && e.count > 0 && <path className="flow" d={path} style={{ animationDuration: `${(2.6 - 1.7 * Math.sqrt(e.count / most)).toFixed(2)}s` }} />}{((near && near.has(id)) || d.edges.length <= 14) && <text x={mx} y={my - 6} textAnchor="middle">{rate(e.count, d)}</text>}</g>
          })}
          {d.nodes.map((n) => { const p = at.get(n.id)!, name = nameOf(n), most = bad(n) ? 15 : 24, line = n.count ? [rate(n.count, d), n.q && `p95 ${dur(n.q[1])}`].filter(Boolean).join(' · ') : kindOf(n)
            return <g key={n.id} className={`node${near && !near.has(n.id) ? ' dim' : ''}${sel === n.id ? ' on' : ''}`} transform={`translate(${p.x} ${p.y})`} aria-label={`${name}, ${kindOf(n)}, ${line}, ${t('errors')} ${percent(share(n))}`} {...press(n.id)}><title>{`${name} (${kindOf(n)})`}</title>
              <rect className="box" width={BOX.w} height={BOX.h} rx="10" />
              <svg x="12" y="12" width="16" height="16"><Icon n={ICON[n.kind]} /></svg>
              <text className="name" x="36" y="25">{name.length > most ? name.slice(0, most - 1) + '…' : name}</text>
              {bad(n) && <text className="err" x={BOX.w - 12} y="25" textAnchor="end">{percent(share(n))} {t('kindError')}</text>}
              <text x="12" y="47">{line}</text></g> })}
        </g>
      </svg>
      <div className="mapzoom">{([['plus', 'apmZoomIn', () => zoom(1.25)], ['minus', 'apmZoomOut', () => zoom(0.8)], ['fit', 'apmFit', fit]] as const).map(([i, k, f]) => <button key={i} className="btn icon" aria-label={t(k)} title={t(k)} onClick={() => { setGlides(true); f() }}><Icon n={i} /></button>)}</div>
    </div>
  )
}

function Table({ d, onPick }: { d: MapData; onPick: (id: string) => void }) {
  const node = new Map(d.nodes.map((n) => [n.id, n])), alone = d.nodes.filter((n) => !d.edges.some((e) => e.from === n.id || e.to === n.id))
  const row = (key: string, a: ReactNode, b: ReactNode, x: { count: number; errors: number; q: number[] | null }) => <tr key={key} className="open" onClick={() => onPick(key)}><td className="any">{a}</td><td className="any">{b}</td><td className="num">{rate(x.count, d)}</td><td className={'num' + (bad(x) ? ' err' : x.errors ? '' : ' faint')}>{percent(share(x))}</td><td className="num soft">{x.q ? dur(x.q[0]) : '–'}</td><td className="num">{x.q ? dur(x.q[1]) : '–'}</td></tr>
  return <div className="scroll"><table><thead><tr><th>{t('apmCaller')}</th><th>{t('apmCalled')}</th><th className="num">{t('apmRate')}</th><th className="num">{t('errors')}</th><th className="num"><span className="cap">{t('median')}</span></th><th className="num">p95</th></tr></thead><tbody>
    {[...d.edges].sort((a, b) => b.count - a.count).map((e) => { const to = node.get(e.to)!; return row(edgeId(e), <button className="link plain" onClick={(x) => { x.stopPropagation(); onPick(edgeId(e)) }}>{nameOf(node.get(e.from))}</button>, <>{nameOf(to)}{to.kind !== 'service' && <span className="faint"> · {kindOf(to)}</span>}</>, e) })}
    {alone.map((n) => row(n.id, <button className="link plain" onClick={(x) => { x.stopPropagation(); onPick(n.id) }}>{nameOf(n)}</button>, <span className="faint">{t('apmNoCalls')}</span>, n))}</tbody></table></div>
}

function Detail({ d, sel, range, onPick, onClose }: { d: MapData; sel: string; range: { from: string; to: string }; onPick: (id: string) => void; onClose: () => void }) {
  const node = new Map(d.nodes.map((n) => [n.id, n])), n = node.get(sel), e = d.edges.find((x) => edgeId(x) === sel), { many } = useProjects(), one = useScope(), cross = many && !one
  if (!n && !e) return null
  const x = (n ?? e)!, from = e && node.get(e.from), to = e && node.get(e.to), svc = n?.kind === 'service' ? n : from?.kind === 'service' ? from : to?.kind === 'service' ? to : undefined
  // Ok ya da depo seçildiyse istekler karşı tarafın adıyla süzülür
  const peer = n ? (n.kind === 'service' || n.kind === 'hidden' ? '' : n.name) : [to, from].find((y) => y && y !== svc && y.kind !== 'hidden')?.name ?? '', place = { ...range, ...(cross && svc ? { in: svc.project || 'default' } : {}) }
  const traces = (more: Record<string, string>) => '/traces' + qs({ ...place, service: svc?.name, calls: peer, ...more })
  const list = (title: string, l: Edge[], other: (e: Edge) => Node | undefined) => l.length > 0 && <section className="stack" style={{ gap: 6 }}><h2>{title}</h2><ul className="toplist">{l.sort((a, b) => b.count - a.count).map((y) => <li key={edgeId(y)} style={{ '--p': y.count / Math.max(...l.map((z) => z.count)) } as React.CSSProperties}><button className="link plain grow cut" style={{ textAlign: 'left' }} onClick={() => onPick(edgeId(y))}>{nameOf(other(y))}</button><span className="nowrap soft">{rate(y.count, d)}{y.errors > 0 && <span className={bad(y) ? 'err' : ''}> · {percent(share(y))}</span>}{y.q && ` · ${dur(y.q[1])}`}</span></li>)}</ul></section>
  return (
    <Drawer title={n ? nameOf(n) : `${nameOf(from)} → ${nameOf(to)}`} onClose={onClose}>
      <div className="row wrap">{n && <span className="tag">{kindOf(n)}</span>}{svc && <ProjectTag id={svc.project} />}</div>
      <div className="mapstats">{([[t('apmRate'), rate(x.count, d), false], [t('errors'), `${percent(share(x))} (${num(x.errors)})`, bad(x)], [t('median'), x.q ? dur(x.q[0]) : '–', false], ['p95', x.q ? dur(x.q[1]) : '–', false], ['p99', x.q ? dur(x.q[2]) : '–', false], [t('count'), num(x.count), false]] as const).map(([k, v, red]) => <div key={k}><span className="faint cap">{k}</span><b className={red ? 'err' : ''}>{v}</b></div>)}</div>
      {e && <p className="faint row"><InfoTip text={t('apmEdgeTip')} />{t('apmEdgeNote')}</p>}
      {(svc || peer) && <div className="row wrap">
        <Link className="btn" data-tour="map-traces" to={traces({})}><Icon n="traces" />{t('apmSeeTraces')}</Link>
        <Link className="btn" data-tour="map-failed" to={traces({ errors: '1' })}>{t('apmFailed')}</Link>
        <Link className="btn" data-tour="map-slow" to={traces({ sort: 'slow' })}>{t('slowestFirst')}</Link>
        {svc && <><Link className="btn" data-tour="map-logs" to={'/logs' + qs({ ...place, q: `service = ${quote(svc.name)}` })}><Icon n="logs" />{t('seeLogs')}</Link>{n && <Link className="btn" data-tour="map-service" to={`/services/${encodeURIComponent(svc.name)}` + qs(place)}><Icon n="services" />{t('apmOpenService')}</Link>}</>}</div>}
      {n && <>{list(t('apmCallers'), d.edges.filter((y) => y.to === n.id), (y) => node.get(y.from))}{list(t('apmCalls'), d.edges.filter((y) => y.from === n.id), (y) => node.get(y.to))}</>}
      {e && <div className="row wrap">{[from, to].map((y) => y && <button key={y.id} className="btn" onClick={() => onPick(y.id)}><Icon n={ICON[y.kind]} />{nameOf(y)}</button>)}</div>}
    </Drawer>
  )
}
