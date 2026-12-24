import { Lanes, slots } from '../chart'
import { ago, clock, day, num, percent, t, tf, when } from '../i18n'
import { qs, quote, setParams, useApi, useLocation, useProjects, useRange, useScope, type Pattern } from '../lib'
import { useCan } from '../me'
import { RangePicker } from '../range'
import { Bar, Empty, Err, Head, InfoTip, Link, ProjectTag } from '../ui'
import { PatternTable } from './Patterns'

interface Count { project: string; service: string; sessions: string; crashed: string; abnormal: string; errored: string; users: string; crashed_users: string; last: string }
interface Version extends Count { version: string; first: string }
interface Health { apps: Count[]; versions: Version[]; series: { project: string; service: string; t: string; sessions: string; crashed: string }[]; step: number; from: string; to: string }

/** Çökmeyenlerin payı. Yuvarlama %100 göstermesin: bir çökme bile varsa en çok %99,99 yazar. */
const free = (bad: string, all: string) => (Number(all) ? Math.min(Number(bad) ? 0.9999 : 1, 1 - Number(bad) / Number(all)) : null)
const share = (v: number | null) => (v === null ? '–' : percent(v, 2))
const Free = ({ bad, all }: { bad: string; all: string }) => { const v = free(bad, all); return <span className={v !== null && v < 0.99 ? 'err' : ''}>{share(v)}</span> }
const FreeHead = ({ k, tip }: { k: 'appFreeSessions' | 'appFreeUsers'; tip: 'appFreeSessionsTip' | 'appFreeUsersTip' }) => <th className="num"><span className="row" style={{ justifyContent: 'flex-end', gap: 5 }}><InfoTip text={t(tip)} />{t(k)}</span></th>

export function Apps() {
  const range = useRange('7d'), r = useApi<Health>('/app-health' + qs(range)), d = r.data, { many } = useProjects(), cross = many && !useScope(), can = useCan()
  const main = (a: Count) => d!.versions.find((v) => v.project === a.project && v.service === a.service)?.version
  return (
    <div className="page">
      <Head title={t('apps')} tip={t('appsTip')}><RangePicker fallback="7d" tour="apps-range" /></Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      <div className="card"><Bar on={r.loading} />{d && (d.apps.length ? <div className="scroll"><table><thead><tr><th>{t('appName')}</th><FreeHead k="appFreeSessions" tip="appFreeSessionsTip" /><FreeHead k="appFreeUsers" tip="appFreeUsersTip" /><th className="num">{t('appCrashes')}</th><th className="num">{t('appSessions')}</th><th className="num">{t('appUsers')}</th><th>{t('appMainVersion')}</th><th>{t('lastSeen')}</th></tr></thead><tbody>{d.apps.map((a) => <tr key={a.project + '|' + a.service}>
        <td><Link to={`/apps/${encodeURIComponent(a.service)}` + qs({ ...(cross ? { in: a.project || 'default' } : {}), ...range })}><b>{a.service || t('empty')}</b></Link>{cross && <> <ProjectTag id={a.project} /></>}</td>
        <td className="num"><Free bad={a.crashed} all={a.sessions} /></td><td className="num"><Free bad={a.crashed_users} all={a.users} /></td><td className={'num' + (Number(a.crashed) ? ' err' : ' faint')}>{num(a.crashed)}</td><td className="num soft">{num(a.sessions)}</td><td className="num soft">{num(a.users)}</td><td className="mono">{main(a) || '–'}</td><td className="soft nowrap" title={when(a.last)}>{ago(a.last)}</td></tr>)}</tbody></table></div>
        : <Empty title={t('appNone')} text={t('appNoneText')}>{can('keys.manage') && <Link className="btn" data-tour="apps-connect" to="/connect?group=sentry">{t('appConnect')}</Link>}</Empty>)}</div>
    </div>
  )
}

export function AppPage({ name }: { name: string }) {
  const { params } = useLocation(), range = useRange('7d'), env = params.get('env') ?? '', q = { service: name, env, ...range }
  const r = useApi<Health>('/app-health' + qs(q)), d = r.data, one = <T extends { service: string }>(l?: T[]) => l?.find((x) => x.service === name)
  const old = useApi<Health>(d ? '/app-health' + qs({ service: name, env, from: new Date(2 * Date.parse(d.from) - Date.parse(d.to)).toISOString(), to: d.from }) : null)
  const p = useApi<Pattern[]>('/patterns' + qs({ ...q, level: 'error', limit: 15 }))
  const a = one(d?.apps), b = one(old.data?.apps), was = (v: number | null, show: (n: number) => string) => <span className="faint">{b && v !== null ? tf('previously', { v: show(v) }) : t('noBefore')}</span>
  const times = d ? slots(d.from, d.to, d.step) : [], at = new Map(times.map((x, i) => [x, i])), fill = (f: (s: number, c: number) => number, none: number) => { const v = times.map(() => none); for (const x of d?.series ?? []) { const i = at.get(Date.parse(x.t)); if (i !== undefined) v[i] = f(Number(x.sessions), Number(x.crashed)) } return v }
  const all = Number(a?.sessions ?? 0), rate = fill((s, c) => (s ? (100 * c) / s : NaN), NaN)
  return (
    <div className="page">
      <Head title={name} extra={env && <span className="tag">{env}</span>}><RangePicker fallback="7d" tour="app-range" /><Link className="btn" data-tour="app-logs" to={'/logs' + qs({ q: `service = ${quote(name)} and level >= error`, ...range })}>{t('seeLogs')}</Link><Link className="btn" data-tour="app-service" to={`/services/${encodeURIComponent(name)}` + qs(range)}>{t('service')}</Link></Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      {d && !a ? <div className="card"><Empty title={t('appNoSessions')} text={t('noLogsText')} /></div> : <>
        <div className="grid4">{a && <>
          <div className="card stat"><span className="row" style={{ gap: 5 }}><InfoTip text={t('appFreeSessionsTip')} />{t('appFreeSessions')}</span><b><Free bad={a.crashed} all={a.sessions} /></b>{was(b ? free(b.crashed, b.sessions) : null, share)}</div>
          <div className="card stat"><span className="row" style={{ gap: 5 }}><InfoTip text={t('appFreeUsersTip')} />{t('appFreeUsers')}</span><b><Free bad={a.crashed_users} all={a.users} /></b>{was(b ? free(b.crashed_users, b.users) : null, share)}</div>
          <div className="card stat"><span>{t('appCrashes')}</span><b className={Number(a.crashed) ? 'err' : ''}>{num(a.crashed)}</b>{was(b ? Number(b.crashed) : null, num)}</div>
          <div className="card stat"><span>{t('appSessions')}</span><b>{num(a.sessions)}</b>{was(b ? Number(b.sessions) : null, num)}</div></>}</div>
        <div className="card body" style={{ minHeight: 280 }}><Bar on={r.loading} />{d && a && <Lanes times={times} step={d.step} onRange={(x, y) => setParams({ from: new Date(x).toISOString(), to: new Date(y).toISOString() })} marks={d.versions.filter((v) => v.version && Date.parse(v.first) > Date.parse(d.from) + d.step * 1000).slice(0, 8).map((v) => ({ at: Date.parse(v.first), label: v.version }))} lanes={[
          { key: 'f', kind: 'lines', height: 110, fmt: (v) => percent(v / 100, 2), head: <b>{t('appCrashShare')}</b>, series: [{ key: 'f', name: t('appCrashShare'), color: 'var(--error-fill)', values: rate }] },
          { key: 'n', kind: 'bars', height: 80, head: <b>{t('appSessions')}</b>, series: [{ key: 'c', name: t('appCrashed'), color: 'var(--error-fill)', values: fill((_, c) => c, 0) }, { key: 'o', name: t('appHealthy'), color: 'var(--quiet)', values: fill((s, c) => s - c, 0) }] }]}
          legend={<><span><i className="dot error" />{t('appCrashed')}</span><span><i className="dot" />{t('appHealthy')}</span></>} />}</div>
        {d && a && <section className="card"><header><h2>{t('appVersions')}</h2></header><div className="scroll"><table><thead><tr><th>{t('version')}</th><FreeHead k="appFreeSessions" tip="appFreeSessionsTip" /><FreeHead k="appFreeUsers" tip="appFreeUsersTip" /><th className="num">{t('appCrashes')}</th><th className="num">{t('appSessions')}</th><th className="num"><span className="row" style={{ justifyContent: 'flex-end', gap: 5 }}><InfoTip text={t('appShareTip')} />{t('appShare')}</span></th><th>{t('appFirst')}</th></tr></thead><tbody>{d.versions.filter((v) => v.service === name).map((v) => <tr key={v.version}>
          <td className="mono">{v.version ? <Link className="link" to={'/logs' + qs({ q: `service = ${quote(name)} and version = ${quote(v.version)} and level >= error`, ...range })}>{v.version}</Link> : t('empty')}</td><td className="num"><Free bad={v.crashed} all={v.sessions} /></td><td className="num"><Free bad={v.crashed_users} all={v.users} /></td><td className={'num' + (Number(v.crashed) ? ' err' : ' faint')}>{num(v.crashed)}</td><td className="num soft">{num(v.sessions)}</td><td className="num soft">{percent(Number(v.sessions) / Math.max(1, all))}</td><td className="soft nowrap">{day(v.first)} {clock(v.first, false).slice(0, 5)}</td></tr>)}</tbody></table></div></section>}
      </>}
      {p.error && <Err e={p.error} retry={p.reload} />}
      <div className="card">{p.data && (p.data.length ? <PatternTable rows={p.data} range={range} /> : <Empty title={t('noPatterns')} />)}</div>
    </div>
  )
}
