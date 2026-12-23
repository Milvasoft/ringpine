import { useEffect, useState } from 'react'
import { ruleName } from '../Account'
import { ago, LANGS, low, t, tErr, tf, when } from '../i18n'
import { ApiError, useApi, useProjects } from '../lib'
import { send, useAct, useCan } from '../me'
import { local, parse } from '../range'
import { Bar, Checks, Confirm, Drawer, Empty, Err, Field, Head, Icon, Link, Segments, Select, Switch, Tabs, useToast } from '../ui'
import { AlertTabs, ClockField, dayName, DayPicks, DAYS, daysText, hhmm, minutesOf, myZone, placeText, ServicesField, useAlertTab, via, ZoneField } from './AlertBits'
import { Alerts } from './Alerts'
import { kindName, useFits } from './Channels'
import { EnvField, ProjectField, usePlaces } from './Places'

export function AlertsPage() { const tab = useAlertTab(); return tab === 'maintenance' ? <Quiet /> : tab === 'reports' ? <ReportsTab /> : <Alerts /> }
const useProjectName = () => { const { all, many } = useProjects(); return (id: string | null) => (!many && !id ? '' : id ? all.find((p) => p.id === id)?.name ?? id : t('allProjects')) }

// ---- bakım zamanları
interface S { mine: boolean; id: string; name: string; enabled: boolean; rules: string[]; project: string | null; services: string[]; weekly: boolean; from: string | null; to: string | null; days: number[]; start: number; minutes: number; zone: string; by: string; until: string | null; over: boolean }
interface R { id: string; name: string; mine: boolean }

function Quiet() {
  const write = useCan()('alerts.write'), r = useApi<S[]>('/silences', 30_000), rules = useApi<R[]>('/rules'), [edit, setEdit] = useState<S | 'new' | null>(null), act = useAct(), pname = useProjectName()
  const flip = (s: S) => act.run(async () => { await send('PUT', `/silences/${s.id}`, { ...s, enabled: !s.enabled }); r.reload() })
  const time = (s: S) => (s.weekly ? `${daysText(s.days)}, ${hhmm(s.start)} – ${hhmm(s.start + s.minutes)}${s.zone === myZone() ? '' : ` (${s.zone})`}` : `${when(s.from!)} – ${when(s.to!)}`)
  const what = (s: S) => [s.rules.map((id) => rules.data?.find((x) => x.id === id)).filter((x) => !!x).map(ruleName).join(', ') || t('notifyAllRules'), (s.project || s.services.length > 0) && placeText(pname(s.project), s.services)].filter(Boolean).join(' · ')
  return (
    <div className="page">
      <Head title={t('alerts')} tip={t('notifyQuietTip')}>{write && <button className="btn primary" data-tour="maintenance-new" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" />{t('notifyNewQuiet')}</button>}</Head>
      <AlertTabs />
      {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
      <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? r.data.map((s) => (
        <div key={s.id} className="item row rule">
          <div className="grow stack" style={{ gap: 3 }}><div className="row wrap" style={{ gap: '2px 8px' }}>{s.mine ? <button className="link plain" onClick={() => setEdit(s)}>{s.name}</button> : <b>{s.name}</b>}{s.until && <span className="tag grew">{tf('notifyQuietNow', { t: when(s.until) })}</span>}{s.over && <span className="tag">{t('notifyQuietOver')}</span>}</div>
            <span className="soft">{time(s)}</span><span className="faint any">{what(s)}</span></div>
          {s.mine && !s.over && <button type="button" role="switch" className="switch" aria-checked={s.enabled} aria-label={`${s.name}: ${t('enabled')}`} disabled={act.busy} onClick={() => flip(s)}><i /></button>}
        </div>)) : <Empty title={t('notifyNoQuiet')} text={t('notifyNoQuietText')} />)}</div>
      {edit && <QuietForm s={edit === 'new' ? null : edit} rules={rules.data ?? []} onSaved={r.reload} onClose={() => setEdit(null)} />}
    </div>
  )
}

function QuietForm({ s, rules, onSaved, onClose }: { s: S | null; rules: R[]; onSaved: () => void; onClose: () => void }) {
  const [first] = useState(() => ({ name: s?.name ?? '', enabled: s?.enabled ?? true, rules: s?.rules ?? [], project: s?.project ?? '', services: s?.services ?? [], weekly: s?.weekly ?? false, from: local(s?.from ? new Date(s.from) : new Date()), to: local(s?.to ? new Date(s.to) : new Date(Date.now() + 2 * 3600e3)), days: s?.weekly ? s.days : [0], start: hhmm(s?.weekly ? s.start : 120), end: hhmm(s?.weekly ? s.start + s.minutes : 240), zone: s?.weekly ? s.zone : myZone() }))
  const [v, setV] = useState(first), [done, setDone] = useState(false), [del, setDel] = useState(false), act = useAct(), toast = useToast(), places = usePlaces(v.project), { many, all } = useProjects()
  const set = (x: Partial<typeof v>) => setV({ ...v, ...x }), dirty = !done && JSON.stringify(v) !== JSON.stringify(first)
  const from = parse(v.from), to = parse(v.to), start = minutesOf(v.start), end = minutesOf(v.end), minutes = start === null || end === null ? 0 : (end - start + 1440) % 1440 || 1440
  const wrong = !v.weekly && from && to && from >= to, ready = v.name.trim() && (v.weekly ? v.days.length && minutes >= 5 : from && to && !wrong)
  // Değişmeyen bitiş saniyesiyle gönderilir; geçmiş bakımın adı da düzeltilebilsin
  const iso = (text: string, was: string, old: string | null | undefined, d: Date | null) => (old && text === was ? old : d?.toISOString() ?? null)
  const body = () => ({ name: v.name, enabled: v.enabled, rules: v.rules, project: v.project || null, services: v.services, weekly: v.weekly, from: v.weekly ? null : iso(v.from, first.from, s?.from, from), to: v.weekly ? null : iso(v.to, first.to, s?.to, to), days: v.days, start: start ?? 0, minutes, zone: v.weekly ? v.zone : 'UTC' })
  const save = async (close: () => void) => { if (await act.run(() => (s ? send('PUT', `/silences/${s.id}`, body()) : send('POST', '/silences', body())))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const time = (k: 'from' | 'to', bad?: string) => <Field label={t(k)} tip={k === 'from' ? `${t('localTime')}. ${t('badTime')}` : undefined} error={bad}>{(id) => <input id={id} className="input mono" data-tour={`maintenance-${k}`} autoComplete="off" value={v[k]} onChange={(e) => set({ [k]: e.target.value })} />}</Field>
  let shut = () => {}
  return (
    <Drawer title={s ? s.name : t('notifyNewQuiet')} dirty={dirty} onClose={onClose} actions={s && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="maintenance-save" disabled={act.busy || !ready || (!!s && !dirty)} onClick={() => save(close)}>{s ? t('save') : t('create')}</button></> }}>
      <div className="stack" data-tour-scope="maintenance-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="maintenance-name" autoComplete="off" maxLength={100} placeholder={t('notifyQuietHint')} value={v.name} onChange={(e) => set({ name: e.target.value })} />}</Field>
        <div className="field"><div className="label">{t('notifyRepeat')}</div><Segments label={t('notifyRepeat')} tour="maintenance-repeat" value={v.weekly ? 'week' : 'once'} items={[{ id: 'once', label: t('notifyOnce') }, { id: 'week', label: t('notifyWeekly') }]} onChange={(x) => set({ weekly: x === 'week' })} /></div>
        {v.weekly ? <><DayPicks tour="maintenance-days" value={v.days} onChange={(days) => set({ days })} />
          <div className="pair even"><ClockField label={t('from')} tour="maintenance-start" value={v.start} onChange={(x) => set({ start: x })} /><ClockField label={t('to')} tour="maintenance-end" value={v.end} onChange={(x) => set({ end: x })} /></div>
          {start !== null && end !== null && end <= start && <p className="soft">{t('notifyNextDay')}</p>}<ZoneField tour="maintenance-zone" value={v.zone} onChange={(zone) => set({ zone })} /></>
          : <div className="pair even">{time('from', v.from && !from ? t('badTime') : undefined)}{time('to', v.to && !to ? t('badTime') : wrong ? t('rangeOrder') : undefined)}</div>}
        <ProjectField tour="maintenance-project" value={v.project} onChange={(project) => set({ project })} all={!many || all.length > 1} />
        <ServicesField tour="maintenance-services" known={places.services} value={v.services} onChange={(services) => set({ services })} />
        {rules.some((x) => x.mine) && <Checks label={t('alertRules')} tip={t('notifyQuietRulesTip')} tour="maintenance-rules" value={v.rules} onChange={(x) => set({ rules: x })} items={rules.filter((x) => x.mine || v.rules.includes(x.id)).map((x) => ({ id: x.id, label: ruleName(x) }))} />}
        <Switch label={t('enabled')} tour="maintenance-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} /></div>
      {del && <Confirm text={tf('notifyDelQuiet', { name: s!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/silences/${s!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}

// ---- düzenli özetler
interface Rep { id: string; name: string; enabled: boolean; weekly: boolean; day: number; time: number; zone: string; project: string | null; services: string[]; env: string; channels: string[]; language: string; next: string | null; last: { time: string; error: string } | null }
interface Ch { id: string; name: string; kind: 'email'; enabled: boolean; project?: string | null }

function ReportsTab() {
  const r = useApi<Rep[]>('/reports', 60_000), ch = useApi<Ch[]>('/channels'), [edit, setEdit] = useState<Rep | 'new' | null>(null), [ask, setAsk] = useState<Rep | null>(null), [sent, setSent] = useState<{ sent: string[]; failed: { name: string; error: string }[] }>(), act = useAct(), pname = useProjectName(), toast = useToast()
  const flip = (x: Rep) => act.run(async () => { await send('PUT', `/reports/${x.id}`, { ...x, enabled: !x.enabled }); r.reload() })
  const now = (x: Rep) => act.run(async () => { setSent(undefined); const d = await send<{ sent: string[]; failed: { name: string; error: string }[] }>('POST', `/reports/${x.id}/send`); setSent(d); if (d.sent.length) toast(tf('notifySent', { to: d.sent.join(', ') })) })
  return (
    <div className="page">
      <Head title={t('alerts')} tip={t('notifyReportsTip')}><button className="btn primary" data-tour="report-new" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" />{t('notifyNewReport')}</button></Head>
      <AlertTabs />
      {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
      {sent && (sent.failed.length > 0 || !sent.sent.length) && <p className="note bad any" role="alert">{sent.failed.length ? sent.failed.map((f) => `${f.name}: ${tErr({ message: f.error })}`).join(' · ') : t('notifySentNone')}</p>}
      <div className="card"><Bar on={r.loading || act.busy} />{r.data && (r.data.length ? r.data.map((x) => (
        <div key={x.id} className="item row rule">
          <div className="grow stack" style={{ gap: 3 }}><div className="row wrap" style={{ gap: '2px 8px' }}><button className="link plain" onClick={() => setEdit(x)}>{x.name}</button>{(x.project || x.services.length > 0) && <span className="tag">{placeText(pname(x.project), x.services)}</span>}</div>
            <span className="soft">{tf(x.weekly ? 'notifyEachWeek' : 'notifyEachDay', { day: dayName(x.day), t: hhmm(x.time) })}{x.zone !== myZone() && ` (${x.zone})`}{ch.data && ` · ${via(x.channels, ch.data)}`}</span>
            <span className={x.last?.error ? 'err any' : 'faint'}>{x.last ? `${t('lastSent')}: ${ago(x.last.time)}${x.last.error ? `. ${tErr({ message: x.last.error })}` : ''}` : t('notifyNeverSent')}{x.next && ` · ${tf('notifyNext', { t: when(x.next) })}`}</span></div>
          <button className="btn small" data-tour="report-send" data-tour-act="never" aria-label={`${t('notifySendNow')}: ${x.name}`} disabled={act.busy} onClick={() => setAsk(x)}>{t('notifySendNow')}</button>
          <button type="button" role="switch" className="switch" aria-checked={x.enabled} aria-label={`${x.name}: ${t('enabled')}`} disabled={act.busy} onClick={() => flip(x)}><i /></button>
        </div>)) : <Empty title={t('notifyNoReports')} text={t('notifyNoReportsText')} />)}</div>
      {ask && <Confirm text={tf('notifySendAsk', { name: ask.name, to: ask.channels.map((id) => ch.data?.find((c) => c.id === id)?.name).filter(Boolean).join(', ') })} yes={t('notifySendNow')} onYes={() => now(ask)} onClose={() => setAsk(null)} />}
      {edit && <ReportForm x={edit === 'new' ? null : edit} channels={(ch.data ?? []).filter((c) => (c.kind as string) !== 'pagerduty')} onSaved={r.reload} onClose={() => setEdit(null)} />}
    </div>
  )
}

function ReportForm({ x, channels: every, onSaved, onClose }: { x: Rep | null; channels: Ch[]; onSaved: () => void; onClose: () => void }) {
  const [first] = useState(() => ({ name: x?.name ?? '', enabled: x?.enabled ?? true, weekly: x?.weekly ?? false, day: x?.weekly ? x.day : 1, time: hhmm(x?.time ?? 540), zone: x?.zone ?? myZone(), project: x?.project ?? '', services: x?.services ?? [], env: x?.env ?? '', channels: x?.channels ?? [], language: x?.language ?? '' }))
  const [v, setV] = useState(first), [tab, setTab] = useState('form'), [done, setDone] = useState(false), [del, setDel] = useState(false), act = useAct(), toast = useToast(), places = usePlaces(v.project), can = useCan(), { many, all } = useProjects()
  const set = (y: Partial<typeof v>) => setV({ ...v, ...y }), dirty = !done && JSON.stringify(v) !== JSON.stringify(first), at = minutesOf(v.time), ready = v.name.trim() && at !== null && v.channels.length > 0
  const body = () => ({ ...v, time: at ?? 540, project: v.project || null }), channels = useFits()(every, v.project || null)
  const save = async (close: () => void) => { if (await act.run(() => (x ? send('PUT', `/reports/${x.id}`, body()) : send('POST', '/reports', body())))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  let shut = () => {}
  return (
    <Drawer title={x ? x.name : t('notifyNewReport')} dirty={dirty} onClose={onClose} actions={x && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="report-save" disabled={act.busy || !ready || (!!x && !dirty)} onClick={() => save(close)}>{x ? t('save') : t('create')}</button></> }}>
      <div className="stack" style={{ gap: 16 }}><Tabs value={tab} items={[{ id: 'form', label: t('notifySetup'), tour: 'report-tab-setup' }, { id: 'preview', label: t('preview'), tour: 'report-tab-preview' }]} onChange={setTab} />
      {act.err && <Err e={act.err} />}
      {tab === 'preview' ? <Preview body={body()} /> : <div className="stack" data-tour-scope="report-form" style={{ gap: 16 }}>
        <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="report-name" autoComplete="off" maxLength={100} placeholder={t('notifyReportHint')} value={v.name} onChange={(e) => set({ name: e.target.value })} />}</Field>
        <div className="field"><div className="label">{t('notifyRepeat')}</div><Segments label={t('notifyRepeat')} tour="report-repeat" value={v.weekly ? 'week' : 'day'} items={[{ id: 'day', label: t('notifyDaily') }, { id: 'week', label: t('notifyWeekly') }]} onChange={(y) => set({ weekly: y === 'week' })} /></div>
        <div className={v.weekly ? 'pair' : ''}>{v.weekly && <Field label={t('notifyDay')}>{(id) => <Select id={id} label={t('notifyDay')} tour="report-day" width="100%" value={String(v.day)} onChange={(d) => set({ day: Number(d) })} options={DAYS.map((d) => ({ value: String(d), label: dayName(d) }))} />}</Field>}<ClockField label={t('atHour')} tour="report-time" value={v.time} onChange={(time) => set({ time })} /></div>
        <ZoneField tour="report-zone" value={v.zone} onChange={(zone) => set({ zone })} />
        <ProjectField tour="report-project" value={v.project} onChange={(project) => set({ project })} all={!many || all.length > 1} />
        <ServicesField tour="report-services" known={places.services} value={v.services} onChange={(services) => set({ services })} />
        <EnvField tour="report-env" list={places.envs} value={v.env} onChange={(env) => set({ env })} />
        <Field label={t('language')}>{(id) => <Select id={id} label={t('language')} tour="report-language" width="100%" value={v.language} onChange={(language) => set({ language })} options={[{ value: '', label: t('notifyGeneralLanguage') }, ...LANGS.map((l) => ({ value: l.id, label: l.name }))]} />}</Field>
        {channels.length ? <Checks label={t('notifySendTo')} tour="report-channels" value={v.channels} onChange={(y) => set({ channels: y })} items={channels.map((c) => ({ id: c.id, label: c.name, note: kindName(c.kind) + (c.enabled ? '' : `, ${low(t('switchedOff'))}`) }))} /> : <p className="note">{t('notifyNeedsChannel')} {can('alerts.write') && <Link className="link" to="/settings/channels">{t('addChannel')}</Link>}</p>}
        <Switch label={t('enabled')} tour="report-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} /></div>}</div>
      {del && <Confirm text={tf('notifyDelReport', { name: x!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/reports/${x!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}

interface Content { title: string; period: string; totals: { name: string; value: string; note: string }[]; sections: { title: string; empty: string; rows: { text: string; value: string; note: string }[] }[] }
/** Şu anki verilerle, henüz kaydedilmemiş ayarlarla. */
function Preview({ body }: { body: object }) {
  const [d, setD] = useState<Content>(), [err, setErr] = useState<ApiError>(), [n, again] = useState(0)
  useEffect(() => { let live = true; setErr(undefined); send<Content>('POST', '/reports/preview', body).then((x) => live && setD(x), (e) => live && setErr(e as ApiError)); return () => { live = false } }, [n]) // eslint-disable-line
  return <div className="stack" style={{ gap: 16 }}><Bar on={!d && !err} />{err && <Err e={err} retry={() => again(n + 1)} />}
    {d && <><div><h2 className="any">{d.title}</h2><p className="faint">{d.period}</p></div>
      <div className="reporttotals">{d.totals.map((x) => <div key={x.name}><span className="soft">{x.name}</span><b>{x.value}</b><span className="faint">{x.note}</span></div>)}</div>
      {d.sections.map((s) => <section key={s.title}><h3>{s.title}</h3>{s.rows.length ? <ul className="reportrows">{s.rows.map((x, i) => <li key={i}><span className="grow any">{x.text}{x.note && <span className="faint">{x.note}</span>}</span><b>{x.value}</b></li>)}</ul> : <p className="soft">{s.empty}</p>}</section>)}</>}</div>
}
