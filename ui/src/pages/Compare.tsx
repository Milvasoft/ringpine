import { useEffect, useState } from 'react'
import { num, percent, t, tf } from '../i18n'
import { api, useScope, type ApiError } from '../lib'
import { Bar, Drawer, Empty, Err, Field, Icon, InfoTip, Segments } from '../ui'
import { dur } from '../units'

interface Diff { field: string; values: { value: string; picked: number; rest: number }[] }
interface Result { picked: number; rest: number; slowMs: number | null; differences: Diff[] }
type Pick = 'errors' | 'slow' | 'query'
export interface CompareProps { tour: string; source: 'logs' | 'traces'; range: { from: string; to: string }; query?: string; service?: string; operation?: string; /** Değere tıklanınca; false dönerse değer tıklanmaz. */ onFilter?: (field: string, value: string) => (() => void) | null }

/** Karşılaştırma düğmesi ve çekmecesi: seçilen kayıtlarda hangi alan değerleri kalanlara göre daha sık? */
export function CompareButton(p: CompareProps) {
  const [open, setOpen] = useState(false)
  return <><button type="button" className="btn" data-tour={p.tour} aria-haspopup="dialog" onClick={() => setOpen(true)}><Icon n="half" />{t('apmCompare')}</button>{open && <Compare {...p} onClose={() => setOpen(false)} />}</>
}
const NAMES: Record<string, () => string> = { service: () => t('service'), env: () => t('env'), host: () => t('host'), version: () => t('version'), name: () => t('operation'), project: () => t('project'), source_file: () => t('apmFile') }

function Compare({ source, range, query, service, operation, onFilter, onClose }: CompareProps & { onClose: () => void }) {
  const [pick, setPick] = useState<Pick>('errors'), [slow, setSlow] = useState(''), [text, setText] = useState(''), [s, set] = useState<{ data?: Result; error?: ApiError; loading: boolean }>({ loading: true }), project = useScope()
  const ms = Number(slow.replace(',', '.')), badSlow = slow.trim() !== '' && !(ms > 0), ready = pick === 'errors' || (pick === 'slow' ? !badSlow : !!text.trim())
  const body = JSON.stringify({ source, pick, query, service, operation, pickQuery: pick === 'query' ? text.trim() : null, slowMs: pick === 'slow' && ms > 0 ? ms : null, ...range })
  useEffect(() => {
    if (!ready) { set({ loading: false }); return }
    const c = new AbortController(); set((x) => ({ data: x.data, loading: true }))
    const x = setTimeout(() => api<Result>('/compare', { method: 'POST', body: JSON.parse(body), signal: c.signal }).then((data) => set({ data, loading: false }), (error) => { if (error.name !== 'AbortError') set({ error, loading: false }) }), pick === 'errors' ? 0 : 500)
    return () => { clearTimeout(x); c.abort() }
  }, [body, ready, project]) // eslint-disable-line
  const d = s.data, one = pick === 'errors' ? t('errors') : pick === 'slow' ? (d?.slowMs ? `≥ ${dur(d.slowMs)}` : t('apmSlow')) : t('apmChosen')
  // Seçimi tanımlayan alan zaten her zaman farklıdır, bir şey söylemez
  const list = (d?.differences ?? []).filter((x) => pick !== 'query' || !new RegExp(`(^|[\\s(])${x.field.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*[!<>=:~]`).test(text))
  return (
    <Drawer title={t('apmCompare')} onClose={onClose}>
      <div className="stack" style={{ gap: 16 }} data-tour-scope="compare-form">
        <div className="field"><div className="label"><InfoTip text={t('apmCompareTip')} />{t('apmCompareWhat')}</div><Segments label={t('apmCompareWhat')} tour="compare-pick" value={pick} onChange={(x) => { if (x !== pick) { setPick(x as Pick); set({ loading: true }) } }} items={[{ id: 'errors', label: t('errors') }, { id: 'slow', label: t('apmSlow') }, ...(source === 'logs' ? [{ id: 'query', label: t('apmOwnSearch') }] : [])]} /></div>
        {pick === 'slow' && <Field label={t('apmSlowFrom')} tip={t('apmSlowFromTip')} error={badSlow ? t('apmNumber') : undefined}>{(id) => <input id={id} className="input" inputMode="decimal" data-tour="compare-slow" autoComplete="off" placeholder={d?.slowMs ? num(Math.round(d.slowMs)) : '500'} value={slow} onChange={(e) => setSlow(e.target.value)} />}</Field>}
        {pick === 'query' && <Field label={t('apmChosen')} tip={t('ruleQueryTip')}>{(id) => <input id={id} className="input mono" data-tour="compare-query" data-autofocus autoComplete="off" spellCheck={false} maxLength={2000} placeholder="status >= 500" value={text} onChange={(e) => setText(e.target.value)} />}</Field>}
      </div>
      <Bar on={s.loading} />
      {s.error ? <Err e={s.error} /> : d && ready && (!d.picked || !d.rest ? <Empty title={t(d.picked ? 'apmNothingElse' : 'apmNothingPicked')} text={t('noLogsText')} /> : <>
        <div className="legend"><span><i className="dot" style={{ background: 'var(--c1)' }} />{one} <b>{num(d.picked)}</b></span><span><i className="dot" />{t('apmRest')} <b>{num(d.rest)}</b></span></div>
        {!list.length ? <Empty title={t('apmNoDifference')} text={t('apmNoDifferenceText')} /> : <div className="diffs" aria-live="polite">{list.map((f) => <section key={f.field}><h3>{NAMES[f.field]?.() ?? f.field}</h3>{f.values.map((v) => { const run = onFilter?.(f.field, v.value), label = v.value || t('empty'); return (
          <div key={v.value} className="diff">{run ? <button type="button" className="link plain cut" title={`${t('onlyThis')}: ${label}`} onClick={() => { run(); onClose() }}>{label}</button> : <span className="cut" title={label}>{label}</span>}
            <div className="diffbars" role="img" aria-label={tf('apmDiffText', { one, a: percent(v.picked), b: percent(v.rest) })}><i style={{ width: `${100 * v.picked}%`, background: 'var(--c1)' }} /><i style={{ width: `${100 * v.rest}%`, background: 'var(--quiet)' }} /></div>
            <span className="diffn" aria-hidden="true"><b>{percent(v.picked)}</b><span className="faint">{percent(v.rest)}</span></span></div>) })}</section>)}</div>}
        {(d.picked > 20_000 || d.rest > 20_000) && <p className="faint">{t('apmSampled')}</p>}</>)}
    </Drawer>
  )
}
