import { memo, useMemo, useRef, useState, type CSSProperties, type PointerEvent, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { Lanes, slots } from '../chart'
import { clock, date, day, lasting, low, num, t, tErr, tf, unit, when, type Key } from '../i18n'
import { qs, setParams, useApi, useLocation, useStored } from '../lib'
import { send, useAct } from '../me'
import { Bar, Confirm, Drawer, Empty, Err, Icon, InfoTip, Menu, Segments, Select, useToast, type Item } from '../ui'
import { dur } from '../units'
import { checkError } from './MonitorNotice'
import { certLeft, certNote, checked, Fact, Pause, share, span, State, what, type Site } from './MonitorParts'

interface Line { checks: number; failed: number; avg: number | null; n: number[]; bad: number[] | null; ms: (number | null)[] }
interface History { range: string; from: string; step: number; count: number; checks: Record<string, Line> }
type Act = 'view' | 'edit' | 'copy'

const RANGES = ['24h', '7d', '30d', '90d']
const rangeName = (r: string) => (r === '24h' ? unit(24, 'hour') : unit(parseInt(r), 'day'))
const reason = (x: { error: string | null; code: number | null }) => (x.error ? checkError(x.error) + (x.error === 'status' && x.code ? ` (${x.code})` : '') : '')
const downFor = (x: Site) => (x.good ? tf('monDownFor', { t: lasting(Date.now() - Date.parse(x.good)) }) : x.checks ? t('monDownLong') : '')

// ---- şerit

const H = 24, rect = (i: number, y: number, h: number) => `M${i * 10 + 1} ${y.toFixed(1)}h8v${h.toFixed(1)}h-8z`
/** Çubuğun boyu, yoklamanın kendi olağan süresine göredir; başarısız dilim boydan boya kırmızıdır. Renk ayırt edilmese de boy fark eder. */
function shape(l: Line) {
  const sorted = l.ms.filter((x) => x !== null).sort((a, b) => a - b), usual = sorted[Math.floor(sorted.length / 2)] || 1
  let ok = '', bad = '', none = '', broken = 0
  l.n.forEach((n, i) => {
    const failed = l.bad?.[i] ?? 0
    if (!n) { none += rect(i, H - 3, 3); return }
    if (!failed) { const h = Math.max(4, Math.min(19, (9 * (l.ms[i] ?? usual)) / usual)); ok += rect(i, H - h, h); return }
    broken++
    const h = H * Math.max(0.5, failed / n)
    bad += rect(i, 0, h); if (h < H) ok += rect(i, h, H - h)
  })
  return { ok, bad, none, broken }
}
const Strip = memo(function Strip({ id, l }: { id: string; l?: Line }) {
  const s = useMemo(() => l && shape(l), [l])
  if (!l || !s) return <div className="upstrip" />
  return <div className="upstrip" data-strip={id}><svg viewBox={`0 0 ${l.n.length * 10} ${H}`} preserveAspectRatio="none" role="img" aria-label={l.checks ? tf('monStripText', { p: share(l.checks - l.failed, l.checks), n: num(s.broken), all: num(l.n.length) }) : t('monNotChecked')}><path className="none" d={s.none} /><path className="ok" d={s.ok} /><path className="bad" d={s.bad} /></svg></div>
})
/** Aynı anda kaç yoklamanın başarısız olduğu. Şeritlerle aynı zaman ekseninde durur: ortak bir kesinti alt alta görünür. */
function Overview({ h, over }: { h: History; over: number[] }) {
  const max = Math.max(3, ...over), T = 40, from = Date.parse(h.from), at = (i: number) => new Date(from + i * h.step * 1000).toISOString()
  return (
    <div>
      <div className="upstrip tall" data-strip="*"><svg viewBox={`0 0 ${h.count * 10} ${T}`} preserveAspectRatio="none" role="img" aria-label={tf('monOverText', { n: num(over.filter(Boolean).length), all: num(h.count) })}><path className="none" d={over.map((v, i) => (v ? '' : rect(i, T - 2, 2))).join('')} /><path className="bad" d={over.map((v, i) => (v ? rect(i, T - Math.max(8, (T * v) / max), Math.max(8, (T * v) / max)) : '')).join('')} /></svg></div>
      <div className="upaxis" aria-hidden="true">{[0, 0.25, 0.5, 0.75].map((p) => { const x = at(Math.round(p * h.count)); return <span key={p} style={{ left: `${p * 100}%` }}>{h.step < 3600 ? clock(x, false).slice(0, 5) : day(x)}</span> })}<span className="end">{t('monAxisNow')}</span></div>
    </div>
  )
}

/** Şeritlerin üstünde gezen imleç: bütün satırlarda aynı anı işaretler. Satırlar yeniden çizilmez. */
function Aim({ h, lines, over, children }: { h?: History; lines: Record<string, Line>; over: number[]; children: ReactNode }) {
  const [at, setAt] = useState<{ id: string; i: number; x: number; y: number } | null>(null), box = useRef<HTMLDivElement>(null)
  const move = (e: PointerEvent) => {
    const el = e.pointerType === 'touch' ? null : (e.target as Element).closest?.('[data-strip]')
    if (!el || !h) { if (at) setAt(null); return }
    const r = el.getBoundingClientRect(), i = Math.max(0, Math.min(h.count - 1, Math.floor(((e.clientX - r.left) / r.width) * h.count))), id = el.getAttribute('data-strip')!
    if (at?.id === id && at.i === i) return
    box.current?.style.setProperty('--at', String(i)); setAt({ id, i, x: r.left + ((i + 0.5) / h.count) * r.width, y: r.bottom })
  }
  const tip = () => {
    if (!at || !h) return null
    const a = Date.parse(h.from) + at.i * h.step * 1000, from = new Date(a).toISOString(), to = new Date(Math.min(Date.now(), a + h.step * 1000)).toISOString(), l = lines[at.id], n = l?.n[at.i] ?? 0, bad = l?.bad?.[at.i] ?? 0, ms = l?.ms[at.i]
    const text = at.id === '*' ? (over[at.i] ? tf('monOverBad', { n: num(over[at.i]) }) : t('monOverNone')) : !n ? t('monSliceNone') : bad ? tf('monSliceBad', { bad: num(bad), n: num(n) }) : tf('monSliceOk', { n: num(n) })
    // Gövdeye çizilir: listenin kapsayıcısı eski tarayıcılarda sabit konumu kendine göre alır
    return createPortal(<div aria-hidden="true" className={'uptip' + (at.y > innerHeight - 110 ? ' above' : '')} style={{ left: Math.max(120, Math.min(at.x, innerWidth - 120)), top: at.y }}><b>{when(from)} – {day(from) === day(to) ? clock(to, false).slice(0, 5) : when(to)}</b><span>{text}</span>{ms != null && <span className="soft">{tf('monAvgN', { ms: dur(ms) })}</span>}</div>, document.body)
  }
  return <div className={'ups' + (at ? ' aiming' : '')} ref={box} style={{ '--n': h?.count ?? 1 } as CSSProperties} onPointerMove={move} onPointerLeave={() => setAt(null)}>{children}{tip()}</div>
}

// ---- liste

interface Group { id: string; name: string; rows: Site[]; all: Site[]; now?: boolean }
const stateOf = (x: Site) => (x.state === 'paused' ? 'paused' : x.state)
const order = (x: Site) => (x.state === 'down' ? 0 : certNote(x) ? 1 : x.state === 'paused' ? 3 : 2)

export function UptimeList({ sites, place, loading, onOpen, onChanged, none }: { sites?: Site[]; place: (x: Site) => string; loading: boolean; onOpen: (id: string, how: Act) => void; onChanged: () => void; none: ReactNode }) {
  const { params } = useLocation(), [stored, setRange] = useStored('uptime.range', '24h'), range = RANGES.includes(stored) ? stored : '24h'
  const [by, setBy] = useStored<string>('uptime.group', ''), [sort, setSort] = useState<{ k: string; down: boolean }>({ k: '', down: false }), [q, setQ] = useState(''), [shut, setShut] = useState<string[]>([]), [del, setDel] = useState<Site>()
  const all = sites ?? [], r = useApi<History>(all.length ? '/monitors/history' + qs({ range }) : null, 60_000), h = r.data, lines = h?.checks ?? {}, act = useAct(), toast = useToast()
  const tags = useMemo(() => [...new Set(all.flatMap((x) => x.tags ?? []))].sort((a, b) => a.localeCompare(b)), [sites]), asked = params.get('tag') ?? '', tag = tags.includes(asked) ? asked : '', only = params.get('state') ?? 'all' // eslint-disable-line
  const services = all.some((x) => x.service), group = by === 'none' || (by === 'service' && services) || (by === 'tag' && tags.length) ? by : tags.length ? 'tag' : 'none'
  // Durum sayıları arama ve etikete uyar, seçili duruma uymaz: hangi durumda kaç tane olduğu hep görünür
  const base = useMemo(() => { const s = low(q.trim()); return all.filter((x) => (!tag || x.tags?.includes(tag)) && (!s || low([x.name, what(x), x.service, x.env, ...(x.tags ?? [])].join(' ')).includes(s))) }, [sites, q, tag]) // eslint-disable-line
  const count = (s: string) => base.filter((x) => stateOf(x) === s).length
  const rows = useMemo(() => {
    const of = (x: Site): number | null => { const l = lines[x.id]; return sort.k === 'share' ? (l?.checks ? (l.checks - l.failed) / l.checks : null) : sort.k === 'ms' ? (x.state === 'down' ? null : x.ms) : null }
    return base.filter((x) => only === 'all' || stateOf(x) === only).sort((a, b) => {
      if (sort.k === 'share' || sort.k === 'ms') { const x = of(a), y = of(b); if (x === null || y === null) { if (x !== y) return Number(x === null) - Number(y === null) } else if (x !== y) return sort.down ? y - x : x - y }
      const n = a.name.localeCompare(b.name, undefined, { numeric: true })
      return sort.k === 'name' ? (sort.down ? -n : n) : (sort.k ? 0 : order(a) - order(b)) || n
    })
  }, [base, only, sort, h]) // eslint-disable-line
  const groups = useMemo(() => {
    const down = rows.filter((x) => x.state === 'down'), rest = rows.filter((x) => x.state !== 'down'), l: Group[] = down.length ? [{ id: '!', name: t('monDownNow'), rows: down, all: down, now: true }] : []
    if (group === 'none') { if (rest.length) l.push({ id: '', name: down.length ? t('monOthers') : '', rows: rest, all: rest }); return l }
    // Etiketi birden çok olan, her etiketin altında görünür
    const keys = (x: Site) => (group === 'tag' ? (tag ? [tag] : x.tags?.length ? x.tags : ['']) : [x.service]), names = [...new Set(rows.flatMap(keys))].sort((a, b) => Number(!a) - Number(!b) || a.localeCompare(b, undefined, { numeric: true }))
    for (const n of names) { const mine = rows.filter((x) => keys(x).includes(n)); l.push({ id: '=' + n, name: n || t(group === 'tag' ? 'monNoTag' : 'monNoService'), rows: mine.filter((x) => x.state !== 'down'), all: mine }) }
    return l
  }, [rows, group, tag]) // eslint-disable-line
  const over = useMemo(() => Array.from({ length: h?.count ?? 0 }, (_, i) => rows.reduce((s, x) => s + (lines[x.id]?.bad?.[i] ? 1 : 0), 0)), [rows, h]) // eslint-disable-line

  const turn = (x: Site) => act.run(async () => { await send('PUT', `/uptime/${x.id}/enabled`, { enabled: !x.enabled }); toast(tf(x.enabled ? 'monPausedN' : 'monResumedN', { name: x.name })); onChanged() })
  const sortBy = (k: string) => setSort(sort.k !== k ? { k, down: k === 'ms' } : sort.down === (k === 'ms') ? { k, down: !sort.down } : { k: '', down: false })
  const th = (k: string, label: string, n = false) => <th scope="col" className={n ? 'num' : ''} aria-sort={sort.k === k ? (sort.down ? 'descending' : 'ascending') : 'none'}><button type="button" className="hostsort" onClick={() => sortBy(k)}>{label}{sort.k === k && <Icon n={sort.down ? 'down' : 'up'} s={12} />}</button></th>
  const clear = () => { setQ(''); setParams({ state: null, tag: null }, true) }

  if (sites && !sites.length) return <div className="card">{none}</div>
  return (
    <>
      {all.length > 0 && <div className="row wrap uptools">
        <input className="input find" type="search" data-tour="uptime-search" aria-label={t('monFind')} placeholder={t('monFind')} autoComplete="off" spellCheck={false} value={q} onChange={(e) => setQ(e.target.value)} />
        <Segments label={t('state')} tour="uptime-state" value={only} onChange={(v) => setParams({ state: v === 'all' ? null : v }, true)} items={[{ id: 'all', label: `${t('monAll')} ${num(base.length)}` }, ...['down', 'up', 'paused'].map((s) => ({ id: s, label: `${t(`mon.state.${s}` as Key)} ${num(count(s))}` }))]} />
        {tags.length > 0 && <Select label={t('monTag')} tour="monitor-tag" value={tag} onChange={(v) => setParams({ tag: v || null }, true)} options={[{ value: '', label: t('monAllTags') }, ...tags.map((x) => ({ value: x, label: x }))]} />}
        {(tags.length > 0 || services) && <Select label={t('monGroup')} tour="uptime-group" value={group} onChange={setBy} options={[{ value: 'none', label: t('monGroup.none') }, ...(tags.length ? [{ value: 'tag', label: t('monGroup.tag') }] : []), ...(services ? [{ value: 'service', label: t('monGroup.service') }] : [])]} />}
        <span className="grow" />
        <Segments label={t('monRange')} tour="uptime-range" value={range} onChange={setRange} items={RANGES.map((x) => ({ id: x, label: rangeName(x) }))} />
      </div>}
      {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
      <div className="card"><Bar on={loading || r.loading} />{sites && (rows.length === 0 ? <Empty title={t('monNoMatch')}><button className="btn" onClick={clear}>{t('monClear')}</button></Empty> :
        <Aim h={h} lines={lines} over={over}>
          <table className="uptable">
            <thead><tr>{th('name', t('name'))}<th scope="col"><span className="row" style={{ gap: 5 }}><InfoTip text={tf('monStripTip', { t: h ? lasting(h.step * 1000) : '' })} />{t('monHistory')}</span></th>{th('share', t('monAvailability'), true)}{th('ms', t('monResponse'), true)}<th scope="col"><span className="vh">{t('monActions')}</span></th></tr></thead>
            <tbody><Total rows={rows} lines={lines} h={h} over={over} range={range} /></tbody>
            {groups.map((g) => { const open = !shut.includes(g.id), title = !!g.name; return (
              <tbody key={g.id} className={g.now ? 'now' : ''}>
                {title && <tr className="upgroup"><th scope="rowgroup" colSpan={5}><button type="button" aria-expanded={open} onClick={() => setShut(open ? [...shut, g.id] : shut.filter((x) => x !== g.id))}><span className="chev"><Icon n="right" s={14} /></span><b>{g.name}</b><span className="faint">{num(g.all.length)}</span>{!g.now && g.rows.length < g.all.length && <span className="err">{tf('monDownAbove', { n: num(g.all.length - g.rows.length) })}</span>}</button></th></tr>}
                {open && g.rows.map((x) => <Row key={x.id} x={x} l={lines[x.id]} place={place(x)} hide={g.id.slice(1)} onOpen={onOpen} onTurn={turn} onDelete={setDel} />)}
              </tbody>) })}
          </table>
        </Aim>)}</div>
      {del && <Remove x={del} onDone={onChanged} onClose={() => setDel(undefined)} />}
    </>
  )
}

function Total({ rows, lines, h, over, range }: { rows: Site[]; lines: Record<string, Line>; h?: History; over: number[]; range: string }) {
  let checks = 0, failed = 0, sum = 0
  for (const x of rows) { const l = lines[x.id]; if (!l) continue; checks += l.checks; failed += l.failed; sum += (l.avg ?? 0) * (l.checks - l.failed) }
  const active = rows.filter((x) => x.state !== 'paused'), down = active.filter((x) => x.state === 'down').length, up = active.filter((x) => x.state === 'up').length, cert = active.filter((x) => certNote(x)).length
  const notes = [active.length - up - down > 0 && tf('monWaitingN', { n: num(active.length - up - down) }), active.length > 0 && rows.length > active.length && tf('monPausedCount', { n: num(rows.length - active.length) }), cert > 0 && tf('monCertN', { n: num(cert) })].filter(Boolean)
  return (
    <tr className="upsum">
      <th scope="row"><b className={down ? 'err' : ''}><span className={'upmark ' + (down ? 'down' : up ? 'up' : 'off')}><Icon n={down ? 'incident' : up ? 'check' : active.length ? 'clock' : 'stop'} s={16} /></span>{down ? tf('monDownOf', { n: num(down), all: num(active.length) }) : !active.length ? t('monAllPaused') : !up ? t('monNotChecked') : up === active.length ? tf('monAllUp', { n: num(up) }) : tf('monUpOf', { n: num(up), all: num(active.length) })}</b>{notes.length > 0 && <span className="faint">{notes.join(' · ')}</span>}</th>
      <td className="c-strip">{h && <Overview h={h} over={over} />}</td>
      <td className="num" data-label={t('monAvailability')}><b>{checks ? share(checks - failed, checks) : '–'}</b><small className="faint">{rangeName(range)}</small></td>
      <td className="num" data-label={t('monResponse')}><b>{checks > failed ? dur(sum / (checks - failed)) : '–'}</b><small className="faint">{t('monAverage')}</small></td>
      <td />
    </tr>
  )
}

function Row({ x, l, place, hide, onOpen, onTurn, onDelete }: { x: Site; l?: Line; place: string; hide: string; onOpen: (id: string, how: Act) => void; onTurn: (x: Site) => void; onDelete: (x: Site) => void }) {
  const cert = certNote(x), down = x.state === 'down', tags = (x.tags ?? []).filter((g) => g !== hide)
  const items: Item[] = [{ label: t('monDetails'), icon: 'chart', run: () => onOpen(x.id, 'view') }, { label: t(x.enabled ? 'monPause' : 'monResume'), icon: x.enabled ? 'stop' : 'live', run: () => onTurn(x) }, { label: t('edit'), icon: 'edit', run: () => onOpen(x.id, 'edit') }, { label: t('monCopy'), icon: 'copy', run: () => onOpen(x.id, 'copy') }, { label: t('remove'), icon: 'trash', danger: true, run: () => onDelete(x) }]
  return (
    <tr className={'open' + (x.enabled ? '' : ' paused')} onClick={(e) => { if (!(e.target as Element).closest('button, a, .select')) onOpen(x.id, 'view') }}>
      <td className="c-name"><span className="row wrap" style={{ gap: '2px 7px' }}><span className="uptitle">{x.state === 'up' ? <span className="upmark up" title={t('mon.state.up')}><Icon n="check" s={13} /><span className="vh">{t('mon.state.up')}</span></span> : null}<button type="button" className="link plain any" aria-haspopup="dialog" onClick={() => onOpen(x.id, 'view')}>{x.name}</button></span>{x.state !== 'up' && <State s={x.state} />}{cert && <span className="tag grew">{cert}</span>}{tags.slice(0, 3).map((g) => <span key={g} className="tag">{g}</span>)}{tags.length > 3 && <span className="tag" title={tags.slice(3).join(', ')}>+{tags.length - 3}</span>}</span>
        <small className={down ? 'err any' : 'faint cut'}>{down ? [reason(x), downFor(x)].filter(Boolean).join(' · ') : <span title={what(x)}>{[what(x), place].filter(Boolean).join(' · ')}</span>}</small></td>
      <td className="c-strip"><Strip id={x.id} l={l} /></td>
      <td className="num" data-label={t('monAvailability')}>{l?.checks ? <><b>{share(l.checks - l.failed, l.checks)}</b>{l.failed > 0 && <small className="faint">{tf('monFailedN', { n: num(l.failed) })}</small>}</> : <span className="faint">–</span>}</td>
      <td className="num" data-label={t('monResponse')}>{x.ms !== null && x.state === 'up' ? <b>{dur(x.ms)}</b> : <span className="faint">–</span>}{l?.avg != null && <small className="faint">{tf('monAvgN', { ms: dur(l.avg) })}</small>}</td>
      <td className="c-act">{x.mine && <Menu className="btn ghost small icon" hide icon="dots" label={tf('monActionsOf', { name: x.name })} items={items} />}</td>
    </tr>
  )
}

function Remove({ x, onDone, onClose }: { x: Site; onDone: () => void; onClose: () => void }) {
  const toast = useToast()
  return <Confirm text={tf('monDelete', { name: x.name })} yes={t('remove')} onYes={() => send('DELETE', `/uptime/${x.id}`).then(() => { toast(t('monDeleted')); onDone() }, (e) => toast(tErr(e)))} onClose={onClose} />
}

// ---- tek yoklama

interface Outage { started: string; ended: string | null; last: string; checks: number; code: number; error: string; before: boolean; lost: boolean }
interface SiteData { from: string; to: string; step: number; checks: number; failed: number; rows: { t: string; n: number; bad: number; avg: number | null; max: number | null }[]; windows: { range: string; checks: number; failed: number; avg: number | null; max: number | null }[]; outages: Outage[] }

export function UptimeView({ s, onChanged, onEdit, onCopy, onClose }: { s: Site; onChanged: () => void; onEdit: () => void; onCopy: () => void; onClose: () => void }) {
  const [stored] = useStored('uptime.range', '24h'), [range, setRange] = useState(RANGES.includes(stored) ? stored : '24h'), [ask, setAsk] = useState(false), r = useApi<SiteData>(`/monitors/${s.id}` + qs({ from: range }), 30_000), d = r.data
  const times = d ? slots(d.from, d.to, d.step) : [], at = new Map(d?.rows.map((x) => [Date.parse(x.t), x])), pick = (k: 'avg' | 'max' | 'bad') => times.map((x) => at.get(x)?.[k] ?? NaN)
  const w = d?.windows.find((x) => x.range === range), left = certLeft(s), web = s.kind === 'http' || s.kind === 'ws', any = d?.windows.some((x) => x.checks > 0), down = s.state === 'down'
  return (
    <Drawer title={s.name} onClose={onClose} actions={s.mine && <Menu className="btn ghost icon" hide icon="dots" tour="uptime-more" label={tf('monActionsOf', { name: s.name })} items={[{ label: t('monCopy'), icon: 'copy', tour: 'uptime-copy', run: onCopy }, { label: t('remove'), icon: 'trash', danger: true, tour: 'uptime-delete', run: () => setAsk(true) }]} />}
      footer={s.mine ? (close) => <><button className="btn" onClick={close}>{t('close')}</button><Pause path="uptime" x={s} onChanged={onChanged} /><button className="btn primary" data-tour="monitor-edit" onClick={onEdit}>{t('edit')}</button></> : undefined}>
      <div><Bar on={r.loading} /><div className="stack" style={{ gap: 20 }}>
        <div className="stack" style={{ gap: 6 }}>
          <div className="row wrap"><State s={s.state} />{down ? <span className="err any">{[reason(s), downFor(s)].filter(Boolean).join(' · ')}</span> : <span className="soft">{checked(s)}</span>}{certNote(s) && <span className="tag grew">{certNote(s)}</span>}</div>
          <span className="mono any soft">{s.kind === 'http' && `${s.target.method} `}{s.kind === 'http' && /^https?:/i.test(s.target.url) ? <a className="link" href={s.target.url} target="_blank" rel="noreferrer noopener">{s.target.url}</a> : what(s)}</span>
          {s.state === 'paused' && <p className="note">{t('monPausedText')}</p>}
        </div>
        <div className="stack" style={{ gap: 8 }}>
          <div className="row" style={{ gap: 4 }}><InfoTip text={t('monAvailabilityTip')} /><b>{t('monAvailability')}</b></div>
          <div className="upwindows" role="group" aria-label={t('monRange')} data-tour="monitor-range">{RANGES.map((x) => { const v = d?.windows.find((y) => y.range === x); return <button type="button" key={x} aria-pressed={x === range} onClick={() => setRange(x)}><span>{rangeName(x)}</span><b>{v?.checks ? share(v.checks - v.failed, v.checks) : '–'}</b><small>{v?.checks ? (v.failed ? tf('monFailedN', { n: num(v.failed) }) : t('monNoneFailed')) : ' '}</small></button> })}</div>
        </div>
        {r.error && <Err e={r.error} retry={r.reload} />}
        <div className="mapstats upfacts">
          <Fact k={t('monNowMs')}>{s.state === 'up' && s.ms !== null ? dur(s.ms) : '–'}</Fact><Fact k={t('monAverage')}>{w?.avg != null ? dur(w.avg) : '–'}</Fact><Fact k={t('monSlowest')}>{w?.max != null ? dur(w.max) : '–'}</Fact>
          <Fact k={t('monInterval')}>{s.target.every < 60 ? unit(s.target.every, 'second') : span(s.target.every / 60)}</Fact>
          {web && <Fact k={t('monCert')}>{left === null ? '–' : <>{left < 0 ? t('monCertOver') : tf('monCertDaysLeft', { d: unit(left, 'day') })}<small className="faint">{date(s.expires!)}</small></>}</Fact>}
        </div>
        {d && (!any ? <Empty title={t('monNotChecked')} text={s.enabled ? t('monNotCheckedText') : undefined} /> : <>
          {d.checks > 0 && <Lanes times={times} step={d.step} lanes={[{ key: 'ms', kind: 'lines', height: 130, fmt: dur, series: [{ key: 'max', name: t('monSlowest'), color: 'var(--quiet)', values: pick('max') }, { key: 'avg', name: t('monResponse'), color: 'var(--c1)', values: pick('avg') }] }, ...(d.failed ? [{ key: 'bad', kind: 'bars' as const, height: 36, series: [{ key: 'bad', name: t('monFailed'), color: 'var(--error-fill)', values: pick('bad') }] }] : [])]} legend={<><span><i className="dot" style={{ background: 'var(--c1)' }} />{t('monResponse')}</span><span><i className="dot" style={{ background: 'var(--quiet)' }} />{t('monSlowest')}</span>{d.failed > 0 && <span><i className="dot error" />{t('monFailed')} <b>{num(d.failed)}</b></span>}</>} />}
          <div className="stack" style={{ gap: 8 }}><b>{t('monOutages')}</b>{d.outages.length ? <ol className="upouts">{d.outages.map((x) => <Break key={x.started} x={x} />)}</ol> : <p className="soft">{t(d.checks ? 'monNoOutages' : 'monSliceNone')}</p>}</div></>)}
      </div></div>
      {ask && <Remove x={s} onDone={() => { onChanged(); onClose() }} onClose={() => setAsk(false)} />}
    </Drawer>
  )
}
/** Bir kesinti: ne zaman başladı, neden, ne zaman düzeldi. */
function Break({ x }: { x: Outage }) {
  const on = !x.ended && !x.lost, end = x.ended ?? (x.lost ? x.last : new Date().toISOString()), same = day(x.started) === day(end)
  return (
    <li className={on ? 'on' : ''}>
      <span className="row wrap" style={{ gap: '2px 8px' }}><b className="grow any">{reason(x) || t('mon.state.down')}</b><span className="nowrap">{lasting(Date.parse(end) - Date.parse(x.started))}</span></span>
      <span className="faint">{x.before ? tf('monBefore', { t: when(x.started) }) : when(x.started)} – {on ? <span className="err">{t('monStill')}</span> : same ? clock(end, false).slice(0, 5) : when(end)}{x.lost && ` · ${t('monLost')}`}{` · ${tf('monFailedN', { n: num(x.checks) })}`}</span>
    </li>
  )
}
