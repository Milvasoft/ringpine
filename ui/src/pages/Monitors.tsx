import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { Lanes, slots } from '../chart'
import { ago, day, fine, lasting, low, num, percent, t, tErr, tf, unit, when, type Key } from '../i18n'
import { qs, setParams, useApi, useLocation, useProjects, useScope } from '../lib'
import { send, useAct, useCan } from '../me'
import { Bar, Checks, Code, Confirm, Drawer, Empty, Err, Field, Head, Icon, InfoTip, Link, Segments, Select, Switch, Tabs, useToast } from '../ui'
import { dur } from '../units'
import { kindName, useFits } from './Channels'
import { CHECKS, checkError } from './MonitorNotice'
import { ImportMonitors } from './MonitorImport'
import { EnvField, NumField, ProjectField, ServiceField, usePlaces } from './Places'
import { StatusPages } from './StatusPages'

interface Place { id: string; name: string; enabled: boolean; project: string; service: string; env: string; channels: string[]; tags?: string[]; mine: boolean }
interface Job extends Place { writeLog: boolean; schedule: { every: number; cron: string; zone: string; grace: number; maxRun: number }; state: string; due: string | null; since: string | null; started: string | null; ended: string | null; ok: boolean; code: number; text: string | null }
interface Site extends Place { kind: string; writeLog: boolean; target: { url: string; method: string; expect: string; contains: string; timeout: number; every: number; certDays: number; anyCert: boolean; headers: string; body: string; user: string; jsonPath: string; jsonValue: string; record: string; resolver: string }; state: string; last: string | null; ms: number | null; code: number | null; error: string | null; expires: string | null; checks: number | null; failed: number | null; avg: number | null }
interface Goal extends Place { source: 'logs' | 'traces'; limitMs: number; percent: number; days: number; alert: boolean; good: number; total: number; left: number | null; hour: number | null; sixHours: number | null; burning: '' | 'fast' | 'slow' }
interface All { heartbeats: Job[]; uptime: Site[]; slos: Goal[] }
interface Ch { id: string; name: string; kind: 'email'; enabled: boolean; project?: string | null }
type Tab = 'heartbeats' | 'uptime' | 'slos'
type Open = { mode: 'new' | 'edit' | 'view'; id: string }

const TABS: Tab[] = ['heartbeats', 'uptime', 'slos'], NEED: Record<Tab, string> = { heartbeats: 'alerts.write', uptime: 'settings.manage', slos: 'alerts.write' }
const RED = ['missing', 'failed', 'long', 'down'], shade = (s: string) => (RED.includes(s) ? 'new' : s === 'late' ? 'grew' : '')
const State = ({ s }: { s: string }) => <span className={'tag ' + shade(s)}>{t(`mon.state.${s}` as Key)}</span>
const span = (m: number) => (m > 0 && m % 1440 === 0 ? unit(m / 1440, 'day') : m > 0 && m % 60 === 0 ? unit(m / 60, 'hour') : unit(m, 'minute'))
const every = (s: number) => (s < 60 ? tf('monEverySeconds', { n: s }) : tf('monEvery', { t: span(s / 60) }))
const plan = (j: Job) => (j.schedule.cron ? `${j.schedule.cron} (${j.schedule.zone || 'UTC'})` : tf('monEvery', { t: span(j.schedule.every) }))
const goalText = (g: Goal) => tf(g.limitMs > 0 ? 'sloFasterThan' : 'sloNoError', { p: fine2(g.percent), ms: dur(g.limitMs), d: unit(g.days, 'day') })
const fine2 = (n: number) => String(Math.round(n * 1000) / 1000)

export function Monitors() {
  const can = useCan(), { params } = useLocation(), asked = params.get('tab') as Tab, tab = TABS.includes(asked) ? asked : 'heartbeats', r = useApi<All>('/monitors', 15_000), write = can(NEED[tab]), ch = useApi<Ch[]>(can('alerts.write') || can('settings.manage') ? '/channels' : null)
  const [open, setOpen] = useState<Open | null>(null), [fresh, setFresh] = useState<{ id: string; token: string } | null>(null), [loading, setLoading] = useState(false), [tag, setTag] = useState(''), projects = useProjects(), scope = useScope(), d = r.data
  const place = (x: Place) => [projects.many && !scope && (projects.all.find((p) => p.id === x.project)?.name ?? x.project), x.service, x.env].filter(Boolean).join(', ')
  const row = (x: Place, state: ReactNode, line: ReactNode, note: ReactNode, side?: ReactNode) => (
    <div key={x.id} className="item row rule">
      <div className="grow stack" style={{ gap: 3 }}><div className="row wrap" style={{ gap: '2px 8px' }}><button className="link plain any" onClick={() => setOpen({ mode: 'view', id: x.id })}>{x.name}</button>{state}{x.tags?.map((g) => <span key={g} className="tag">{g}</span>)}</div>
        <span className="soft any">{line}{place(x) && <span className="faint"> · {place(x)}</span>}</span><span className="faint any">{note}</span></div>{side}
    </div>)
  const tags = d && tab !== 'slos' ? [...new Set((d[tab] as Place[]).flatMap((x) => x.tags ?? []))].sort((a, b) => a.localeCompare(b)) : [], only = tags.includes(tag) ? tag : '', tagged = <T extends Place>(l: T[]) => (only ? l.filter((x) => x.tags?.includes(only)) : l)
  const lists: Record<Tab, () => ReactNode[]> = {
    heartbeats: () => sorted(tagged(d!.heartbeats), (x) => RED.includes(x.state)).map((x) => row(x, <State s={x.state} />, plan(x), jobNote(x))),
    uptime: () => sorted(tagged(d!.uptime), (x) => x.state === 'down').map((x) => row(x, <State s={x.state} />, `${what(x)}, ${low(every(x.target.every))}`, siteNote(x), !!x.checks && <span className="num nowrap"><b>{share(x.checks - (x.failed ?? 0), x.checks)}</b><br /><span className="faint">{t('mon24h')}</span></span>)),
    slos: () => sorted(d!.slos, (x) => !!x.burning).map((x) => row(x, <>{!x.enabled && <State s="paused" />}{x.burning && <span className={'tag ' + (x.burning === 'fast' ? 'new' : 'grew')}>{t('sloBurning')}</span>}</>, goalText(x), x.total ? tf('sloNow', { p: share(x.good, x.total), n: num(x.total) }) : t('sloNoData'), x.left !== null && <Budget left={x.left} />)),
  }
  const list = d?.[tab], close = () => { setOpen(null); setFresh(null) }, shared = { channels: ch.data ?? [], onSaved: r.reload, onClose: close }, now = open && open.mode !== 'new' ? list?.find((x) => x.id === open.id) : undefined, edit = () => setOpen({ mode: 'edit', id: open!.id })
  const bad = (k: Tab) => (!d ? 0 : k === 'slos' ? d.slos.filter((x) => x.burning).length : (d[k] as (Job | Site)[]).filter((x) => RED.includes(x.state)).length)
  const pages = can('alerts.write') || can('settings.manage'), status = pages && params.get('tab') === 'status'
  const tabs = <Tabs value={status ? 'status' : tab} onChange={(x) => { close(); setParams({ tab: x === 'heartbeats' ? null : x }) }} items={[...TABS.map((x) => ({ id: x as string, label: t(`monTab.${x}`), note: bad(x) ? num(bad(x)) : undefined, tour: `monitor-tab-${x}` })), ...(pages ? [{ id: 'status', label: t('statusPages'), tour: 'status-tab' }] : [])]} />
  if (status) return <StatusPages tabs={tabs} />
  return (
    <div className="page">
      <Head title={t('monitors')} tip={t('monitorsTip')}>{tab === 'uptime' && write && <button className="btn" data-tour="monitor-import" aria-haspopup="dialog" onClick={() => setLoading(true)}>{t('monImport')}</button>}{write && <button className="btn primary" data-tour={`monitor-new-${tab}`} aria-haspopup="dialog" onClick={() => setOpen({ mode: 'new', id: '' })}><Icon n="plus" />{t(`monNew.${tab}`)}</button>}</Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      {tabs}
      {tags.length > 0 && <div className="row"><Select label={t('monTag')} tour="monitor-tag" value={only} onChange={setTag} options={[{ value: '', label: t('monAllTags') }, ...tags.map((x) => ({ value: x, label: x }))]} /></div>}
      <div className="card"><Bar on={r.loading} />{list && (list.length ? lists[tab]() : <Empty title={t(`monNone.${tab}`)} text={t(`monNoneText.${tab}`)} />)}</div>
      {loading && <ImportMonitors onSaved={r.reload} onClose={() => setLoading(false)} channels={(value, onChange, project) => <Channels list={ch.data ?? []} project={project} value={value} onChange={onChange} />} />}
      {fresh ? <Address token={fresh.token} onClose={close} />
        : tab === 'heartbeats' ? open && (open.mode === 'new' || now) && (open.mode === 'view' ? <JobView j={now as Job} onChanged={r.reload} onEdit={edit} onToken={(token) => setFresh({ id: now!.id, token })} onClose={close} /> : <JobForm key={open.id} j={(now as Job) ?? null} {...shared} onCreated={(id, token) => { setFresh({ id, token }); r.reload() }} />)
        : tab === 'uptime' ? open && (open.mode === 'new' || now) && (open.mode === 'view' ? <SiteView s={now as Site} onChanged={r.reload} onEdit={edit} onClose={close} /> : <SiteForm key={open.id} s={(now as Site) ?? null} {...shared} />)
        : open && (open.mode === 'new' || now) && (open.mode === 'view' ? <GoalView g={now as Goal} onEdit={edit} onClose={close} /> : <GoalForm key={open.id} g={(now as Goal) ?? null} {...shared} />)}
    </div>
  )
}
const sorted = <T extends Place>(l: T[], bad: (x: T) => boolean) => [...l].sort((a, b) => Number(bad(b)) - Number(bad(a)) || a.name.localeCompare(b.name))
/** Yüzde 100 yalnızca hiç hata yokken yazar. */
const share = (ok: number, all: number) => { const v = ok / Math.max(1, all); return v < 1 && v > 0.999 ? `${fine2(Math.floor(v * 1e5) / 1e3)}%` : percent(v) }
const jobNote = (x: Job) => {
  if (x.state === 'waiting') return t('monWaiting')
  if (x.state === 'paused') return x.ended ? tf('monLastRun', { ago: ago(x.ended) }) : ''
  if (x.state === 'running') return tf('monRunningSince', { ago: ago(x.started!) })
  if (x.state === 'long') return tf('monLongSince', { ago: ago(x.started!), max: span(x.schedule.maxRun) })
  const last = x.ended ?? x.started, parts = [x.state === 'missing' ? tf('monExpected', { t: when(x.since!) }) : x.state === 'failed' && x.code ? tf('monExit', { n: x.code }) : '', last && tf('monLastRun', { ago: ago(last) }), x.state !== 'missing' && x.due && tf('monNext', { t: when(x.due) })]
  return parts.filter(Boolean).join(' · ')
}
const siteNote = (x: Site) => (x.state === 'waiting' || !x.last ? t('monNotChecked') : [x.state === 'down' && x.error ? checkError(x.error) + (x.error === 'status' && x.code ? ` (${x.code})` : '') : x.ms !== null && dur(x.ms), tf('monChecked', { ago: ago(x.last) }), certLeft(x) !== null && x.target.certDays > 0 && certLeft(x)! < x.target.certDays && (certLeft(x)! < 0 ? t('monCertOver') : tf('monCertLeft', { d: unit(certLeft(x)!, 'day') }))].filter(Boolean).join(' · '))
/** Yoklamanın neye baktığı: "Ping example.com" */
const what = (x: Site) => (x.kind === 'http' || x.kind === 'ws' ? x.target.url : `${CHECKS[x.kind] ?? x.kind}${x.target.record ? ` ${x.target.record}` : ''} ${x.target.url}`)
const certLeft = (x: Site) => (x.expires ? Math.floor((Date.parse(x.expires) - Date.now()) / 86400e3) : null)
const Budget = ({ left }: { left: number }) => <div style={{ width: 128 }}><div className="meter" role="meter" aria-label={t('sloBudget')} aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.max(0, Math.round(left))}><i className={left < 25 ? 'warn' : ''} style={{ width: `${Math.max(0, Math.min(100, left))}%` }} /></div><span className={left < 0 ? 'err' : 'faint'}>{left < 0 ? t('sloSpent') : tf('sloLeft', { p: percent(left / 100) })}</span></div>
const Fact = ({ k, tip, children }: { k: string; tip?: string; children: ReactNode }) => <div><span className="faint row" style={{ gap: 4 }}>{tip && <InfoTip text={tip} />}{k}</span><b className="any">{children}</b></div>

// ---- işler

const ADDRESS = '<address>'
function snippets(url: string, cron: string) {
  const curl = 'curl -fsS -m 10 --retry 5 -o /dev/null', at = cron && !cron.startsWith('@') ? cron : '0 3 * * *'
  return {
    cron: `${at} ${curl} "${url}/start"; /path/to/job.sh; ${curl} "${url}/$?"`,
    bash: `${curl} "${url}/start"\nout=$(/path/to/job.sh 2>&1); code=$?\n${curl} --data-raw "$(printf %s "$out" | tail -c 1000)" "${url}/$code"`,
    powershell: `$ping = "${url}"\nInvoke-RestMethod "$ping/start" -TimeoutSec 10 | Out-Null\n& "C:\\Jobs\\job.exe"\n$result = if ($LASTEXITCODE -eq 0) { "success" } else { "fail" }\nInvoke-RestMethod "$ping/$result" -Method Post -Body "exit code $LASTEXITCODE" -TimeoutSec 10 | Out-Null`,
    github: `env:\n  PING: \${{ secrets.JOB_PING }}  # ${url}\nsteps:\n  - run: ${curl} "$PING/start"\n  - run: ./job.sh\n  - if: always()\n    run: ${curl} "$PING/\${{ job.status == 'success' && 'success' || 'fail' }}"`,
  }
}
function Snippets({ url, cron }: { url: string; cron: string }) {
  const [k, set] = useState<keyof ReturnType<typeof snippets>>('cron')
  return <div className="stack" style={{ gap: 8 }}><div className="row" style={{ gap: 4 }}><InfoTip text={t('monSnippetTip')} /><b>{t('monSnippets')}</b></div><Segments label={t('monSnippets')} tour="monitor-snippet-kind" value={k} onChange={(v) => set(v as typeof k)} items={[{ id: 'cron', label: 'cron' }, { id: 'bash', label: 'Bash' }, { id: 'powershell', label: 'PowerShell' }, { id: 'github', label: 'GitHub Actions' }]} /><Code text={snippets(url, cron)[k]} tour="monitor-snippet-copy" /></div>
}
function Address({ token, onClose }: { token: string; onClose: () => void }) {
  const url = `${location.origin}/ping/${token}`
  return (
    <Drawer title={t('monAddressReady')} onClose={onClose} footer={(close) => <button className="btn primary" data-tour="monitor-address-done" onClick={close}>{t('monDone')}</button>}>
      <div className="stack" data-tour-state="monitor-created" style={{ gap: 16 }}><div className="note warn" role="status">{t('monAddressOnce')}</div><Code text={url} tour="monitor-address-copy" /><Snippets url={url} cron="" /></div>
    </Drawer>
  )
}
function JobView({ j, onChanged, onEdit, onToken, onClose }: { j: Job; onChanged: () => void; onEdit: () => void; onToken: (t: string) => void; onClose: () => void }) {
  const r = useApi<{ runs: { start: string | null; end: string | null; status: string; ms: number | null; code: number; text: string }[] }>(`/monitors/${j.id}`, 15_000), [ask, setAsk] = useState(false), act = useAct(), runs = r.data?.runs
  return (
    <Drawer title={j.name} onClose={onClose} footer={j.mine ? (close) => <><button className="btn" onClick={close}>{t('close')}</button><Pause path="heartbeats" x={j} onChanged={onChanged} /><button className="btn primary" data-tour="monitor-edit" onClick={onEdit}>{t('edit')}</button></> : undefined}>
      <div className="stack" style={{ gap: 18 }}>
        <div className="row wrap"><State s={j.state} /><span className="soft">{jobNote(j)}</span></div>
        <div className="mapstats"><Fact k={t('monSchedule')}>{plan(j)}</Fact><Fact k={t('monGrace')}>{span(j.schedule.grace)}</Fact><Fact k={t('monMaxRun')}>{j.schedule.maxRun ? span(j.schedule.maxRun) : t('monNoLimit')}</Fact></div>
        {j.state === 'waiting' && <p className="note">{t('monWaitingText')}</p>}
        <div className="stack" style={{ gap: 8 }}><b>{t('monRuns')}</b><Bar on={r.loading} />{r.error && <Err e={r.error} retry={r.reload} />}
          {runs && (runs.length ? <div className="sessions">{runs.map((x, i) => <div key={i} className="item row" style={{ alignItems: 'flex-start' }}><span className={'tag ' + (x.status === 'fail' ? 'new' : x.status === 'unfinished' ? 'grew' : '')} style={{ flex: 'none' }}>{t(`mon.run.${x.status}` as Key)}</span><span className="grow stack" style={{ gap: 2 }}><span>{when((x.start ?? x.end)!)}{x.code > 0 && <span className="faint"> · {tf('monExit', { n: x.code })}</span>}</span>{x.text && <span className="tmpl soft any" style={{ whiteSpace: 'pre-wrap' }}>{x.text}</span>}</span>{x.ms !== null && <span className="faint nowrap">{x.ms < 1000 ? dur(x.ms) : lasting(x.ms)}</span>}</div>)}</div> : <p className="soft">{t('monNoRuns')}</p>)}</div>
        <Snippets url={ADDRESS} cron={j.schedule.cron} />
        {j.mine && <div className="stack" style={{ gap: 8 }}>{act.err && <Err e={act.err} />}<p className="soft">{t('monAddressHidden')}</p><div><button className="btn" data-tour="monitor-address-new" data-tour-act="never" aria-haspopup="dialog" disabled={act.busy} onClick={() => setAsk(true)}>{t('monAddressNew')}</button></div></div>}
      </div>
      {ask && <Confirm text={tf('monAddressAsk', { name: j.name })} yes={t('monAddressNew')} onYes={() => act.run(async () => onToken((await send<{ token: string }>('POST', `/heartbeats/${j.id}/token`)).token))} onClose={() => setAsk(false)} />}
    </Drawer>
  )
}

function Pause({ path, x, onChanged }: { path: string; x: Place; onChanged: () => void }) {
  const act = useAct(), toast = useToast()
  useEffect(() => { if (act.err) toast(tErr(act.err)) }, [act.err]) // eslint-disable-line
  return <button className="btn" data-tour="monitor-pause" disabled={act.busy} onClick={() => act.run(async () => { await send('PUT', `/${path}/${x.id}/enabled`, { enabled: !x.enabled }); onChanged() })}>{t(x.enabled ? 'monPause' : 'monResume')}</button>
}

/** Üç formun ortak parçaları: silme, kaydetme, yer, kanallar. */
function useForm<T extends { name: string }>(first0: () => T, path: string, id: string | null, onSaved: () => void) {
  const first = useMemo(first0, []), [v, setV] = useState(first), [done, setDone] = useState(false), act = useAct(), toast = useToast() // eslint-disable-line
  const save = async (body: unknown, close: () => void, created?: (x: { id: string; token?: string }) => void) => {
    let made: { id: string; token?: string } | undefined
    if (!(await act.run(async () => { if (id) await send('PUT', `/${path}/${id}`, body); else made = await send('POST', `/${path}`, body) }))) return
    setDone(true); toast(t('saved')); onSaved()
    if (made && created) created(made); else close()
  }
  const drop = async (close: () => void) => { if (await act.run(() => send('DELETE', `/${path}/${id}`))) { setDone(true); onSaved(); close() } }
  return { v, set: (x: Partial<T>) => setV((o) => ({ ...o, ...x })), act, save, drop, dirty: !done && JSON.stringify(v) !== JSON.stringify(first) }
}
function Shell({ title, name, f, body, valid, isNew, scope, onClose, onCreated, children }: { title: string; name?: string; f: { dirty: boolean; act: ReturnType<typeof useAct>; save: (b: unknown, close: () => void, created?: (x: { id: string; token?: string }) => void) => void; drop: (close: () => void) => void }; body: () => unknown; valid: boolean; isNew: boolean; scope: string; onClose: () => void; onCreated?: (x: { id: string; token?: string }) => void; children: ReactNode }) {
  const [del, setDel] = useState(false)
  let shut = () => {}
  return (
    <Drawer title={title} dirty={f.dirty} onClose={onClose} actions={!isNew && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="monitor-save" disabled={f.act.busy || !valid || (!isNew && !f.dirty)} onClick={() => f.save(body(), close, onCreated)}>{isNew ? t('create') : t('save')}</button></> }}>
      <div className="stack" data-tour-scope={scope} style={{ gap: 16 }}>{f.act.err && <Err e={f.act.err} />}{children}</div>
      {del && <Confirm text={tf('monDelete', { name: name ?? '' })} yes={t('remove')} onYes={() => f.drop(shut)} onClose={() => setDel(false)} />}
    </Drawer>
  )
}
const NameField = ({ value, hint, onChange }: { value: string; hint: string; onChange: (v: string) => void }) => <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="monitor-name" autoComplete="off" maxLength={100} placeholder={hint} value={value} onChange={(e) => onChange(e.target.value)} />}</Field>
type Where = { project: string; service: string; env: string }
function WhereFields({ v, set, tip }: { v: Where; set: (x: Partial<Where>) => void; tip?: string }) {
  const p = usePlaces(v.project)
  return <><ProjectField tour="monitor-project" value={v.project} onChange={(project) => set({ project })} all={false} /><div className="pair even"><ServiceField tour="monitor-service" tip={tip} list={p.services} value={v.service} onChange={(service) => set({ service })} /><EnvField tour="monitor-env" list={p.envs} value={v.env} onChange={(env) => set({ env })} /></div></>
}
function Channels({ list: all, project, value, onChange }: { list: Ch[]; project: string; value: string[]; onChange: (v: string[]) => void }) {
  const can = useCan(), list = useFits()(all, project || 'default')
  return list.length ? <Checks label={t('sendTo')} tip={t('sendToTip')} tour="monitor-channels" value={value} onChange={onChange} items={list.map((c) => ({ id: c.id, label: c.name, note: kindName(c.kind) + (c.enabled ? '' : `, ${low(t('switchedOff'))}`) }))} /> : <p className="note">{t('noChannelsYet')} {can('alerts.write') && <Link className="link" to="/settings/channels">{t('addChannel')}</Link>}</p>
}
const TagsField = ({ value, onChange }: { value: string; onChange: (v: string) => void }) => <Field label={t('monTags')} tip={t('monTagsTip')}>{(id) => <input id={id} className="input" data-tour="monitor-tags" autoComplete="off" maxLength={420} value={value} onChange={(e) => onChange(e.target.value)} />}</Field>
const words = (v: string) => v.split(',').map((x) => x.trim()).filter(Boolean)
const start = (x: Place | null) => ({ tags: x?.tags?.join(', ') ?? '', name: x?.name ?? '', enabled: x?.enabled ?? true, project: x?.project || new URLSearchParams(location.search).get('project') || 'default', service: x?.service ?? '', env: x?.env ?? '', channels: x?.channels ?? [] })
const zones = () => { try { return ['UTC', ...Intl.supportedValuesOf('timeZone').filter((z) => z !== 'UTC')] } catch { return ['UTC'] } }
const UNITS = { minute: 1, hour: 60, day: 1440 } as const
type Unit = keyof typeof UNITS
/** Dakika, okunacağı en büyük birimle. */
const split = (m: number): { n: string; u: Unit } => { const u: Unit = m && m % 1440 === 0 ? 'day' : m && m % 60 === 0 ? 'hour' : 'minute'; return { n: String(m / UNITS[u]), u } }
const minutes = (x: { n: string; u: Unit }) => Number(x.n) * UNITS[x.u]
const Span = ({ label, tip, v, set, tour }: { label: string; tip?: string; v: { n: string; u: Unit }; set: (x: { n: string; u: Unit }) => void; tour: string }) => <div className="pair even"><NumField label={label} tip={tip} tour={tour} value={v.n} onChange={(n) => set({ ...v, n: n.slice(0, 5) })} /><Select label={`${label}: ${t('monUnit')}`} tour={`${tour}-unit`} width="100%" value={v.u} onChange={(u) => set({ ...v, u: u as Unit })} options={(Object.keys(UNITS) as Unit[]).map((u) => ({ value: u, label: t(`monUnit.${u}`) }))} /></div>

function JobForm({ j, channels, onSaved, onClose, onCreated }: { j: Job | null; channels: Ch[]; onSaved: () => void; onClose: () => void; onCreated: (id: string, token: string) => void }) {
  const f = useForm(() => ({ ...start(j), mode: j?.schedule.cron ? 'cron' : 'every', every: split(j?.schedule.every || 1440), cron: j?.schedule.cron || '0 3 * * *', zone: j ? j.schedule.zone || 'UTC' : Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC', grace: split(j?.schedule.grace ?? 15), maxRun: split(j?.schedule.maxRun ?? 0), writeLog: j?.writeLog ?? false }), 'heartbeats', j?.id ?? null, onSaved), { v, set } = f, cron = v.mode === 'cron'
  const [next, setNext] = useState<string[] | string>()
  // Yazma durunca sunucuya sorulur: ifadenin ne zaman çalışacağı kaydetmeden görünür
  useEffect(() => {
    setNext(undefined)
    if (!cron) return
    let live = true
    const x = setTimeout(() => send<{ next: string[] }>('POST', '/heartbeats/schedule', { cron: v.cron, zone: v.zone }).then((d) => live && setNext(d.next), (e) => live && setNext(tErr(e))), 400)
    return () => { live = false; clearTimeout(x) }
  }, [cron, v.cron, v.zone])
  const body = () => ({ name: v.name.trim(), enabled: v.enabled, project: v.project, service: v.service, env: v.env, channels: v.channels, tags: words(v.tags), writeLog: v.writeLog, every: cron ? 0 : minutes(v.every), cron: cron ? v.cron.trim() : '', zone: cron ? v.zone : '', grace: minutes(v.grace), maxRun: minutes(v.maxRun) })
  const at = (x: string) => new Date(x).toLocaleString(undefined, { timeZone: v.zone, day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
  return (
    <Shell title={j ? j.name : t('monNew.heartbeats')} name={j?.name} f={f} body={body} isNew={!j} scope="monitor-job-form" valid={!!v.name.trim() && (cron ? !!v.cron.trim() && typeof next !== 'string' : minutes(v.every) > 0)} onClose={onClose} onCreated={(x) => onCreated(x.id, x.token!)}>
      <NameField value={v.name} hint={t('monJobHint')} onChange={(name) => set({ name })} />
      <div className="field"><div className="label"><InfoTip text={t('monScheduleTip')} />{t('monSchedule')}</div><Segments label={t('monSchedule')} tour="monitor-schedule-kind" value={v.mode} onChange={(mode) => set({ mode })} items={[{ id: 'every', label: t('monInterval') }, { id: 'cron', label: t('monCron') }]} /></div>
      {cron ? <><Field label={t('monCronText')} tip={t('monCronTip')} error={typeof next === 'string' ? next : undefined}>{(id) => <input id={id} className="input mono" data-tour="monitor-cron" autoComplete="off" spellCheck={false} maxLength={200} placeholder="0 3 * * *" aria-invalid={typeof next === 'string'} value={v.cron} onChange={(e) => set({ cron: e.target.value })} />}</Field>
        <Field label={t('monZone')}>{(id) => <Select id={id} label={t('monZone')} tour="monitor-zone" width="100%" value={v.zone} onChange={(zone) => set({ zone })} options={[...new Set([...zones(), v.zone])].map((z) => ({ value: z, label: z }))} />}</Field>
        <p className="soft" role="status">{Array.isArray(next) ? (next.length ? tf('monNextRuns', { list: next.map(at).join(', ') }) : t('monNeverRuns')) : ''}</p></>
        : <Span label={t('monEveryLabel')} tour="monitor-every" v={v.every} set={(x) => set({ every: x })} />}
      <Span label={t('monGrace')} tip={t('monGraceTip')} tour="monitor-grace" v={v.grace} set={(x) => set({ grace: x })} />
      <Span label={t('monMaxRun')} tip={t('monMaxRunTip')} tour="monitor-max-run" v={v.maxRun} set={(x) => set({ maxRun: x })} />
      <TagsField value={v.tags} onChange={(tags) => set({ tags })} />
      <WhereFields v={v} set={set} tip={t('monWhereTip')} />
      <Channels list={channels} project={v.project} value={v.channels} onChange={(x) => set({ channels: x })} />
      <Switch label={t('monWriteLog')} tip={t('monWriteLogTip')} tour="monitor-write-log" on={v.writeLog} onChange={(writeLog) => set({ writeLog })} />
      <Switch label={t('enabled')} tour="monitor-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} />
    </Shell>
  )
}

// ---- yoklamalar

interface SiteData { from: string; to: string; step: number; checks: number; failed: number; rows: { t: string; n: number; bad: number; avg: number | null; max: number | null }[]; failures: { ts: string; code: number; error: string; ms: number }[] }
function SiteView({ s, onChanged, onEdit, onClose }: { s: Site; onChanged: () => void; onEdit: () => void; onClose: () => void }) {
  const [range, setRange] = useState('24h'), r = useApi<SiteData>(`/monitors/${s.id}` + qs({ from: range }), 30_000), d = r.data
  const times = d ? slots(d.from, d.to, d.step) : [], at = new Map(d?.rows.map((x) => [Date.parse(x.t), x])), pick = (k: 'avg' | 'max' | 'bad') => times.map((x) => at.get(x)?.[k] ?? NaN)
  const sum = d?.rows.reduce((a, x) => (x.avg === null ? a : [a[0] + x.avg * (x.n - x.bad), a[1] + x.n - x.bad]), [0, 0]) ?? [0, 0], left = certLeft(s)
  return (
    <Drawer title={s.name} onClose={onClose} footer={s.mine ? (close) => <><button className="btn" onClick={close}>{t('close')}</button><Pause path="uptime" x={s} onChanged={onChanged} /><button className="btn primary" data-tour="monitor-edit" onClick={onEdit}>{t('edit')}</button></> : undefined}>
      <div className="stack" style={{ gap: 18 }}>
        <div className="row wrap"><State s={s.state} /><span className="soft">{siteNote(s)}</span></div>
        <span className="mono any">{s.kind === 'http' ? `${s.target.method} ` : ''}{what(s)}</span>
        <Segments label={t('monRange')} tour="monitor-range" value={range} onChange={setRange} items={[{ id: '24h', label: unit(24, 'hour') }, { id: '7d', label: unit(7, 'day') }, { id: '30d', label: unit(30, 'day') }]} />
        <Bar on={r.loading} />{r.error && <Err e={r.error} retry={r.reload} />}
        {d && (d.checks ? <><div className="mapstats"><Fact k={t('monAvailability')} tip={t('monAvailabilityTip')}>{share(d.checks - d.failed, d.checks)}</Fact><Fact k={t('monResponse')}>{sum[1] ? dur(sum[0] / sum[1]) : '–'}</Fact>{(s.kind === 'http' || s.kind === 'ws') && <Fact k={t('monCert')}>{left === null ? '–' : left < 0 ? t('monCertOver') : unit(left, 'day')}</Fact>}</div>
          <Lanes times={times} step={d.step} lanes={[{ key: 'ms', kind: 'lines', height: 120, fmt: dur, series: [{ key: 'avg', name: t('monResponse'), color: 'var(--c1)', values: pick('avg') }, { key: 'max', name: t('monSlowest'), color: 'var(--quiet)', values: pick('max') }] }, ...(d.failed ? [{ key: 'bad', kind: 'bars' as const, height: 36, series: [{ key: 'bad', name: t('monFailed'), color: 'var(--error-fill)', values: pick('bad') }] }] : [])]} legend={<><span><i className="dot" style={{ background: 'var(--c1)' }} />{t('monResponse')}</span><span><i className="dot" style={{ background: 'var(--quiet)' }} />{t('monSlowest')}</span>{d.failed > 0 && <span><i className="dot error" />{t('monFailed')} <b>{num(d.failed)}</b></span>}</>} />
          <div className="stack" style={{ gap: 8 }}><b>{t('monFailures')}</b>{d.failures.length ? <div className="sessions">{d.failures.map((x) => <div key={x.ts} className="item row"><span className="grow any">{checkError(x.error)}{x.code > 0 && x.error === 'status' && ` (${x.code})`}</span><time className="faint nowrap" dateTime={x.ts}>{when(x.ts)}</time></div>)}</div> : <p className="soft">{t('monNoFailures')}</p>}</div></> : <Empty title={t('monNotChecked')} text={t('monNotCheckedText')} />)}
      </div>
    </Drawer>
  )
}
const EVERY = [30, 60, 120, 300, 600, 900, 1800, 3600]
const HINT: Record<string, string> = { http: 'https://example.com/health', ws: 'wss://example.com/live', tcp: 'mail.example.com:25', ping: 'router.example.com', dns: 'example.com' }
const RECORDS = ['A', 'AAAA', 'CNAME', 'MX', 'TXT', 'NS', 'SRV', 'CAA', 'SOA', 'PTR']
function SiteForm({ s, channels, onSaved, onClose }: { s: Site | null; channels: Ch[]; onSaved: () => void; onClose: () => void }) {
  const g = s?.target, f = useForm(() => ({ ...start(s), kind: s?.kind ?? 'http', url: g?.url ?? '', method: g?.method || 'GET', expect: g?.expect || '200-299', contains: g?.contains ?? '', timeout: String(g?.timeout ?? 10), every: g?.every ?? 60, certDays: String(g?.certDays || 14), cert: g ? g.certDays > 0 : true, anyCert: g?.anyCert ?? false, writeLog: s?.writeLog ?? false,
    headers: (g?.headers ?? '').split('\n').filter(Boolean).map((x) => x + ':').join('\n'), body: g?.body ?? '', user: g?.user ?? '', password: '', jsonPath: g?.jsonPath ?? '', jsonValue: g?.jsonValue ?? '', record: g?.record || 'A', resolver: g?.resolver ?? '' }), 'uptime', s?.id ?? null, onSaved), { v, set } = f
  const http = v.kind === 'http', web = http || v.kind === 'ws', dns = v.kind === 'dns', secure = web && /^(https|wss):/i.test(v.url.trim()), bodied = http && v.method !== 'GET' && v.method !== 'HEAD', kept = !!g?.user && g.user === v.user.trim()
  const [seen, setSeen] = useState<{ up: boolean; ms: number; code: number; error: string; expires: string | null }>(), [more, setMore] = useState(!!(g?.headers || g?.body || g?.user || g?.jsonPath)), test = useAct()
  // Dokunulmayan parola gönderilmez: sunucu kayıtlı olanı korur
  const body = () => ({ name: v.name.trim(), kind: v.kind, enabled: v.enabled, project: v.project, service: v.service, env: v.env, channels: v.channels, tags: words(v.tags), writeLog: v.writeLog, url: v.url.trim(), method: v.method, expect: v.expect, contains: (http && v.method !== 'HEAD') || dns ? v.contains : '', timeout: Number(v.timeout), every: v.every, certDays: web && v.cert ? Number(v.certDays) : 0, anyCert: web && v.anyCert,
    headers: web ? v.headers : '', user: web ? v.user.trim() : '', password: kept && !v.password ? undefined : v.password, body: bodied ? v.body : '', jsonPath: http && v.method !== 'HEAD' ? v.jsonPath.trim() : '', jsonValue: v.jsonValue.trim(), record: v.record, resolver: dns ? v.resolver.trim() : '' })
  // Deneme sürerken değişen adresin altında eski adresin sonucu yazmasın
  const turn = useRef(0), change = (x: Partial<typeof v>) => { turn.current++; setSeen(undefined); set(x) }
  const text = (k: 'expect' | 'contains' | 'jsonPath' | 'jsonValue' | 'resolver' | 'user', label: Key, tour: string, max: number, tip?: Key, hint?: string) => <Field label={t(label)} tip={tip && t(tip)}>{(id) => <input id={id} className="input" data-tour={tour} autoComplete="off" spellCheck={false} maxLength={max} placeholder={hint} value={v[k]} onChange={(e) => change({ [k]: e.target.value })} />}</Field>
  return (
    <Shell title={s ? s.name : t('monNew.uptime')} name={s?.name} f={f} body={body} isNew={!s} scope="monitor-uptime-form" valid={!!v.name.trim() && !!v.url.trim()} onClose={onClose}>
      <NameField value={v.name} hint={t('monSiteHint')} onChange={(name) => set({ name })} />
      {!s && <Field label={t('monCheckKind')}>{(id) => <Select id={id} label={t('monCheckKind')} tour="monitor-check-kind" width="100%" value={v.kind} onChange={(kind) => change({ kind })} options={Object.entries(CHECKS).map(([value, label]) => ({ value, label }))} />}</Field>}
      <Field label={t(web ? 'monUrl' : v.kind === 'ping' ? 'monHost' : dns ? 'monDnsName' : 'monHostPort')} tip={t(http ? 'monUrlTip' : v.kind === 'ws' ? 'monWsTip' : v.kind === 'ping' ? 'monPingTip' : dns ? 'monDnsTip' : v.kind === 'tcp' ? 'monHostPortTip' : 'monServerTip')}>{(id) => <input id={id} className="input mono" data-tour="monitor-url" autoComplete="off" spellCheck={false} maxLength={2000} inputMode="url" placeholder={HINT[v.kind] ?? 'db.example.com'} value={v.url} onChange={(e) => change({ url: e.target.value })} />}</Field>
      {dns && <><div className="pair even"><Field label={t('monRecord')}>{(id) => <Select id={id} label={t('monRecord')} tour="monitor-record" width="100%" value={v.record} onChange={(record) => change({ record })} options={RECORDS.map((x) => ({ value: x, label: x }))} />}</Field>{text('resolver', 'monResolver', 'monitor-resolver', 300, 'monResolverTip', '1.1.1.1')}</div>{text('contains', 'monRecordHas', 'monitor-record-has', 500, 'monRecordHasTip')}</>}
      {http && <><div className="pair even"><Field label={t('monMethod')}>{(id) => <Select id={id} label={t('monMethod')} tour="monitor-method" width="100%" value={v.method} onChange={(method) => change({ method })} options={['GET', 'HEAD', 'POST', 'PUT', 'PATCH', 'DELETE', 'OPTIONS'].map((x) => ({ value: x, label: x }))} />}</Field>{text('expect', 'monExpect', 'monitor-expect', 100, 'monExpectTip')}</div>
        {v.method !== 'HEAD' && text('contains', 'monContains', 'monitor-contains', 500, 'monContainsTip')}</>}
      {web && <div><button type="button" className="link" data-tour="monitor-more" aria-expanded={more} onClick={() => setMore(!more)}>{t(more ? 'monLess' : 'monMore')}</button></div>}
      {web && more && <>
        {http && v.method !== 'HEAD' && <div className="pair even">{text('jsonPath', 'monJsonPath', 'monitor-json-path', 200, 'monJsonPathTip', 'checks[0].status')}{text('jsonValue', 'monJsonValue', 'monitor-json-value', 500, 'monJsonValueTip', 'ok')}</div>}
        <div className="pair even">{text('user', 'monUser', 'monitor-user', 200, 'monUserTip')}<Field label={t('password')}>{(id) => <input id={id} type="password" className="input" data-tour="monitor-password" autoComplete="new-password" maxLength={1000} placeholder={kept ? t('secretKeep') : ''} value={v.password} onChange={(e) => change({ password: e.target.value })} />}</Field></div>
        <Field label={t('monHeaders')} tip={t('monHeadersTip')}>{(id) => <textarea id={id} className="input mono" rows={3} data-tour="monitor-headers" autoComplete="off" spellCheck={false} maxLength={20000} placeholder="Accept: application/json" value={v.headers} onChange={(e) => change({ headers: e.target.value })} />}</Field>
        {bodied && <Field label={t('monBody')} tip={t('monBodyTip')}>{(id) => <textarea id={id} className="input mono" rows={4} data-tour="monitor-body" autoComplete="off" spellCheck={false} maxLength={10000} value={v.body} onChange={(e) => change({ body: e.target.value })} />}</Field>}
      </>}
      <div className="pair even"><Field label={t('monEveryLabel')} tip={t('monCheckEveryTip')}>{(id) => <Select id={id} label={t('monEveryLabel')} tour="monitor-check-every" width="100%" value={String(v.every)} onChange={(x) => set({ every: Number(x) })} options={[...new Set([...EVERY, v.every])].sort((a, b) => a - b).map((x) => ({ value: String(x), label: every(x) }))} />}</Field><NumField label={t('monTimeout')} unit="s" tour="monitor-timeout" value={v.timeout} onChange={(timeout) => change({ timeout })} /></div>
      {web && <><Switch label={t('monCertWarn')} tip={t('monCertWarnTip')} tour="monitor-cert" on={v.cert} onChange={(cert) => set({ cert })} />{v.cert && <NumField label={t('monCertDays')} unit={t('monUnit.day')} tour="monitor-cert-days" value={v.certDays} onChange={(certDays) => set({ certDays })} />}<Switch label={t('monAnyCert')} tip={t('monAnyCertTip')} tour="monitor-any-cert" on={v.anyCert} onChange={(anyCert) => change({ anyCert })} /></>}
      <div className="stack" style={{ gap: 8 }}><div><button type="button" className="btn" data-tour="monitor-test" disabled={test.busy || !v.url.trim()} onClick={() => test.run(async () => { const n = ++turn.current, r = await send<NonNullable<typeof seen>>('POST', '/uptime/test', { ...body(), id: s?.id, name: '-', channels: [], tags: [] }); if (n === turn.current) setSeen(r) })}>{t(test.busy ? 'monTesting' : 'monTest')}</button></div>{test.err && <Err e={test.err} />}{seen && <p className={'note' + (seen.up ? '' : ' bad')} role="status">{seen.up ? tf('monTestOk', { ms: dur(seen.ms) }) : checkError(seen.error)}{seen.code > 0 && ` HTTP ${seen.code}.`}{secure && seen.expires && ` ${tf('monCertUntil', { d: `${day(seen.expires)} ${new Date(seen.expires).getFullYear()}` })}`}</p>}</div>
      <TagsField value={v.tags} onChange={(tags) => set({ tags })} />
      <WhereFields v={v} set={set} tip={t('monWhereTip')} />
      <Channels list={channels} project={v.project} value={v.channels} onChange={(x) => set({ channels: x })} />
      <Switch label={t('monWriteLog')} tip={t('monWriteLogTip')} tour="monitor-write-log" on={v.writeLog} onChange={(writeLog) => set({ writeLog })} />
      <Switch label={t('enabled')} tour="monitor-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} />
    </Shell>
  )
}

// ---- hedefler

function GoalView({ g, onEdit, onClose }: { g: Goal; onEdit: () => void; onClose: () => void }) {
  const r = useApi<{ from: string; to: string; step: number; rows: { t: string; good: number; total: number }[] }>(`/slos/${g.id}`, 60_000), d = r.data
  const times = d ? slots(d.from, d.to, d.step) : [], at = new Map(d?.rows.map((x) => [Date.parse(x.t), x])), all = d?.rows.reduce((s, x) => s + x.total, 0) ?? 0, room = all * (1 - g.percent / 100)
  // Bütçe dönemin bütün isteklerine göredir; çizgi, harcandıkça sıfıra iner
  let spent = 0
  const left = times.map((x) => { const p = at.get(x); if (p) spent += p.total - p.good; return room > 0 ? Math.max(0, 1 - spent / room) : NaN }), bad = times.map((x) => { const p = at.get(x); return p ? p.total - p.good : 0 })
  return (
    <Drawer title={g.name} onClose={onClose} footer={g.mine ? (close) => <><button className="btn" onClick={close}>{t('close')}</button><button className="btn primary" data-tour="monitor-edit" onClick={onEdit}>{t('edit')}</button></> : undefined}>
      <div className="stack" style={{ gap: 18 }}>
        <div className="row wrap">{g.burning && <span className={'tag ' + (g.burning === 'fast' ? 'new' : 'grew')}>{t('sloBurning')}</span>}<span className="soft">{goalText(g)}</span></div>
        {g.total ? <div className="mapstats"><Fact k={t('sloReached')}>{share(g.good, g.total)}</Fact><Fact k={t('sloBudget')} tip={t('sloBudgetTip')}>{g.left === null ? '–' : g.left < 0 ? t('sloSpent') : percent(g.left / 100)}</Fact><Fact k={t('sloBurn')} tip={t('sloBurnTip')}>{g.hour === null ? '–' : `${fine(g.hour)}×`}</Fact></div> : <Empty title={t('sloNoData')} text={t(g.source === 'traces' ? 'sloNoTraces' : 'sloNoLogs')} />}
        <Bar on={r.loading} />{r.error && <Err e={r.error} retry={r.reload} />}
        {d && all > 0 && <Lanes times={times} step={d.step} lanes={[{ key: 'left', kind: 'lines', height: 120, fmt: percent, series: [{ key: 'left', name: t('sloBudget'), color: 'var(--c1)', values: left }] }, { key: 'bad', kind: 'bars', height: 48, series: [{ key: 'bad', name: t(g.limitMs > 0 ? 'sloBadSlow' : 'sloBad'), color: 'var(--error-fill)', values: bad }] }]} legend={<><span><i className="dot" style={{ background: 'var(--c1)' }} />{t('sloBudget')}</span><span><i className="dot error" />{t(g.limitMs > 0 ? 'sloBadSlow' : 'sloBad')} <b>{num(spent)}</b></span></>} />}
      </div>
    </Drawer>
  )
}
function GoalForm({ g, channels, onSaved, onClose }: { g: Goal | null; channels: Ch[]; onSaved: () => void; onClose: () => void }) {
  const f = useForm(() => ({ ...start(g), source: (g?.source ?? 'logs') as string, what: g && g.limitMs > 0 ? 'time' : 'errors', limitMs: String(g?.limitMs || 500), percent: fine2(g?.percent ?? 99.9), days: String(g?.days ?? 28), alert: g?.alert ?? true }), 'slos', g?.id ?? null, onSaved), { v, set } = f, p = Number(v.percent.replace(',', '.')), okay = p >= 50 && p <= 99.999
  const body = () => ({ name: v.name.trim(), enabled: v.enabled, project: v.project, service: v.service, env: v.env, channels: v.channels, source: v.source, limitMs: v.what === 'time' ? Number(v.limitMs) : 0, percent: p, days: Number(v.days), alert: v.alert })
  return (
    <Shell title={g ? g.name : t('monNew.slos')} name={g?.name} f={f} body={body} isNew={!g} scope="monitor-slo-form" valid={!!v.name.trim() && !!v.service && okay && (v.what !== 'time' || Number(v.limitMs) > 0)} onClose={onClose}>
      <NameField value={v.name} hint={t('sloHint')} onChange={(name) => set({ name })} />
      <WhereFields v={v} set={set} tip={t('sloServiceTip')} />
      {!v.service && <p className="soft" role="status">{t('err.slo_service')}</p>}
      <Field label={t('sloSource')} tip={t('sloSourceTip')}>{(id) => <Select id={id} label={t('sloSource')} tour="monitor-slo-source" width="100%" value={v.source} onChange={(source) => set({ source })} options={[{ value: 'logs', label: t('sloFromLogs') }, { value: 'traces', label: t('sloFromTraces') }]} />}</Field>
      <div className="field"><div className="label">{t('sloGood')}</div><Segments label={t('sloGood')} tour="monitor-slo-what" value={v.what} onChange={(what) => set({ what })} items={[{ id: 'errors', label: t('sloWithoutError') }, { id: 'time', label: t('sloInTime') }]} /></div>
      {v.what === 'time' && <NumField label={t('sloLimit')} unit="ms" tour="monitor-slo-limit" value={v.limitMs} onChange={(limitMs) => set({ limitMs })} />}
      <div className="pair even"><Field label={t('sloPercent')} error={v.percent && !okay ? t('err.slo_percent') : undefined}>{(id) => <div className="unitbox"><input id={id} className="input" data-tour="monitor-slo-percent" autoComplete="off" inputMode="decimal" aria-invalid={!okay} value={v.percent} onChange={(e) => set({ percent: e.target.value.replace(/[^\d.,]/g, '').slice(0, 7) })} /><span className="faint" aria-hidden="true">%</span></div>}</Field>
        <Field label={t('sloDays')}>{(id) => <Select id={id} label={t('sloDays')} tour="monitor-slo-days" width="100%" value={v.days} onChange={(days) => set({ days })} options={['7', '28', '30'].map((x) => ({ value: x, label: unit(Number(x), 'day') }))} />}</Field></div>
      {okay && <p className="soft">{tf('sloMeans', { n: num(Math.round((100 - p) * 1000)), d: unit(Number(v.days), 'day') })}</p>}
      <Switch label={t('sloAlert')} tip={t('sloAlertTip')} tour="monitor-slo-alert" on={v.alert} onChange={(alert) => set({ alert })} />
      {v.alert && <Channels list={channels} project={v.project} value={v.channels} onChange={(x) => set({ channels: x })} />}
      <Switch label={t('enabled')} tour="monitor-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} />
    </Shell>
  )
}
