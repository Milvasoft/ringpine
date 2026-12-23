import { useEffect, useState } from 'react'
import { ago, t, tErr, tf, when, type Key } from '../i18n'
import { qs, useApi, useProjects, type Pattern } from '../lib'
import { send, useAct, useCan } from '../me'
import { Bar, Confirm, Drawer, Empty, Err, Field, Head, Icon, Link, Select, Switch, useToast } from '../ui'
import { ProjectField } from './Places'

const KINDS = { github: 'GitHub', gitlab: 'GitLab', jira: 'Jira', azure: 'Azure DevOps' } as const
type Kind = keyof typeof KINDS
interface T { id: string; kind: Kind; name: string; enabled: boolean; url: string; project: string; hasSecret: boolean; userName: string; type: string; labels: string[]; sync: boolean; for: string | null; issues: number; open: number; last: { time: string; error: string } | null }

/** Ayarlar: bağlı iş takip araçları. */
export function Trackers() {
  const r = useApi<T[]>('/trackers'), [edit, setEdit] = useState<T | 'new' | null>(null), { many, all } = useProjects()
  return <>
    <Head title={t('notifyTrackers')} tip={t('notifyTrackersTip')}><button className="btn primary" data-tour="tracker-new" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" />{t('notifyNewTracker')}</button></Head>
    {r.error && <Err e={r.error} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('name')}</th><th>{t('notifyRepo')}</th><th>{t('notifySyncState')}</th><th className="num">{t('notifyIssues')}</th></tr></thead><tbody>{r.data.map((x) => <tr key={x.id} className="open" onClick={() => setEdit(x)}><td className="nowrap"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(x) }}>{x.name}</button> <span className="tag">{KINDS[x.kind]}</span>{!x.enabled && <span className="tag" style={{ marginLeft: 6 }}>{t('switchedOff')}</span>}</td><td className="soft any">{x.project}{many && x.for && <span className="faint"> · {all.find((p) => p.id === x.for)?.name ?? x.for}</span>}</td><td className={x.sync && x.last?.error ? 'err any' : 'soft'}>{!x.sync ? t('switchedOff') : x.last ? `${ago(x.last.time)}${x.last.error ? `: ${tErr({ message: x.last.error })}` : ''}` : t('never')}</td><td className="num">{x.issues}</td></tr>)}</tbody></table></div> : <Empty title={t('notifyNoTrackers')} text={t('notifyNoTrackersText')} />)}</div>
    {edit && <Form x={edit === 'new' ? null : edit} onSaved={r.reload} onClose={() => setEdit(null)} />}
  </>
}

const HINT: Record<Kind, { url: string; repo: string }> = { github: { url: 'https://github.example.com', repo: 'acme/shop' }, gitlab: { url: 'https://gitlab.example.com', repo: 'acme/shop' }, jira: { url: 'https://acme.atlassian.net', repo: 'SHOP' }, azure: { url: 'https://dev.azure.com/acme', repo: 'Shop' } }
function Form({ x, onSaved, onClose }: { x: T | null; onSaved: () => void; onClose: () => void }) {
  const first = { kind: x?.kind ?? ('github' as Kind), name: x?.name ?? '', enabled: x?.enabled ?? true, url: x?.url ?? '', project: x?.project ?? '', userName: x?.userName ?? '', type: x?.type ?? 'Bug', labels: x?.labels.join(', ') ?? '', sync: x?.sync ?? true, for: x?.for ?? '' }
  const [v, setV] = useState(first), [secret, setSecret] = useState(''), [done, setDone] = useState(false), [del, setDel] = useState(false), [tested, setTested] = useState<{ ok: boolean; text: string }>(), act = useAct(), toast = useToast()
  const k = v.kind, hub = k === 'github' || k === 'gitlab', dirty = !done && (JSON.stringify(v) !== JSON.stringify(first) || !!secret), set = (y: Partial<typeof v>) => { setV({ ...v, ...y }); setTested(undefined) }
  const ready = v.name.trim() && v.project.trim() && (hub || v.url.trim()) && (secret || x?.hasSecret)
  const body = () => ({ ...v, for: v.for || null, secret: secret || null, labels: v.labels.split(',').map((l) => l.trim()).filter(Boolean) })
  const save = async (close: () => void) => { if (await act.run(() => (x ? send('PUT', `/trackers/${x.id}`, body()) : send('POST', '/trackers', body())))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const test = () => act.run(async () => { setTested(undefined); const d = await send<{ error: string; name: string }>('POST', '/trackers/test' + (x ? `?id=${x.id}` : ''), body()); setTested({ ok: !d.error, text: d.error ? `${t('testFailed')} ${tErr({ message: d.error })}` : tf('notifyTrackerOk', { name: d.name }) }) })
  const text = (f: 'name' | 'url' | 'project' | 'userName' | 'type' | 'labels', label: Key, hint = '', tip?: Key) => <Field label={t(label)} tip={tip && t(tip)}>{(id) => <input id={id} className="input" data-tour={`tracker-${f === 'userName' ? 'user' : f}`} autoComplete="off" spellCheck={false} maxLength={200} placeholder={hint} value={v[f]} onChange={(e) => set({ [f]: e.target.value })} />}</Field>
  let shut = () => {}
  return (
    <Drawer title={x ? x.name : t('notifyNewTracker')} dirty={dirty} onClose={onClose} actions={x && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" data-tour="tracker-test" disabled={act.busy || !ready} onClick={test}>{t('notifyTest')}</button><span className="grow" /><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="tracker-save" disabled={act.busy || !ready || (!!x && !dirty)} onClick={() => save(close)}>{t('save')}</button></> }}>
      <div className="stack" data-tour-scope="tracker-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}{tested && <p className={'note any' + (tested.ok ? '' : ' bad')} role="status">{tested.text}</p>}
        {!x && <Field label={t('notifyTrackerKind')}>{(id) => <Select id={id} label={t('notifyTrackerKind')} tour="tracker-kind" width="100%" value={k} onChange={(y) => { setSecret(''); set({ ...first, name: v.name, kind: y as Kind }) }} options={(Object.keys(KINDS) as Kind[]).map((y) => ({ value: y, label: KINDS[y] }))} />}</Field>}
        {text('name', 'name', KINDS[k])}
        {text('url', hub ? 'notifyOwnServer' : 'address', HINT[k].url, `notifyUrl.${k}` as Key)}
        {text('project', hub ? 'notifyRepo' : k === 'jira' ? 'notifyJiraKey' : 'notifyAzureProject', HINT[k].repo)}
        {k === 'jira' && text('userName', 'notifyJiraUser', 'you@example.com', 'notifyJiraUserTip')}
        <Field label={t('notifyToken')} tip={t(`notifyToken.${k}` as Key)}>{(id) => <input id={id} className="input mono" type="password" data-tour="tracker-token" autoComplete="new-password" placeholder={x?.hasSecret ? t('secretKeep') : ''} value={secret} onChange={(e) => { setSecret(e.target.value); setTested(undefined) }} />}</Field>
        {!hub && text('type', 'notifyIssueType', 'Bug', 'notifyIssueTypeTip')}
        {text('labels', 'notifyLabels', 'bug, production', 'notifyLabelsTip')}
        <ProjectField tour="tracker-for" tip={t('notifyForTip')} value={v.for} onChange={(y) => set({ for: y })} />
        <Switch label={t('notifySync')} tip={t('notifySyncTip')} tour="tracker-sync" on={v.sync} onChange={(sync) => set({ sync })} />
        <Switch label={t('enabled')} tour="tracker-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} /></div>
      {del && <Confirm text={tf('notifyDelTracker', { name: x!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/trackers/${x!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}

interface L { tracker: string; kind: Kind; name: string; label: string; url: string; title: string; project: string; service: string; by: string; created: string; state: 'open' | 'closed' | 'gone' }
interface O { id: string; name: string; kind: Kind; project: string; for: string | null }
const placeOf = (p: Pattern) => `${p.project || 'default'}|${p.service}`

/** Kalıbın sayfasında: açılmış kayıtlar ve yenisini açma. */
export function PatternIssues({ id, rows, onDone }: { id: string; rows: Pattern[]; onDone: () => void }) {
  const can = useCan(), write = can('fixes.write'), links = useApi<L[]>(`/trackers/links?pattern=${id}`), opts = useApi<O[]>(write ? '/trackers/options' : null), [open, setOpen] = useState(false), [del, setDel] = useState<L | null>(null), act = useAct()
  const places = [...new Map(rows.map((p) => [placeOf(p), p])).values()], usable = (opts.data ?? []).filter((o) => places.some((p) => !o.for || o.for === (p.project || 'default')))
  if (!links.data?.length && !usable.length && !(write && can('settings.manage') && opts.data)) return null
  return <div className="card"><header><h2 className="grow">{t('notifyIssues')}</h2>{usable.length > 0 && <button className="btn small" data-tour="pattern-create-issue" aria-haspopup="dialog" onClick={() => setOpen(true)}><Icon n="plus" s={14} />{t('notifyCreateIssue')}</button>}</header>
    {(links.error ?? act.err) && <div className="body"><Err e={(links.error ?? act.err)!} retry={links.reload} /></div>}
    {links.data?.length ? links.data.map((l) => <div key={l.tracker + l.project + l.service} className="item row"><span className="grow stack" style={{ gap: 2 }}><span className="row wrap" style={{ gap: '2px 8px' }}><a className="link any" href={l.url} target="_blank" rel="noreferrer noopener">{l.label} {l.title}</a><span className="tag">{t(`notifyState.${l.state}` as Key)}</span></span><span className="faint" title={when(l.created)}>{[l.name, l.by, ago(l.created), places.length > 1 && l.service].filter(Boolean).join(' · ')}</span></span>{write && <button className="btn ghost small icon" data-tour-act="never" aria-label={`${t('notifyUnlink')}: ${l.label}`} title={t('notifyUnlink')} onClick={() => setDel(l)}><Icon n="close" s={14} /></button>}</div>)
      : links.data && <div className="body soft">{usable.length ? t('notifyNoIssues') : <>{t('notifyNoTrackersHere')} <Link className="link" to="/settings/trackers">{t('notifyNewTracker')}</Link></>}</div>}
    {open && <CreateIssue id={id} places={places} trackers={usable} links={links.data ?? []} onSaved={() => { links.reload(); onDone() }} onClose={() => setOpen(false)} />}
    {del && <Confirm text={tf('notifyUnlinkAsk', { ref: del.label, name: del.name })} yes={t('notifyUnlink')} onYes={() => act.run(async () => { await send('DELETE', `/trackers/${del.tracker}/issues` + qs({ project: del.project, service: del.service, pattern: id })); links.reload() })} onClose={() => setDel(null)} />}
  </div>
}

function CreateIssue({ id, places, trackers, links, onSaved, onClose }: { id: string; places: Pattern[]; trackers: O[]; links: L[]; onSaved: () => void; onClose: () => void }) {
  const [place, setPlace] = useState(placeOf(places[0])), p = places.find((x) => placeOf(x) === place)!, project = p.project || 'default', fit = trackers.filter((o) => !o.for || o.for === project), [picked, setPicked] = useState(fit[0]?.id ?? ''), tracker = fit.find((o) => o.id === picked) ?? fit[0]
  const draft = useApi<{ title: string; body: string }>('/trackers/draft' + qs({ pattern: id, project, service: p.service })), [v, setV] = useState<{ title: string; body: string }>(), [done, setDone] = useState(false), act = useAct(), toast = useToast()
  useEffect(() => { setV(draft.data) }, [draft.data])
  const had = links.find((l) => l.tracker === tracker?.id && l.project === project && l.service === p.service && l.state === 'open'), dirty = !done && !!v && !!draft.data && (v.title !== draft.data.title || v.body !== draft.data.body)
  const save = async (close: () => void) => { let label = ''; if (await act.run(async () => { label = (await send<{ label: string }>('POST', `/trackers/${tracker!.id}/issues`, { project, service: p.service, patternId: id, ...v })).label })) { setDone(true); toast(tf('notifyIssueMade', { ref: label })); onSaved(); close() } }
  return (
    <Drawer title={t('notifyCreateIssue')} dirty={dirty} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="issue-save" data-tour-act="never" disabled={act.busy || !tracker || !!had || !v?.title.trim()} onClick={() => save(close)}>{t('create')}</button></>}>
      <div className="stack" data-tour-scope="issue-form" style={{ gap: 16 }}>{(act.err ?? draft.error) && <Err e={(act.err ?? draft.error)!} />}
        {places.length > 1 && <Field label={t('service')}>{(f) => <Select id={f} label={t('service')} tour="issue-service" width="100%" value={place} onChange={setPlace} options={places.map((x) => ({ value: placeOf(x), label: x.service, note: x.project || undefined }))} />}</Field>}
        {tracker ? <Field label={t('notifyTracker')}>{(f) => <Select id={f} label={t('notifyTracker')} tour="issue-tracker" width="100%" value={tracker.id} onChange={setPicked} options={fit.map((o) => ({ value: o.id, label: o.name, note: o.project }))} />}</Field> : <p className="note">{t('notifyNoFit')}</p>}
        {had && <p className="note" role="status">{t('err.notify_linked')} <a className="link" href={had.url} target="_blank" rel="noreferrer noopener">{had.label}</a></p>}
        <Bar on={draft.loading} />
        {v && <><Field label={t('notifyTitle')}>{(f) => <input id={f} className="input" data-autofocus data-tour="issue-title" autoComplete="off" maxLength={250} value={v.title} onChange={(e) => setV({ ...v, title: e.target.value })} />}</Field>
          <Field label={t('notifyBody')} tip={t('notifyBodyTip')}>{(f) => <textarea id={f} className="input mono" data-tour="issue-body" rows={18} maxLength={30000} spellCheck={false} value={v.body} onChange={(e) => setV({ ...v, body: e.target.value })} />}</Field></>}</div>
    </Drawer>
  )
}
