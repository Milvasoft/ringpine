import { useState, type ReactNode } from 'react'
import { LANGS, ago, num, t, tf, when, type Key } from '../i18n'
import { useApi } from '../lib'
import { send, useAct, useCan } from '../me'
import { local, parse } from '../range'
import { Bar, Checks, Code, Confirm, Drawer, Empty, Err, Field, Head, Icon, InfoTip, Menu, Segments, Select, Switch, useToast } from '../ui'
import { NumField } from './Places'

type Impact = 'degraded' | 'down'
type Kind = 'incident' | 'maintenance'
interface Part { key?: string; name: string; monitor: string }
interface Group { name: string; parts: Part[] }
interface Update { id: string; at: string; state: string; text: string; notify: boolean; by: string }
interface Incident { id: string; kind: Kind; title: string; affected: { key: string; impact: Impact }[]; from: string; to: string | null; state: string; open: boolean; auto: boolean; updates: Update[] }
interface Page { id: string; name: string; slug: string; description: string; published: boolean; theme: string; language: string; days: number; groups: Group[]; locked: boolean; host: string; index: boolean; autoIncidents: boolean; autoAfter: number; mailChannel: string; logo: boolean; address: string; mailReady: boolean; subscribers: number; incidents: Incident[] }
interface All { enabled: boolean; off: boolean; publicUrl: string; monitors: { id: string; name: string; kind: string }[]; mail: { id: string; name: string }[] | null; pages: Page[] }
type Open = { at: 'new' } | { at: 'view' | 'edit'; page: string } | { at: 'write'; page: string; kind: Kind } | { at: 'incident' | 'change'; page: string; incident: string }

const STATES = ['investigating', 'identified', 'monitoring', 'resolved'], MAX_LOGO = 200 * 1024
const state = (s: string) => t(`statusState.${s || 'note'}` as Key)
const address = (p: Page) => p.address || `${location.origin}/status/${p.slug}`
const parts = (p: Page) => p.groups.flatMap((g) => g.parts)
const slugOf = (s: string) => s.replace(/ı/g, 'i').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 60).replace(/-+$/, '')
const Section = ({ title, tip, side, children }: { title: string; tip?: string; side?: ReactNode; children: ReactNode }) => <div className="stack" style={{ gap: 8 }}><div className="row wrap" style={{ gap: 4 }}>{tip && <InfoTip text={tip} />}<b className="grow">{title}</b>{side}</div>{children}</div>
const Tag = ({ i }: { i: Incident }) => <span className={'tag' + (i.open ? (i.kind === 'incident' ? ' new' : ' grew') : '')}>{state(i.state)}</span>

/** Durum sayfaları sekmesi. Sayfayı yönetici kurar, olayları uyarı yetkisi olan da yazar. */
export function StatusPages({ tabs }: { tabs: ReactNode }) {
  const r = useApi<All>('/status-pages', 15_000), admin = useCan()('settings.manage'), [open, setOpen] = useState<Open | null>(null), act = useAct(), d = r.data
  const page = open && 'page' in open ? d?.pages.find((p) => p.id === open.page) : undefined, incident = open && 'incident' in open ? page?.incidents.find((i) => i.id === open.incident) : undefined
  const close = () => setOpen(null), back = () => setOpen(page ? { at: 'view', page: page.id } : null), live = !!d?.enabled && !d.off
  const line = (p: Page) => [tf('statusParts', { n: num(parts(p).length) }), p.locked && t('statusLocked'), admin && p.subscribers > 0 && tf('statusSubscribers', { n: num(p.subscribers) })].filter(Boolean).join(' · ')
  return (
    <div className="page">
      <Head title={t('monitors')} tip={t('statusTip')}>{admin && <button className="btn primary" data-tour="status-new" aria-haspopup="dialog" disabled={!d} onClick={() => setOpen({ at: 'new' })}><Icon n="plus" />{t('statusNew')}</button>}</Head>
      {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
      {tabs}
      {d?.off && <p className="note warn">{t('statusForcedOff')}</p>}
      {d && !d.off && admin && <Switch label={t('statusEnabled')} tip={t('statusEnabledTip')} tour="status-enabled" disabled={act.busy} on={d.enabled} onChange={(enabled) => act.run(async () => { await send('PUT', '/settings/status-pages', { enabled }); r.reload() })} />}
      {d && !d.off && !d.enabled && !admin && <p className="note warn">{t('statusOffNow')}</p>}
      <div className="card"><Bar on={r.loading} />{d && (d.pages.length ? d.pages.map((p) => { const now = p.incidents.filter((i) => i.open); return (
        <div key={p.id} className="item row rule">
          <div className="grow stack" style={{ gap: 3 }}><div className="row wrap" style={{ gap: '2px 8px' }}><button className="link plain any" onClick={() => setOpen({ at: 'view', page: p.id })}>{p.name}</button>{!p.published && <span className="tag">{t('statusDraft')}</span>}{now.map((i) => <Tag key={i.id} i={i} />)}</div>
            <span className="soft any">{address(p)}</span><span className="faint any">{line(p)}</span></div>
          {p.published && live && <a className="btn" href={address(p)} target="_blank" rel="noreferrer" aria-label={`${t('statusOpen')}: ${p.name}`}>{t('statusOpen')}</a>}
        </div>) }) : <Empty title={t('statusNone')} text={t(admin ? 'statusNoneText' : 'statusNoneMine')} />)}</div>
      {d && open?.at === 'new' && <PageForm key="new" d={d} p={null} onSaved={r.reload} onClose={close} />}
      {d && page && open?.at === 'edit' && <PageForm key={page.id} d={d} p={page} onSaved={r.reload} onClose={close} />}
      {page && open?.at === 'view' && <PageView p={page} admin={admin} live={live} onOpen={setOpen} onChanged={r.reload} onClose={close} />}
      {page && open?.at === 'write' && <IncidentForm key={open.kind} p={page} kind={open.kind} i={null} onSaved={r.reload} onClose={back} />}
      {page && incident && open?.at === 'change' && <IncidentForm key={incident.id} p={page} kind={incident.kind} i={incident} onSaved={r.reload} onClose={back} />}
      {page && incident && open?.at === 'incident' && <IncidentView key={incident.id} p={page} i={incident} onEdit={() => setOpen({ at: 'change', page: page.id, incident: incident.id })} onSaved={r.reload} onClose={back} />}
    </div>
  )
}

function PageView({ p, admin, live, onOpen, onChanged, onClose }: { p: Page; admin: boolean; live: boolean; onOpen: (o: Open) => void; onChanged: () => void; onClose: () => void }) {
  const [part, setPart] = useState(''), base = address(p) + (part ? `/c/${part}` : ''), act = useAct(), toast = useToast()
  const flip = () => act.run(async () => { await send('PUT', `/status-pages/${p.id}`, { ...p, password: null, published: !p.published }); toast(t('saved')); onChanged() })
  return (
    <Drawer title={p.name} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('close')}</button>{admin && <><button className="btn" data-tour="status-publish" disabled={act.busy} onClick={flip}>{t(p.published ? 'statusUnpublish' : 'statusPublish')}</button><button className="btn primary" data-tour="status-edit" onClick={() => onOpen({ at: 'edit', page: p.id })}>{t('edit')}</button></>}</>}>
      <div className="stack" style={{ gap: 20 }}>
        {act.err && <Err e={act.err} />}
        <p className="note" data-tour-state={p.published && live ? 'status-page-published' : 'status-page-hidden'}>{t(!live ? 'statusOffNow' : p.published ? (p.locked ? 'statusLiveLocked' : 'statusLive') : 'statusDraftText')}</p>
        <div className="stack" style={{ gap: 8 }}><Code text={address(p)} tour="status-address-copy" />
          <div className="row wrap"><a className="btn" data-tour="status-preview" href={`/api/status-pages/${p.id}/preview`} target="_blank" rel="noreferrer">{t('statusPreview')}</a>{p.published && live && <a className="btn" data-tour="status-open" href={address(p)} target="_blank" rel="noreferrer">{t('statusOpen')}</a>}</div></div>
        <Section title={t('statusIncidents')} side={<><button className="btn small" data-tour="status-maintenance-new" onClick={() => onOpen({ at: 'write', page: p.id, kind: 'maintenance' })}>{t('statusNewMaintenance')}</button><button className="btn small" data-tour="status-incident-new" onClick={() => onOpen({ at: 'write', page: p.id, kind: 'incident' })}>{t('statusNewIncident')}</button></>}>
          {p.incidents.length ? <div className="sessions">{p.incidents.map((i) => <div key={i.id} className="item row"><div className="grow stack" style={{ gap: 2 }}><div className="row wrap" style={{ gap: '2px 8px' }}><button className="link plain any" onClick={() => onOpen({ at: 'incident', page: p.id, incident: i.id })}>{i.title}</button><Tag i={i} /></div><span className="faint any">{when(i.from)}{i.to && ` – ${when(i.to)}`}{i.auto && ` · ${t('statusAuto')}`}</span></div></div>)}</div> : <p className="soft">{t('statusNoIncidents')}</p>}
        </Section>
        <Section title={t('statusEmbed')} tip={t('statusEmbedTip')}>
          <Select label={t('statusPart')} tour="status-embed-part" width="100%" value={part} onChange={setPart} options={[{ value: '', label: t('statusWhole') }, ...parts(p).map((x) => ({ value: x.key!, label: x.name }))]} />
          <span className="soft">{t('statusBadge')}</span><Code text={`${base}/badge.svg`} tour="status-badge-copy" /><span className="soft">JSON</span><Code text={`${base}/status.json`} tour="status-json-copy" />{!part && <><span className="soft">{t('statusFeed')}</span><Code text={`${base}/feed.xml`} tour="status-feed-copy" /></>}
        </Section>
        {admin && p.mailChannel && <Subscribers p={p} onChanged={onChanged} />}
      </div>
    </Drawer>
  )
}

function Subscribers({ p, onChanged }: { p: Page; onChanged: () => void }) {
  const r = useApi<{ id: string; email: string; language: string; at: string }[]>(`/status-pages/${p.id}/subscribers`), [ask, setAsk] = useState<{ id: string; email: string } | null>(null), act = useAct()
  return (
    <Section title={t('statusSubscriberList')} tip={t('statusSubscriberTip')}><Bar on={r.loading} />{(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}{!p.mailReady && <p className="note warn">{t('statusMailNotReady')}</p>}
      {r.data && (r.data.length ? <div className="sessions">{r.data.map((x) => <div key={x.id} className="item row"><span className="grow any">{x.email}<span className="faint"> · {ago(x.at)}</span></span><button className="btn ghost icon" data-tour-act="never" aria-label={`${t('remove')}: ${x.email}`} disabled={act.busy} onClick={() => setAsk(x)}><Icon n="trash" /></button></div>)}</div> : <p className="soft">{t('statusNoSubscribers')}</p>)}
      {ask && <Confirm text={tf('statusSubscriberDelete', { name: ask.email })} yes={t('remove')} onYes={() => act.run(async () => { await send('DELETE', `/status-pages/${p.id}/subscribers/${ask.id}`); r.reload(); onChanged() })} onClose={() => setAsk(null)} />}
    </Section>
  )
}

function PageForm({ d, p, onSaved, onClose }: { d: All; p: Page | null; onSaved: () => void; onClose: () => void }) {
  const [first] = useState(() => ({ name: p?.name ?? '', slug: p?.slug ?? '', description: p?.description ?? '', published: p?.published ?? false, theme: p?.theme ?? 'auto', language: p?.language ?? 'auto', days: String(p?.days ?? 90), groups: p?.groups ?? [{ name: '', parts: [{ name: '', monitor: '' }] }] as Group[], lock: p?.locked ?? false, password: '', host: p?.host ?? '', index: p?.index ?? false, autoIncidents: p?.autoIncidents ?? false, autoAfter: String(p?.autoAfter ?? 2), mailChannel: p?.mailChannel ?? '', logo: null as { name: string; data: string } | 'remove' | null }))
  const [v, setV] = useState(first), [made, setMade] = useState(p?.id ?? ''), [done, setDone] = useState(false), [del, setDel] = useState(false), [badLogo, setBadLogo] = useState(''), act = useAct(), toast = useToast()
  const set = (x: Partial<typeof v>) => setV((o) => ({ ...o, ...x })), dirty = !done && JSON.stringify(v) !== JSON.stringify(first)
  const slug = v.slug, all = v.groups.flatMap((g) => g.parts), badSlug = !!slug && slugOf(slug) !== slug, shortPass = v.lock && v.password.length > 0 && v.password.length < 6
  const ready = v.name.trim() && slug && !badSlug && all.every((x) => x.name.trim()) && !shortPass && (!v.lock || p?.locked || v.password)
  const group = (i: number, x: Partial<Group>) => set({ groups: v.groups.map((g, n) => (n === i ? { ...g, ...x } : g)) }), part = (i: number, k: number, x: Partial<Part>) => group(i, { parts: v.groups[i].parts.map((y, n) => (n === k ? { ...y, ...x } : y)) })
  const moved = <T,>(l: T[], i: number, by: number) => { const n = [...l]; [n[i], n[i + by]] = [n[i + by], n[i]]; return n }
  const pick = (f?: File) => {
    if (!f) return
    if (f.size > MAX_LOGO) return setBadLogo(t('err.status_logo_size'))
    const read = new FileReader(); read.onload = () => { setBadLogo(''); set({ logo: { name: f.name, data: String(read.result).split(',')[1] ?? '' } }) }; read.onerror = () => setBadLogo(t('err.status_logo_type')); read.readAsDataURL(f)
  }
  const save = async (close: () => void) => {
    const body = { name: v.name, slug, description: v.description, published: v.published, theme: v.theme, language: v.language, days: Number(v.days), groups: v.groups.filter((g) => g.parts.length || g.name.trim()), password: v.lock ? v.password || null : '', host: v.host.trim(), index: v.index, autoIncidents: v.autoIncidents, autoAfter: Number(v.autoAfter || 0), mailChannel: v.mailChannel }
    // Logo kabul edilmezse sayfa ikinci kez oluşturulmasın diye numarası tutulur
    if (await act.run(async () => { let id = made; if (id) await send('PUT', `/status-pages/${id}`, body); else { id = (await send<{ id: string }>('POST', '/status-pages', body)).id; setMade(id) } if (v.logo === 'remove') await send('DELETE', `/status-pages/${id}/logo`); else if (v.logo) await send('PUT', `/status-pages/${id}/logo`, { data: v.logo.data }) })) { setDone(true); toast(t('saved')); onSaved(); close() }
  }
  let shut = () => {}
  return (
    <Drawer title={p ? p.name : t('statusNew')} dirty={dirty} onClose={onClose} actions={p && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="status-save" disabled={act.busy || !ready || (!!p && !dirty)} onClick={() => save(close)}>{p ? t('save') : t('create')}</button></> }}>
      <div className="stack" data-tour-scope="status-page-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('name')} tip={t('statusNameTip')}>{(id) => <input id={id} className="input" data-autofocus data-tour="status-name" autoComplete="off" maxLength={100} value={v.name} onChange={(e) => set({ name: e.target.value, ...(!p && slug === slugOf(v.name) && { slug: slugOf(e.target.value) }) })} />}</Field>
        <Field label={t('statusSlug')} tip={tf('statusSlugTip', { url: `${d.publicUrl || location.origin}/status/${slug || '…'}` })} error={badSlug ? t('err.status_slug') : undefined}>{(id) => <input id={id} className="input mono" data-tour="status-slug" autoComplete="off" spellCheck={false} maxLength={60} value={slug} onChange={(e) => set({ slug: e.target.value.toLowerCase() })} />}</Field>
        <Field label={t('description')} tip={t('statusDescriptionTip')}>{(id) => <textarea id={id} className="input" data-tour="status-description" rows={2} maxLength={1000} value={v.description} onChange={(e) => set({ description: e.target.value })} />}</Field>
        <Switch label={t('statusPublished')} tip={t('statusPublishedTip')} tour="status-published" on={v.published} onChange={(published) => set({ published })} />

        <Section title={t('statusShown')} tip={t('statusShownTip')}>
          {v.groups.map((g, i) => (
            <div key={i} className="note stack" style={{ gap: 10 }}>
              <div className="row"><input className="input grow" data-tour="status-group-name" aria-label={`${t('statusGroup')} ${i + 1}`} placeholder={t('statusGroupHint')} autoComplete="off" maxLength={100} value={g.name} onChange={(e) => group(i, { name: e.target.value })} />
                <Menu label={`${t('statusMore')}: ${g.name || `${t('statusGroup')} ${i + 1}`}`} icon="dots" className="btn ghost icon" hide items={[i > 0 ? { label: t('moveUp'), run: () => set({ groups: moved(v.groups, i, -1) }) } : null, i < v.groups.length - 1 ? { label: t('moveDown'), run: () => set({ groups: moved(v.groups, i, 1) }) } : null, { label: t('statusGroupRemove'), danger: true, run: () => set({ groups: v.groups.filter((_, n) => n !== i) }) }]} /></div>
              {g.parts.map((x, k) => (
                <div key={k} className="row"><div className="pair even grow" style={{ gap: 8 }}><input className="input" data-tour="status-part-name" aria-label={`${t('statusPartName')} ${k + 1}`} placeholder={t('statusPartName')} autoComplete="off" maxLength={100} value={x.name} onChange={(e) => part(i, k, { name: e.target.value })} />
                  <Select label={`${t('statusMonitor')}: ${x.name || k + 1}`} tour="status-part-monitor" width="100%" value={x.monitor} onChange={(monitor) => part(i, k, { monitor })} options={[{ value: '', label: t('statusByHand') }, ...d.monitors.map((m) => ({ value: m.id, label: m.name })), ...(x.monitor && !d.monitors.some((m) => m.id === x.monitor) ? [{ value: x.monitor, label: t('statusMonitorGone') }] : [])]} /></div>
                  <Menu label={`${t('statusMore')}: ${x.name || `${t('statusPart')} ${k + 1}`}`} icon="dots" className="btn ghost icon" hide items={[k > 0 ? { label: t('moveUp'), run: () => group(i, { parts: moved(g.parts, k, -1) }) } : null, k < g.parts.length - 1 ? { label: t('moveDown'), run: () => group(i, { parts: moved(g.parts, k, 1) }) } : null, { label: t('remove'), danger: true, run: () => group(i, { parts: g.parts.filter((_, n) => n !== k) }) }]} /></div>))}
              <div><button type="button" className="btn small" data-tour="status-part-add" onClick={() => group(i, { parts: [...g.parts, { name: '', monitor: '' }] })}><Icon n="plus" s={14} />{t('statusPartAdd')}</button></div>
            </div>))}
          <div><button type="button" className="btn small" data-tour="status-group-add" onClick={() => set({ groups: [...v.groups, { name: '', parts: [{ name: '', monitor: '' }] }] })}><Icon n="plus" s={14} />{t('statusGroupAdd')}</button></div>
        </Section>

        <div className="field"><div className="label"><InfoTip text={t('statusDaysTip')} />{t('statusDays')}</div><Segments label={t('statusDays')} tour="status-days" value={v.days} onChange={(days) => set({ days })} items={['30', '60', '90'].map((x) => ({ id: x, label: tf('statusDaysN', { n: x }) }))} /></div>
        <Switch label={t('statusAutoIncidents')} tip={t('statusAutoIncidentsTip')} tour="status-auto" on={v.autoIncidents} onChange={(autoIncidents) => set({ autoIncidents })} />
        {v.autoIncidents && <NumField label={t('statusAutoAfter')} tip={t('statusAutoAfterTip')} tour="status-auto-after" unit={t('statusMinutes')} value={v.autoAfter} onChange={(autoAfter) => set({ autoAfter })} />}
        <Field label={t('statusMail')} tip={t('statusMailTip')}>{(id) => <Select id={id} label={t('statusMail')} tour="status-mail" width="100%" value={v.mailChannel} onChange={(mailChannel) => set({ mailChannel })} options={[{ value: '', label: t('statusMailNone') }, ...(d.mail ?? []).map((c) => ({ value: c.id, label: c.name }))]} />}</Field>
        {v.mailChannel && !d.publicUrl && !v.host.trim() && <p className="note warn">{t('statusMailNotReady')}</p>}
        <Switch label={t('statusLock')} tip={t('statusLockTip')} tour="status-lock" on={v.lock} onChange={(lock) => set({ lock, password: '' })} />
        {v.lock && <Field label={t('password')} tip={p?.locked ? t('statusPasswordKeep') : undefined} error={shortPass ? t('err.status_password') : undefined}>{(id) => <input id={id} className="input" type="password" data-tour="status-password" autoComplete="new-password" maxLength={200} value={v.password} onChange={(e) => set({ password: e.target.value })} />}</Field>}

        <div className="pair even">
          <Field label={t('theme')}>{(id) => <Select id={id} label={t('theme')} tour="status-theme" width="100%" value={v.theme} onChange={(theme) => set({ theme })} options={[{ value: 'auto', label: t('statusThemeAuto') }, { value: 'light', label: t('light') }, { value: 'dark', label: t('dark') }]} />}</Field>
          <Field label={t('language')}>{(id) => <Select id={id} label={t('language')} tour="status-language" width="100%" value={v.language} onChange={(language) => set({ language })} options={[{ value: 'auto', label: t('statusLanguageAuto') }, ...LANGS.map((l) => ({ value: l.id, label: l.name }))]} />}</Field></div>
        <div className="field"><div className="label"><InfoTip text={t('statusLogoTip')} />{t('statusLogo')}</div><div className="row wrap"><label className="btn filebtn">{t('chooseFile')}<input type="file" className="vh" accept="image/png,image/jpeg,image/gif,image/webp" data-tour="status-logo" onChange={(e) => { pick(e.target.files?.[0]); e.target.value = '' }} /></label><span className="soft any">{v.logo === 'remove' ? t('statusLogoNone') : v.logo ? v.logo.name : t(p?.logo ? 'statusLogoSet' : 'statusLogoNone')}</span>{(v.logo && v.logo !== 'remove' ? true : p?.logo && !v.logo) && <button type="button" className="btn small" onClick={() => set({ logo: v.logo ? null : 'remove' })}>{t('remove')}</button>}</div>{badLogo && <span className="err" role="alert">{badLogo}</span>}</div>
        <Field label={t('statusHost')} tip={t('statusHostTip')}>{(id) => <input id={id} className="input mono" data-tour="status-host" autoComplete="off" spellCheck={false} maxLength={253} placeholder="status.example.com" value={v.host} onChange={(e) => set({ host: e.target.value })} />}</Field>
        <Switch label={t('statusIndex')} tip={t('statusIndexTip')} tour="status-index" on={v.index} onChange={(index) => set({ index })} />
      </div>
      {del && <Confirm text={tf('statusDelete', { name: p!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/status-pages/${p!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}

const StateField = ({ value, onChange }: { value: string; onChange: (v: string) => void }) => <Field label={t('statusStateNow')}>{(id) => <Select id={id} label={t('statusStateNow')} tour="status-state" width="100%" value={value} onChange={onChange} options={STATES.map((x) => ({ value: x, label: state(x) }))} />}</Field>
const Tell = ({ p, on, onChange }: { p: Page; on: boolean; onChange: (v: boolean) => void }) => (p.mailReady ? <Switch label={t('statusNotify')} tip={t('statusNotifyTip')} tour="status-notify" on={on} onChange={onChange} /> : null)

function IncidentForm({ p, kind, i, onSaved, onClose }: { p: Page; kind: Kind; i: Incident | null; onSaved: () => void; onClose: () => void }) {
  const work = kind === 'maintenance'
  const [first] = useState(() => ({ title: i?.title ?? '', affected: Object.fromEntries(i?.affected.map((a) => [a.key, a.impact]) ?? []) as Record<string, string>, from: local(i ? new Date(i.from) : new Date()), to: i?.to ? local(new Date(i.to)) : work ? local(new Date(Date.now() + 3600e3)) : '', state: 'investigating', text: '', notify: true }))
  const [v, setV] = useState(first), [done, setDone] = useState(false), act = useAct(), toast = useToast(), set = (x: Partial<typeof v>) => setV((o) => ({ ...o, ...x })), dirty = !done && JSON.stringify(v) !== JSON.stringify(first)
  const from = parse(v.from), to = parse(v.to), ended = work || !!i?.to, wrong = ended && from && to && from >= to, future = !work && !!from && +from > Date.now() + 60_000, ready = v.title.trim() && from && !future && (!ended || (to && !wrong))
  // Dokunulmayan zaman saniyesiyle geri gönderilir
  const iso = (x: string, was: string, old: string | null | undefined, z: Date | null) => (old && x === was ? old : z?.toISOString() ?? null)
  const save = async (close: () => void) => {
    const body = { kind, title: v.title, affected: Object.entries(v.affected).filter(([, impact]) => impact).map(([key, impact]) => ({ key, impact })), from: iso(v.from, first.from, i?.from, from), to: ended ? iso(v.to, first.to, i?.to, to) : null, state: work ? null : v.state, text: v.text, notify: p.mailReady && v.notify }
    if (await act.run(() => (i ? send('PUT', `/status-pages/${p.id}/incidents/${i.id}`, body) : send('POST', `/status-pages/${p.id}/incidents`, body)))) { setDone(true); toast(t('saved')); onSaved(); close() }
  }
  const time = (k: 'from' | 'to', label: string, bad?: string) => <Field label={label} tip={k === 'from' ? `${t('localTime')}. ${t('badTime')}` : undefined} error={bad}>{(id) => <input id={id} className="input mono" data-tour={k === 'from' ? 'status-incident-from' : 'status-incident-to'} autoComplete="off" value={v[k]} onChange={(e) => set({ [k]: e.target.value })} />}</Field>
  const start = time('from', t(work ? 'from' : 'statusStarted'), !from ? t('badTime') : future ? t('err.status_future') : undefined)
  return (
    <Drawer title={i ? i.title : t(work ? 'statusNewMaintenance' : 'statusNewIncident')} dirty={dirty} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="status-incident-save" data-tour-act="never" disabled={act.busy || !ready || (!!i && !dirty)} onClick={() => save(close)}>{i ? t('save') : t('statusAnnounce')}</button></>}>
      <div className="stack" data-tour-scope="status-incident-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('statusTitle')} tip={t('statusTitleTip')}>{(id) => <input id={id} className="input" data-autofocus data-tour="status-incident-title" autoComplete="off" maxLength={200} placeholder={t(work ? 'statusTitleHintWork' : 'statusTitleHint')} value={v.title} onChange={(e) => set({ title: e.target.value })} />}</Field>
        {!i && !work && <StateField value={v.state} onChange={(x) => set({ state: x })} />}
        {ended ? <div className="pair even">{start}{time('to', t('to'), !to ? t('badTime') : wrong ? t('rangeOrder') : undefined)}</div> : start}
        {parts(p).length > 0 && (work ? <Checks label={t('statusAffected')} tour="status-affected" value={Object.keys(v.affected).filter((k) => v.affected[k])} onChange={(l) => set({ affected: Object.fromEntries(l.map((k) => [k, v.affected[k] || 'degraded'])) })} items={parts(p).map((x) => ({ id: x.key!, label: x.name }))} />
          : <Section title={t('statusAffected')} tip={t('statusAffectedTip')}>{parts(p).map((x) => <div key={x.key} className="row"><span className="grow any">{x.name}</span><Select label={`${t('statusAffected')}: ${x.name}`} tour="status-impact" width={170} value={v.affected[x.key!] ?? ''} onChange={(z) => set({ affected: { ...v.affected, [x.key!]: z } })} options={[{ value: '', label: t('statusNotAffected') }, { value: 'degraded', label: t('statusDegraded') }, { value: 'down', label: t('statusDownNow') }]} /></div>)}</Section>)}
        {!i && <><Field label={t('statusText')} tip={t('statusTextTip')}>{(id) => <textarea id={id} className="input" data-tour="status-incident-text" rows={5} maxLength={4000} value={v.text} onChange={(e) => set({ text: e.target.value })} />}</Field><Tell p={p} on={v.notify} onChange={(notify) => set({ notify })} /></>}
      </div>
    </Drawer>
  )
}

function IncidentView({ p, i, onEdit, onSaved, onClose }: { p: Page; i: Incident; onEdit: () => void; onSaved: () => void; onClose: () => void }) {
  const work = i.kind === 'maintenance', over = work && i.state === 'done', names = Object.fromEntries(parts(p).map((x) => [x.key, x.name]))
  const [next, setNext] = useState(work ? '' : i.state), [text, setText] = useState(''), [tell, setTell] = useState(true), [del, setDel] = useState(false), [done, setDone] = useState(false), act = useAct(), toast = useToast()
  const dirty = !done && (!!text || next !== (work ? '' : i.state)), ready = !!text.trim() || (work ? next === 'done' : next !== i.state)
  const post = async (close: () => void) => { if (await act.run(() => send('POST', `/status-pages/${p.id}/incidents/${i.id}/updates`, { state: next, text, notify: p.mailReady && tell }))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  let shut = () => {}
  return (
    <Drawer title={i.title} dirty={dirty} onClose={onClose} actions={<button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn" data-tour="status-incident-edit" disabled={dirty} onClick={onEdit}>{t('edit')}</button><button className="btn primary" data-tour="status-update-save" data-tour-act="never" disabled={act.busy || !ready} onClick={() => post(close)}>{t('statusAnnounce')}</button></> }}>
      <div className="stack" data-tour-scope="status-update-form" style={{ gap: 18 }}>{act.err && <Err e={act.err} />}
        <div className="stack" style={{ gap: 4 }}><div className="row wrap"><Tag i={i} /><span className="soft">{when(i.from)}{i.to && ` – ${when(i.to)}`}</span></div>{i.affected.length > 0 && <span className="soft any">{t('statusAffected')}: {i.affected.map((a) => names[a.key]).filter(Boolean).join(', ')}</span>}</div>
        {!work ? <StateField value={next} onChange={setNext} /> : !over && <Switch label={t('statusFinish')} tip={t('statusFinishTip')} tour="status-finish" on={next === 'done'} onChange={(x) => setNext(x ? 'done' : '')} />}
        <Field label={t('statusUpdate')} tip={t('statusTextTip')}>{(id) => <textarea id={id} className="input" data-tour="status-update-text" rows={4} maxLength={4000} value={text} onChange={(e) => setText(e.target.value)} />}</Field>
        <Tell p={p} on={tell} onChange={setTell} />
        <Section title={t('statusUpdates')}><div className="sessions">{i.updates.map((u) => <div key={u.id} className="item stack" style={{ gap: 2 }}><span><b>{state(u.state)}</b><span className="faint"> · {when(u.at)}{!(i.auto && u.by === 'status') && u.by && ` · ${u.by}`}</span></span>{u.text && <span className="soft any" style={{ whiteSpace: 'pre-wrap' }}>{u.text}</span>}</div>)}</div></Section>
      </div>
      {del && <Confirm text={tf('statusIncidentDelete', { name: i.title })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/status-pages/${p.id}/incidents/${i.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}
