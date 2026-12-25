import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { LogHistogram } from '../chart'
import { num, t, tErr, when, type Key } from '../i18n'
import { addFilter, api, exclusions, hasFilter, qs, quote, removeFilter, scope, setParams, toggleFilter, useApi, useLocation, useRange, useScope, useStored, type ApiError, type Deploy, type Histogram, type Log } from '../lib'
import { RangePicker } from '../range'
import { useCan } from '../me'
import { Bar, Empty, Err, Icon, Link, Menu, useDismiss } from '../ui'
import { CompareButton } from './Compare'
import { LogRows, nameOf, WithLog } from './LogDrawer'
import { JumpButton, useLogView, ViewButton } from './LogView'
import { Saved } from './Saved'
import { useAi } from '../ai'
import { AskButton, Words } from './Ask'

interface Page { rows: Log[]; cursor: string | null; partial: boolean; searchedFrom: string }
const KNOWN = ['level', 'service', 'env', 'host', 'version', 'message', 'exception', 'exception_type', 'trace_id', 'pattern', 'file', 'duration']

export function Logs() {
  const { params } = useLocation()
  const q = params.get('q') ?? '', live = params.get('live') === '1', range = useRange()
  const [tick, setTick] = useState(0), project = useScope(), can = useCan(), look = useLogView()
  const [rows, setRows] = useState<Log[]>([]), [page, setPage] = useState<Page | null>(null), [error, setError] = useState<ApiError>(), [busy, setBusy] = useState(false)
  const [skipped, setSkipped] = useState(0), [showFacets, setShowFacets] = useState(false)
  const [sel, setSel] = useState<Log | null>(null)
  const key = qs({ query: q, from: range.from, to: range.to })
  const hist = useApi<Histogram>(live ? null : `/histogram${key}${tick ? `&_=${tick}` : ''}`)
  const deploys = useApi<Deploy[]>(live ? null : '/deploys' + qs(range))
  const abort = useRef<AbortController>(null)

  const load = useCallback(async (cursor?: string, to?: string) => {
    abort.current?.abort()
    const c = (abort.current = new AbortController())
    setBusy(true); setError(undefined)
    try {
      const p = await api<Page>('/search' + qs({ query: q, from: range.from, to: to ?? range.to, limit: 200, cursor }), { signal: c.signal })
      setRows((r) => (cursor || to ? [...r, ...p.rows] : p.rows)); setPage(p); setBusy(false)
    } catch (e) { if ((e as Error).name !== 'AbortError') { setError(e as ApiError); setBusy(false) } }
  }, [q, range.from, range.to, project])

  useEffect(() => { if (live) return; setRows([]); setPage(null); load(); return () => abort.current?.abort() }, [load, live, tick])
  useEffect(() => {
    if (!live) return
    setRows([]); setPage(null); setError(undefined); setSkipped(0); setBusy(false)
    const s = new EventSource('/api/tail' + qs({ query: q, project }))
    s.onmessage = (m) => { const d = JSON.parse(m.data) as { rows: Log[]; skipped: number }; setSkipped(d.skipped); setRows((r) => { const seen = new Set(r.slice(0, 1000).map((x) => x.id)); return [...d.rows.filter((x) => !seen.has(x.id)).reverse(), ...r].slice(0, 1000) }) }
    s.onerror = () => { if (s.readyState === EventSource.CLOSED) api('/search' + qs({ query: q, from: '1m', limit: 1 })).catch((e) => setError(e)) }
    return () => s.close()
  }, [live, q, project])

  const filter = (f: string) => setParams({ q: addFilter(q, f) })
  const file = (format: string) => '/api/export' + qs({ format, query: q, ...range, limit: 1_000_000, project: scope() })
  const fresh = !q && page && !rows.length && !live
  return (
    <div className="page">
      <div className="row wrap tools">
        <SearchBox value={q} range={range} error={error?.position !== undefined ? error : undefined} />
        {!live && <RangePicker tour="logs-range" />}
        <button className={'btn' + (live ? ' pulse' : '')} data-tour="logs-live" aria-pressed={live} onClick={() => setParams({ live: live ? null : '1' })}><Icon n={live ? 'stop' : 'live'} />{live ? t('stopLive') : t('live')}</button>
        {!live && <button className="btn icon" data-tour="logs-refresh" aria-label={t('refresh')} onClick={() => setTick(tick + 1)}><Icon n="refresh" /></button>}
        <JumpButton /><ViewButton range={range} />
        {!live && <CompareButton tour="logs-compare" source="logs" range={range} query={q} onFilter={(k, v) => (k === 'project' ? null : () => filter(v ? `${k === 'source_file' ? 'file' : k} = ${quote(v)}` : `not has(${k})`))} />}
        <Saved page="logs" />
        <AskButton tour="logs-ask" place={{ page: 'logs', from: range.from, to: range.to, query: q }} />
        {can('logs.export') && !live && <Menu className="btn icon" label={t('download')} icon="download" tour="logs-download" hide disabled={!!error || !rows.length} items={[{ label: 'CSV', note: t('csvNote'), href: file('csv'), tour: 'logs-download-csv' }, { label: 'NDJSON', note: t('ndjsonNote'), href: file('ndjson'), tour: 'logs-download-ndjson' }]}><p className="faint savednone">{t('downloadLimit')}</p></Menu>}
        <button className="btn only-s" aria-expanded={showFacets} onClick={() => setShowFacets(!showFacets)}><Icon n="filter" />{t('filters')}</button>
      </div>
      <Excluded q={q} range={range} />
      {error && error.position === undefined && <Err e={error} retry={() => setTick(tick + 1)} />}
      <WithLog className="explorer" log={sel} onPick={setSel} onFilter={filter}>
        <aside className={'facets' + (showFacets ? ' open' : '')} aria-label={t('filters')}><Facets range={range} q={q} onPick={(f) => setParams({ q: toggleFilter(q, f) || null })} onHide={filter} /></aside>
        <div className="stack grow">
          {!live && !hist.error && <div className="card body" style={{ minHeight: 206 }}>{hist.data && <LogHistogram h={hist.data} marks={deploys.data?.map((d) => ({ at: Date.parse(d.time), label: `${d.service} ${d.version}` }))} onRange={(a, b) => setParams({ from: new Date(a).toISOString(), to: new Date(b).toISOString() })} />}</div>}
          {live && skipped > 0 && <div className="note warn" role="status">{num(skipped)} {t('skipped')}</div>}
          <div className={'card logs' + (live ? ' live' : '')}>
            <Bar on={busy} />
            <LogRows rows={rows} live={live} sel={sel} onPick={setSel} cols={look.cols} view={look.view} />
            {!rows.length && !busy && !error && (live ? <Empty title={t('waiting')} /> : fresh ? <Empty title={t('noLogs')} text={t('firstLogsText')}><Link className="btn primary" to="/connect">{t('connectApp')}</Link></Empty> : page && !page.partial && <Empty title={t('noLogs')} text={t('noLogsText')} />)}
            {page?.partial && !live && <div className="note warn row wrap" style={{ margin: 12 }}><span className="grow">{t('partial')} {when(page.searchedFrom)}</span><button className="btn small" disabled={busy} onClick={() => load(undefined, page.searchedFrom)}>{t('keepSearching')}</button></div>}
            {page?.cursor && !live && <div style={{ padding: 12, textAlign: 'center' }}><button className="btn" data-tour="logs-older" disabled={busy} onClick={() => load(page.cursor!)}>{t('more')}</button></div>}
          </div>
        </div>
      </WithLog>
    </div>
  )
}

/** Arama kutusu: alan ve değer önerir, yazım hatasının yerini gösterir. */
function SearchBox({ value, range, error }: { value: string; range: { from: string; to: string }; error?: ApiError }) {
  const [text, setText] = useState(value), [open, setOpen] = useState(false), [on, setOn] = useState(-1), [vals, setVals] = useState<string[]>([])
  const input = useRef<HTMLInputElement>(null), paint = useRef<HTMLDivElement>(null)
  const follow = () => { if (input.current && paint.current) paint.current.scrollLeft = input.current.scrollLeft }
  useEffect(follow)
  const close = useCallback(() => setOpen(false), [])
  const ref = useDismiss(open, close)
  const fields = useApi<{ k: string }[]>('/fields' + qs(range)), ai = useAi().data?.ready
  useEffect(() => setText(value), [value])
  const pos = input.current?.selectionStart ?? text.length
  const head = text.slice(0, pos)
  const val = /([\p{L}_@][\p{L}\p{N}_.\-]*)\s*(?:=|!=|:)\s*"?([^\s"=()]*)$/u.exec(head)
  const word = val ? val[2] : (/[\p{L}_@][\p{L}\p{N}_.\-]*$/u.exec(head)?.[0] ?? '')
  const field = val?.[1]
  useEffect(() => { setVals([]); if (!open || !field) return; const c = new AbortController(); const x = setTimeout(() => api<{ v: string }[]>('/group' + qs({ field, ...range, limit: 50 }), { signal: c.signal }).then((r) => setVals(r.map((y) => y.v).filter(Boolean)), () => {}), 150); return () => { clearTimeout(x); c.abort() } }, [open, field, range.from, range.to])
  const options = useMemo(() => {
    const l = word.toLowerCase()
    if (field) return vals.filter((v) => v.toLowerCase().includes(l) && v !== word).slice(0, 12)
    if (!word) return []
    return [...new Set([...KNOWN, ...(fields.data ?? []).map((f) => f.k)])].filter((k) => k.toLowerCase().includes(l) && k !== word).sort((a, b) => Number(!a.toLowerCase().startsWith(l)) - Number(!b.toLowerCase().startsWith(l))).slice(0, 12)
  }, [word, field, vals, fields.data])
  const pick = (o: string) => { const ins = field ? quote(o) + ' ' : o + ' = '; const start = head.length - word.length - (field && head[head.length - word.length - 1] === '"' ? 1 : 0); const next = text.slice(0, start) + ins + text.slice(pos); setText(next); setOn(-1); setOpen(true); requestAnimationFrame(() => { input.current?.focus(); input.current?.setSelectionRange(start + ins.length, start + ins.length) }) }
  const submit = () => { setParams({ q: text.trim() || null }); close() }
  return (
    <div className={'search' + (ai ? ' withai' : '')} ref={ref}>
      <div className={'box' + (error ? ' bad' : '')}><Icon n="search" />
      <div className="paint" ref={paint} aria-hidden="true"><Painted q={text} /></div>
      <input ref={input} onScroll={follow} data-tour="logs-search" role="combobox" aria-expanded={open && options.length > 0} aria-label={t('search')} aria-invalid={!!error} placeholder={t('searchHint')} spellCheck={false} autoComplete="off" value={text}
        onChange={(e) => { setText(e.target.value); setOn(-1); setOpen(true) }}
        onKeyDown={(e) => {
          if (e.key === 'Enter') { e.preventDefault(); if (open && on >= 0 && options[on]) pick(options[on]); else submit() }
          else if (e.key === 'Tab' && open && options.length && word) { e.preventDefault(); pick(options[Math.max(0, on)]) }
          else if (e.key === 'ArrowDown' && options.length) { e.preventDefault(); setOpen(true); setOn(Math.min(options.length - 1, on + 1)) }
          else if (e.key === 'ArrowUp' && options.length) { e.preventDefault(); setOn(Math.max(-1, on - 1)) }
        }} /></div>
      {open && options.length > 0 && <div className="pop" role="listbox" aria-label={t('search')}>{options.map((o, i) => <button key={o} role="option" aria-selected={i === on} tabIndex={-1} className={'opt mono' + (i === on ? ' on' : '')} onMouseDown={(e) => { e.preventDefault(); pick(o) }}>{o}</button>)}<div className="faint" style={{ padding: '6px 10px', fontSize: 12.5 }}>{t('fieldHelp')}</div></div>}
      {ai && <Words onOpen={close} />}
      {error && <div className="err" role="alert" style={{ marginTop: 5 }}>{tErr(error)} <span className="mono">{value.slice(Math.max(0, error.position! - 12), error.position!)}▸{value.slice(error.position!, error.position! + 12)}</span></div>}
    </div>
  )
}

/** Yazı kutusunun altındaki renkli kopya: alan adı, değer ve bağlaçlar ayrı renkte. Kutunun kendi yazısı saydamdır. */
const PART = /([\p{L}_@][\p{L}\p{N}_.\-]*)(\s*)(!=|>=|<=|=|>|<|:|!~|~)(\s*)("(?:[^"\\]|\\.)*"?|[^\s()]*)|\b(?:and|or|not)\b/giu
function Painted({ q }: { q: string }) {
  const out: React.ReactNode[] = []
  let at = 0
  for (const m of q.matchAll(PART)) { out.push(q.slice(at, m.index)); out.push(m[1] ? <span key={m.index}><span className="jk">{m[1]}</span>{m[2]}<span className="faint">{m[3]}</span>{m[4]}<span className="jv">{m[5]}</span></span> : <span key={m.index} className="faint">{m[0]}</span>); at = m.index + m[0].length }
  return <>{out}{q.slice(at)}</>
}

/** Hariç tutulanlar, tek tek geri alınabilen etiketler olarak. */
function Excluded({ q, range }: { q: string; range: { from: string; to: string } }) {
  const list = exclusions(q)
  return list.length ? <div className="row wrap excluded" role="group" aria-label={t('excluded')}><span className="faint">{t('excluded')}</span>{list.map((x) => { const name = SIDE.includes(x.k) || x.k === 'pattern' ? t((x.k === 'pattern' ? 'openPattern' : x.k) as Key) : x.k; return <span key={x.f} className="tag chip"><span className="faint">{name}</span><span className="cut">{x.k === 'pattern' ? <PatternName id={x.v} range={range} /> : x.v || t('empty')}</span><button type="button" aria-label={`${t('clearFilter')}: ${name} ${x.v}`} title={t('clearFilter')} onClick={() => setParams({ q: removeFilter(q, x.f) || null })}><Icon n="close" s={13} /></button></span> })}</div> : null
}
function PatternName({ id, range }: { id: string; range: { from: string; to: string } }) {
  const known = nameOf.get(id), r = useApi<{ patterns: { template: string }[] }>(known || !/^\d+$/.test(id) ? null : `/patterns/${id}` + qs(range)), text = known ?? r.data?.patterns[0]?.template ?? id
  return <span title={text}>{text}</span>
}

const SIDE = ['level', 'service', 'env', 'version', 'host']
function Facets({ range, q, onPick, onHide }: { range: { from: string; to: string }; q: string; onPick: (f: string) => void; onHide: (f: string) => void }) {
  const [open, setOpen] = useStored<string[]>('facets', ['level', 'service'])
  const fields = useApi<{ k: string }[]>('/fields' + qs(range))
  const all = [...SIDE, ...(fields.data ?? []).map((f) => f.k).slice(0, 12)]
  return <>{all.map((f) => { const o = open.includes(f); return <div className="facet" key={f}><button aria-expanded={o} onClick={() => setOpen(o ? open.filter((x) => x !== f) : [...open, f])}><span className="chev"><Icon n="right" s={14} /></span><span className="cut">{SIDE.includes(f) ? t(f as Key) : f}</span></button>{o && <FacetValues f={f} range={range} q={q} onPick={onPick} onHide={onHide} />}</div> })}</>
}
function FacetValues({ f, range, q, onPick, onHide }: { f: string; range: { from: string; to: string }; q: string; onPick: (f: string) => void; onHide: (f: string) => void }) {
  const r = useApi<{ v: string; n: string }[]>('/group' + qs({ field: f, query: q, ...range, limit: 10 }))
  if (r.error) return <p className="faint" style={{ padding: '0 8px 10px' }}>{r.error.position !== undefined ? '' : tErr(r.error)}</p>
  if (r.data && !r.data.length) return <p className="faint" style={{ padding: '0 8px 10px' }}>{t('none')}</p>
  const sum = Math.max(1, (r.data ?? []).reduce((s, x) => s + Number(x.n), 0))
  return <ul>{r.data?.map((x) => { const cond = x.v ? `${f} = ${quote(x.v)}` : `not has(${f})`, on = hasFilter(q, cond); return <li key={x.v}><button className="fv" aria-pressed={on} style={{ '--p': Number(x.n) / sum } as React.CSSProperties} title={t(on ? 'clearFilter' : 'onlyThis')} onClick={() => onPick(cond)}>{f === 'level' && <i className={`dot ${x.v}`} />}<span className="grow cut">{x.v || t('empty')}</span><span>{num(x.n)}</span>{on && <Icon n="close" s={13} />}</button>{!on && <button className="btn ghost small icon hide" aria-label={`${t('notThis')}: ${x.v || t('empty')}`} title={t('notThis')} onClick={() => onHide(x.v ? `${f} != ${quote(x.v)}` : `has(${f})`)}><Icon n="exclude" s={14} /></button>}</li> })}</ul>
}
