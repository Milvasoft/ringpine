import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { num, t, tErr, tf, type Key } from '../i18n'
import { useApi, type ApiError } from '../lib'
import { send, useAct } from '../me'
import { Bar, Confirm, Drawer, Empty, Err, Field, Head, Icon, Lv, ProjectTag, Checks, Select, Switch, useToast } from '../ui'
import { EnvField, NumField, ProjectField, ServiceField, usePlaces } from './Places'

type Level = 'trace' | 'debug' | 'info' | 'warn' | 'error' | 'fatal'
const LEVELS: Level[] = ['trace', 'debug', 'info', 'warn', 'error', 'fatal'], KINDS = ['extract', 'drop', 'field', 'mask', 'metric'] as const, READ = ['grok', 'regex', 'logfmt', 'json'] as const, CHANGE = ['set', 'rename', 'copy', 'remove'] as const
type Kind = (typeof KINDS)[number]
interface R { id: string; name: string; enabled: boolean; kind: Kind; project: string | null; service: string; env: string; levels: string[]; query: string; method: string; field: string; to: string; pattern: string; keep: number; fields: string[]; matched: number; dropped: number; failed: number }
interface Data { rules: R[]; patterns: { name: string; example: string }[] }
interface Seen { scanned: number; matched: number; dropped: number; failed: number; partial: boolean; rows: { id: string; ts: string; level: Level; service: string; message: string; outcome: 'none' | 'matched' | 'dropped' | 'failed'; changes: { field: string; before: string | null; after: string | null }[]; labels: Record<string, string> | null }[] }

const kindName = (k: Kind) => t(`processingKind.${k}` as Key), list = (s: string) => s.split(',').map((x) => x.trim()).filter(Boolean)
const about = (r: R) =>
  r.kind === 'extract' ? tf('processingAboutExtract', { field: r.field, how: t(`processingRead.${r.method}` as Key) })
  : r.kind === 'drop' ? (r.keep ? tf('processingAboutKeep', { n: num(r.keep) }) : t('processingAboutDrop'))
  : r.kind === 'field' ? tf(`processingAbout.${r.method}` as Key, { field: r.field, to: r.to })
  : r.kind === 'mask' ? tf('processingAboutMask', { what: [...r.fields, ...(r.pattern ? [t('processingPatternWord')] : [])].join(', ') })
  : tf('processingAboutMetric', { name: r.to })
const place = (r: R) => [r.service, r.env, r.levels.join(', ')].filter(Boolean).join(' · ')

export function Processing() {
  const r = useApi<Data>('/processing'), [edit, setEdit] = useState<R | 'new' | null>(null), [moved, setMoved] = useState<R[] | null>(null), act = useAct()
  const rules = moved ?? r.data?.rules ?? [], keep = useRef<{ id: string; up: boolean } | null>(null), box = useRef<HTMLDivElement>(null)
  useEffect(() => setMoved(null), [r.data])
  // Satır yer değiştirince odak düğmede kalsın; kenara gelen satırda öbür yönün düğmesine geçer
  useLayoutEffect(() => {
    const k = keep.current
    if (!k) return
    keep.current = null
    const b = [...(box.current?.querySelectorAll<HTMLButtonElement>(`[data-row="${k.id}"] [data-move]`) ?? [])]
    ;(b.find((x) => x.dataset.move === (k.up ? 'up' : 'down') && !x.disabled) ?? b.find((x) => !x.disabled))?.focus()
  }, [moved])
  const move = async (i: number, to: number) => {
    if (act.busy || moved) return
    const next = [...rules], [x] = next.splice(i, 1)
    next.splice(to, 0, x)
    keep.current = { id: x.id, up: to < i }
    setMoved(next)
    if (!(await act.run(() => send('PUT', '/processing/order', { ids: next.map((y) => y.id) })))) setMoved(null)
    r.reload()
  }
  const flip = async (x: R) => { await act.run(() => send('PUT', `/processing/${x.id}/enabled`, { enabled: !x.enabled })); r.reload() }
  return <>
    <Head title={t('processing')} tip={t('processingTip')}><button className="btn primary" data-tour="processing-new" aria-haspopup="dialog" disabled={!r.data} onClick={() => setEdit('new')}><Icon n="plus" />{t('newRule')}</button></Head>
    {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.error ? r.reload : undefined} />}
    <div className="card" ref={box}><Bar on={r.loading} />{r.data && (rules.length ? <>
      {rules.map((x, i) => (
        <div key={x.id} className="item row rule" data-row={x.id}>
          <span className="faint mono" aria-hidden="true">{i + 1}</span>
          <div className="grow stack" style={{ gap: 3 }}>
            <div className="row wrap" style={{ gap: '2px 8px' }}><button className="link plain any" aria-haspopup="dialog" onClick={() => setEdit(x)}>{x.name}</button>{x.project !== null && <ProjectTag id={x.project} />}</div>
            <span className="soft any">{about(x)}{place(x) && <span className="faint"> · {place(x)}</span>}</span>
            {x.query && <span className="tmpl soft any">{x.query}</span>}
            <span className="faint">{x.matched || x.failed ? <>{tf('processingMatched', { n: num(x.matched) })}{x.dropped > 0 && ` · ${tf('processingDropped', { n: num(x.dropped) })}`}{x.failed > 0 && <span className="procwarn"> · {tf('processingFailed', { n: num(x.failed) })}</span>}</> : t('processingNoCount')}</span>
          </div>
          <span className="row" style={{ gap: 0 }}>
            <button className="btn ghost small icon" data-move="up" aria-label={`${t('moveUp')}: ${x.name}`} title={t('moveUp')} disabled={!i} onClick={() => move(i, i - 1)}><Icon n="up" s={14} /></button>
            <button className="btn ghost small icon" data-move="down" aria-label={`${t('moveDown')}: ${x.name}`} title={t('moveDown')} disabled={i === rules.length - 1} onClick={() => move(i, i + 1)}><Icon n="down" s={14} /></button>
          </span>
          <button type="button" role="switch" className="switch" aria-checked={x.enabled} aria-label={`${x.name}: ${t('enabled')}`} disabled={act.busy} onClick={() => flip(x)}><i /></button>
        </div>))}
      <p className="faint procfoot">{t('processingWeek')}</p></> : <Empty title={t('processingEmpty')} text={t('processingEmptyText')} />)}</div>
    {edit && <Form r={edit === 'new' ? null : edit} patterns={r.data?.patterns ?? []} onSaved={r.reload} onClose={() => setEdit(null)} />}
  </>
}

function Form({ r, patterns, onSaved, onClose }: { r: R | null; patterns: Data['patterns']; onSaved: () => void; onClose: () => void }) {
  const first = useMemo(() => ({ name: r?.name ?? '', enabled: r?.enabled ?? true, kind: r?.kind ?? ('extract' as Kind), project: r?.project ?? '', service: r?.service ?? '', env: r?.env ?? '', levels: r?.levels ?? [], query: r?.query ?? '', method: r?.method || 'grok', field: r?.field ?? '', to: r?.to ?? '', pattern: r?.pattern ?? '', keep: String(r?.keep ?? 0), fields: (r?.fields ?? []).join(', ') }), []) // eslint-disable-line
  const [v, setV] = useState(first), [done, setDone] = useState(false), [del, setDel] = useState(false), act = useAct(), toast = useToast(), places = usePlaces(v.project)
  const set = (x: Partial<typeof v>) => setV({ ...v, ...x }), dirty = !done && JSON.stringify(v) !== JSON.stringify(first), k = v.kind, m = v.method, keep = Number(v.keep.replace(',', '.'))
  const withPattern = k === 'mask' || (k === 'extract' && (m === 'grok' || m === 'regex'))
  const body = () => ({ ...v, project: v.project || null, method: k === 'extract' || k === 'field' ? m : '', field: v.field.trim(), to: v.to.trim(), pattern: withPattern ? v.pattern : '', keep: k === 'drop' ? keep : 0, fields: k === 'mask' || k === 'metric' ? list(v.fields) : [] })
  const keepBad = k === 'drop' && (v.keep === '' || !(keep >= 0 && keep < 100))
  const ready = k === 'extract' ? !withPattern || !!v.pattern.trim() : k === 'drop' ? !keepBad : k === 'field' ? !!v.field.trim() && (m === 'remove' || !!v.to.trim()) : k === 'mask' ? !!v.pattern.trim() || !!list(v.fields).length : !!v.to.trim()
  const seen = usePreview(ready ? body() : null), queryError = seen.error?.position !== undefined ? `${t('queryError')}: ${tErr(seen.error)}` : undefined
  const save = async (close: () => void) => { if (await act.run(() => (r ? send('PUT', `/processing/${r.id}`, body()) : send('POST', '/processing', body())))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const text = (f: 'field' | 'to' | 'fields', label: Key, tour: string, hint = '', tip?: Key) => <Field label={t(label)} tip={tip && t(tip)}>{(id) => <input id={id} className="input mono" data-tour={tour} autoComplete="off" spellCheck={false} maxLength={f === 'fields' ? 2000 : 200} placeholder={hint} value={v[f]} onChange={(e) => set({ [f]: e.target.value })} />}</Field>
  // İşlem değişince önceki işlemin değerleri yeni alanlara taşınmasın
  const pick = (kind: Kind) => set({ kind, method: kind === 'field' ? 'set' : 'grok', field: '', to: '', pattern: '', fields: '', ...(kind === r?.kind ? { method: first.method, field: first.field, to: first.to, pattern: first.pattern, fields: first.fields } : {}) })
  let shut = () => {}
  return (
    <Drawer title={r ? r.name : t('newRule')} dirty={dirty} onClose={onClose} actions={r && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="processing-save" disabled={act.busy || !v.name.trim() || !ready || !!seen.error || (!!r && !dirty)} onClick={() => save(close)}>{r ? t('save') : t('create')}</button></> }}>
      <div className="stack" data-tour-scope="processing-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="processing-name" autoComplete="off" maxLength={100} placeholder={t('processingNameHint')} value={v.name} onChange={(e) => set({ name: e.target.value })} />}</Field>
        <h3>{t('processingWhen')}</h3>
        <ProjectField tour="processing-project" value={v.project} onChange={(project) => set({ project })} />
        <div className="pair even"><ServiceField tour="processing-service" tip={t('servicePrefixTip')} list={places.services} value={v.service} onChange={(service) => set({ service })} /><EnvField tour="processing-env" list={places.envs} value={v.env} onChange={(env) => set({ env })} /></div>
        <div className="proclevels"><Checks label={t('levels')} tip={t('levelsTip')} tour="processing-levels" value={v.levels} onChange={(levels) => set({ levels })} items={LEVELS.map((l) => ({ id: l, label: l }))} /></div>
        <Field label={t('ruleQuery')} tip={t('processingQueryTip')} error={queryError}>{(id) => <input id={id} className="input mono" data-tour="processing-query" autoComplete="off" spellCheck={false} maxLength={2000} placeholder='message ~ "health check"' aria-invalid={!!queryError} value={v.query} onChange={(e) => set({ query: e.target.value })} />}</Field>
        <h3>{t('processingThen')}</h3>
        <Field label={t('processingAction')}>{(id) => <><Select id={id} label={t('processingAction')} tour="processing-kind" width="100%" value={k} onChange={(x) => pick(x as Kind)} options={KINDS.map((x) => ({ value: x, label: kindName(x) }))} /><span className="faint">{t(`processingKindNote.${k}` as Key)}</span></>}</Field>
        {k === 'extract' && <Field label={t('processingFormat')}>{(id) => <><Select id={id} label={t('processingFormat')} tour="processing-method" width="100%" value={m} onChange={(method) => set({ method })} options={READ.map((x) => ({ value: x, label: t(`processingRead.${x}` as Key) }))} /><span className="faint any">{t(`processingReadNote.${m}` as Key)}</span></>}</Field>}
        {k === 'field' && <Field label={t('processingChange')}>{(id) => <Select id={id} label={t('processingChange')} tour="processing-method" width="100%" value={m} onChange={(method) => set({ method })} options={CHANGE.map((x) => ({ value: x, label: t(`processingChange.${x}` as Key) }))} />}</Field>}
        {k === 'field' && <div className={m === 'remove' ? undefined : 'pair even'}>{text('field', m === 'copy' || m === 'rename' ? 'processingFrom' : 'processingField', 'processing-field', m === 'set' ? 'team' : 'usr_id', 'processingFieldTip')}{m !== 'remove' && text('to', m === 'set' ? 'processingValue' : 'processingTo', 'processing-to', m === 'set' ? 'payments' : 'user_id')}</div>}
        {k === 'mask' && text('fields', 'processingMaskFields', 'processing-fields', 'card_no, customer.phone', 'processingMaskFieldsTip')}
        {withPattern && <Field label={t(m === 'grok' && k === 'extract' ? 'processingGrok' : 'processingRegex')} tip={t(k === 'mask' ? 'processingMaskPatternTip' : m === 'grok' ? 'processingGrokTip' : 'processingRegexTip')}>{(id) => <textarea id={id} className="input mono" data-tour="processing-pattern" rows={3} spellCheck={false} maxLength={2000} placeholder={k === 'mask' ? 'CUST-[0-9]{6}' : m === 'grok' ? '%{IP:client} %{METHOD:method} %{PATH:path} %{INT:status}' : 'took (?<elapsed>[0-9]+) ms'} value={v.pattern} onChange={(e) => set({ pattern: e.target.value.replace(/[\r\n\t]+/g, ' ') })} />}</Field>}
        {k === 'extract' && m === 'grok' && <Known patterns={patterns} onPick={(name) => set({ pattern: `${v.pattern}${v.pattern && !v.pattern.endsWith(' ') ? ' ' : ''}%{${name}:${name.toLowerCase()}}` })} />}
        {k === 'extract' && <div className="pair even">{text('field', 'processingFrom', 'processing-field', 'message')}{text('to', 'processingPrefix', 'processing-to', 'req.', 'processingPrefixTip')}</div>}
        {k === 'mask' && text('to', 'processingLabel', 'processing-to', 'masked', 'processingLabelTip')}
        {k === 'drop' && <NumField label={t('processingKeep')} tip={t('processingKeepTip')} unit="%" tour="processing-keep" error={keepBad ? t('err.processing_keep') : undefined} value={v.keep} onChange={(x) => set({ keep: x.slice(0, 5) })} />}
        {k === 'metric' && <>{text('to', 'processingMetric', 'processing-to', 'orders.failed', 'processingMetricTip')}{text('fields', 'processingLabels', 'processing-fields', 'path, status', 'processingLabelsTip')}</>}
        <h3>{t('preview')}</h3>
        {ready ? <Preview seen={seen} kind={k} /> : <p className="soft">{t('processingPreviewWait')}</p>}
        <Switch label={t('enabled')} tour="processing-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} /></div>
      {del && <Confirm text={tf('processingDelete', { name: r!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/processing/${r!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}

function Known({ patterns, onPick }: { patterns: Data['patterns']; onPick: (name: string) => void }) {
  const [open, setOpen] = useState(false)
  return <div className="stack" style={{ gap: 8 }}><button type="button" className="btn small" data-tour="processing-patterns" aria-expanded={open} style={{ justifySelf: 'start' }} onClick={() => setOpen(!open)}><Icon n={open ? 'up' : 'down'} s={14} />{t('processingPatterns')}</button>
    {open && <div className="procgrok">{patterns.map((p) => <button type="button" key={p.name} aria-label={tf('processingInsert', { name: p.name })} onClick={() => onPick(p.name)}><b className="mono">{p.name}</b><span className="faint any">{p.example}</span></button>)}</div>}</div>
}

/** Yazma durunca kaydedilmemiş kural gerçek satırlarda denenir. Yeni sonuç gelene kadar eskisi yerinde durur. */
function usePreview(rule: object | null) {
  const [data, setData] = useState<Seen>(), [error, setError] = useState<ApiError>(), [busy, setBusy] = useState(false)
  // Ad ve açık/kapalı sonucu etkilemez
  const asked = rule && JSON.stringify({ ...rule, name: '', enabled: true })
  useEffect(() => {
    setError(undefined)
    if (!asked) { setBusy(false); return }
    let live = true
    setBusy(true)
    const x = setTimeout(() => send<Seen>('POST', '/processing/preview', JSON.parse(asked)).then((d) => { if (live) { setData(d); setBusy(false) } }, (e) => { if (live) { setError(e); setData(undefined); setBusy(false) } }), 500)
    return () => { live = false; clearTimeout(x) }
  }, [asked])
  return { data, error, busy }
}

function Preview({ seen: { data, error, busy }, kind }: { seen: ReturnType<typeof usePreview>; kind: Kind }) {
  if (error) return error.position !== undefined ? <p className="soft">{t('processingPreviewWait')}</p> : <p className="err any" role="alert">{tErr(error)}</p>
  if (!data) return <p className="soft" role="status">{t('measuring')}</p>
  if (!data.scanned) return <p className="soft" role="status">{t('processingPreviewNone')}</p>
  return <div className="stack" style={{ gap: 10 }} aria-busy={busy}>
    <p className="soft" role="status">{tf('processingPreviewText', { n: num(data.scanned), m: num(data.matched) })}{kind === 'drop' && ` ${tf('processingPreviewDrop', { n: num(data.dropped) })}`}{data.failed > 0 && <span className="procwarn"> {tf('processingPreviewFailed', { n: num(data.failed) })}</span>}</p>
    <div className="proclines" style={busy ? { opacity: .6 } : undefined}>{data.rows.map((x) => <div key={x.id} className="procline">
      <div className="row" style={{ gap: 8 }}><Lv l={x.level} /><span className="faint grow any">{x.service}</span><span className={'tag' + (x.outcome === 'dropped' || x.outcome === 'failed' ? ' grew' : '')}>{t(x.outcome === 'matched' ? (kind === 'drop' ? 'processingKept' : kind === 'metric' ? 'processingCounted' : 'processingChanged') : (`processingOutcome.${x.outcome}` as Key))}</span></div>
      <span className="tmpl soft any clamp">{x.message}</span>
      {x.changes.length > 0 && <dl>{x.changes.map((c) => <div key={c.field}><dt className="mono any">{c.field}</dt><dd className="mono any">{c.before !== null && <del><span className="vh">{t('processingBefore')}: </span>{c.before}</del>}{c.after !== null ? <ins><span className="vh">{t('processingAfter')}: </span>{c.after}</ins> : <em>{t('processingRemoved')}</em>}</dd></div>)}</dl>}
      {x.labels && Object.keys(x.labels).length > 0 && <dl>{Object.entries(x.labels).map(([n, l]) => <div key={n}><dt className="mono any">{n}</dt><dd className="mono any"><ins>{l || '–'}</ins></dd></div>)}</dl>}
    </div>)}</div>
    {data.partial && <p className="faint">{t('processingPreviewPartial')}</p>}
  </div>
}
