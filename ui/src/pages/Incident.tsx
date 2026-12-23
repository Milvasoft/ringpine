import { useEffect, useRef, useState } from 'react'
import { Trend, spanLabel } from '../chart'
import { clock, day, lasting, num, t, tErr, tf, useLang, when, type Key } from '../i18n'
import { ApiError, copy, qs, setParams, useApi, useLocation, type Deploy, type Log, type Pattern, type Resolution } from '../lib'
import { Answer, stream, useAi, whereTo } from '../ai'
import { useCan } from '../me'
import { RangePicker } from '../range'
import { Bar, Code, Err, Head, Icon, InfoTip, Link, Lv, ProjectTag, Tabs, useToast } from '../ui'
import { WithLog, codeOf } from './LogDrawer'
import { AskButton } from './Ask'
import { HostStates, type HostState } from './HostLine'
import { ShareButton } from './Share'
import { CodeLink } from './StackView'
import { Fix, ServiceFilter, State } from './Patterns'

interface Spread { parts: number[]; hosts: { host: string; count: number }[]; serviceHosts: number; values: { name: string; value: string; percent: number }[] }
interface Packet { text: string; data: { from: string; to: string; baseFrom: string; tokens: number; hosts?: HostState[]; deploys: Deploy[]; traceId: string | null; patterns: { pattern: Pattern; isNew: boolean; spread: Spread | null; sample: Log | null }[]; started: { pattern: Pattern; message: string }[]; stopped: Pattern[]; similar: { resolution: Resolution; why: string }[]; quiet: Pattern[] } }

export function Incident() {
  const { params } = useLocation(), toast = useToast()
  const q = { from: params.get('from'), to: params.get('to'), service: params.get('service'), env: params.get('env'), version: params.get('version') }
  const r = useApi<Packet>('/incident' + qs(q)), d = r.data?.data
  const chain = useApi<Log[]>(d?.traceId ? `/traces/${encodeURIComponent(d.traceId)}` : null)
  const [sel, setSel] = useState<Log | null>(null)
  const [tab, setTab] = useState('evidence'), side = !!d && (d.deploys.length > 0 || (chain.data?.length ?? 0) > 1)
  return (
    <div className="page">
      <Head title={t('incident')} tip={t('incidentText')}><button className="btn" data-tour="incident-copy" disabled={!r.data} onClick={() => copy(r.data!.text).then(() => toast(t('copied')))}><Icon n="copy" />{t('copyForAi')}</button><ShareButton tour="incident-share" disabled={!r.data} body={{ kind: 'incident', from: d?.from, to: d?.to, service: q.service, env: q.env, version: q.version }} /><AskButton tour="incident-ask" place={{ page: 'incident', from: q.from ?? d?.from, to: q.to ?? d?.to, service: q.service, env: q.env }} /><ExplainButton q={q} disabled={!r.data} /></Head>
      <div className="row wrap"><button className="btn" data-tour="incident-since-deploy" aria-pressed={!q.from && !q.version} onClick={() => setParams({ from: null, to: null, version: null })}>{t('sinceDeploy')}</button><RangePicker fallback="" tour="incident-range" /><ServiceFilter />{d && <span className="faint">{spanLabel(d.from, d.to)}</span>}<span className="grow" />
        {d && <Tabs value={tab} onChange={setTab} items={[{ id: 'evidence', label: t('evidence'), tour: 'incident-tab-evidence' }, { id: 'text', label: t('packetText'), note: `${num(d.tokens)} ${t('tokens')}`, tour: 'incident-tab-text' }]} />}</div>
      {r.error && <Err e={r.error} retry={r.reload} />}<Bar on={r.loading} />
      {d && r.data && (tab === 'text' ? <Code text={r.data.text} /> : <WithLog log={sel} onPick={setSel} min={1600}><div className="col">
        <Finding d={d} />
        {!!d.hosts?.length && <HostStates list={d.hosts} range={{ from: new Date(Date.parse(d.from) - 30 * 60e3).toISOString(), to: d.to }} />}
        <div className={side ? 'two' : 'col'}>
          <div className="col">
            {d.patterns.length > 0 && <Suspicious d={d} />}
            <div className="half">
              {d.stopped.length > 0 && <Quiet title={t('stoppedLines')} rows={d.stopped.map((p) => ({ p, text: p.template, side: `${t('lastAt')} ${at(p.last_seen)}` }))} />}
              {d.started.length > 0 && <Quiet title={t('startedLines')} rows={d.started.map((x) => ({ p: x.pattern, text: x.message || x.pattern.template, side: at(x.pattern.first_seen) }))} />}
              {d.quiet.length > 0 && <Quiet title={t('usual')} tip={t('usualTip')} rows={d.quiet.map((p) => ({ p, text: p.template, side: num(p.count) }))} />}
            </div>
            {d.similar.length > 0 && <div className="card"><header><h2>{t('earlierFixes')}</h2></header>{d.similar.map((x) => <div className="item stack" style={{ gap: 6 }} key={x.resolution.id}><Link to={`/patterns/${x.resolution.patternId}`} className="row"><b>{x.resolution.service}</b><span className="mono cut">{x.resolution.template}</span></Link><Fix r={x.resolution} why={x.why} /></div>)}</div>}
          </div>
          {side && <div className="col">
            {d.deploys.length > 0 && <div className="card"><header><h2>{t('deploys')}</h2></header>{d.deploys.map((x) => <div className="item" key={x.project + x.service + x.env + x.version}><DeployLine d={x} hits={d.patterns.filter((p) => p.isNew && p.pattern.project === x.project && p.pattern.service === x.service && p.pattern.first_version === x.version).map((p) => p.pattern.source_file)} /></div>)}</div>}
            {chain.data && chain.data.length > 1 && <div className="card"><header><h2 className="grow">{t('requestChain')}</h2><Link className="link" to={`/traces/${encodeURIComponent(d.traceId!)}`}>{t('openTrace')}</Link></header><Chain rows={chain.data.slice(0, 20)} sel={sel} onPick={setSel} /></div>}
          </div>}
        </div>
      </div></WithLog>)}
    </div>
  )
}
const at = (s: string) => (day(s) === day(new Date().toISOString()) ? clock(s, false).slice(0, 5) : when(s))
const bad = (p: Pattern) => p.level === 'error' || p.level === 'fatal'

/** En üstteki sonuç cümlesi. Neden iddia etmez: yalnız ne, ne zaman ve hangi satır. */
function Finding({ d }: { d: Packet['data'] }) {
  const x = d.patterns.find((p) => p.isNew && bad(p.pattern)) ?? d.patterns.find((p) => bad(p.pattern)) ?? d.patterns[0]
  if (!x) return <div className="finding"><h2>{t('nothingSuspicious')}</h2></div>
  const p = x.pattern, n = Number(p.count), kind = t(((bad(p) ? 'kindError' : 'kindWarn') + (n === 1 ? '1' : '')) as Key)
  const dep = x.isNew ? d.deploys.find((y) => y.project === p.project && y.service === p.service && Date.parse(y.time) <= Date.parse(p.first_seen) + 60e3 && (!p.first_version || p.first_version === y.version)) : undefined
  const v = { n: num(n), kind, what: dep ? `${dep.service} ${dep.version}` : p.service, e: num(p.expected) }
  const gap = dep ? Date.parse(p.first_seen) - Date.parse(dep.time) : 0
  return <div className="finding"><h2>{tf(dep ? 'afterDeploy' : x.isNew ? 'newIn' : Number(p.no_history) ? 'firstIn' : 'grewIn', v)}</h2>
    <p className="soft any">{gap >= 1000 && tf('firstAfter', { d: lasting(gap) }) + ' '}{codeOf(p) && <>{t('codeAt')} <span className="mono" style={{ color: 'var(--text)' }}><CodeLink url={p.code_url}>{codeOf(p)}</CodeLink></span></>}</p></div>
}

function Suspicious({ d }: { d: Packet['data'] }) {
  const f = d.patterns[0].pattern, parts = f.trend?.length ?? 0, cut = parts ? (100 * (f.split ?? 0)) / parts : 50
  const dep = d.deploys.find((x) => Math.abs(Date.parse(x.time) - Date.parse(d.from)) < 1000), hm = (s: string) => clock(s, false).slice(0, 5)
  return <section className="card sus">
    <div className="g hr"><h2>{t('suspicious')}</h2><div className="when" aria-hidden="true">{cut > 14 && <span style={{ left: 0 }}>{hm(d.baseFrom)}</span>}<span style={{ left: `${cut}%`, transform: 'translateX(-50%)' }}>{hm(d.from)}</span>{cut < 86 && <span style={{ right: 0 }}>{hm(d.to)}</span>}</div><span className="num">{t('count')}</span><span className="row" style={{ justifyContent: 'flex-end', gap: 5 }}><InfoTip text={t('expectedTip')} />{t('expectedCol')}</span></div>
    {d.patterns.map(({ pattern: p, sample, spread }) => <div className="g it" key={p.project + p.pattern_id + p.service + p.env}>
      <div className="stack" style={{ gap: 4 }}><div className="row wrap"><Lv l={p.level} /><b>{p.service}</b><ProjectTag id={p.project} /><State p={p} />{p.first_version && Number(p.is_new) > 0 && <span className="faint">{p.first_version}</span>}</div>
        <Link to={`/patterns/${p.pattern_id}`} className="mono"><b className="any" style={{ fontWeight: 600 }}>{p.template}</b></Link>
        {codeOf(p) && <span className="mono faint cut" title={codeOf(p)}><CodeLink url={p.code_url}>{[p.source_file && p.source_file.split(/[\\/]/).pop() + (p.source_line ? `:${p.source_line}` : ''), p.source_function.split('.').pop(), p.exception_type.split('.').pop()].filter(Boolean).join('  ')}</CodeLink></span>}
        {p.suspects?.[0] && <span className="cut" style={{ fontSize: 13 }} title={p.suspects[0].files.join('\n')}><span className="soft">{t('srcSuspects')}: </span><CodeLink url={p.suspects[0].url}><span className="mono">{p.suspects[0].sha.slice(0, 10)}</span></CodeLink> {p.suspects[0].message}</span>}
        {sample && sample.message !== p.template && <span className="mono faint cut" title={sample.message}>{sample.message}</span>}
        {spread && <Shared s={spread} count={Number(p.count)} />}</div>
      <Trend p={p} hot /><span className="num n">{num(p.count)}</span><span className="num soft">{Number(p.no_history) ? '–' : num(p.expected)}</span>
    </div>)}
    <div className="g over" aria-hidden="true"><div><i className="mark" style={{ left: `${cut}%` }} />{dep && <span className="flag" style={{ left: `${cut}%` }}>{dep.version}</span>}</div></div>
  </section>
}
const Quiet = ({ title, tip, rows }: { title: string; tip?: string; rows: { p: Pattern; text: string; side: string }[] }) => <div className="card"><header><h2>{title}</h2>{tip && <InfoTip text={tip} />}</header><ul className="quietlist">{rows.map(({ p, text, side }) => <li key={p.project + p.pattern_id + p.service + p.env}><span className="soft cut">{p.service}</span><Link to={`/patterns/${p.pattern_id}`} className="mono cut">{text}</Link><span className="faint nowrap">{side}</span></li>)}</ul></div>
function Chain({ rows, sel, onPick }: { rows: Log[]; sel: Log | null; onPick: (l: Log) => void }) {
  const t0 = Date.parse(rows[0].ts), total = Math.max(1, Date.parse(rows[rows.length - 1].ts) - t0)
  return <div className="body"><div className="lines">{rows.map((x) => { const ms = Date.parse(x.ts) - t0; return <button key={x.id} className={`line ${x.level}${sel?.id === x.id ? ' on' : ''}`} style={{ gap: 0 }} aria-expanded={sel?.id === x.id} onClick={() => onPick(x)}><span className="row"><span className="msg grow cut" title={x.message}>{x.message}</span><span className="mono faint nowrap">+{num(ms)} ms</span></span><span className="svc">{x.service}</span><span className="rail"><i style={{ left: `calc((100% - 8px) * ${ms / total})` }} /></span></button> })}</div></div>
}

/** Hatanın toplandığı sunucu ve çoğunda ortak olan değerler. */
function Shared({ s, count }: { s: Spread; count: number }) {
  const top = s.hosts[0], one = count >= 10 && s.serviceHosts > 1 && top && top.count >= 0.8 * count, vals = s.values.filter((v) => v.percent < 100 || s.values.length < 3).slice(0, 3)
  if (!one && !vals.length) return null
  return <div className="row wrap" style={{ gap: 6 }}>{one && <span className="tag">{t('mostlyOnHost')} {top.host} ({Math.round((100 * top.count) / count)}%)</span>}{vals.map((v) => <span className="tag mono" key={v.name}>{v.name}={v.value} ({v.percent}%)</span>)}</div>
}

const sameFile = (src: string, f: string) => { const a = src.replaceAll('\\', '/').toLowerCase(), b = f.replaceAll('\\', '/').toLowerCase(); return !!a && (a.endsWith(b) || b.endsWith('/' + a.split('/').pop())) }
/** Bir deploy. "hits" bu sürümde ilk kez görülen hataların dosyalarıdır; değişen dosyalar arasındaysa işaretlenir. */
export function DeployLine({ d, hits }: { d: Deploy; hits?: string[] }) {
  const [all, setAll] = useState(false)
  const files = d.files.map((f) => ({ f, hit: !!hits?.some((h) => sameFile(h, f)) })).sort((a, b) => Number(b.hit) - Number(a.hit)), shown = all ? files : files.slice(0, hits ? 6 : 3)
  return <div className="stack" style={{ gap: 8 }}><div><div className="row wrap" style={{ gap: '2px 8px' }}><b style={{ fontSize: 15 }}>{d.service}</b>{d.env && <span className="soft">{d.env}</span>}<ProjectTag id={d.project} /><span className="mono soft">{d.previousVersion && `${d.previousVersion} → `}<b style={{ color: 'var(--text)' }}>{d.version}</b></span><span className="grow" /><span className="faint">{when(d.time)}</span></div>{(d.message || d.commit) && <p className="soft">{d.message} {d.commit && <span className="mono faint">{d.commit.slice(0, 12)}</span>}</p>}</div>
    {files.length > 0 && <div><h3 className="faint" style={{ fontSize: 13, fontWeight: 500, marginBottom: 2 }}>{t('changedFiles')}</h3><ul className="files">{shown.map(({ f, hit }) => <li key={f} className={hit ? 'hit' : ''}><span className="grow any">{f}</span>{hit && <span>{t('errorLineHere')}</span>}</li>)}</ul>{files.length > shown.length && <button className="link" style={{ fontSize: 13 }} onClick={() => setAll(true)}>{tf('moreFiles', { n: files.length - shown.length })}</button>}</div>}</div>
}

/** Açıklama yalnızca düğmeye basılınca istenir; metin geldikçe yazılır. */
function ExplainButton({ q, disabled }: { q: Record<string, string | null>; disabled: boolean }) {
  const can = useCan(), cfg = useAi(), lang = useLang()
  const [s, set] = useState<{ text: string; busy: boolean; error?: string; end?: { input: number; output: number; model: string } } | null>(null)
  const stop = useRef<AbortController>(null), box = useRef<HTMLDivElement>(null)
  useEffect(() => { stop.current?.abort(); set(null) }, [JSON.stringify(q)])
  useEffect(() => () => stop.current?.abort(), [])
  if (!cfg.data) return null
  if (!cfg.data.ready) return !can('settings.manage') ? null : <Link className="btn" to="/settings/ai" data-tour="incident-ai-setup"><Icon n="spark" />{t('aiSetUp')}</Link>
  const run = async () => {
    const c = (stop.current = new AbortController())
    set({ text: '', busy: true })
    try {
      await stream('/ai/explain', { ...q, language: lang }, c.signal, (m) => set((x) => x && ({ ...x, text: x.text + (m.text ?? ''), error: m.error ?? (m.cut ? 'ai_cut' : x.error), end: m.done ? (m as { input: number; output: number; model: string }) : x.end })))
      set((x) => x && ({ ...x, busy: false }))
    } catch (e) { if ((e as Error).name !== 'AbortError') set((x) => ({ text: x?.text ?? '', busy: false, error: e instanceof ApiError ? e.message : 'ai_failed' })) }
    box.current?.scrollIntoView({ block: 'nearest' })
  }
  return <>
    <button className="btn primary" data-tour="incident-explain" disabled={disabled || s?.busy} onClick={run}><Icon n="spark" />{s?.busy ? t('explaining') : t('explain')}</button>
    {s && <div className="card" ref={box} style={{ flex: '1 0 100%' }} aria-live="polite"><header><h2>{t('aiAnswer')}</h2></header><Bar on={s.busy} /><div className="body stack">{s.text && <Answer text={s.text} />}{s.error && <div className="note bad" role="alert">{tErr({ message: s.error })}</div>}<p className="faint">{whereTo(cfg.data.host)} {t('aiNote')}{s.end && ` ${s.end.model} · ${num(s.end.input)} + ${num(s.end.output)} ${t('tokens')}`}</p></div></div>}
  </>
}
