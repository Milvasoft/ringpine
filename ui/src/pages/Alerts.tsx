import { useEffect, useMemo, useState } from 'react'
import { NoticeLine, ruleName, useNotices } from '../Account'
import { ago, low, num, t, tErr, tf, unit, when, type Key } from '../i18n'
import { setParams, useApi, useLocation, useProjects } from '../lib'
import { send, useAct, useCan } from '../me'
import { Bar, Checks, Confirm, Drawer, Empty, Err, Field, Head, Icon, Link, Menu, Select, Switch, useToast, type Item } from '../ui'
import { typed, unitOf, withUnit, type Metric } from '../units'
import { kindName, useFits } from './Channels'
import { AlertTabs, EscalateFields, type Escalate } from './AlertBits'
import { ANOMALY, ANOMALY_MINUTES, AnomalyFields, AnomalyPreview, type AnomalySeen, type AnomalySetting } from './Anomaly'
import { HOST_WHATS, HostFields, hostCondition, hostOk, type HostSeen, type HostSetting } from './HostRule'
import { MeasureFields, type Measure } from './Dashboards'
import { later } from './Issue'
import { EnvField, ProjectField, ServiceField, usePlaces } from './Places'

type Kind = 'new_error' | 'above' | 'below' | 'metric_above' | 'metric_below' | 'anomaly' | 'host' | 'system'
const metric = (k: Kind) => k === 'metric_above' || k === 'metric_below'
interface R { mine: boolean; project: string | null; mutedUntil: string | null; measure: Measure | null; id: string; name: string; kind: Kind; enabled: boolean; query: string; service: string; env: string; threshold: number; minutes: number; channels: string[]; escalate: Escalate | null; anomaly: AnomalySetting | null; host: HostSetting | null; status: string | null; last: string | null }
interface Ch { id: string; name: string; kind: 'email'; enabled: boolean; project?: string | null }

const condition = (r: R, metrics: Metric[]) => {
  if (r.kind === 'system') return t('cond.system')
  if (r.kind === 'new_error') return t('cond.new')
  if (r.kind === 'host') return hostCondition(r.host, r.threshold, r.minutes)
  if (r.kind === 'anomaly') return tf('cond.anomaly', { what: r.measure ? `${t('duration')} ${r.measure.agg || 'p95'}` : t('anomalyCount'), m: num(r.minutes) })
  if (!r.measure) return tf(r.kind === 'above' ? 'cond.above' : Number(r.threshold) === 1 ? 'cond.none' : 'cond.below', { x: num(r.threshold), m: num(r.minutes) })
  const m = r.measure, u = unitOf(metrics.find((x) => x.name === m.metric))
  return tf(r.kind === 'metric_above' ? 'cond.metricAbove' : 'cond.metricBelow', { what: m.source === 'duration' ? `${t('duration')} ${m.agg || 'p95'}` : m.metric, x: withUnit(Number(r.threshold), m, u), m: num(r.minutes) })
}
const muted = (r: R) => !!r.mutedUntil && Date.parse(r.mutedUntil) > Date.now()

const on = (r: R) => r.enabled && r.status === 'firing'

/** Metrik sayfasından "uyarı oluştur" ile gelinmişse form o ölçümle dolu açılır. */
const startOf = (s: string | null): Measure | undefined => { try { const m = JSON.parse(s ?? 'null') as Measure | null; return m?.source === 'metric' && typeof m.metric === 'string' ? m : undefined } catch { return undefined } }

export function Alerts() {
  const can = useCan(), write = can('alerts.write'), r = useApi<R[]>('/rules', 15_000), ch = useApi<Ch[]>(write ? '/channels' : null), { params } = useLocation(), start = useMemo(() => startOf(params.get('measure')), []), [edit, setEdit] = useState<R | 'new' | null>(write && (start || params.get('host')) ? 'new' : null), act = useAct() // eslint-disable-line
  const { r: list, all, more, busy, err } = useNotices(), projects = useProjects(), metrics = useApi<Metric[]>(r.data?.some((x) => x.measure?.metric) ? '/metrics?from=7d' : null)
  const place = (x: R) => [projects.many && x.kind !== 'system' && (x.project ? projects.all.find((p) => p.id === x.project)?.name ?? x.project : t('allProjects')), x.service, x.env || x.measure?.env].filter(Boolean).join(', ')
  const mute = (x: R, ms: number | null) => act.run(async () => { await send('PUT', `/rules/${x.id}/mute`, { until: ms && later(ms) }); r.reload() })
  const muteItems = (x: R): (Item | null)[] => [...([['for1h', 1], ['for8h', 8], ['for1d', 24], ['for7d', 168]] as [Key, number][]).map(([k, h]) => ({ label: t(k), run: () => mute(x, h * 3600e3) })), ...(muted(x) ? [null, { label: t('unmute'), run: () => mute(x, null) }] : [])]
  const flip = (x: R) => act.run(async () => { await send('PUT', `/rules/${x.id}`, { ...x, enabled: !x.enabled }); r.reload() })
  const via = (x: R) => x.channels.map((id) => ch.data?.find((c) => c.id === id)?.name).filter(Boolean).join(', ')
  return (
    <div className="page">
      <Head title={t('alerts')} tip={t('alertsTip')}>{write && <button className="btn primary" data-tour="rule-new" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" />{t('newRule')}</button>}</Head>
      <AlertTabs />
      {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
      <div className="two">
        <div className="card"><header><h2>{t('alertRules')}</h2></header><Bar on={r.loading} />{r.data && (r.data.length ? [...r.data].sort((a, b) => Number(on(b)) - Number(on(a)) || ruleName(a).localeCompare(ruleName(b))).map((x) => (
          <div key={x.id} className="item row rule">
            <div className="grow stack" style={{ gap: 3 }}><div className="row wrap" style={{ gap: '2px 8px' }}>{x.mine ? <button className="link plain" onClick={() => setEdit(x)}>{ruleName(x)}</button> : <b>{ruleName(x)}</b>}{on(x) && <span className={'tag ' + (x.kind === 'system' ? 'new' : 'grew')}>{t('firing')}</span>}{muted(x) && <span className="tag">{tf('mutedUntil', { t: when(x.mutedUntil!) })}</span>}</div>
              <span className="soft">{condition(x, metrics.data ?? [])}{place(x) && <span className="faint"> · {place(x)}</span>}</span>{x.query && <span className="tmpl soft any">{x.query}</span>}
              <span className="faint">{x.last ? tf('lastFired', { ago: ago(x.last) }) : t('neverFired')}{write && ch.data && ` · ${via(x) || t('bellOnly')}`}</span></div>
            {x.mine && <Menu className="btn ghost small icon" label={`${t('mute')}: ${ruleName(x)}`} icon="mute" tour="rule-mute" hide items={muteItems(x)} />}
            {x.mine && <button type="button" role="switch" className="switch" aria-checked={x.enabled} aria-label={`${ruleName(x)}: ${t('enabled')}`} disabled={act.busy} onClick={() => flip(x)}><i /></button>}
          </div>)) : <Empty title={t('noRules')} text={t('noRulesText')} />)}</div>
        <div className="card"><header><h2>{t('history')}</h2></header><Bar on={list.loading} />{(list.error ?? err) && <div className="body"><Err e={(list.error ?? err)!} retry={list.reload} /></div>}
          {list.data && (all.length ? <div className="notices">{all.map((n) => <NoticeLine key={n.id} n={n} />)}</div> : <Empty title={t('noNotices')} text={t('noNoticesText')} />)}
          {more && <div className="body"><button className="btn" disabled={busy} onClick={more}>{t('more')}</button></div>}</div>
      </div>
      {edit && (edit === 'new' || !edit.measure?.metric || !metrics.loading) && <Form r={edit === 'new' ? null : edit} start={edit === 'new' && params.has('measure') ? start : undefined} startHost={edit === 'new' ? params.get('host') ?? '' : ''} known={metrics.data ?? []} system={!!r.data?.some((x) => x.kind === 'system')} channels={ch.data ?? []} onSaved={r.reload} onClose={() => { setEdit(null); if (params.has('measure') || params.has('host')) setParams({ measure: null, host: null }, true) }} />}
    </div>
  )
}

const MINUTES = [1, 5, 10, 15, 30, 60, 180, 360, 720, 1440]
function Form({ r, start, startHost = '', known, system, channels: every, onSaved, onClose }: { r: R | null; start?: Measure; startHost?: string; known: Metric[]; system: boolean; channels: Ch[]; onSaved: () => void; onClose: () => void }) {
  const can = useCan(), here = new URLSearchParams(location.search).get('project') ?? '', { all: projects, many } = useProjects()
  const first = useMemo(() => ({ name: r ? ruleName(r) : start ? start.metric + (start.query ? ` (${start.query})` : '') : '', kind: r?.kind ?? ((start ? 'metric_above' : startHost ? 'host' : 'above') as Kind), host: r?.host ?? ({ what: 'down', hosts: startHost ? [startHost] : [] } as HostSetting), enabled: r?.enabled ?? true, query: r?.query ?? 'level >= error', project: r?.project ?? here, service: r?.service ?? start?.service ?? '', env: r?.env ?? '', threshold: String(Number(r?.threshold ?? 100) / typed(unitOf(known.find((x) => x.name === r?.measure?.metric))).scale), minutes: r?.minutes ?? (startHost ? 2 : 5), channels: r?.channels ?? [], escalate: r?.escalate ?? null, anomaly: r?.anomaly ?? ANOMALY, oddTime: r?.kind === 'anomaly' && !!r.measure, measure: r?.measure ?? start ?? ({ source: 'duration', query: '', metric: '', agg: 'p95', service: '', env: '', group: '' } as Measure) }), []) // eslint-disable-line
  const [v, setV] = useState(first), [done, setDone] = useState(false), [del, setDel] = useState(false), [seen, setSeen] = useState<{ now: number | null; min: number | null; max: number | null } | AnomalySeen | HostSeen | string>(), act = useAct(), toast = useToast()
  const channels = useFits()(every, v.project || null)
  const counts = v.kind === 'above' || v.kind === 'below', measures = metric(v.kind), odd = v.kind === 'anomaly', machine = v.kind === 'host', timed = measures || (odd && v.oddTime), dirty = !done && JSON.stringify(v) !== JSON.stringify(first), places = usePlaces(v.project), metrics = useApi<Metric[]>(measures ? `/metrics?from=7d${v.project ? `&project=${v.project}` : ''}` : null)
  const set = (x: Partial<typeof v>) => setV({ ...v, ...x }), m = v.measure, mUnit = m.source === 'metric' ? unitOf([...(metrics.data ?? []), ...known].find((x) => x.name === m.metric)) : '', limit = typed(mUnit), number = Number(v.threshold.replace(',', '.')) * (measures ? limit.scale : 1), body = () => ({ ...v, name: v.name.trim() || '-', threshold: number || 0, project: v.kind === 'system' ? null : v.project || null, measure: measures ? m : timed ? { ...m, source: 'duration', query: '', metric: '', group: '', agg: m.agg || 'p95' } : null, anomaly: odd ? v.anomaly : null, host: machine ? v.host : null, ...(machine ? { service: '' } : {}) })
  const show = (x: number | null) => (x === null ? '–' : measures ? withUnit(x, m, mUnit) : num(x)), ready = !measures || m.source !== 'metric' || !!m.metric
  // Yazma durunca ölçülür; eşik seçmek için bugünkü sayılar gösterilir
  const asked = JSON.stringify([v.kind, v.query, v.minutes, v.project, v.service, timed && m, odd && v.anomaly, machine && [v.host, v.threshold]])
  useEffect(() => {
    setSeen(undefined)
    if ((!counts && !measures && !odd && !machine) || !ready || (machine && !hostOk(v.host, number))) return
    let live = true
    const x = setTimeout(() => send<{ now: number | null; min: number | null; max: number | null } | AnomalySeen | HostSeen>('POST', '/rules/preview', { ...body(), channels: [], ...(machine ? {} : { threshold: 1 }) }).then((d) => live && setSeen(d), (e) => live && setSeen(`${t('queryError')}: ${tErr(e)}`)), 500)
    return () => { live = false; clearTimeout(x) }
  }, [asked]) // eslint-disable-line
  const save = async (close: () => void) => { if (await act.run(() => (r ? send('PUT', `/rules/${r.id}`, body()) : send('POST', '/rules', body())))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  let shut = () => {}
  return (
    <Drawer title={r ? ruleName(r) : t('newRule')} dirty={dirty} onClose={onClose} actions={r && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="rule-save" disabled={act.busy || !v.name.trim() || (!!v.escalate && !v.escalate.channels.length) || typeof seen === 'string' || !ready || (machine && !hostOk(v.host, number)) || ((counts || measures) && !Number.isFinite(number)) || v.threshold === '' || (!!r && !dirty)} onClick={() => save(close)}>{r ? t('save') : t('create')}</button></> }}>
      <div className="stack" data-tour-scope="rule-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="rule-name" autoComplete="off" maxLength={100} placeholder={t('ruleNameHint')} value={v.name} onChange={(e) => set({ name: e.target.value })} />}</Field>
        {r?.kind !== 'system' && <Field label={t('ruleKind')}>{(id) => <Select id={id} label={t('ruleKind')} tour="rule-kind" width="100%" value={v.kind} onChange={(k) => set({ kind: k as Kind, ...(k === 'anomaly' && !ANOMALY_MINUTES.includes(v.minutes) ? { minutes: 30 } : k === 'host' ? { minutes: HOST_WHATS.find((x) => x.what === v.host.what)!.minutes, threshold: HOST_WHATS.find((x) => x.what === v.host.what)!.threshold } : {}) })} options={(['new_error', 'above', 'below', 'metric_above', 'metric_below', 'anomaly', 'host', ...(system ? [] : ['system'])] as Kind[]).map((k) => ({ value: k, label: t(`kind.${k}` as Key) }))} />}</Field>}
        {v.kind === 'system' && <p className="note">{t('systemRuleText')}</p>}
        {v.kind !== 'system' && <><ProjectField tour="rule-project" value={v.project} onChange={(project) => set({ project })} all={!many || projects.length > 1} />
          {machine ? <HostFields v={v} project={v.project} seen={seen && typeof seen !== 'string' && 'bad' in seen ? seen : undefined} set={set} /> : v.kind === 'new_error' || timed ? <div className="pair even"><ServiceField tour="rule-service" list={places.services} value={v.service} onChange={(service) => set({ service })} /><EnvField tour="rule-env" list={places.envs} value={timed ? m.env : v.env} onChange={(env) => set(timed ? { measure: { ...m, env } } : { env })} /></div> : <ServiceField tour="rule-service" list={places.services} value={v.service} onChange={(service) => set({ service })} />}</>}
        {measures && <MeasureFields m={m} set={(x) => set({ measure: { ...m, ...x } })} tour="rule" sources={['duration', 'metric']} metrics={metrics.data ?? []} />}
        {odd && <AnomalyFields a={v.anomaly} set={(x) => set({ anomaly: { ...v.anomaly, ...x } })} duration={v.oddTime} onDuration={(oddTime) => set({ oddTime, measure: { ...m, agg: ['p50', 'p95', 'p99'].includes(m.agg) ? m.agg : 'p95' } })} agg={m.agg || 'p95'} onAgg={(agg) => set({ measure: { ...m, agg } })} />}
        {(counts || (odd && !timed)) && <Field label={t('ruleQuery')} tip={t(odd ? 'anomalyQueryTip' : 'ruleQueryTip')} error={typeof seen === 'string' ? seen : undefined}>{(id) => <input id={id} className="input mono" data-tour="rule-query" autoComplete="off" spellCheck={false} maxLength={2000} placeholder="service = checkout and level >= error" aria-invalid={typeof seen === 'string'} value={v.query} onChange={(e) => set({ query: e.target.value })} />}</Field>}
        {odd && <><Field label={t('within')}>{(id) => <Select id={id} label={t('within')} tour="rule-minutes" width="100%" value={String(v.minutes)} onChange={(x) => set({ minutes: Number(x) })} options={ANOMALY_MINUTES.map((x) => ({ value: String(x), label: x < 60 ? unit(x, 'minute') : unit(x / 60, 'hour') }))} />}</Field>
          {timed && typeof seen === 'string' && <p className="err" role="alert">{seen}</p>}{seen && typeof seen !== 'string' && 'points' in seen ? <AnomalyPreview d={seen} duration={timed} /> : typeof seen !== 'string' && <p className="soft" role="status">{t('measuring')}</p>}</>}
        {(counts || measures) && <>
          <div className="pair even"><Field label={counts ? t(v.kind === 'above' ? 'moreThan' : 'fewerThan') : t(v.kind === 'metric_above' ? 'above' : 'below') + (m.source === 'duration' ? ' (ms)' : limit.label ? ` (${limit.label})` : '')}>{(id) => <input id={id} className="input" data-tour="rule-threshold" autoComplete="off" inputMode={counts ? 'numeric' : 'decimal'} value={v.threshold} onChange={(e) => set({ threshold: e.target.value.replace(counts ? /\D/g : /[^\d.,-]/g, '').slice(0, 18) })} />}</Field><Field label={t('within')}>{(id) => <Select id={id} label={t('within')} tour="rule-minutes" width="100%" value={String(v.minutes)} onChange={(x) => set({ minutes: Number(x) })} options={[...new Set([...MINUTES, v.minutes])].sort((x, y) => x - y).map((x) => ({ value: String(x), label: x < 60 || x % 60 ? unit(x, 'minute') : unit(x / 60, 'hour') }))} />}</Field></div>
          {measures && typeof seen === 'string' && <p className="err" role="alert">{seen}</p>}
          <p className="soft" role="status">{seen && typeof seen !== 'string' && 'now' in seen ? (measures && seen.now === null && seen.min === null ? t('noMeasure') : tf(measures ? 'previewMeasure' : 'previewText', { now: show(seen.now), min: show(seen.min), max: show(seen.max) })) : typeof seen === 'string' || !ready ? '' : t('measuring')}</p></>}
        {channels.length ? <Checks label={t('sendTo')} tip={t('sendToTip')} tour="rule-channels" value={v.channels} onChange={(x) => set({ channels: x })} items={channels.map((c) => ({ id: c.id, label: c.name, note: kindName(c.kind) + (c.enabled ? '' : `, ${low(t('switchedOff'))}`) }))} /> : <p className="note">{t('noChannelsYet')} {can('alerts.write') && <Link className="link" to="/settings/channels">{t('addChannel')}</Link>}</p>}
        {channels.length > 0 && <EscalateFields value={v.escalate} onChange={(escalate) => set({ escalate })} channels={channels.map((c) => ({ id: c.id, label: c.name, note: kindName(c.kind) + (c.enabled ? '' : `, ${low(t('switchedOff'))}`) }))} />}
        <Switch label={t('enabled')} tour="rule-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} /></div>
      {del && <Confirm text={tf('deleteRule', { name: ruleName(r!) })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/rules/${r!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}
