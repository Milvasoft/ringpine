import { useState } from 'react'
import { ago, t, tf, when } from '../i18n'
import { ApiError } from '../lib'
import { send, useCan } from '../me'
import { Err, useToast } from '../ui'

export interface Ack { by: string; at: string | null; escalated: string[] | null; escalatedAt: string | null }
export interface AckNotice { id: string; waits?: boolean; ack?: Ack | null; data: { silenced?: string; ackWithin?: number } }

/** Bildirimin altındaki durum: bakımda mı kaldı, kim üstlendi, başka kanala taşındı mı. */
export function NoticeAck({ n }: { n: AckNotice }) {
  const can = useCan(), toast = useToast(), [mine, setMine] = useState<{ by: string; at: string }>(), [busy, setBusy] = useState(false), [err, setErr] = useState<ApiError>()
  const a = mine ? { ...n.ack, ...mine } : n.ack, up = n.ack?.escalated
  const take = async () => { setBusy(true); setErr(undefined); try { setMine(await send('POST', `/notices/${n.id}/ack`)); toast(t('notifyAcked')) } catch (e) { setErr(e as ApiError) } finally { setBusy(false) } }
  const lines = [n.data.silenced && tf('notifySilencedBy', { name: n.data.silenced }), up?.length && tf('notifyEscalated', { to: up.join(', ') })].filter(Boolean)
  if (!lines.length && !a?.at && !n.waits) return null
  return (
    <div className="ackline">
      {lines.map((x) => <span key={String(x)} className="faint any">{x}</span>)}
      {a?.at ? <span className="faint any" title={when(a.at)} role={mine ? 'status' : undefined} data-tour-state={mine ? 'alert-acknowledged' : undefined}>{a.by ? tf('notifyAckedBy', { who: a.by, ago: ago(a.at) }) : tf('notifyAckedLink', { ago: ago(a.at) })}</span>
        : n.waits && <>{!up?.length && <span className="faint">{tf('notifyWaits', { m: n.data.ackWithin ?? 0 })}</span>}{can('fixes.write') && <button className="btn small" data-tour="alert-ack" disabled={busy} onClick={take}>{t('notifyAck')}</button>}</>}
      {err && <Err e={err} />}
    </div>
  )
}
