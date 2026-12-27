import { DiagnoseButton } from './Diagnose'
import { useEffect, useState } from 'react'
import { LogHistogram, Trend } from '../chart'
import { ago, clock, day, num, t, tf, when, type Key } from '../i18n'
import { api, qs, setParams, useApi, useLocation, useProjects, useRange, useScope, type ApiError, type Histogram, type Log, type Pattern, type Resolution } from '../lib'
import { useCan, useMe } from '../me'
import { RangePicker } from '../range'
import { Bar, Drawer, Empty, Err, Field, Head, Icon, InfoTip, Link, Lv, Select, Tabs, levelOptions, useToast } from '../ui'
import { Waiting } from '../Waiting'
import { IssueActions, IssueTags } from './Issue'
import { IssueDetail, MergeButton } from './IssueDetail'
import { LogRows, WithLog, codeOf } from './LogDrawer'
import { Saved } from './Saved'
import { PatternIssues } from './Trackers'

export const grew = (p: Pattern) => !Number(p.is_new) && !Number(p.no_history) && Number(p.count) >= 5 && Number(p.count) > 2 * p.expected + 3
export const State = ({ p }: { p: Pattern }) => Number(p.is_new) ? <span className="tag new">{t('isNew')}</span> : grew(p) ? <span className="tag grew">{t('grew')}</span> : Number(p.no_history) ? <span className="tag" title={t('noHistoryTip')}>{t('noHistory')}</span> : null

export function ServiceFilter({ all = true }: { all?: boolean }) {
  const { params } = useLocation(), range = useRange('24h')
  const s = useApi<{ service: string; env: string }[]>('/services' + qs({ from: '7d', to: range.to }))
  const services = [...new Set((s.data ?? []).map((x) => x.service))].sort(), envs = [...new Set((s.data ?? []).map((x) => x.env).filter(Boolean))].sort()
  const service = params.get('service') ?? '', env = params.get('env') ?? ''
  if (service && !services.includes(service)) services.push(service)
  return <>
    <Select label={t('service')} tour="filter-service" value={service} onChange={(v) => setParams({ service: v })} options={[...(all ? [{ value: '', label: t('allServices') }] : []), ...services.map((v) => ({ value: v, label: v }))]} />
    {envs.length > 0 && <Select label={t('env')} tour="filter-env" value={env} onChange={(v) => setParams({ env: v })} options={[{ value: '', label: t('allEnvs') }, ...envs.map((v) => ({ value: v, label: v }))]} />}
  </>
}

const STATES = ['open', 'mine', 'resolved', 'ignored', 'all'] as const
const keyOf = (p: Pattern) => [p.project, p.service, p.pattern_id].join('|')
export function Patterns() {
  const { params } = useLocation(), range = useRange('24h'), level = params.get('level') ?? 'warn', state = STATES.find((x) => x === params.get('state')) ?? 'open', can = useCan(), { me } = useMe()
  const path = '/patterns' + qs({ ...range, service: params.get('service'), env: params.get('env'), level, state: state === 'all' ? null : state })
  const r = useApi<Pattern[]>(path), [sel, setSel] = useState<string[]>([]), project = useScope()
  useEffect(() => setSel([]), [path, project])
  const rows = r.data?.filter((p) => sel.includes(keyOf(p))) ?? [], after = () => { setSel([]); r.reload() }
  return (
    <div className="page">
      <Head title={t('patterns')} tip={t('patternsText')}><ServiceFilter /><Select label={t('minLevel')} tour="patterns-level" value={level} onChange={(v) => setParams({ level: v === 'warn' ? null : v })} options={levelOptions()} /><RangePicker fallback="24h" tour="patterns-range" /><Saved page="patterns" /></Head>
      <div className="row wrap statebar"><div className="grow"><Tabs value={state} onChange={(v) => setParams({ state: v === 'open' ? null : v })} items={STATES.filter((x) => x !== 'mine' || me.id).map((x) => ({ id: x, label: t(`state.${x}`), tour: `patterns-state-${x}` }))} /></div>
        {rows.length > 0 && <div className="row wrap" role="group" aria-label={t('selected')}><span className="soft">{tf('selectedN', { n: num(new Set(rows.map(keyOf)).size) })}</span><IssueActions small rows={[...new Map(rows.map((p) => [keyOf(p), p])).values()]} onDone={after} /><MergeButton rows={[...new Map(rows.map((p) => [keyOf(p), p])).values()]} onDone={after} /><button className="btn ghost small icon" aria-label={t('clearSelection')} title={t('clearSelection')} onClick={() => setSel([])}><Icon n="close" s={14} /></button></div>}</div>
      {r.error && <Err e={r.error} retry={r.reload} />}
      <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <PatternTable rows={r.data} range={range} grouped sel={can('fixes.write') ? sel : undefined} onSel={setSel} /> : <Empty title={t(state === 'open' || state === 'all' ? 'noPatterns' : 'noPatternsHere')} text={t(state === 'mine' ? 'noMineText' : state === 'resolved' || state === 'ignored' ? 'noClosedText' : 'noLogsText')} />)}</div>
    </div>
  )
}
/** "Son 24 saat" ve ondan öncekinin adı. Elle seçilen aralıkta genel ad yazılır. */
const windows = (r: { from: string; to: string }): [string, string] => (!r.to && /^(15m|1h|6h|24h|7d|30d)$/.test(r.from) ? [t(`prev.${r.from}` as Key), t(`range.${r.from}` as Key)] : [t('beforeWindow'), t('thisWindow')])
const seen = (s: string) => (day(s) === day(new Date().toISOString()) ? clock(s, false).slice(0, 5) : day(s))
const short = (x: Pattern) => [x.exception_type && !x.template.includes(x.exception_type) ? x.exception_type : '', x.source_file && x.source_file.split(/[\\/]/).pop() + (x.source_line ? `:${x.source_line}` : ''), x.source_function].filter(Boolean).join('  ')
export function PatternTable({ rows, range, grouped = false, sel, onSel }: { rows: Pattern[]; range: { from: string; to: string }; grouped?: boolean; /** Verilirse satırlar seçilebilir */ sel?: string[]; onSel?: (v: string[]) => void }) {
  const [a, b] = windows(range), one = !grouped, { many } = useProjects(), project = useScope(), cross = many && !project
  const groups: [string, Pattern[]][] = grouped ? [[t('isNew'), rows.filter((p) => Number(p.is_new))], [t('grew'), rows.filter(grew)], [t('noHistory'), rows.filter((p) => !Number(p.is_new) && Number(p.no_history))], [t('unchanged'), rows.filter((p) => !Number(p.is_new) && !Number(p.no_history) && !grew(p))]] : [['', rows]]
  const flip = (k: string) => onSel?.(sel!.includes(k) ? sel!.filter((x) => x !== k) : [...sel!, k])
  const row = (p: Pattern) => { const hot = !!Number(p.is_new) || grew(p), code = short(p), k = keyOf(p), on = !!sel?.includes(k); return <tr key={k + p.env} className={(hot ? 'big' : '') + (on ? ' on' : '')}>
    {sel && <td className="c-x"><button type="button" role="checkbox" aria-checked={on} className="tickbtn" aria-label={`${t('selectRow')}: ${p.template.slice(0, 80)}`} onClick={() => flip(k)}><span className="tick">{on && <Icon n="check" s={12} />}</span></button></td>}
    <td><Lv l={p.level} /></td><td><Link to={`/patterns/${p.pattern_id}` + (cross ? qs({ in: p.project || 'default' }) : '')}><span className="tmpl cut" title={p.template}>{p.template}</span></Link>{(p.issue || p.merged || (hot && code)) && <div className="row sub"><IssueTags p={p} />{hot && code && <span className="mono faint cut" title={codeOf(p)}>{code}</span>}</div>}</td>
    <td className="x-tr"><Trend p={p} hot={hot} /></td><td className="num"><span className={hot ? 'n' : ''}>{num(p.count)}</span></td><td className="num faint x-b">{num(p.before)}</td>{!one && <td className="x-s cut" title={p.env}>{p.service}{cross && <div className="faint cut"><ProjectName id={p.project} /></div>}</td>}<td className="soft nowrap x-f" title={when(p.first_seen)}>{seen(p.first_seen)}</td><td className="mono faint cut x-v">{p.first_version}</td></tr> }
  return <div className="pats"><table><thead><tr>{sel && <th className="c-x"><span className="vh">{t('selected')}</span></th>}<th className="c-lv">{t('level')}</th><th>{t('message')}</th><th className="c-tr"><span className="row" style={{ gap: 0 }}><span className="cut" style={{ flex: 1 }}>{a}</span><span className="cut" style={{ flex: 1 }}>{b}</span></span></th><th className="c-n num">{t('count')}</th><th className="c-b num"><span className="row" style={{ justifyContent: 'flex-end', gap: 5 }}><InfoTip text={t('beforeTip')} />{t('before')}</span></th>{!one && <th className="c-s">{t('service')}</th>}<th className="c-f">{t('firstSeen')}</th><th className="c-v">{t('version')}</th></tr></thead>
    <tbody>{groups.filter((g) => g[1].length).map(([name, list]) => [name && <tr key={name} className="group"><td>{name}<small>{list.length}</small></td></tr>, ...list.map(row)])}</tbody></table></div>
}
function ProjectName({ id }: { id: string }) { const { all } = useProjects(), v = id || 'default'; return <>{all.find((p) => p.id === v)?.name ?? v}</> }

interface Detail { patterns: Pattern[]; samples: Log[]; histogram: Histogram['rows']; from: string; to: string; step: number; resolutions: { resolution: Resolution; why: string }[] }
export function PatternPage({ id }: { id: string }) {
  const range = useRange('24h')
  const r = useApi<Detail>(`/patterns/${id}` + qs(range))
  const [sel, setSel] = useState<Log | null>(null), [form, setForm] = useState(false), can = useCan(), { many } = useProjects()
  if (r.error?.status === 404) return <div className="page"><div className="card"><Empty title={t('notFound')} text={t('notFoundText')} /></div></div>
  const p = r.data?.patterns[0]
  return (
    <div className="page">
      <Head title={<span className="mono" style={{ fontSize: 16 }}>{p?.template ?? t('patterns')}</span>}><RangePicker fallback="24h" tour="pattern-range" /><Link className="btn" data-tour="pattern-logs" to={'/logs' + qs({ q: `pattern = ${id}`, from: range.from, to: range.to })}>{t('seeLogs')}</Link>{p && <IssueActions rows={[...new Map(r.data!.patterns.map((x) => [keyOf(x), x])).values()]} onDone={r.reload} />}{can('fixes.write') && <button className="btn" data-tour="pattern-add-fix" onClick={() => setForm(true)}>{t('addFix')}</button>}{p && <DiagnoseButton tour="pattern-diagnose" subject={{ pattern: id, service: p.service, project: p.project || 'default' }} />}</Head>
      {p && <p className="row wrap soft" style={{ marginTop: -6 }}><Lv l={p.level} />{r.data!.patterns.map((x) => <span className="tag" key={x.project + x.service + x.env}>{many && <><ProjectName id={x.project} />{' · '}</>}{x.service}{x.env && ` · ${x.env}`}</span>)}<IssueTags p={p} /><span className="mono any">{codeOf(p)}</span></p>}
      {r.error && <Err e={r.error} retry={r.reload} />}<Bar on={r.loading} /><Waiting on={r.loading && !r.data} />
      {p && r.data && <WithLog log={sel} onPick={setSel}><div className="col">
        <div className="grid4">{([['total', num(r.data.patterns.reduce((s, x) => s + Number(x.total), 0)), ''], ['firstSeen', ago(p.first_seen), when(p.first_seen)], ['lastSeen', ago(p.last_seen), when(p.last_seen)], ['version', p.first_version || '–', p.first_commit.slice(0, 12)]] as const).map(([k, v, s]) => <div className="card stat" key={k}><span className="soft">{t(k as Key)}</span><b>{v}</b><span className="faint">{s}</span></div>)}</div>
        <div className="card body"><LogHistogram h={{ from: r.data.from, to: r.data.to, step: r.data.step, rows: r.data.histogram }} /></div>
        <IssueDetail id={id} rows={r.data.patterns} range={range} onDone={r.reload} />
        <PatternIssues id={id} rows={r.data.patterns} onDone={r.reload} />
        <div className="card"><header><h2>{t('earlierFixes')}</h2></header><div className="body stack">{r.data.resolutions.length ? r.data.resolutions.map((x) => <Fix key={x.resolution.id} r={x.resolution} why={x.why} />) : <p className="soft">{t('noFix')}</p>}</div></div>
        <div className="card"><header><h2>{t('samples')}</h2></header><div className="logs" style={{ paddingInline: 6 }}>{r.data.samples.length ? <LogRows rows={r.data.samples} sel={sel} onPick={setSel} /> : <Empty title={t('noLogs')} text={t('noLogsText')} />}</div></div>
      </div></WithLog>}
      {form && <FixForm patternId={id} onClose={() => setForm(false)} onSaved={r.reload} />}
    </div>
  )
}
export const Fix = ({ r, why }: { r: Resolution; why?: string }) => <div className="kv"><span className="faint">{t('cause')}</span><span>{r.cause}</span><span className="faint">{t('fix')}</span><span>{r.fix}</span><span className="faint full row wrap">{r.commit && <span className="mono">{r.commit.slice(0, 12)}</span>}<span>{when(r.time)}</span><span>{r.by}</span>{why && <span className="tag">{why === 'same pattern' ? t('samePattern') : t('sameErrorFile')}</span>}</span></div>

function FixForm({ patternId, onClose, onSaved }: { patternId: string; onClose: () => void; onSaved: () => void }) {
  const [v, setV] = useState({ cause: '', fix: '', commit: '' }), [err, setErr] = useState<ApiError>(), [busy, setBusy] = useState(false), toast = useToast()
  const [done, setDone] = useState(false)
  const save = async (close: () => void) => { setBusy(true); setErr(undefined); try { await api('/resolutions', { method: 'POST', body: { patternId, ...v } }); setDone(true); toast(t('fixSaved')); onSaved(); close() } catch (e) { setErr(e as ApiError) } finally { setBusy(false) } }
  return (
    <Drawer title={t('addFix')} onClose={onClose} dirty={!done && !!(v.cause || v.fix || v.commit)} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="fix-save" disabled={busy || !v.cause.trim() || !v.fix.trim()} onClick={() => save(close)}>{t('save')}</button></>}>
      <div className="stack" data-tour-scope="fix-form">
        {err && <Err e={err} />}
        <Field label={t('cause')} tip={t('fixTip')}>{(id) => <textarea id={id} data-autofocus className="input" data-tour="fix-cause" maxLength={2000} value={v.cause} onChange={(e) => setV({ ...v, cause: e.target.value })} />}</Field>
        <Field label={t('fix')}>{(id) => <textarea id={id} className="input" data-tour="fix-fix" maxLength={2000} value={v.fix} onChange={(e) => setV({ ...v, fix: e.target.value })} />}</Field>
        <Field label={t('commit')}>{(id) => <input id={id} className="input mono" data-tour="fix-commit" maxLength={80} value={v.commit} onChange={(e) => setV({ ...v, commit: e.target.value })} />}</Field>
      </div>
    </Drawer>
  )
}
