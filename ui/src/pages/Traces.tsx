import { useEffect, useState } from 'react'
import { num, t, tf, when } from '../i18n'
import { qs, setParams, useApi, useLocation, useProjects, useRange, useScope } from '../lib'
import { RangePicker } from '../range'
import { Bar, Empty, Err, Head, Icon, InfoTip, Link, ProjectTag, Select, Tabs } from '../ui'
import { dur } from '../units'
import { CompareButton } from './Compare'
import { ServiceFilter } from './Patterns'

interface Row { trace_id: string; ts: string; project: string; service: string; env: string; name: string; duration_ms: number; status: string; spans: string; errors: string; services: string[] }
interface Op { project: string; service: string; name: string; count: string; errors: string; q: number[]; slowest: number }
const SLOW = [['0', 'anyDuration'], ['100', ''], ['500', ''], ['1000', ''], ['5000', '']] as const

export function Traces() {
  const { params } = useLocation(), tab = params.get('tab') === 'operations' ? 'operations' : 'traces', range = useRange('1h')
  return (
    <div className="page">
      <Head title={t('traces')} tip={t('tracesTip')}><ServiceFilter /><RangePicker fallback="1h" tour="traces-range" /></Head>
      <Tabs value={tab} onChange={(v) => setParams({ tab: v === 'traces' ? null : v })} items={[{ id: 'traces', label: t('requestsTab'), tour: 'traces-tab-list' }, { id: 'operations', label: t('operations'), tour: 'traces-tab-operations' }]} />
      {tab === 'traces' ? <List range={range} /> : <Operations range={range} />}
    </div>
  )
}
const None = () => <Empty title={t('noTraces')} text={t('noTracesText')}><Link className="btn" to="/connect?group=traces">{t('connectTraces')}</Link></Empty>

function List({ range }: { range: { from: string; to: string } }) {
  const { params } = useLocation(), g = (k: string) => params.get(k) ?? '', { many } = useProjects(), one = useScope(), cross = many && !one
  const r = useApi<Row[]>('/traces' + qs({ ...range, service: g('service'), operation: g('operation'), query: g('text'), errors: g('errors') && 'true', minMs: g('min'), sort: g('sort'), calls: g('calls'), limit: 100 }))
  const [text, setText] = useState(g('text')), max = Math.max(1, ...(r.data ?? []).map((x) => x.duration_ms)), filtered = ['service', 'operation', 'text', 'errors', 'min', 'calls'].some((k) => params.has(k))
  useEffect(() => setText(params.get('text') ?? ''), [params.get('text')]) // eslint-disable-line
  return <>
    <form className="row wrap" onSubmit={(e) => { e.preventDefault(); setParams({ text: text.trim() }) }}>
      <input className="input grow" style={{ minWidth: 200 }} type="search" data-tour="traces-search" aria-label={t('traceSearch')} placeholder={t('traceSearch')} autoComplete="off" spellCheck={false} value={text} onChange={(e) => setText(e.target.value)} />
      <Select label={t('duration')} tour="traces-duration" value={g('min') || '0'} onChange={(v) => setParams({ min: v === '0' ? null : v })} options={SLOW.map(([v, k]) => ({ value: v, label: k ? t(k) : `≥ ${dur(Number(v))}` }))} />
      <button type="button" className="btn" data-tour="traces-errors" aria-pressed={!!g('errors')} onClick={() => setParams({ errors: g('errors') ? null : '1' })}>{t('onlyErrors')}</button>
      <Select label={t('sortBy')} tour="traces-sort" value={g('sort')} onChange={(v) => setParams({ sort: v })} options={[{ value: '', label: t('newestFirst') }, { value: 'slow', label: t('slowestFirst') }]} />
      {g('operation') && <button type="button" className="btn" onClick={() => setParams({ operation: null })} aria-label={`${t('clearFilter')}: ${g('operation')}`}><span className="cut" style={{ maxWidth: 260 }}>{g('operation')}</span><Icon n="close" s={14} /></button>}
      {g('calls') && <button type="button" className="btn" onClick={() => setParams({ calls: null })} aria-label={`${t('clearFilter')}: ${g('calls')}`}><span className="cut" style={{ maxWidth: 260 }}>{tf('apmCallsTo', { name: g('calls') })}</span><Icon n="close" s={14} /></button>}
      <CompareButton tour="traces-compare" source="traces" range={range} service={g('service')} operation={g('operation')} query={g('text')} onFilter={(k, v) => (k === 'service' ? () => setParams({ service: v }) : k === 'name' ? () => setParams({ operation: v }) : ['env', 'host', 'version', 'project'].includes(k) || !v ? null : () => setParams({ text: v }))} />
      <button type="button" className="btn icon" aria-label={t('refresh')} title={t('refresh')} data-tour="traces-refresh" onClick={r.reload}><Icon n="refresh" /></button>
    </form>
    {r.error && <Err e={r.error} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('time')}</th><th>{t('operation')}</th><th className="hide-s">{t('services')}</th><th className="num hide-s">{t('spans')}</th><th style={{ width: '24%', minWidth: 90 }}>{t('duration')}</th></tr></thead><tbody>{r.data.map((x) => <tr key={x.trace_id}><td className="soft nowrap">{when(x.ts)}</td><td className="any"><Link to={`/traces/${encodeURIComponent(x.trace_id)}`}><b>{x.name}</b></Link>{Number(x.errors) > 0 && <span className="tag new" style={{ marginLeft: 8 }}>{num(x.errors)} {t(Number(x.errors) === 1 ? 'kindError1' : 'kindError')}</span>}<div className="faint">{x.service}{x.env && ` · ${x.env}`} {cross && <ProjectTag id={x.project} />}</div></td><td className="soft hide-s">{x.services.join(', ')}</td><td className="num soft hide-s">{num(x.spans)}</td><td><div className="durbar"><i className={x.status === 'error' ? 'error' : ''} style={{ width: `${Math.max(1, (100 * x.duration_ms) / max)}%` }} /></div><span className="mono">{dur(x.duration_ms)}</span></td></tr>)}</tbody></table></div> : filtered ? <Empty title={t('noTracesMatch')} text={t('noLogsText')} /> : <None />)}</div>
  </>
}

function Operations({ range }: { range: { from: string; to: string } }) {
  const { params } = useLocation(), { many } = useProjects(), one = useScope(), cross = many && !one, r = useApi<Op[]>('/operations' + qs({ ...range, service: params.get('service') }))
  return <>
    {r.error && <Err e={r.error} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('operation')}</th><th>{t('service')}</th><th className="num">{t('count')}</th><th className="num">{t('errors')}</th><th className="num"><span className="cap">{t('median')}</span></th><th className="num"><span className="row" style={{ justifyContent: 'flex-end', gap: 5 }}><InfoTip text={t('opP95Tip')} />p95</span></th><th className="num">p99</th><th className="num">{t('slowest')}</th></tr></thead><tbody>{r.data.map((x) => { const e = Number(x.errors) / Math.max(1, Number(x.count)); return <tr key={x.project + x.service + x.name}><td className="any"><Link className="link plain" to={'/operation' + qs({ service: x.service, name: x.name, ...(params.has('from') ? range : {}), ...(cross ? { in: x.project || 'default' } : {}) })}>{x.name}</Link></td><td className="soft">{x.service} {cross && <ProjectTag id={x.project} />}</td><td className="num">{num(x.count)}</td><td className={'num' + (e ? ' err' : ' faint')}>{num(x.errors)}{e > 0 && ` (${num(e * 100)}%)`}</td>{x.q.map((v, i) => <td key={i} className={'num' + (i === 1 ? '' : ' soft')}>{dur(v)}</td>)}<td className="num soft">{dur(x.slowest)}</td></tr> })}</tbody></table></div> : <None />)}</div>
  </>
}
