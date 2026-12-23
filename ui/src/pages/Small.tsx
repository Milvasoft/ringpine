import { useState } from 'react'
import { ago, bytes, num, t, tf, when, type Key } from '../i18n'
import { api, brand, qs, useApi, useLocation, useRange, type Deploy, type Resolution } from '../lib'
import { RangePicker } from '../range'
import { Bar, Code, Confirm, Drawer, Empty, Err, Head, Icon, InfoTip, Link } from '../ui'
import { useCan } from '../me'
import { DeployLine } from './Incident'
import { Fix, ServiceFilter } from './Patterns'

export function Deploys() {
  const { params } = useLocation(), range = useRange('30d'), r = useApi<Deploy[]>('/deploys' + qs({ ...range, service: params.get('service') }))
  const [help, setHelp] = useState(false), env = params.get('env')
  const rows = r.data?.filter((d) => !env || !d.env || d.env === env)
  return (
    <div className="page">
      <Head title={t('deploys')} tip={t('noDeploysText')}><ServiceFilter /><RangePicker fallback="30d" tour="deploys-range" /><button className="btn primary" data-tour="deploys-report" aria-haspopup="dialog" onClick={() => setHelp(true)}>{t('reportDeploy')}</button></Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      <div className="card"><Bar on={r.loading} />{rows && (rows.length ? rows.map((d) => <div key={d.project + d.service + d.env + d.version} className="item row wrap" style={{ alignItems: 'flex-start' }}><div className="grow"><DeployLine d={d} /></div><span className="tag">{d.source === 'auto' ? t('detected') : t('reported')}</span><Link className="btn small" to={'/incident' + qs({ in: d.project || 'default', service: d.service, env: d.env, version: d.version })}>{t('whatChanged')}</Link></div>) : <Empty title={t('noDeploys')} />)}</div>
      {help && <Drawer title={t('reportDeploy')} onClose={() => setHelp(false)}><Code text={`curl -X POST ${location.origin}/api/deploys \\\n  -H "X-Api-Key: $${brand.envPrefix}_KEY" -H "Content-Type: application/json" \\\n  -d '{"service":"checkout","env":"prod","version":"1.4.1","commit":"9f2c1ab",\n       "previousCommit":"77d0e13","message":"Coupon support",\n       "files":["src/Checkout/CartService.cs"]}'`} /></Drawer>}
    </div>
  )
}

export function Fixes() {
  const r = useApi<Resolution[]>('/resolutions'), [del, setDel] = useState<Resolution | null>(null), can = useCan()
  return (
    <div className="page">
      <Head title={t('fixes')} tip={t('fixTip')} />
      {r.error && <Err e={r.error} retry={r.reload} />}
      <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? r.data.map((x) => <div key={x.id} className="item row" style={{ alignItems: 'flex-start' }}><div className="grow stack" style={{ gap: 8 }}><Link to={`/patterns/${x.patternId}`} className="row"><b>{x.service}</b><span className="tmpl cut">{x.template}</span></Link><Fix r={x} /></div>{can('fixes.write') && <button className="btn ghost small icon" data-tour-act="never" aria-label={`${t('remove')}: ${x.cause.slice(0, 40)}`} onClick={() => setDel(x)}><Icon n="trash" s={14} /></button>}</div>) : <Empty title={t('noFixes')} text={t('noFixesText')} />)}</div>
      {del && <Confirm text={`${t('remove')}: ${del.cause}`} yes={t('remove')} onYes={() => api(`/resolutions/${del.id}`, { method: 'DELETE' }).then(r.reload)} onClose={() => setDel(null)} />}
    </div>
  )
}

interface Sys { version: string; database: boolean; started: string; role: string; retentionDays: number; ingest: Record<string, number> & { lastShipError: string; lastShipped: string | null }; queue: { rows: number; bytes: number; max: number; full: string | null }; spanQueue: { rows: number; bytes: number }; storage: { table: string; rows: number; bytes: number; raw: number; oldest: string }[]; hosts: { name: string; shard: number; replica: number; state: number; error: string }[] | null }
export function System() {
  const r = useApi<Sys>('/system', 3000), d = r.data, can = useCan()
  const cards: [Key, string, Key | null, boolean][] = d ? [['accepted', num(d.ingest.accepted), 'acceptedTip', false], ['queue', num(d.queue.rows), null, !!d.queue.full], ['spansReceived', num(d.ingest.spans), 'spansReceivedTip', false], ['refused', num(d.ingest.rejectedBusy), 'refusedTip', d.ingest.rejectedBusy > 0], ['quotaRefused', num(d.ingest.rejectedQuota), 'quotaRefusedTip', d.ingest.rejectedQuota > 0], ['keyRefused', num(d.ingest.rejectedAuth), 'keyRefusedTip', d.ingest.rejectedAuth > 0], ['bad', num(d.ingest.rejectedBad), null, d.ingest.rejectedBad > 0], ['repeated', num(d.ingest.repeated), 'repeatedTip', false], ['dbRejected', num(d.ingest.rejectedByDb), null, d.ingest.rejectedByDb > 0], ['masked', num(d.ingest.masked), 'maskedTip', false], ['overflow', num(d.ingest.patternOverflow), null, false]] : []
  return (
    <div className="page">
      <Head title={t('system')} extra={<span className="soft">{brand.name} {d?.version}{d && `, ${t('sinceStart')} (${ago(d.started)})`}</span>} />
      {r.error && <Err e={r.error} retry={r.reload} />}
      {d && <>
        <div className={'note' + (d.database ? '' : ' bad')} role="status">{d.database ? t('dbUp') : t('dbDown')}{d.ingest.lastShipped && ` · ${t('last')}: ${when(d.ingest.lastShipped)}`}{!d.database && d.ingest.lastShipError && <div className="mono">{d.ingest.lastShipError}</div>}</div>
        <div className="grid4">{cards.map(([k, v, tip, bad]) => <div className="card stat" key={k}><span className="soft row" style={{ gap: 5 }}>{tip && <InfoTip text={t(tip)} />}{t(k)}</span><b className={bad ? 'err' : ''}>{v}</b>{k === 'queue' && <span className="faint">{bytes(d.queue.bytes)} / {bytes(d.queue.max)}</span>}{k === 'accepted' && <span className="faint">{bytes(d.ingest.acceptedBytes)}</span>}{k === 'spansReceived' && d.spanQueue.rows > 0 && <span className="faint">{tf('inQueue', { n: num(d.spanQueue.rows) })}</span>}</div>)}</div>
        {d.hosts && <div className="card"><header><h2 className="grow row" style={{ gap: 6 }}><InfoTip text={t('dbHostsTip')} />{t('dbHosts')}</h2></header><div className="scroll"><table><thead><tr><th>{t('server')}</th><th className="num">{t('shard')}</th><th className="num">{t('replica')}</th><th>{t('state')}</th></tr></thead><tbody>{d.hosts.map((h) => <tr key={h.name}><td className="mono">{h.name}</td><td className="num">{h.shard}</td><td className="num">{h.replica}</td><td><span className={'tag' + (h.state === 2 ? '' : h.state === 1 ? ' grew' : ' new')}>{t(h.state === 2 ? 'dbHostUp' : h.state === 1 ? 'dbHostBehind' : 'dbHostDown')}</span>{h.error && <div className="mono faint" style={{ marginTop: 4 }}>{h.error}</div>}</td></tr>)}</tbody></table></div></div>}
        <div className="card"><header><h2 className="grow">{t('storage')}</h2><span className="soft">{t('retention')}: {num(d.retentionDays)} {t('days')}</span>{can('settings.manage') && <Link className="link" to="/settings/retention">{t('change')}</Link>}</header><div className="scroll"><table><thead><tr><th>{t('table')}</th><th className="num">{t('rows')}</th><th className="num">{t('size')}</th><th>{t('oldest')}</th></tr></thead><tbody>{d.storage.map((s) => <tr key={s.table}><td className="mono">{s.table}</td><td className="num">{num(s.rows)}</td><td className="num">{bytes(s.bytes)}</td><td className="soft">{s.oldest && !s.oldest.startsWith('1970') ? when(s.oldest.replace(' ', 'T').replace(/Z?$/, 'Z')) : '–'}</td></tr>)}</tbody></table></div></div>
      </>}
    </div>
  )
}
