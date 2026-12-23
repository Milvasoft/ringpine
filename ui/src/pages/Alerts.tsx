import { useEffect, useState } from 'react'
import { NoticeLine, ruleName, useNotices } from '../Account'
import { ago, num, t, tf, type Key } from '../i18n'
import { qs, useApi } from '../lib'
import { send, useAct, useCan } from '../me'
import { Bar, Checks, Confirm, Drawer, Empty, Err, Field, Head, Icon, Link, Select, Switch, useToast } from '../ui'
import { kindName } from './Channels'

type Kind = 'new_error' | 'above' | 'below' | 'system'
interface R { id: string; name: string; kind: Kind; enabled: boolean; query: string; service: string; env: string; threshold: number; minutes: number; channels: string[]; status: string | null; last: string | null }
interface Ch { id: string; name: string; kind: 'email'; enabled: boolean }

const condition = (r: R) => r.kind === 'system' ? t('cond.system') : r.kind === 'new_error' ? t('cond.new') + (r.service || r.env ? ` · ${[r.service, r.env].filter(Boolean).join(', ')}` : '') : tf(r.kind === 'above' ? 'cond.above' : Number(r.threshold) === 1 ? 'cond.none' : 'cond.below', { x: num(r.threshold), m: num(r.minutes) })

const on = (r: R) => r.enabled && r.status === 'firing'

export function Alerts() {
  const can = useCan(), write = can('alerts.write'), r = useApi<R[]>('/rules', 15_000), ch = useApi<Ch[]>(write ? '/channels' : null), [edit, setEdit] = useState<R | 'new' | null>(null), act = useAct()
  const { r: list, all, more, busy, err } = useNotices()
  const flip = (x: R) => act.run(async () => { await send('PUT', `/rules/${x.id}`, { ...x, enabled: !x.enabled }); r.reload() })
  const via = (x: R) => x.channels.map((id) => ch.data?.find((c) => c.id === id)?.name).filter(Boolean).join(', ')
  return (
    <div className="page">
      <Head title={t('alerts')} tip={t('alertsTip')}>{write && <button className="btn primary" data-tour="rule-new" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" />{t('newRule')}</button>}</Head>
      {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
      <div className="two">
        <div className="card"><header><h2>{t('alertRules')}</h2></header><Bar on={r.loading} />{r.data && (r.data.length ? [...r.data].sort((a, b) => Number(on(b)) - Number(on(a)) || ruleName(a).localeCompare(ruleName(b))).map((x) => (
          <div key={x.id} className="item row rule">
            <div className="grow stack" style={{ gap: 3 }}><div className="row wrap" style={{ gap: '2px 8px' }}>{write ? <button className="link plain" onClick={() => setEdit(x)}>{ruleName(x)}</button> : <b>{ruleName(x)}</b>}{on(x) && <span className={'tag ' + (x.kind === 'system' ? 'new' : 'grew')}>{t('firing')}</span>}</div>
              <span className="soft">{condition(x)}</span>{x.query && <span className="tmpl soft any">{x.query}</span>}
              <span className="faint">{x.last ? tf('lastFired', { ago: ago(x.last) }) : t('neverFired')}{write && ch.data && ` · ${via(x) || t('bellOnly')}`}</span></div>
            {write && <button type="button" role="switch" className="switch" aria-checked={x.enabled} aria-label={`${ruleName(x)}: ${t('enabled')}`} disabled={act.busy} onClick={() => flip(x)}><i /></button>}
          </div>)) : <Empty title={t('noRules')} text={t('noRulesText')} />)}</div>
        <div className="card"><header><h2>{t('history')}</h2></header><Bar on={list.loading} />{(list.error ?? err) && <div className="body"><Err e={(list.error ?? err)!} retry={list.reload} /></div>}
          {list.data && (all.length ? <div className="notices">{all.map((n) => <NoticeLine key={n.id} n={n} />)}</div> : <Empty title={t('noNotices')} text={t('noNoticesText')} />)}
          {more && <div className="body"><button className="btn" disabled={busy} onClick={more}>{t('more')}</button></div>}</div>
      </div>
      {edit && <Form r={edit === 'new' ? null : edit} system={!!r.data?.some((x) => x.kind === 'system')} channels={ch.data ?? []} onSaved={r.reload} onClose={() => setEdit(null)} />}
    </div>
  )
}

const MINUTES = [1, 5, 10, 15, 30, 60, 180, 360, 720, 1440]
function Form({ r, system, channels, onSaved, onClose }: { r: R | null; system: boolean; channels: Ch[]; onSaved: () => void; onClose: () => void }) {
  const can = useCan(), first = { name: r ? ruleName(r) : '', kind: r?.kind ?? ('above' as Kind), enabled: r?.enabled ?? true, query: r?.query ?? 'level >= error', service: r?.service ?? '', env: r?.env ?? '', threshold: String(r?.threshold ?? 100), minutes: r?.minutes ?? 5, channels: r?.channels ?? [] }
  const [v, setV] = useState(first), [done, setDone] = useState(false), [del, setDel] = useState(false), [seen, setSeen] = useState<{ now: number; min: number; max: number } | string>(), act = useAct(), toast = useToast()
  const services = useApi<{ service: string; env: string }[]>('/services' + qs({ from: '7d' })), counts = v.kind === 'above' || v.kind === 'below', dirty = !done && JSON.stringify(v) !== JSON.stringify(first)
  const set = (x: Partial<typeof v>) => setV({ ...v, ...x }), body = () => ({ ...v, threshold: Number(v.threshold) || 0 })
  // Yazma durunca ölçülür; eşik seçmek için bugünkü sayılar gösterilir
  useEffect(() => {
    setSeen(undefined)
    if (!counts) return
    let live = true
    const x = setTimeout(() => send<{ now: number; min: number; max: number }>('POST', '/rules/preview', { kind: 'above', query: v.query, threshold: 1, minutes: v.minutes }).then((d) => live && setSeen(d), (e) => live && setSeen(`${t('queryError')}: ${e.message}`)), 500)
    return () => { live = false; clearTimeout(x) }
  }, [counts, v.query, v.minutes])
  const save = async (close: () => void) => { if (await act.run(() => (r ? send('PUT', `/rules/${r.id}`, body()) : send('POST', '/rules', body())))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const pick = (list: string[], now: string) => [...new Set([...list, now])].filter(Boolean).sort().map((s) => ({ value: s, label: s }))
  let shut = () => {}
  return (
    <Drawer title={r ? ruleName(r) : t('newRule')} dirty={dirty} onClose={onClose} actions={r && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="rule-save" disabled={act.busy || !v.name.trim() || (counts && typeof seen === 'string') || (!!r && !dirty)} onClick={() => save(close)}>{r ? t('save') : t('create')}</button></> }}>
      <div className="stack" data-tour-scope="rule-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="rule-name" autoComplete="off" maxLength={100} placeholder={t('ruleNameHint')} value={v.name} onChange={(e) => set({ name: e.target.value })} />}</Field>
        {r?.kind !== 'system' && <Field label={t('ruleKind')}>{(id) => <Select id={id} label={t('ruleKind')} tour="rule-kind" width="100%" value={v.kind} onChange={(k) => set({ kind: k as Kind })} options={(['new_error', 'above', 'below', ...(system ? [] : ['system'])] as Kind[]).map((k) => ({ value: k, label: t(`kind.${k}` as Key) }))} />}</Field>}
        {v.kind === 'system' && <p className="note">{t('systemRuleText')}</p>}
        {v.kind === 'new_error' && <div className="pair even"><Field label={t('service')}>{(id) => <Select id={id} label={t('service')} tour="rule-service" width="100%" value={v.service} onChange={(service) => set({ service })} options={[{ value: '', label: t('allServices') }, ...pick(services.data?.map((s) => s.service) ?? [], v.service)]} />}</Field><Field label={t('env')}>{(id) => <Select id={id} label={t('env')} tour="rule-env" width="100%" value={v.env} onChange={(env) => set({ env })} options={[{ value: '', label: t('allEnvs') }, ...pick(services.data?.map((s) => s.env) ?? [], v.env)]} />}</Field></div>}
        {counts && <>
          <Field label={t('ruleQuery')} tip={t('ruleQueryTip')} error={typeof seen === 'string' ? seen : undefined}>{(id) => <input id={id} className="input mono" data-tour="rule-query" autoComplete="off" spellCheck={false} maxLength={2000} placeholder="service = checkout and level >= error" aria-invalid={typeof seen === 'string'} value={v.query} onChange={(e) => set({ query: e.target.value })} />}</Field>
          <div className="pair even"><Field label={t(v.kind === 'above' ? 'moreThan' : 'fewerThan')}>{(id) => <input id={id} className="input" data-tour="rule-threshold" autoComplete="off" inputMode="numeric" value={v.threshold} onChange={(e) => set({ threshold: e.target.value.replace(/\D/g, '').slice(0, 12) })} />}</Field><Field label={t('within')}>{(id) => <Select id={id} label={t('within')} tour="rule-minutes" width="100%" value={String(v.minutes)} onChange={(m) => set({ minutes: Number(m) })} options={[...new Set([...MINUTES, v.minutes])].sort((a, b) => a - b).map((m) => ({ value: String(m), label: m < 60 ? tf('minutesN', { n: m }) : tf('hoursN', { n: num(m / 60) }) }))} />}</Field></div>
          <p className="soft" role="status">{seen && typeof seen !== 'string' ? tf('previewText', { now: num(seen.now), min: num(seen.min), max: num(seen.max) }) : typeof seen === 'string' ? '' : t('measuring')}</p></>}
        {channels.length ? <Checks label={t('sendTo')} tip={t('sendToTip')} tour="rule-channels" value={v.channels} onChange={(x) => set({ channels: x })} items={channels.map((c) => ({ id: c.id, label: c.name, note: kindName(c.kind) + (c.enabled ? '' : `, ${t('switchedOff').toLocaleLowerCase()}`) }))} /> : <p className="note">{t('noChannelsYet')} {can('settings.manage') && <Link className="link" to="/settings/channels">{t('addChannel')}</Link>}</p>}
        <Switch label={t('enabled')} tour="rule-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} /></div>
      {del && <Confirm text={tf('deleteRule', { name: ruleName(r!) })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/rules/${r!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}
