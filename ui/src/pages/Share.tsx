import { useState } from 'react'
import { createPortal } from 'react-dom'
import { t, tf, when } from '../i18n'
import { api, copy, useApi } from '../lib'
import { send, useAct, useCan } from '../me'
import { Bar, Confirm, Drawer, Empty, Err, Field, Head, Icon, InfoTip, ProjectTag, Select, Switch, useToast } from '../ui'

interface Rules { enabled: boolean; maxDays: number }
interface Shared { id: string; kind: 'log' | 'incident'; title: string; project: string; service: string; by: string; created: string; expires: string }
interface List { rules: Rules; every: boolean; shares: Shared[] }
const DAYS = [1, 3, 7, 14, 30, 90, 180, 365]
const span = (n: number) => (n === 1 ? t('srcOneDay') : tf('srcDays', { n }))

/** Bir kaydın ya da olayın o anki halini oturumsuz görülebilen bir bağlantıya koyar. */
export function ShareButton({ body, tour, small = false, disabled = false }: { body: Record<string, string | null | undefined>; tour: string; small?: boolean; disabled?: boolean }) {
  const can = useCan(), [open, setOpen] = useState(false)
  if (!can('logs.share')) return null
  return <>
    <button className={'btn' + (small ? ' small' : '')} data-tour={tour} aria-haspopup="dialog" disabled={disabled} onClick={() => setOpen(true)}><Icon n="out" s={small ? 14 : 16} />{t('srcShare')}</button>
    {open && createPortal(<ShareForm body={body} onClose={() => setOpen(false)} />, document.body)}
  </>
}
function ShareForm({ body, onClose }: { body: object; onClose: () => void }) {
  const r = useApi<List>('/shares'), act = useAct(), toast = useToast(), [days, setDays] = useState(7), [made, setMade] = useState<{ url: string; expires: string }>()
  const max = r.data?.rules.maxDays ?? 0, choices = [...new Set([...DAYS.filter((d) => d <= max), max])].filter(Boolean), off = r.data && !r.data.rules.enabled, use = Math.min(days, max)
  const create = () => act.run(async () => setMade(await send<{ url: string; expires: string }>('POST', '/shares', { ...body, days: use })))
  return <Drawer title={t('srcShare')} onClose={onClose} footer={(close) => made || off ? <button className="btn primary" onClick={close}>{t('close')}</button> : <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="share-create" data-tour-act="never" disabled={act.busy || !r.data} onClick={create}>{t('srcMakeLink')}</button></>}>
    <div className="stack" data-tour-scope="share-form" style={{ gap: 16 }}><Bar on={r.loading || act.busy} />{(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} />}
      {off ? <p className="note">{t('err.share_off')}</p> : made ? <>
        <Field label={t('srcLink')}>{(id) => <input id={id} className="input mono" readOnly data-autofocus data-tour="share-link" value={made.url} onFocus={(e) => e.target.select()} />}</Field>
        <button className="btn" data-tour="share-copy" onClick={() => copy(made.url).then(() => toast(t('copied')))}><Icon n="copy" />{t('srcCopyLink')}</button>
        <p className="soft" role="status">{tf('srcLinkOnce', { t: when(made.expires) })}</p>
      </> : r.data && <>
        <p className="note warn">{t('srcShareWarn')}</p>
        <Field label={t('srcWorksFor')}>{(id) => <Select id={id} label={t('srcWorksFor')} tour="share-days" width="100%" value={String(use)} onChange={(v) => setDays(Number(v))} options={choices.map((n) => ({ value: String(n), label: span(n) }))} />}</Field>
      </>}</div>
  </Drawer>
}

export function SharedLinks() {
  const r = useApi<List>('/shares'), can = useCan(), act = useAct(), toast = useToast(), [del, setDel] = useState<Shared | null>(null), rules = r.data?.rules
  const set = (x: Partial<Rules>) => act.run(async () => { await send('PUT', '/settings/sharing', { ...rules, ...x }); toast(t('saved')); r.reload() })
  return <>
    <Head title={t('srcShares')} tip={t('srcSharesTip')} />
    {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
    {rules && can('settings.manage') && <div className="card body stack">
      <Switch label={t('srcSharingOn')} tip={t('srcSharingOnTip')} tour="sharing-enabled" disabled={act.busy} on={rules.enabled} onChange={(enabled) => set({ enabled })} />
      {rules.enabled && <Field label={t('srcMaxDays')}>{(id) => <Select id={id} label={t('srcMaxDays')} tour="sharing-max-days" width={220} value={String(rules.maxDays)} onChange={(v) => set({ maxDays: Number(v) })} options={[...new Set([...DAYS, rules.maxDays])].sort((a, b) => a - b).map((n) => ({ value: String(n), label: span(n) }))} />}</Field>}
    </div>}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.shares.length ? <div className="scroll"><table><thead><tr><th>{t('srcWhat')}</th><th>{t('service')}</th><th>{t('who')}</th><th>{t('created')}</th><th><span className="row" style={{ gap: 5 }}>{t('srcUntil')}<InfoTip text={t('srcUntilTip')} /></span></th><th><span className="vh">{t('remove')}</span></th></tr></thead><tbody>{r.data.shares.map((s) => <tr key={s.id}><td className="any"><span className="tag">{t(s.kind === 'log' ? 'srcKindLog' : 'incident')}</span> {s.title || '–'}</td><td className="soft">{s.service} <ProjectTag id={s.project === '*' ? '' : s.project} /></td><td>{s.by}</td><td className="soft nowrap">{when(s.created)}</td><td className="soft nowrap">{when(s.expires)}</td><td className="num"><button className="btn ghost icon" data-tour-act="never" aria-label={`${t('remove')}: ${s.title}`} title={t('remove')} onClick={() => setDel(s)}><Icon n="trash" /></button></td></tr>)}</tbody></table></div> : <Empty title={t('srcNoShares')} text={t('srcNoSharesText')} />)}</div>
    {del && <Confirm text={tf('srcDeleteShare', { name: del.title.slice(0, 80) })} yes={t('remove')} onYes={() => act.run(async () => { await api(`/shares/${del.id}`, { method: 'DELETE' }); r.reload() })} onClose={() => setDel(null)} />}
  </>
}
