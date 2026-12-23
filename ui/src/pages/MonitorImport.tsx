import { useRef, useState, type ReactNode } from 'react'
import { t, tf, tOr } from '../i18n'
import { send, useAct } from '../me'
import { Code, Drawer, Empty, Err } from '../ui'
import { CHECKS } from './MonitorNotice'
import { ProjectField, ServiceField, usePlaces } from './Places'

interface Row { name: string; type: string; kind: string; target: string; enabled: boolean | null; error: string; notes: string[]; token: string }
interface Result { added: number; rows: Row[] }
const why = (k: string) => tOr(`monImp.${k}`, tOr(`err.${k}`, k))

/** Uptime Kuma yedeği: dosya seçilince ne olacağı gösterilir, kayıt ikinci adımdadır. */
export function ImportMonitors({ channels, onSaved, onClose }: { channels: (value: string[], onChange: (v: string[]) => void, project: string) => ReactNode; onSaved: () => void; onClose: () => void }) {
  const [file, setFile] = useState<{ name: string; backup: unknown }>(), [seen, setSeen] = useState<Result>(), [done, setDone] = useState<Result>(), [bad, setBad] = useState(false), act = useAct()
  const [v, setV] = useState({ project: new URLSearchParams(location.search).get('project') || 'default', service: '', channels: [] as string[] }), places = usePlaces(v.project)
  // Yer hızlı değişince eski yerin yanıtı sonra gelebilir
  const turn = useRef(0), ask = (backup: unknown, place: typeof v, apply: boolean) => { const n = ++turn.current; return act.run(async () => { const r = await send<Result>('POST', '/uptime/import', { backup, ...place, apply }); if (apply) { setDone(r); onSaved() } else if (n === turn.current) setSeen(r) }) }
  const read = async (f?: File) => {
    if (!f) return
    setSeen(undefined); setFile(undefined); setBad(false)
    let backup: unknown
    try { if (f.size > 8e6) throw new Error(); backup = JSON.parse(await f.text()) } catch { setBad(true); return }
    setFile({ name: f.name, backup })
    await ask(backup, v, false)
  }
  // Yer değişince "zaten var" ve yetki sonuçları da değişebilir
  const set = (x: Partial<typeof v>) => { const n = { ...v, ...x }; setV(n); if (file && !x.channels) ask(file.backup, n, false) }
  const shown = done ?? seen, fresh = done?.rows.filter((x) => x.token) ?? []
  return (
    <Drawer title={t('monImportTitle')} dirty={!!seen && !done} onClose={onClose} footer={(close) => done ? <button className="btn primary" data-tour="monitor-import-done" onClick={close}>{t('monDone')}</button> : <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="monitor-import-save" disabled={act.busy || !seen?.added} onClick={() => file && ask(file.backup, v, true)}>{seen?.added ? tf('monImportGo', { n: seen.added }) : t('monImport')}</button></>}>
      <div className="stack" data-tour-scope="monitor-import-form" data-tour-state={done ? 'monitors-imported' : undefined} style={{ gap: 16 }}>
        {act.err && <Err e={act.err} />}
        {!done && <><p className="soft">{t('monImportText')}</p>
          <div className="row"><label className="btn filebtn">{t('chooseFile')}<input type="file" className="vh" accept=".json,application/json" data-tour="monitor-import-file" disabled={act.busy} onChange={(e) => { read(e.target.files?.[0]); e.target.value = '' }} /></label>{file && <span className="soft any">{file.name}</span>}</div>
          {bad && <p className="note bad" role="alert">{t('err.import_invalid')}</p>}
          <ProjectField tour="monitor-project" value={v.project} onChange={(project) => set({ project })} all={false} /><ServiceField tour="monitor-service" list={places.services} value={v.service} onChange={(service) => set({ service })} />
          {channels(v.channels, (x) => set({ channels: x }), v.project)}</>}
        {fresh.length > 0 && <div className="stack" style={{ gap: 12 }}><p className="note warn" role="status">{t('monImportAddresses')}</p>{fresh.map((x, i) => <div key={i} className="stack" style={{ gap: 4 }}><b className="any">{x.name}</b><Code text={`${location.origin}/ping/${x.token}`} tour="monitor-address-copy" /></div>)}</div>}
        {shown && (shown.rows.length ? <div className="stack" style={{ gap: 4 }}><b role="status">{done ? tf('monImportDone', { n: done.added }) : tf('monImportFound', { n: shown.added, all: shown.rows.length })}</b>
          <div className="sessions">{shown.rows.map((x, i) => <div key={i} className="item stack" style={{ gap: 2 }}><span className="row wrap" style={{ gap: '2px 8px' }}><span className={'any' + (x.error ? ' faint' : '')}>{x.name}</span>{x.error ? <span className="tag grew">{t('monImportSkipped')}</span> : x.enabled === false && <span className="tag">{t('mon.state.paused')}</span>}</span>
            <span className="faint any">{x.error ? `${x.type} · ${why(x.error)}` : [x.kind === 'heartbeat' ? t('monTab.heartbeats') : `${CHECKS[x.kind] ?? x.kind} ${x.target}`, ...x.notes.map(why)].join(' · ')}</span></div>)}</div></div> : <Empty title={t('monNone.uptime')} />)}
      </div>
    </Drawer>
  )
}
