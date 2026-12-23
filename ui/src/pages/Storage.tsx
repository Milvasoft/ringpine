import { useEffect, useState } from 'react'
import { ago, bytes, clock, date, lasting, num, sizes, t, tf, when, type Key } from '../i18n'
import { ApiError, go, qs, useApi, useProjects, type Level, type Project } from '../lib'
import { send, useAct, useCan } from '../me'
import { local, parse } from '../range'
import { Bar, Checks, Confirm, Drawer, Empty, Err, Field, Head, Icon, InfoTip, Select, Switch, useToast } from '../ui'
import { EnvField, NumField, ProjectField, ServiceField, usePlaces } from './Places'

// ---- Projeler
export function Projects() {
  const r = useApi<Project[]>('/projects'), ctx = useProjects(), [edit, setEdit] = useState<Project | 'new' | null>(null)
  return <>
    <Head title={t('projects')} tip={t('projectsTip')}><button className="btn primary" data-tour="project-new" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" />{t('newProject')}</button></Head>
    {r.error && <Err e={r.error} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && <div className="scroll"><table><thead><tr><th>{t('name')}</th><th>{t('projectId')}</th><th className="num">{t('ingestKeys')}</th><th className="num">{t('roles')}</th><th>{t('created')}</th></tr></thead><tbody>{r.data.map((p) => <tr key={p.id} className="open" onClick={() => setEdit(p)}><td className="any"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(p) }}>{p.name}</button>{p.isDefault && p.name !== t('defaultProject') && <span className="tag" style={{ marginLeft: 8 }}>{t('defaultProject')}</span>}{p.description && <div className="faint">{p.description}</div>}</td><td className="mono soft">{p.id}</td><td className="num">{num(p.keys)}</td><td className="num">{num(p.roles)}</td><td className="soft nowrap">{p.isDefault ? '–' : when(p.created)}</td></tr>)}</tbody></table></div>}</div>
    {edit && <ProjectForm p={edit === 'new' ? null : edit} taken={(r.data ?? []).map((x) => x.id)} onSaved={() => { r.reload(); ctx.reload() }} onClose={() => setEdit(null)} />}
  </>
}
const slug = (s: string) => s.replace(/ı/g, 'i').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 40)
function ProjectForm({ p, taken, onSaved, onClose }: { p: Project | null; taken: string[]; onSaved: () => void; onClose: () => void }) {
  const [name, setName] = useState(p?.name ?? ''), [text, setText] = useState(p?.description ?? ''), [own, setOwn] = useState<string | null>(null), [done, setDone] = useState(false), [del, setDel] = useState(false), act = useAct(), toast = useToast()
  const id = p?.id ?? own ?? slug(name), dirty = !done && (name !== (p?.name ?? '') || text !== (p?.description ?? '')), bad = !p && id ? (!/^[a-z0-9][a-z0-9-]{0,39}$/.test(id) ? t('err.project_id_invalid') : taken.includes(id) ? t('err.project_exists') : undefined) : undefined
  const save = async (close: () => void) => { if (await act.run(() => (p ? send('PUT', `/projects/${p.id}`, { name, description: text }) : send('POST', '/projects', { id, name, description: text })))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  let shut = () => {}
  return (
    <Drawer title={p ? p.name : t('newProject')} dirty={dirty} onClose={onClose} actions={p && !p.isDefault && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="project-save" disabled={act.busy || !name.trim() || !id || !!bad || (!!p && !dirty)} onClick={() => save(close)}>{t(p ? 'save' : 'create')}</button></> }}>
      <div className="stack" data-tour-scope="project-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('name')}>{(i) => <input id={i} className="input" data-autofocus data-tour="project-name" autoComplete="off" maxLength={80} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
        <Field label={t('projectId')} tip={t('projectIdTip')} error={bad}>{(i) => <input id={i} className="input mono" data-tour="project-id" autoComplete="off" spellCheck={false} maxLength={40} disabled={!!p} value={id} onChange={(e) => setOwn(e.target.value.toLowerCase())} />}</Field>
        <Field label={t('description')}>{(i) => <input id={i} className="input" data-tour="project-description" autoComplete="off" maxLength={300} value={text} onChange={(e) => setText(e.target.value)} />}</Field>
        {!p && <p className="note">{t('projectNext')}</p>}</div>
      {del && <Confirm text={tf('deleteProject', { name: p!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/projects/${p!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}

// ---- Saklama
interface Rule { project: string | null; service: string; env: string; levels: string[]; days: number }
interface Policy { days: number; metricDays: number; traceDays: number; maxGb: number; diskPercent: number; coldDays: number; rules: Rule[] }
interface Stored extends Policy { fromSettings: boolean; use: { table: string; bytes: number; rows: number; oldest: string; perDay: number }[]; disks: { name: string; host: string; free: number; total: number }[]; cold: boolean }
const NUMBERS = ['days', 'metricDays', 'traceDays', 'maxGb', 'diskPercent', 'coldDays'] as const
const draftOf = (d: Policy) => ({ ...Object.fromEntries(NUMBERS.map((k) => [k, String(d[k])])) as Record<(typeof NUMBERS)[number], string>, rules: d.rules })

export function Retention() {
  const r = useApi<Stored>('/settings/retention'), [v, setV] = useState<ReturnType<typeof draftOf>>(), act = useAct(), toast = useToast(), [edit, setEdit] = useState<number | 'new' | null>(null), [ask, setAsk] = useState(false), { all } = useProjects()
  useEffect(() => { if (r.data) setV(draftOf(r.data)) }, [r.data])
  const d = r.data, same = !v || !d || JSON.stringify(v) === JSON.stringify(draftOf(d)), body = () => ({ ...Object.fromEntries(NUMBERS.map((k) => [k, Number(v![k])])), rules: v!.rules })
  // Süre kısalırsa ya da boyut sınırı küçülürse veri silinir; önce sorulur
  const loses = !!v && !!d && ((['days', 'metricDays', 'traceDays'] as const).some((k) => Number(v[k]) < d[k]) || (Number(v.maxGb) > 0 && (!d.maxGb || Number(v.maxGb) < d.maxGb)) || JSON.stringify(v.rules) !== JSON.stringify(d.rules))
  const save = () => act.run(async () => { await send('PUT', '/settings/retention', body()); toast(t('saved')); r.reload() })
  const set = (k: (typeof NUMBERS)[number]) => (x: string) => setV({ ...v!, [k]: x }), move = (i: number, to: number) => { const l = [...v!.rules]; l.splice(to, 0, ...l.splice(i, 1)); setV({ ...v!, rules: l }) }
  const size = (table: string, days: string) => { const u = d?.use.find((x) => x.table === table); return u && u.perDay > 0 && Number(days) > 0 ? <span className="faint">{tf('willUse', { size: bytes(u.perDay * Number(days)) })}</span> : null }
  const about = (x: Rule) => [x.project && (all.find((p) => p.id === x.project)?.name ?? x.project), x.service, x.env, x.levels.join(', ')].filter(Boolean).join(' · ') || t('everything')
  return <>
    <Head title={t('retentionPage')} tip={t('retentionTip')}><button className="btn primary" data-tour="retention-save" disabled={act.busy || same || NUMBERS.some((k) => v![k] === '')} onClick={() => (loses ? setAsk(true) : save())}>{t('save')}</button></Head>
    {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} />}
    {!v || !d ? <Bar on={r.loading} /> : <>
      <div className="half" data-tour-scope="retention-form">
        <div className="card"><header><h2>{t('howLong')}</h2></header><div className="body stack">
          <NumField label={t('logs')} tour="retention-days" unit={t('days')} value={v.days} onChange={set('days')} />{size('logs', v.days)}
          <NumField label={t('metrics')} tour="retention-metrics" unit={t('days')} value={v.metricDays} onChange={set('metricDays')} />{size('metrics', v.metricDays)}
          <NumField label={t('traces')} tour="retention-traces" unit={t('days')} value={v.traceDays} onChange={set('traceDays')} />{size('spans', v.traceDays)}</div></div>
        <div className="card"><header><h2>{t('diskUse')}</h2></header><div className="body stack">
          {d.disks.map((x) => { const used = Number(x.total) - Number(x.free), p = used / Math.max(1, Number(x.total)); return <div key={x.host + x.name} className="stack" style={{ gap: 5 }}><div className="row"><span className="grow">{x.name === 'backups' ? t('backups') : <>{t('databaseDisk')}{(x.host || x.name !== 'default') && ` (${[x.host, x.name !== 'default' && x.name].filter(Boolean).join(', ')})`}</>}</span><span className="soft">{tf('usedOf', { used: bytes(used), total: bytes(x.total) })}</span></div><div className="meter" role="img" aria-label={`${Math.round(p * 100)}%`}><i className={Number(v.diskPercent) && p * 100 >= Number(v.diskPercent) ? 'warn' : ''} style={{ width: `${p * 100}%` }} /></div></div> })}
          <dl className="props">{(['logs', 'metrics', 'spans'].flatMap((x) => d.use.filter((u) => u.table === x))).map((u) => <div key={u.table}><dt>{t(({ logs: 'logs', metrics: 'metrics', spans: 'traces' } as Record<string, Key>)[u.table])}</dt><dd>{bytes(u.bytes)} <span className="faint">{num(u.rows)} {t('rows').toLowerCase()}{u.oldest && `, ${t('oldest').toLowerCase()} ${date(u.oldest.replace(/^(\d{4})-?(\d\d)-?(\d\d).*/, '$1-$2-$3T12:00:00'))}`}</span></dd></div>)}</dl>
          <NumField label={t('maxSize')} tip={t('maxSizeTip')} tour="retention-size" unit={sizes()[3]} value={v.maxGb} onChange={set('maxGb')} />
          <NumField label={t('diskWarning')} tip={t('diskWarningTip')} tour="retention-disk" unit="%" value={v.diskPercent} onChange={set('diskPercent')} />
          {d.cold ? <NumField label={t('coldAfter')} tip={t('coldAfterTip')} tour="retention-cold" unit={t('days')} value={v.coldDays} onChange={set('coldDays')} /> : <p className="note">{t('coldOff')}</p>}</div></div>
      </div>
      <div className="card"><header><h2 className="grow row"><InfoTip text={t('retentionRulesTip')} />{t('retentionRules')}</h2><button className="btn small" data-tour="retention-rule-new" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" s={14} />{t('addRule')}</button></header>
        {v.rules.length ? v.rules.map((x, i) => <div key={i} className="item row"><span className="faint mono">{i + 1}</span><button className="link plain grow any" onClick={() => setEdit(i)}>{about(x)}</button><span className="nowrap">{num(x.days)} {t('days')}</span><button className="btn ghost small icon" aria-label={`${t('moveUp')}: ${about(x)}`} title={t('moveUp')} disabled={!i} onClick={() => move(i, i - 1)}><Icon n="up" s={14} /></button><button className="btn ghost small icon" aria-label={`${t('moveDown')}: ${about(x)}`} title={t('moveDown')} disabled={i === v.rules.length - 1} onClick={() => move(i, i + 1)}><Icon n="down" s={14} /></button><button className="btn ghost small icon" aria-label={`${t('remove')}: ${about(x)}`} title={t('remove')} onClick={() => setV({ ...v, rules: v.rules.filter((_, j) => j !== i) })}><Icon n="trash" s={14} /></button></div>) : <p className="body faint">{t('noRetentionRules')}</p>}</div>
    </>}
    {edit !== null && v && <RuleForm x={edit === 'new' ? null : v.rules[edit]} onClose={() => setEdit(null)} onDone={(x) => setV({ ...v, rules: edit === 'new' ? [...v.rules, x] : v.rules.map((y, i) => (i === edit ? x : y)) })} />}
    {ask && <Confirm text={t('retentionShorter')} yes={t('save')} onYes={save} onClose={() => setAsk(false)} />}
  </>
}
function RuleForm({ x, onDone, onClose }: { x: Rule | null; onDone: (x: Rule) => void; onClose: () => void }) {
  const first = { project: x?.project ?? '', service: x?.service ?? '', env: x?.env ?? '', levels: x?.levels ?? [], days: String(x?.days ?? 7) }, [v, setV] = useState(first), [done, setDone] = useState(false), places = usePlaces(v.project), set = (y: Partial<typeof v>) => setV({ ...v, ...y })
  return (
    <Drawer title={t('retentionRule')} dirty={!done && JSON.stringify(v) !== JSON.stringify(first)} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="retention-rule-save" disabled={!Number(v.days)} onClick={() => { setDone(true); onDone({ ...v, project: v.project || null, days: Number(v.days) }); close() }}>{t(x ? 'apply' : 'add')}</button></>}>
      <div className="stack" data-tour-scope="retention-rule-form" style={{ gap: 16 }}>
        <ProjectField tour="retention-rule-project" value={v.project} onChange={(project) => set({ project })} />
        <ServiceField tour="retention-rule-service" list={places.services} tip={t('servicePrefixTip')} value={v.service} onChange={(service) => set({ service })} />
        <EnvField tour="retention-rule-env" list={places.envs} value={v.env} onChange={(env) => set({ env })} />
        <Checks label={t('levels')} tip={t('levelsTip')} tour="retention-rule-levels" value={v.levels} onChange={(levels) => set({ levels })} items={(['trace', 'debug', 'info', 'warn', 'error', 'fatal'] as Level[]).map((l) => ({ id: l, label: l }))} />
        <NumField label={t('keepFor')} tour="retention-rule-days" unit={t('days')} value={v.days} onChange={(days) => set({ days })} /></div>
    </Drawer>
  )
}

// ---- Kalıcı silme
interface Purge { id: string; query: string; project: string | null; from: string; to: string; count: number; by: string; created: string; status: 'waiting' | 'running' | 'done' | 'failed'; error: string; finished: string | null }
export function Purges() {
  const [fast, setFast] = useState(false), r = useApi<Purge[]>('/logs/purge', fast ? 3000 : undefined), [open, setOpen] = useState(false), { all } = useProjects(), busy = !!r.data?.some((x) => x.status === 'waiting' || x.status === 'running')
  useEffect(() => setFast(busy), [busy])
  return <>
    <Head title={t('deleteLogs')} tip={t('deleteLogsTip')}><button className="btn primary" data-tour="purge-new" aria-haspopup="dialog" onClick={() => setOpen(true)}>{t('chooseLogs')}</button></Head>
    {r.error && <Err e={r.error} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('ruleQuery')}</th><th>{t('window')}</th><th className="num">{t('lines')}</th><th>{t('state')}</th><th>{t('who')}</th></tr></thead><tbody>{r.data.map((p) => <tr key={p.id}><td className="any"><span className="mono">{p.query || t('everything')}</span>{p.project && <div className="faint">{all.find((x) => x.id === p.project)?.name ?? p.project}</div>}</td><td className="soft nowrap">{when(p.from)} – {when(p.to)}</td><td className="num">{num(p.count)}</td><td className={p.status === 'failed' ? 'err any' : ''}>{t(`purge.${p.status}`)}{p.error && `: ${p.error}`}</td><td className="soft nowrap">{p.by}<div className="faint" title={when(p.created)}>{ago(p.created)}</div></td></tr>)}</tbody></table></div> : <Empty title={t('noPurges')} text={t('noPurgesText')} />)}</div>
    {open && <PurgeForm onDone={r.reload} onClose={() => setOpen(false)} />}
  </>
}
function PurgeForm({ onDone, onClose }: { onDone: () => void; onClose: () => void }) {
  const [v, setV] = useState({ project: '', query: '', from: local(new Date(Date.now() - 864e5)), to: local(new Date()) }), [seen, setSeen] = useState<{ count: number; from: string; to: string }>(), [ask, setAsk] = useState(false), [done, setDone] = useState(false), act = useAct(), toast = useToast()
  const a = parse(v.from), b = parse(v.to), bad = !a || !b ? t('badTime') : a >= b ? t('rangeOrder') : undefined, set = (x: Partial<typeof v>) => { setV({ ...v, ...x }); setSeen(undefined) }
  const body = () => ({ query: v.query, project: v.project || null, from: a!.toISOString(), to: b!.toISOString() })
  const preview = () => act.run(async () => setSeen(await send<{ count: number; from: string; to: string }>('POST', '/logs/purge/preview', body())))
  // Sayım ile silme arasında yeni satırlar gelmiş olabilir; fark büyükse yeni sayıyla yeniden sorulur
  const remove = (close: () => void) => act.run(async () => {
    try { await send('POST', '/logs/purge', { ...body(), expect: seen!.count }) } catch (e) { if (e instanceof ApiError && e.message === 'purge_changed') { setSeen(await send('POST', '/logs/purge/preview', body())) } throw e }
    setDone(true); toast(t('purgeStarted')); onDone(); close()
  })
  let shut = () => {}
  return (
    <Drawer title={t('deleteLogs')} dirty={!done && !!v.query} onClose={onClose} footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button>{seen && seen.count > 0 ? <button className="btn danger" data-tour="purge-delete" data-tour-act="never" disabled={act.busy} onClick={() => setAsk(true)}>{tf('deleteN', { n: num(seen.count) })}</button> : <button className="btn primary" data-tour="purge-count" disabled={act.busy || !!bad} onClick={preview}>{t('countFirst')}</button>}</> }}>
      <div className="stack" data-tour-scope="purge-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}<p className="note warn">{t('purgeWarning')}</p>
        <ProjectField tour="purge-project" value={v.project} onChange={(project) => set({ project })} />
        <Field label={t('ruleQuery')} tip={t('purgeQueryTip')}>{(id) => <input id={id} className="input mono" data-autofocus data-tour="purge-query" autoComplete="off" spellCheck={false} maxLength={2000} placeholder="service = checkout and CustomerId = 4412" value={v.query} onChange={(e) => set({ query: e.target.value })} />}</Field>
        <div className="pair even"><Field label={t('from')} tip={`${t('localTime')}. ${t('badTime')}`}>{(id) => <input id={id} className="input mono" data-tour="purge-from" autoComplete="off" value={v.from} onChange={(e) => set({ from: e.target.value })} />}</Field><Field label={t('to')}>{(id) => <input id={id} className="input mono" data-tour="purge-to" autoComplete="off" value={v.to} onChange={(e) => set({ to: e.target.value })} />}</Field></div>
        {bad ? <p className="err" role="alert">{bad}</p> : <p role="status">{act.busy ? t('measuring') : seen ? (seen.count ? tf('purgeCount', { n: num(seen.count) }) : t('err.purge_empty')) : ''} {seen && seen.count > 0 && <button className="link" onClick={() => { shut(); go('/logs' + qs({ q: v.query, from: seen.from, to: seen.to, project: v.project })) }}>{t('seeThem')}</button>}</p>}</div>
      {ask && <Confirm text={tf('purgeConfirm', { n: num(seen!.count) })} yes={t('remove')} onYes={() => remove(shut)} onClose={() => setAsk(false)} />}
    </Drawer>
  )
}

// ---- Yedekler
interface Copy { name: string; base: string; created: string; bytes: number; seconds: number; version: string; by: string }
interface Plan { enabled: boolean; hour: number; keep: number; fullEvery: number }
interface State { configured: boolean; where: string; plan: Plan; job: { kind: 'backup' | 'restore'; name: string; status: 'running' | 'done' | 'failed'; started: string; finished: string | null; error: string } | null; error: string; items: Copy[]; previousBytes: number }
export function Backups() {
  const [fast, setFast] = useState(false), r = useApi<State>('/backups', fast ? 2000 : undefined), can = useCan(), act = useAct(), toast = useToast(), d = r.data, job = d?.job, busy = job?.status === 'running'
  const [ask, setAsk] = useState<{ kind: 'restore' | 'delete'; x: Copy } | 'previous' | null>(null), [plan, setPlan] = useState(false)
  useEffect(() => setFast(busy), [busy])
  // İş arka planda başlar; ilk yoklamada görünmesi için hemen hızlı okunur
  const go_ = (f: () => Promise<unknown>, text: Key) => act.run(async () => { await f(); toast(t(text)); setFast(true); setTimeout(r.reload, 700) })
  if (d && !d.configured) return <><Head title={t('backups')} tip={t('backupsTip')} /><div className="card"><Empty title={t('backupsOff')} text={t('backupsOffText')} /></div></>
  const utc = (h: number) => clock(new Date(Date.UTC(2026, 0, 1, h)).toISOString(), false).slice(0, 5)
  return <>
    <Head title={t('backups')} tip={t('backupsTip')}>{d && <><button className="btn" data-tour="backup-plan" aria-haspopup="dialog" onClick={() => setPlan(true)}><Icon n="clock" />{t('schedule')}</button><button className="btn primary" data-tour="backup-now" disabled={act.busy || busy} onClick={() => go_(() => send('POST', '/backups'), 'backupStarted')}>{t('backupNow')}</button></>}</Head>
    {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}<Bar on={r.loading && !d} />
    {d && <>
      {d.error && <div className="note bad any" role="alert">{t('backupPlaceError')} {d.error}</div>}
      {job && (busy || job.status === 'failed') && <div className={'note' + (job.status === 'failed' ? ' bad' : '')} role="status">{busy ? t(job.kind === 'backup' ? 'backupRunning' : 'restoreRunning') : `${t(job.kind === 'backup' ? 'backupFailed' : 'restoreFailed')} (${when(job.started)}) ${job.error}`}<Bar on={busy} /></div>}
      <div className="card"><div className="item row wrap"><span className="grow">{d.plan.enabled ? tf('planText', { t: utc(d.plan.hour), n: num(d.plan.keep) }) : t('planOff')}</span><span className="mono faint any">{d.where}</span></div>
        {d.items.length ? <div className="scroll"><table><thead><tr><th>{t('created')}</th><th>{t('kind')}</th><th className="num">{t('size')}</th><th className="num">{t('took')}</th><th>{t('who')}</th><th></th></tr></thead><tbody>{d.items.map((x) => <tr key={x.name}><td className="nowrap"><b>{when(x.created)}</b><div className="faint mono">{x.name}</div></td><td className="soft">{x.base ? <span title={x.base}>{t('incremental')}</span> : t('fullBackup')}</td><td className="num">{bytes(x.bytes)}</td><td className="num soft">{lasting(x.seconds * 1000)}</td><td className="soft">{x.by || t('schedule')}</td><td className="num nowrap">{can('users.manage') && <button className="btn small" data-tour="backup-restore" data-tour-act="never" disabled={busy} onClick={() => setAsk({ kind: 'restore', x })}>{t('restore')}</button>} <button className="btn ghost small icon" data-tour-act="never" disabled={busy} aria-label={`${t('remove')}: ${x.name}`} title={t('remove')} onClick={() => setAsk({ kind: 'delete', x })}><Icon n="trash" s={14} /></button></td></tr>)}</tbody></table></div> : <Empty title={t('noBackups')} text={t('noBackupsText')} />}</div>
      {d.previousBytes > 0 && <div className="note row wrap"><span className="grow">{tf('previousKept', { size: bytes(d.previousBytes) })}</span>{can('users.manage') && <button className="btn small" data-tour="backup-drop-previous" data-tour-act="never" onClick={() => setAsk('previous')}>{t('deletePrevious')}</button>}</div>}</>}
    {plan && d && <PlanForm p={d.plan} onSaved={r.reload} onClose={() => setPlan(false)} />}
    {ask && (ask === 'previous' ? <Confirm text={t('previousConfirm')} yes={t('remove')} onYes={() => act.run(async () => { await send('DELETE', '/backups/previous'); r.reload() })} onClose={() => setAsk(null)} />
      : <Confirm text={tf(ask.kind === 'restore' ? 'restoreConfirm' : 'backupDelete', { t: when(ask.x.created) })} yes={t(ask.kind === 'restore' ? 'restore' : 'remove')} onYes={() => (ask.kind === 'restore' ? go_(() => send('POST', `/backups/${ask.x.name}/restore`), 'restoreStarted') : act.run(async () => { await send('DELETE', `/backups/${ask.x.name}`); r.reload() }))} onClose={() => setAsk(null)} />)}
  </>
}
function PlanForm({ p, onSaved, onClose }: { p: Plan; onSaved: () => void; onClose: () => void }) {
  const first = { enabled: p.enabled, hour: String(p.hour), keep: String(p.keep), fullEvery: String(p.fullEvery) }, [v, setV] = useState(first), [done, setDone] = useState(false), act = useAct(), toast = useToast(), set = (x: Partial<typeof v>) => setV({ ...v, ...x }), dirty = !done && JSON.stringify(v) !== JSON.stringify(first)
  const save = async (close: () => void) => { if (await act.run(() => send('PUT', '/backups/plan', { enabled: v.enabled, hour: Number(v.hour), keep: Number(v.keep), fullEvery: Number(v.fullEvery) }))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const hours = Array.from({ length: 24 }, (_, h) => ({ value: String(h), label: clock(new Date(Date.UTC(2026, 0, 1, h)).toISOString(), false).slice(0, 5) })).sort((a, b) => a.label.localeCompare(b.label))
  return (
    <Drawer title={t('schedule')} dirty={dirty} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="backup-plan-save" disabled={act.busy || !dirty || !Number(v.keep)} onClick={() => save(close)}>{t('save')}</button></>}>
      <div className="stack" data-tour-scope="backup-plan-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Switch label={t('backupDaily')} tour="backup-plan-on" on={v.enabled} onChange={(enabled) => set({ enabled })} />
        {v.enabled && <><Field label={t('atHour')} tip={t('localTime')}>{(id) => <Select id={id} label={t('atHour')} tour="backup-plan-hour" width="100%" value={v.hour} onChange={(hour) => set({ hour })} options={hours} />}</Field>
          <NumField label={t('keepLast')} tip={t('keepLastTip')} tour="backup-plan-keep" value={v.keep} onChange={(keep) => set({ keep })} />
          <Field label={t('fullEvery')} tip={t('fullEveryTip')}>{(id) => <Select id={id} label={t('fullEvery')} tour="backup-plan-full" width="100%" value={v.fullEvery} onChange={(fullEvery) => set({ fullEvery })} options={[...new Set(['1', '7', '14', '30', v.fullEvery])].sort((a, b) => Number(a) - Number(b)).map((x) => ({ value: x, label: x === '1' ? t('alwaysFull') : tf('everyN', { n: x }) }))} />}</Field></>}</div>
    </Drawer>
  )
}
