import { useState } from 'react'
import { t, tErr, tf, tOr } from '../i18n'
import { useApi, type ApiError } from '../lib'
import { send, useAct, useMe } from '../me'
import { Bar, Checks, Code, Confirm, Drawer, Empty, Err, Field, Head, Icon, Switch, useToast } from '../ui'

interface Kind { name: string; allowed: boolean; count: number }
interface Change { kind: string; id: string; name: string; action: 'add' | 'change' | 'remove' | 'same' | 'extra'; fields: { name: string; before?: unknown; after?: unknown }[]; error?: string }
interface Slot { name: string; kind: string; item: string; state: 'given' | 'kept' | 'missing' }
interface Plan { applied: boolean; stamp: string; errors: number; added: number; changed: number; removed: number; same: number; changes: Change[]; placeholders: Slot[] }
interface File_ { name: string; json: object }

const kindName = (k: string) => tOr(`adminKind.${k}`, k)
const why = (e: string) => (e.startsWith('file_field:') ? tf('adminFileField', { name: e.slice(11) }) : tErr({ message: e }))
const slotLabel = (p: Plan, s: Slot) => `${kindName(s.kind)}: ${p.changes.find((c) => c.kind === s.kind && c.id === s.item)?.name || s.item} (${s.name.split('.').at(-1)})`
const brief = (v: unknown) => { const s = v === undefined || v === null ? '–' : typeof v === 'string' ? v || '""' : JSON.stringify(v); return s.length > 160 ? s.slice(0, 160) + '…' : s }

export function ConfigFile() {
  const kinds = useApi<Kind[]>('/settings/file/kinds'), { me } = useMe(), act = useAct(), toast = useToast()
  const [off, setOff] = useState<string[]>([]), [file, setFile] = useState<File_>(), [bad, setBad] = useState(''), [remove, setRemove] = useState(false), [plan, setPlan] = useState<Plan>(), [secrets, setSecrets] = useState<Record<string, string>>({}), [ask, setAsk] = useState(false), [key, setKey] = useState(false)
  const can = kinds.data?.filter((k) => k.allowed) ?? [], picked = can.filter((k) => !off.includes(k.name)).map((k) => k.name), full = me.permissions.includes('users.manage') && me.permissions.includes('keys.manage')
  const compare = (f = file, more: { remove?: boolean } = {}) => act.run(async () => setPlan(await send<Plan>('POST', '/settings/file', { file: f!.json, secrets, remove: more.remove ?? remove })))
  const read = async (f?: File) => {
    if (!f) return
    setBad(''); setPlan(undefined); setSecrets({}); act.setErr(undefined)
    try { const json = JSON.parse(await f.text()) as object, next = { name: f.name, json }; setFile(next); await compare(next) } catch { setFile(undefined); setBad(t('adminFileBad')) }
  }
  const apply = async () => {
    const ok = await act.run(async () => { const p = await send<Plan>('POST', '/settings/file', { file: file!.json, secrets, remove, apply: true, seen: plan!.stamp }); setPlan(p); toast(t('adminFileDone')); kinds.reload() })
    if (!ok) await send<Plan>('POST', '/settings/file', { file: file!.json, secrets, remove }).then(setPlan, () => {})
  }
  const changes = plan ? plan.added + plan.changed + plan.removed : 0, waiting = plan?.placeholders.filter((p, i, l) => p.state !== 'kept' && l.findIndex((x) => x.name === p.name) === i) ?? []
  return <>
    <Head title={t('adminFile')} tip={t('adminFileTip')}><button className="btn" data-tour="file-key" aria-haspopup="dialog" disabled={!full} onClick={() => setKey(true)}><Icon n="key" />{t('adminFileKey')}</button>{picked.length ? <a className="btn primary" data-tour="file-export" href={`/api/settings/file?kinds=${picked.join(',')}`} download><Icon n="download" />{t('adminFileExport')}</a> : <button className="btn primary" disabled><Icon n="download" />{t('adminFileExport')}</button>}</Head>
    {(kinds.error ?? act.err) && <Err e={(kinds.error ?? act.err)!} />}
    <div className="half">
      <div className="card"><header><h2>{t('adminFileWhat')}</h2></header><div className="body stack"><Bar on={kinds.loading} />
        {kinds.data && <Checks label={t('adminFileSections')} tip={t('adminFileSectionsTip')} tour="file-sections" value={picked} onChange={(v) => setOff(can.map((k) => k.name).filter((k) => !v.includes(k)))} items={kinds.data.map((k) => ({ id: k.name, label: kindName(k.name), note: k.allowed ? k.name === 'retention' ? '' : tf('adminFileCount', { n: k.count }) : t('err.forbidden'), disabled: !k.allowed }))} />}</div></div>
      <div className="card"><header><h2>{t('adminFileImport')}</h2></header><div className="body stack">
        <p className="soft">{t('adminFileImportText')}</p>
        <div className="row"><label className="btn filebtn">{t('chooseFile')}<input type="file" className="vh" accept=".json,application/json" data-tour="file-choose" disabled={act.busy} onChange={(e) => { read(e.target.files?.[0]); e.target.value = '' }} /></label>{file && <span className="soft any">{file.name}</span>}</div>
        {bad && <p className="note bad" role="alert">{bad}</p>}
        <Switch label={t('adminFileRemove')} tip={t('adminFileRemoveTip')} tour="file-remove" disabled={act.busy} on={remove} onChange={(v) => { setRemove(v); if (file) compare(file, { remove: v }) }} /></div></div>
    </div>
    {plan && <div className="card"><header><h2 className="grow">{plan.applied ? t('adminFileApplied') : t('adminFilePlan')}</h2>{!plan.applied && <button className="btn primary" data-tour="file-apply" data-tour-act="never" disabled={act.busy || !changes || plan.errors > 0} onClick={() => (plan.removed ? setAsk(true) : apply())}>{t('adminFileApply')}</button>}</header>
      <div className="body stack"><Bar on={act.busy} /><p className="soft" role="status">{tf('adminFileSum', { added: plan.added, changed: plan.changed, removed: plan.removed, same: plan.same })}{plan.errors > 0 && <> <span className="err">{tf('adminFileErrors', { n: plan.errors })}</span></>}</p>
        {!plan.applied && waiting.length > 0 && <div className="stack" data-tour-scope="file-secrets"><p>{t('adminFileSecrets')}</p>{waiting.map((s) => <Field key={s.name} label={slotLabel(plan!, s)}>{(id) => <input id={id} className="input mono" type="password" autoComplete="new-password" value={secrets[s.name] ?? ''} onChange={(e) => setSecrets({ ...secrets, [s.name]: e.target.value })} />}</Field>)}<button className="btn" style={{ justifySelf: 'start' }} data-tour="file-compare" disabled={act.busy} onClick={() => compare()}>{t('adminFileAgain')}</button></div>}</div>
      {plan.changes.length ? <div className="scroll"><table><thead><tr><th>{t('adminFileAction')}</th><th>{t('adminFileKind')}</th><th>{t('name')}</th><th>{t('moreInfo')}</th></tr></thead><tbody>{plan.changes.map((c, i) => <tr key={`${c.kind}/${c.id}/${i}`}><td className="nowrap"><span className="tag">{t(`adminDo.${c.action}`)}</span></td><td className="nowrap">{kindName(c.kind)}</td><td className="any"><b style={{ fontWeight: 550 }}>{c.name || c.id}</b></td><td className="any">{c.error ? <span className="err">{why(c.error)}</span> : c.fields.map((f) => <div key={f.name} className="soft"><span className="mono">{f.name}</span>: {f.before === undefined && f.after === undefined ? t('adminFileNewSecret') : <>{brief(f.before)} → {brief(f.after)}</>}</div>)}</td></tr>)}</tbody></table></div> : <Empty title={t('adminFileSame')} />}</div>}
    {ask && <Confirm text={tf('adminFileAsk', { n: plan!.removed })} yes={t('adminFileApply')} onYes={apply} onClose={() => setAsk(false)} />}
    {key && <FileKey onClose={() => setKey(false)} />}
  </>
}

function FileKey({ onClose }: { onClose: () => void }) {
  const [name, setName] = useState(''), [days, setDays] = useState('90'), [secret, setSecret] = useState(''), act = useAct()
  return (
    <Drawer title={t('adminFileKey')} dirty={!secret && !!name} onClose={onClose} footer={(close) => secret ? <button className="btn primary" onClick={close}>{t('close')}</button> : <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="file-key-create" disabled={act.busy || !name.trim() || Number(days) > 3650} onClick={() => act.run(async () => setSecret((await send<{ secret: string }>('POST', '/settings/file/key', { name, days: Number(days) || null })).secret))}>{t('create')}</button></>}>
      <div className="stack" data-tour-scope="file-key-form" style={{ gap: 16 }}>{act.err && <Err e={act.err as ApiError} />}
        {secret ? <Field label={t('adminFileKey')}>{() => <><Code text={secret} tour="file-key-copy" /><p className="soft">{t('adminTokenOnce')}</p></>}</Field> : <><p className="note warn">{t('adminFileKeyText')}</p>
          <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="file-key-name" autoComplete="off" maxLength={80} placeholder="CI" value={name} onChange={(e) => setName(e.target.value)} />}</Field>
          <Field label={t('adminFileKeyDays')} tip={t('adminFileKeyDaysTip')}>{(id) => <input id={id} className="input" data-tour="file-key-days" inputMode="numeric" autoComplete="off" maxLength={4} value={days} onChange={(e) => setDays(e.target.value.replace(/\D/g, ''))} />}</Field></>}</div>
    </Drawer>
  )
}
