import { useState } from 'react'
import { ago, num, t, tf, tOr, when, type Key } from '../i18n'
import { qs, useApi, useProjects, type Pattern } from '../lib'
import { send, useAct, useCan } from '../me'
import { Bar, Confirm, Err, Icon, InfoTip, Link, Menu, useToast } from '../ui'
import { CodeLink } from './StackView'

interface Event { id: string; at: string; kind: string; by: string; text: string; service: string; pattern: string; mine: boolean }
interface Member { project: string; service: string; pattern_id: string; template: string; total: number; last_seen: string; main: boolean }
interface Suspect { sha: string; author: string; message: string; url: string; at: string; files: string[] }
interface Detail { members: Member[]; timeline: Event[]; versions: { version: string; n: string; first: string; last: string }[]; services: { project: string; service: string; env: string; n: string }[]; hosts: { host: string; n: string }[]; users: number; sessions: number; suspects: Suspect[]; code: { file: string; line: number; function: string; url: string; mapped: boolean } | null }
const item = (p: { project: string; service: string; pattern_id: string }) => ({ project: p.project || 'default', service: p.service, patternId: p.pattern_id })

/** Hata sayfasının alt kısmı: kimleri etkiliyor, hangi commit, neler oldu, kim ne yazdı. */
export function IssueDetail({ id, rows, range, onDone }: { id: string; rows: Pattern[]; range: { from: string; to: string }; onDone: () => void }) {
  const r = useApi<Detail>(`/issues/${id}/detail` + qs(range)), can = useCan(), act = useAct(), d = r.data, [split, setSplit] = useState<Member | null>(null)
  if (r.error) return <Err e={r.error} retry={r.reload} />
  if (!d) return <div className="card"><Bar on /><div className="body"><p className="soft">{t('loading')}</p></div></div>
  const again = () => { r.reload(); onDone() }
  const parts = [{ k: 'version', rows: d.versions.filter((v) => v.version).map((v) => ({ name: v.version, n: Number(v.n) })), tip: 'srcVersionsTip' }, { k: 'service', rows: d.services.map((s) => ({ name: s.service + (s.env ? ` · ${s.env}` : ''), n: Number(s.n) })) }, { k: 'host', rows: d.hosts.filter((h) => h.host).map((h) => ({ name: h.host, n: Number(h.n) })) }].filter((p) => p.rows.length)
  return <>
    {act.err && <Err e={act.err} />}
    {d.code && (d.code.url || d.code.mapped) && <div className="card body row wrap"><span className="soft">{t('codeAt')}</span><span className="mono any">{d.code.function && `${d.code.function}  `}<CodeLink url={d.code.url}>{d.code.file}:{d.code.line}</CodeLink></span></div>}
    {d.suspects.length > 0 && <div className="card"><header><h2>{t('srcSuspects')}</h2><InfoTip text={t('srcSuspectsTip')} /></header>{d.suspects.map((s) => <div className="item stack" style={{ gap: 4 }} key={s.sha}><div className="row wrap" style={{ gap: '2px 8px' }}><CodeLink url={s.url}><span className="mono">{s.sha.slice(0, 10)}</span></CodeLink><b className="any">{s.message}</b><span className="grow" /><span className="faint">{s.author} · {when(s.at)}</span></div><p className="mono soft any" style={{ fontSize: 12.5 }}>{s.files.join('  ')}</p></div>)}</div>}
    <div className="half">
      {parts.map((p) => { const top = Math.max(1, ...p.rows.map((x) => x.n)); return <div className="card" key={p.k}><header><h2>{t(p.k as Key)}</h2>{p.tip && <InfoTip text={t(p.tip as Key)} />}</header><ul className="body srcparts">{p.rows.slice(0, 8).map((x) => <li key={x.name}><span className="cut" title={x.name}>{x.name}</span><i aria-hidden="true"><i style={{ width: `${(100 * x.n) / top}%` }} /></i><span className="num">{num(x.n)}</span></li>)}</ul></div> })}
      {(d.users > 0 || d.sessions > 0) && <div className="card"><header><h2>{t('srcAffected')}</h2><InfoTip text={t('srcAffectedTip')} /></header><div className="body row wrap" style={{ gap: 28 }}>{d.users > 0 && <div className="stat" style={{ padding: 0 }}><span className="soft">{t('srcUsers')}</span><b>{num(d.users)}</b></div>}{d.sessions > 0 && <div className="stat" style={{ padding: 0 }}><span className="soft">{t('srcSessions')}</span><b>{num(d.sessions)}</b></div>}</div></div>}
    </div>
    {d.members.length > 1 && <div className="card"><header><h2>{t('srcMerged')}</h2><InfoTip text={t('srcMergedTip')} /></header>{d.members.map((m) => <div className="item row" key={m.project + m.service + m.pattern_id}><Link className="mono grow cut" to={`/patterns/${m.pattern_id}`}>{m.template}</Link>{m.main && <span className="tag">{t('srcMain')}</span>}<span className="faint nowrap">{m.service} · {num(m.total)}</span>{can('fixes.write') && <button className="btn small" aria-label={`${t('srcSplit')}: ${m.template.slice(0, 80)}`} disabled={act.busy} onClick={() => setSplit(m)}>{t('srcSplit')}</button>}</div>)}</div>}
    <Timeline id={id} row={rows[0]} events={d.timeline} onDone={r.reload} />
    {split && <Confirm text={tf('srcSplitAsk', { name: split.template.slice(0, 100) })} yes={t('srcSplit')} onYes={() => act.run(async () => { await send('POST', '/issues/split', item(split)); again() })} onClose={() => setSplit(null)} />}
  </>
}

const text = (e: Event) => {
  if (e.kind === 'resolved' && e.text === 'next') return t('srcEv.resolvedNext')
  if (e.kind === 'ignored' && e.text) return tf('srcEv.ignoredUntil', { t: when(e.text) })
  if (e.kind === 'regressed' && !e.text) return t('cameBack')
  if (e.kind === 'first_seen' && !e.text) return t('firstSeen')
  return tOr(`srcEv.${e.kind}`, e.kind).replace('{x}', e.text)
}
function Timeline({ id, row, events, onDone }: { id: string; row: Pattern; events: Event[]; onDone: () => void }) {
  const can = useCan(), act = useAct(), toast = useToast(), write = can('fixes.write'), people = useApi<{ id: string; name: string; me: boolean }[]>(write ? '/people' : null)
  const [v, setV] = useState(''), [named, setNamed] = useState<{ id: string; name: string }[]>([]), [all, setAll] = useState(false), [del, setDel] = useState<Event | null>(null), shown = all ? events : events.slice(0, 12)
  // Adı metinden silinen kişiye haber gitmez
  const save = () => act.run(async () => { await send('POST', '/issues/comments', { ...item(row), text: v, mentions: named.filter((p) => v.includes('@' + p.name)).map((p) => p.id) }); setV(''); setNamed([]); toast(t('srcCommentSaved')); onDone() })
  return <div className="card"><header><h2>{t('srcTimeline')}</h2></header><div className="body stack" style={{ gap: 14 }}>
    {act.err && <Err e={act.err} />}
    {write && <div className="stack" data-tour-scope="issue-comment-form" style={{ gap: 8 }}><textarea className="input" data-tour="issue-comment" aria-label={t('srcComment')} placeholder={t('srcComment')} rows={2} maxLength={4000} value={v} onChange={(e) => setV(e.target.value)} />
      <div className="row"><Menu className="btn small" right={false} label={t('srcMention')} icon="user" tour="issue-mention" disabled={!people.data?.some((p) => !p.me)} items={(people.data ?? []).filter((p) => !p.me).map((p) => ({ label: p.name, run: () => { setNamed([...named.filter((x) => x.id !== p.id), p]); setV((x) => `${x}${x && !/\s$/.test(x) ? ' ' : ''}@${p.name} `) } }))} /><span className="grow" /><button className="btn small primary" data-tour="issue-comment-save" disabled={act.busy || !v.trim()} onClick={save}>{t('srcCommentAdd')}</button></div></div>}
    <ol className="srctime">{shown.map((e) => <li key={e.id} className={e.kind === 'comment' ? 'said' : e.kind === 'regressed' || e.kind === 'first_seen' ? 'hot' : ''}>
      <div className="row wrap" style={{ gap: '2px 8px' }}>{e.kind === 'comment' ? <b>{e.by}</b> : <span className="any">{text(e)}{e.service && e.kind === 'deploy' && <span className="soft"> · {e.service}</span>}{e.by && <span className="soft"> · {e.by}</span>}</span>}<time className="faint" title={when(e.at)}>{ago(e.at)}</time>{e.kind === 'comment' && write && (e.mine || can('settings.manage')) && <button className="btn ghost small icon" data-tour-act="never" aria-label={t('srcCommentDelete')} title={t('srcCommentDelete')} onClick={() => setDel(e)}><Icon n="trash" s={13} /></button>}</div>
      {e.kind === 'comment' && <p className="any" style={{ whiteSpace: 'pre-wrap' }}>{e.text}</p>}
    </li>)}</ol>
    {events.length > shown.length && <button className="link" style={{ justifySelf: 'start' }} onClick={() => setAll(true)}>{tf('srcShowAll', { n: events.length })}</button>}
    {del && <Confirm text={t('srcCommentDeleteAsk')} yes={t('remove')} onYes={() => act.run(async () => { await send('DELETE', `/issues/comments/${del.id}` + qs({ pattern: del.pattern || id })); onDone() })} onClose={() => setDel(null)} />}
  </div></div>
}

/** Listede seçilen hataları tek hata yapar; en eskisi ana hata olur. */
export function MergeButton({ rows, onDone }: { rows: Pattern[]; onDone: () => void }) {
  const can = useCan(), act = useAct(), toast = useToast(), { many } = useProjects(), [ask, setAsk] = useState(false)
  if (!can('fixes.write') || rows.length < 2 || rows.length > 50) return null
  const main = [...rows].sort((a, b) => a.first_seen.localeCompare(b.first_seen))[0], mixed = many && rows.some((p) => p.project !== main.project)
  return <>
    {act.err && <Err e={act.err} />}
    <button className="btn small" data-tour="issue-merge" disabled={act.busy || mixed} title={mixed ? t('err.merge_project') : undefined} onClick={() => setAsk(true)}>{t('srcMerge')}</button>
    {ask && <Confirm text={tf('srcMergeAsk', { n: rows.length, name: main.template.slice(0, 100) })} yes={t('srcMerge')} onYes={() => act.run(async () => { await send('POST', '/issues/merge', { into: item(main), items: rows.filter((p) => p !== main).map(item) }); toast(t('srcMergeDone')); onDone() })} onClose={() => setAsk(false)} />}
  </>
}
