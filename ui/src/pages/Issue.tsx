import { useState } from 'react'
import { t, tf, when } from '../i18n'
import { useApi, type Pattern } from '../lib'
import { send, useAct, useCan } from '../me'
import { Err, Menu, useToast, type Item } from '../ui'

interface Person { id: string; name: string; me: boolean }
const HOUR = 3600e3, DAY = 24 * HOUR
export const later = (ms: number) => new Date(Date.now() + ms).toISOString()

/** Kalıbın takip durumu: kimde, çözüldü mü, geri mi geldi. */
export function IssueTags({ p }: { p: Pattern }) {
  const i = p.issue, merged = p.merged ? <span className="tag">{tf('srcMergedN', { n: p.merged })}</span> : null
  if (!i) return merged
  return <>
    {merged}
    {i.regressed && i.status === 'open' && <span className="tag new" title={when(i.regressed)}>{t('cameBack')}</span>}
    {i.status === 'resolved' && <span className="tag" title={`${i.by}, ${when(i.changed)}`}>{t(i.next ? 'resolvedNext' : 'resolved')}</span>}
    {i.status === 'ignored' && <span className="tag" title={`${i.by}, ${when(i.changed)}`}>{i.until ? tf('ignoredUntil', { t: when(i.until) }) : t('ignored')}</span>}
    {i.assigneeName && <span className="tag">{i.assigneeName}</span>}
  </>
}

/** Seçilen kalıpların durumunu ve sorumlusunu değiştirir; hem listede toplu hem kalıbın kendi sayfasında kullanılır. */
export function IssueActions({ rows, onDone, small = false }: { rows: Pattern[]; onDone: () => void; small?: boolean }) {
  const can = useCan(), act = useAct(), toast = useToast(), people = useApi<Person[]>(can('fixes.write') ? '/people' : null), [asking, setAsking] = useState(false)
  if (!can('fixes.write')) return null
  const apply = (change: object, text: string) => { setAsking(true); act.run(async () => { await send('PUT', '/issues', { items: rows.map((p) => ({ project: p.project || 'default', service: p.service, patternId: p.pattern_id })), ...change }); toast(text); onDone() }).finally(() => setAsking(false)) }
  const closed = rows.length > 0 && rows.every((p) => p.issue && p.issue.status !== 'open'), who = rows.length === 1 ? rows[0].issue?.assignee : undefined
  const ignore = (label: string, ms: number | null): Item => ({ label, run: () => apply({ status: 'ignored', until: ms && later(ms) }, t('ignoredDone')) })
  const css = 'btn' + (small ? ' small' : '')
  return <>
    {act.err && <Err e={act.err} />}
    {closed ? <button className={css} data-tour="issue-reopen" disabled={asking} onClick={() => apply({ status: 'open' }, t('reopened'))}>{t('reopen')}</button>
      : <><Menu className={css} label={t('resolve')} icon="check" tour="issue-resolve" disabled={asking || !rows.length} items={[{ label: t('resolveNow'), note: t('resolveNowTip'), run: () => apply({ status: 'resolved' }, t('resolvedDone')) }, { label: t('resolveNext'), note: t('resolveNextTip'), run: () => apply({ status: 'resolved', next: true }, t('resolvedDone')) }]} />
        <Menu className={css} label={t('ignore')} icon="mute" tour="issue-ignore" disabled={asking || !rows.length} items={[ignore(t('for1d'), DAY), ignore(t('for7d'), 7 * DAY), ignore(t('for30d'), 30 * DAY), ignore(t('forever'), null)]} /></>}
    <Menu className={css} label={rows.length === 1 && rows[0].issue?.assigneeName ? rows[0].issue.assigneeName : t('assign')} icon="user" tour="issue-assign" disabled={asking || !rows.length} items={[...(people.data ?? []).map((x): Item => ({ label: x.me ? tf('personMe', { name: x.name }) : x.name, on: x.id === who, run: () => apply({ assignee: x.id }, tf('assignedTo', { name: x.name })) })), ...(rows.some((p) => p.issue?.assignee) ? [null, { label: t('unassign'), run: () => apply({ assignee: '' }, t('unassigned')) }] : [])]} />
  </>
}
