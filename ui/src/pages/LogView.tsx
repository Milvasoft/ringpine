import { useCallback, useState } from 'react'
import { low, num, t, type Key } from '../i18n'
import { qs, setParams, useApi, useLocation, type Log } from '../lib'
import { local, parse } from '../range'
import { Field, Icon, Segments, useDismiss } from '../ui'

const FIXED = ['env', 'host', 'version', 'exception_type', 'file', 'duration', 'trace_id', 'commit'], MOST = 8
/** Seçili sütunlar ve satır görünümü adrestedir; kayıtlı arama onları da saklar. */
export function useLogView() {
  const { params } = useLocation(), cols = (params.get('cols') ?? '').split(',').filter(Boolean).slice(0, MOST), view = params.get('view')
  return { cols, view: view === 'wrap' || view === 'compact' ? view : '' }
}
export const cell = (l: Log, k: string): string => (k === 'file' ? l.source_file && l.source_file.split(/[\\/]/).pop() + (l.source_line ? `:${l.source_line}` : '') : k === 'duration' ? (l.duration_ms === null ? '' : `${num(l.duration_ms)} ms`) : FIXED.includes(k) ? String(l[k as 'env'] ?? '') : l.attrs[k] ?? '')
export const colName = (k: string) => (['env', 'host', 'version', 'commit', 'duration'].includes(k) ? t(k as Key) : k === 'exception_type' ? t('exceptionType') : k === 'trace_id' ? 'TraceId' : k === 'file' ? t('apmFile') : k)
const put = (cols: string[]) => setParams({ cols: cols.join(',') || null }, true)

export function ViewButton({ range }: { range: { from: string; to: string } }) {
  const { cols, view } = useLogView(), [open, setOpen] = useState(false), [q, setQ] = useState(''), close = useCallback(() => setOpen(false), []), ref = useDismiss(open, close)
  const fields = useApi<{ k: string }[]>(open ? '/fields' + qs(range) : null), all = [...new Set([...cols, ...FIXED, ...(fields.data ?? []).map((x) => x.k)])].filter((k) => !k.includes(',') && low(`${k} ${colName(k)}`).includes(low(q.trim())))
  return <div className="select" ref={ref}>
    <button type="button" className="btn icon" data-tour="logs-view" aria-haspopup="dialog" aria-expanded={open} aria-label={t('apmLogView')} title={t('apmLogView')} onClick={() => setOpen(!open)}><Icon n="table" /></button>
    {open && <div className="pop right viewpop" role="dialog" aria-label={t('apmLogView')}>
      <div className="field"><div className="label">{t('apmRows')}</div><Segments label={t('apmRows')} tour="logs-density" value={view} onChange={(v) => setParams({ view: v || null }, true)} items={[{ id: 'compact', label: t('apmCompact') }, { id: '', label: t('apmNormal') }, { id: 'wrap', label: t('apmWrap') }]} /></div>
      <Field label={t('apmColumns')} tip={t('apmColumnsTip')}>{(id) => <input id={id} className="input" type="search" data-tour="logs-columns" autoComplete="off" spellCheck={false} placeholder={t('apmFindField')} value={q} onChange={(e) => setQ(e.target.value)} />}</Field>
      <div className="checks" role="group" aria-label={t('apmColumns')}>{all.slice(0, 200).map((k) => { const on = cols.includes(k); return <button type="button" key={k} role="checkbox" aria-checked={on} disabled={!on && cols.length >= MOST} onClick={() => put(on ? cols.filter((x) => x !== k) : [...cols, k])}><span className="tick">{on && <Icon n="check" s={12} />}</span><span className="grow any">{colName(k)}</span></button> })}{!all.length && <p className="faint savednone">{t('none')}</p>}</div>
    </div>}
  </div>
}

/** Seçili sütunların başlığı: yeri değiştirilir ya da kaldırılır. */
export function LogHead({ cols, dated }: { cols: string[]; dated: boolean }) {
  if (!cols.length) return null
  return <div className={'log loghead' + (dated ? ' dated' : '')}><span>{t('time')}</span><span>{t('level')}</span><span>{t('service')}</span><span className="lcols">{cols.map((k, i) => <span key={k} className="row" style={{ gap: 0 }}>{i > 0 && <button type="button" className="btn ghost small icon" aria-label={`${t('apmMoveLeft')}: ${colName(k)}`} title={t('apmMoveLeft')} onClick={() => { const l = [...cols]; l.splice(i - 1, 0, ...l.splice(i, 1)); put(l) }}><Icon n="left" s={12} /></button>}<span className="cut" title={colName(k)}>{colName(k)}</span><button type="button" className="btn ghost small icon" aria-label={`${t('remove')}: ${colName(k)}`} title={t('remove')} onClick={() => put(cols.filter((x) => x !== k))}><Icon n="close" s={12} /></button></span>)}</span><span>{t('message')}</span></div>
}

/** Yazılan ana gider: o andan önceki bir saat açılır, en üstteki satır o ana en yakın olandır. */
export function JumpButton() {
  const [open, setOpen] = useState(false), [v, setV] = useState(''), [err, setErr] = useState(''), close = useCallback(() => setOpen(false), []), ref = useDismiss(open, close)
  const jump = () => {
    const today = local(new Date()).slice(0, 10), s = v.trim(), d = parse(/^\d\d?:\d\d(:\d\d)?$/.test(s) ? `${today} ${s}` : s); if (!d) return setErr(t('apmBadTime'))
    // Bugünün henüz gelmemiş saati yazıldıysa dün kastedilmiştir
    if (/^\d\d?:/.test(s) && +d > Date.now()) d.setDate(d.getDate() - 1)
    const end = +d + (/:\d\d:\d\d$/.test(s) ? 1000 : 60_000)
    setParams({ from: new Date(end - 3600e3).toISOString(), to: new Date(end).toISOString(), cursor: null, live: null }); close()
  }
  return <div className="select" ref={ref}>
    <button type="button" className="btn icon" data-tour="logs-jump" aria-haspopup="dialog" aria-expanded={open} aria-label={t('apmJump')} title={t('apmJump')} onClick={() => { setV(local(new Date())); setErr(''); setOpen(!open) }}><Icon n="clock" /></button>
    {open && <div className="pop right viewpop" role="dialog" aria-label={t('apmJump')}><form className="stack" onSubmit={(e) => { e.preventDefault(); jump() }}>
      <Field label={t('apmJump')} tip={t('apmJumpTip')} error={err}>{(id) => <input id={id} className="input mono" autoFocus data-tour="logs-jump-time" autoComplete="off" spellCheck={false} value={v} onFocus={(e) => e.target.select()} onChange={(e) => { setV(e.target.value); setErr('') }} />}</Field>
      <button className="btn primary" data-tour="logs-jump-go">{t('apmGo')}</button></form></div>}
  </div>
}
