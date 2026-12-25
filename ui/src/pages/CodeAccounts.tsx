import { useEffect, useMemo, useState } from 'react'
import { ago, date, num, t, tErr, tf, when } from '../i18n'
import { useApi } from '../lib'
import { send, useAct } from '../me'
import { Bar, Checks, Confirm, Drawer, Err, Field, Icon, InfoTip, ProjectTag, Select, Switch, useToast } from '../ui'

export interface Account { id: string; name: string; kind: string; url: string; expires: string | null; repos: number; linked: number; read: string | null; error: string }
interface Match { project: string; service: string; url: string; by: '' | 'commit' | 'name'; near: string[] }
export interface HostRepo { url: string; name: string; group: string; branch: string; account: string }
export interface Matches { services: Match[]; repos: HostRepo[]; more: boolean; ignored: number }
interface Rule { url: string; pipeline: string; project: string; services: string[]; env: string; branch: string; on: boolean; saved: boolean; last: { time: string; branch: string; commit: string; url: string } | null }

export const HOST = { azure: 'Azure DevOps', github: 'GitHub', gitlab: 'GitLab', bitbucket: 'Bitbucket' } as const
const NONE = '-', path = (url: string) => { try { return decodeURIComponent(new URL(url).pathname.slice(1)).replace('/_git/', '/') } catch { return url } }
const Tick = ({ on, label, tour, onClick, disabled }: { on: boolean; label: string; tour?: string; onClick: () => void; disabled?: boolean }) => <button type="button" role="checkbox" aria-checked={on} aria-label={label} className="tickbtn" data-tour={tour} disabled={disabled} onClick={onClick}><span className="tick">{on && <Icon n="check" s={12} />}</span></button>

/** Bağlı git hesapları. Hesap yokken yer kaplamaz; bağlama düğmesi sayfanın başındadır. */
export function Accounts({ list, onChange }: { list: Account[]; onChange: () => void }) {
  const [edit, setEdit] = useState<Account | null>(null), act = useAct()
  if (!list.length) return null
  const state = (a: Account) => a.error ? <span className="err">{tErr({ message: a.error })}</span> : a.expires && new Date(a.expires).getTime() - Date.now() < 7 * 864e5 ? <span className="tag warn">{tf('accEnds', { d: date(a.expires) })}</span> : a.read ? <span className="soft" title={when(a.read)}>{tf('accRead', { t: ago(a.read) })}</span> : null
  return <div className="card"><header><h2>{t('accTitle')}</h2></header>{act.err && <Err e={act.err} />}
    <div className="scroll"><table><thead><tr><th>{t('name')}</th><th className="num">{t('srcRepos')}</th><th className="num">{t('accLinked')}</th><th>{t('accState')}</th><th><span className="vh">{t('refresh')}</span></th></tr></thead><tbody>{list.map((a) => <tr key={a.id} className="open" onClick={() => setEdit(a)}>
      <td className="any"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(a) }}>{a.name}</button> <span className="tag">{HOST[a.kind as keyof typeof HOST]}</span></td><td className="num">{num(a.repos)}</td><td className="num">{num(a.linked)}</td><td>{state(a)}</td>
      <td className="num"><button className="btn ghost small icon" aria-label={`${t('accRefresh')}: ${a.name}`} title={t('accRefresh')} disabled={act.busy} onClick={(e) => { e.stopPropagation(); act.run(async () => { await send('POST', `/settings/accounts/${a.id}/refresh`); onChange() }) }}><Icon n="refresh" s={14} /></button></td></tr>)}</tbody></table></div>
    {edit && <AccountForm a={edit} onSaved={onChange} onClose={() => setEdit(null)} />}
  </div>
}

const DAYS = [30, 60, 90, 180, 365]
export function AccountForm({ a, onSaved, onClose }: { a?: Account; onSaved: () => void; onClose: () => void }) {
  const first = { kind: a?.kind ?? 'azure', url: a?.url ?? '', name: a?.name ?? '', token: '', days: '' }
  const [v, setV] = useState(first), [done, setDone] = useState(false), [del, setDel] = useState(false), act = useAct(), toast = useToast(), set = (c: Partial<typeof v>) => setV({ ...v, ...c }), dirty = !done && JSON.stringify(v) !== JSON.stringify(first), kind = v.kind as keyof typeof HOST
  const save = (close: () => void) => act.run(async () => {
    const days = v.days ? Number(v.days) : undefined
    if (a) { await send('PUT', `/settings/accounts/${a.id}`, { name: v.name, token: v.token || undefined, days }); toast(t('saved')) }
    else { const x = await send<Account>('POST', '/settings/accounts', { kind: v.kind, url: v.url, token: v.token, days }); toast(tf('accConnected', { n: num(x.repos) })) }
    setDone(true); onSaved(); close()
  })
  let shut = () => {}
  return <Drawer title={a ? a.name : t('accNew')} dirty={dirty} onClose={onClose} actions={a && <button className="btn ghost icon" data-tour-act="never" aria-label={t('accRemove')} title={t('accRemove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
    footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="account-save" disabled={act.busy || (a ? !dirty || !v.name.trim() : !v.url.trim() || !v.token.trim())} onClick={() => save(close)}>{t(a ? 'save' : act.busy ? 'accConnecting' : 'accConnect')}</button></> }}>
    <form className="stack" data-tour-scope="account-form" style={{ gap: 16 }} onSubmit={(e) => { e.preventDefault(); if (!act.busy && (a ? dirty && v.name.trim() : v.url.trim() && v.token.trim())) save(shut) }}>{act.err && <Err e={act.err} />}
      {!a && <Field label={t('srcHost')}>{(id) => <Select id={id} label={t('srcHost')} tour="account-kind" width="100%" value={v.kind} onChange={(k) => set({ kind: k })} options={Object.entries(HOST).map(([value, label]) => ({ value, label }))} />}</Field>}
      {a ? <Field label={t('name')}>{(id) => <input id={id} className="input" data-tour="account-name" autoComplete="off" value={v.name} onChange={(e) => set({ name: e.target.value })} />}</Field>
        : <Field label={t(`accAddress.${kind}`)} tip={t('accAddressTip')}>{(id) => <input id={id} className="input" data-autofocus data-tour="account-url" spellCheck={false} autoComplete="off" placeholder="company" value={v.url} onChange={(e) => set({ url: e.target.value })} />}</Field>}
      <Field label={t('srcToken')} tip={t('accTokenTip')}>{(id) => <input id={id} className="input mono" type="password" data-tour="account-token" spellCheck={false} autoComplete="new-password" placeholder={a ? t('srcTokenKept') : ''} value={v.token} onChange={(e) => set({ token: e.target.value })} />}</Field>
      <p className="soft small">{t(`accNeeds.${kind}`)}</p>
      <Field label={t('accDays')} tip={t('accDaysTip')}>{(id) => <Select id={id} label={t('accDays')} tour="account-days" width="100%" value={v.days} onChange={(days) => set({ days })} options={[{ value: '', label: a?.expires && !v.token ? date(a.expires) : t('accDaysNone') }, ...DAYS.map((n) => ({ value: String(n), label: tf('srcDays', { n }) }))]} />}</Field>
      <button type="submit" hidden />
    </form>
    {del && <Confirm text={tf('accDelete', { name: a!.name, n: num(a!.linked) })} yes={t('accRemove')} onYes={async () => { if (await act.run(() => send('DELETE', `/settings/accounts/${a!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
  </Drawer>
}

/** Deposu olmayan servisler için öneriler: kişi yanlışları düzeltir, tek düğmeyle onaylar. */
export function MatchCard({ version, onLinked }: { version: number; onLinked: () => void }) {
  const r = useApi<Matches>(`/settings/repos/matches?v=${version}`), [pick, setPick] = useState<Record<string, { url: string; on: boolean }>>({}), [ai, setAi] = useState(false), act = useAct(), toast = useToast(), d = r.data, { reload } = r
  // Commit araması süreye sığmadıysa sunucu kaldığı yerden sürdürür
  useEffect(() => { if (!d?.more) return; const x = setTimeout(reload, 1500); return () => clearTimeout(x) }, [d, reload])
  const names = useMemo(() => new Map(d?.repos.map((x) => [x.url, x])), [d])
  if (r.error) return <Err e={r.error} retry={reload} />
  if (!d) return <div className="card"><Bar on={r.loading} /><p className="soft" style={{ padding: 16 }} role="status">{t('accMatching')}</p></div>
  if (!d.services.length && !d.ignored) return null
  const key = (s: Match) => `${s.project}|${s.service}`, of = (s: Match) => pick[key(s)] ?? { url: s.url, on: !!s.url }, set = (s: Match, c: Partial<{ url: string; on: boolean }>) => setPick({ ...pick, [key(s)]: { ...of(s), ...c } })
  const options = (s: Match) => { const near = s.near.filter((u) => names.has(u)), rest = d.repos.filter((x) => !near.includes(x.url)), o = (x: HostRepo) => ({ value: x.url, label: x.name, note: x.group }); return [{ value: NONE, label: t('accNoRepo') }, ...near.map((u) => o(names.get(u)!)), ...rest.map(o)] }
  const chosen = d.services.filter((s) => of(s).on && of(s).url), all = d.services.filter((s) => of(s).url), every = all.length > 0 && chosen.length === all.length
  const save = () => act.run(async () => { const x = await send<{ linked: number }>('POST', '/settings/repos/links', { links: chosen.map((s) => ({ project: s.project, service: s.service, url: of(s).url === NONE ? undefined : of(s).url })), ai: ai || undefined }); setPick({}); toast(x.linked ? tf('accLinkedN', { n: num(x.linked) }) : t('saved')); reload(); onLinked() })
  return <div className="card" data-tour-scope="match-form"><header><h2 className="row" style={{ gap: 6 }}><InfoTip text={t('accMatchTip')} />{t('accMatch')}</h2>{d.ignored > 0 && <button className="btn ghost small" data-tour="match-restore" disabled={act.busy} onClick={() => act.run(async () => { await send('DELETE', '/settings/repos/ignored'); reload() })}>{tf('accRestore', { n: num(d.ignored) })}</button>}</header><Bar on={r.loading || d.more} />{act.err && <Err e={act.err} />}
    {!d.services.length ? <p className="soft body">{t('accAllMatched')}</p> : <><div className="pairs" role="table" aria-label={t('accMatch')}>
      <div role="row" className="pair head"><span role="columnheader"><Tick on={every} label={t('accAll')} tour="match-all" onClick={() => setPick({ ...pick, ...Object.fromEntries(all.map((s) => [key(s), { url: of(s).url, on: !every }])) })} /></span><span role="columnheader">{t('service')}</span><span role="columnheader">{t('accRepo')}</span><span role="columnheader">{t('accWhy')}</span></div>
      {d.services.map((s) => { const p = of(s), by = p.url && p.url === s.url ? s.by : ''; return <div role="row" className="pair" key={key(s)}>
        <span role="cell"><Tick on={p.on && !!p.url} disabled={!p.url} label={`${t('accLink')}: ${s.service}`} onClick={() => set(s, { on: !p.on })} /></span><span role="cell" className="cut" title={s.service}><b>{s.service}</b> <ProjectTag id={s.project} /></span>
        <span role="cell"><Select label={`${t('accRepo')}: ${s.service}`} width="100%" value={p.url} onChange={(url) => set(s, { url, on: true })} options={options(s)} /></span>
        <span role="cell" className="soft">{by === 'commit' ? <span className="tag hostup">{t('accByCommit')}</span> : by === 'name' ? t('accByName') : p.url ? '' : t(s.near.length ? 'accUnsure' : 'accNoneLike')}</span></div> })}
    </div>
    <div className="body stack"><Switch label={t('accAi')} tip={t('srcAiTip')} tour="match-ai" on={ai} onChange={setAi} /><div><button className="btn primary" data-tour="match-save" disabled={act.busy || !chosen.length} onClick={save}>{tf('accLinkN', { n: num(chosen.length) })}</button></div></div></>}
  </div>
}

/** Bağlı depoların pipeline'ları: hangisi biterse hangi servis deploy edilmiş sayılır. */
export function PipelineCard() {
  const r = useApi<{ pipelines: Rule[]; errors: Record<string, string> }>('/settings/pipelines'), [pick, setPick] = useState<Record<string, Rule>>({}), [edit, setEdit] = useState<Rule | null>(null), act = useAct(), toast = useToast(), d = r.data
  if (r.error) return <Err e={r.error} retry={r.reload} />
  if (!d) return <div className="card"><Bar on={r.loading} /><p className="soft" style={{ padding: 16 }} role="status">{t('accReading')}</p></div>
  const errors = Object.entries(d.errors), key = (x: Rule) => `${x.url}|${x.pipeline}`, rows = d.pipelines.map((x) => pick[key(x)] ?? x)
  if (!rows.length && !errors.length) return null
  const changed = rows.filter((x) => !x.saved || pick[key(x)]), keep = (x: Rule) => setPick({ ...pick, [key(x)]: x })
  const save = () => act.run(async () => { await send('PUT', '/settings/pipelines', { rules: changed.map(({ url, pipeline, project, services, env, branch, on }) => ({ url, pipeline, project, services, env, branch, on })) }); setPick({}); toast(t('saved')); r.reload() })
  return <div className="card"><header><h2 className="row" style={{ gap: 6 }}><InfoTip text={t('accPipesTip')} />{t('accPipes')}</h2></header><Bar on={r.loading} />{act.err && <Err e={act.err} />}
    {errors.length > 0 && <div className="body"><p className="note warn">{tf('accPipesFail', { n: num(errors.length), why: tErr({ message: errors[0][1] }) })}</p></div>}
    {rows.length > 0 && <><div className="scroll"><table><thead><tr><th style={{ width: 1 }}><span className="vh">{t('accCounts')}</span></th><th>{t('accPipe')}</th><th>{t('srcHookServices')}</th><th>{t('env')}</th><th>{t('srcBranch')}</th><th>{t('accLast')}</th></tr></thead><tbody>{rows.map((x) => <tr key={key(x)} className="open" onClick={() => setEdit(x)}>
      <td className="c-x" onClick={(e) => e.stopPropagation()}><Tick on={x.on} label={`${t('accCounts')}: ${x.pipeline}`} onClick={() => (x.services.length ? keep({ ...x, on: !x.on }) : setEdit({ ...x, on: true }))} /></td>
      <td className="any"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(x) }}>{x.pipeline}</button>{!x.saved && !pick[key(x)] && <> <span className="tag">{t('accSuggested')}</span></>}<div className="faint small">{path(x.url)}</div></td>
      <td className="soft any">{x.services.join(', ') || '–'}</td><td className="soft">{x.env || t('accAnyEnv')}</td><td className={x.branch ? 'mono soft' : 'soft'}>{x.branch || t('accAnyBranch')}</td><td className="soft nowrap" title={x.last ? when(x.last.time) : undefined}>{x.last ? ago(x.last.time) : '–'}</td></tr>)}</tbody></table></div>
      <div className="body"><button className="btn primary" data-tour="pipelines-save" disabled={act.busy || !changed.length} onClick={save}>{t('accPipesSave')}</button></div></>}
    {edit && <RuleForm x={edit} onDone={keep} onClose={() => setEdit(null)} />}
  </div>
}
function RuleForm({ x, onDone, onClose }: { x: Rule; onDone: (x: Rule) => void; onClose: () => void }) {
  const [v, setV] = useState(x), [done, setDone] = useState(false), repos = useApi<{ project: string; service: string; url: string }[]>('/settings/repos'), set = (c: Partial<Rule>) => setV({ ...v, ...c })
  const mine = [...new Set([...(repos.data ?? []).filter((r) => r.url === x.url && r.project === x.project && r.service).map((r) => r.service), ...x.services])].sort(), bad = v.on && !v.services.length
  return <Drawer title={x.pipeline} dirty={!done && JSON.stringify(v) !== JSON.stringify(x)} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="pipeline-apply" disabled={bad} onClick={() => { setDone(true); onDone(v); close() }}>{t('accApply')}</button></>}>
    <div className="stack" data-tour-scope="pipeline-form" style={{ gap: 16 }}>
      <Switch label={t('accCountsLong')} tour="pipeline-on" on={v.on} onChange={(on) => set({ on })} />
      <Checks label={t('srcHookServices')} tip={t('accServicesTip')} tour="pipeline-services" value={v.services} items={mine.map((id) => ({ id, label: id }))} onChange={(services) => set({ services })} />
      {bad && <p className="err small" role="status">{t('accPickService')}</p>}
      <Field label={t('env')} tip={t('srcHookEnvAzureTip')}>{(id) => <input id={id} className="input" data-tour="pipeline-env" autoComplete="off" spellCheck={false} placeholder={t('accAnyEnv')} value={v.env} onChange={(e) => set({ env: e.target.value })} />}</Field>
      <Field label={t('srcBranch')} tip={t('srcHookBranchAzureTip')}>{(id) => <input id={id} className="input mono" data-tour="pipeline-branch" autoComplete="off" spellCheck={false} placeholder={t('accAnyBranch')} value={v.branch} onChange={(e) => set({ branch: e.target.value })} />}</Field>
      <p className="faint small">{t('accSaveAfter')}</p>
    </div>
  </Drawer>
}
