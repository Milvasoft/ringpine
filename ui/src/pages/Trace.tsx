import { useState } from 'react'
import { num, t, when } from '../i18n'
import { useApi, type Log } from '../lib'
import { Bar, Empty, Err, Head, Lv } from '../ui'
import { WithLog } from './LogDrawer'

function TraceRows({ rows, sel, onPick }: { rows: Log[]; sel: Log | null; onPick: (l: Log) => void }) {
  const t0 = new Date(rows[0].ts).getTime(), total = Math.max(1, new Date(rows[rows.length - 1].ts).getTime() - t0)
  return <div className="scroll"><table><thead><tr><th className="num">ms</th><th>{t('service')}</th><th>{t('level')}</th><th>{t('message')}</th></tr></thead><tbody>{rows.map((r) => { const d = new Date(r.ts).getTime() - t0; return <tr key={r.id} className={'open' + (sel?.id === r.id ? ' on' : '')} tabIndex={0} aria-selected={sel?.id === r.id} onClick={() => onPick(r)} onKeyDown={(e) => { if (e.key === 'Enter') onPick(r) }}><td className="num mono" style={{ width: 150 }}>+{num(d)}<span className={`rail ${r.level}`}><i style={{ left: `calc((100% - 8px) * ${d / total})` }} /></span></td><td className="nowrap">{r.service}</td><td><Lv l={r.level} /></td><td className="mono" style={{ overflowWrap: 'anywhere', minWidth: 260 }}>{r.message}</td></tr> })}</tbody></table></div>
}
export function TracePage({ id }: { id: string }) {
  const r = useApi<Log[]>(`/traces/${encodeURIComponent(id)}`)
  const [sel, setSel] = useState<Log | null>(null)
  return <div className="page"><Head title={t('trace')} extra={<><span className="soft mono any">{id}</span>{r.data?.[0] && <span className="faint">{when(r.data[0].ts)}</span>}</>} />{r.error && <Err e={r.error} retry={r.reload} />}<WithLog log={sel} onPick={setSel}><div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <TraceRows rows={r.data} sel={sel} onPick={setSel} /> : <Empty title={t('traceNone')} />)}</div></WithLog></div>
}
