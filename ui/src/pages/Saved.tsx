import { useState } from 'react'
import { t, tf } from '../i18n'
import { setParams, useApi, useLocation } from '../lib'
import { send, useAct } from '../me'
import { Confirm, Drawer, Err, Field, Icon, Menu, Switch, useToast } from '../ui'

interface S { id: string; name: string; page: string; params: string; shared: boolean; ownerName: string; mine: boolean; editable: boolean }
/** Saklanmayan parametreler: imleç ve canlı akış o ana, proje ise bakana aittir. */
const SKIP = ['cursor', 'live', 'in']

/** Sayfanın süzgeçlerini adıyla saklar; paylaşılanı herkes görür. */
export function Saved({ page, className = 'btn icon' }: { page: 'logs' | 'patterns'; className?: string }) {
  const r = useApi<S[]>('/searches'), { params } = useLocation(), [edit, setEdit] = useState<S | 'new' | null>(null)
  const list = r.data?.filter((x) => x.page === page) ?? []
  const now = () => { const p = new URLSearchParams(params); for (const k of SKIP) p.delete(k); return p.toString() }
  const open = (x: S) => { const p = new URLSearchParams(x.params), change: Record<string, string | null> = {}; for (const k of params.keys()) change[k] = null; for (const [k, v] of p) change[k] = v; setParams(change) }
  const entry = (x: S) => <div className="row savedrow" key={x.id}><button type="button" className="opt grow" onClick={() => open(x)}><span className="grow cut">{x.name}{!x.mine && <small>{x.ownerName}</small>}</span>{x.shared && x.mine && <Icon n="users" s={14} />}</button>{x.editable && <button type="button" className="btn ghost small icon" aria-label={`${t('edit')}: ${x.name}`} title={t('edit')} onClick={() => setEdit(x)}><Icon n="edit" s={14} /></button>}</div>
  return <>
    <Menu className={className} label={t('savedSearches')} icon="bookmark" tour={`${page}-saved`} hide items={[{ label: t('saveThisSearch'), icon: 'plus', tour: `${page}-save-search`, run: () => setEdit('new') }, ...(list.length ? [null] : [])]}>{list.length ? list.map(entry) : <p className="faint savednone">{t('noSearches')}</p>}</Menu>
    {edit && <Form s={edit === 'new' ? null : edit} page={page} params={now()} onSaved={r.reload} onClose={() => setEdit(null)} />}
  </>
}
function Form({ s, page, params, onSaved, onClose }: { s: S | null; page: string; params: string; onSaved: () => void; onClose: () => void }) {
  const [name, setName] = useState(s?.name ?? ''), [shared, setShared] = useState(s?.shared ?? false), [fresh, setFresh] = useState(false), [del, setDel] = useState(false), [done, setDone] = useState(false), act = useAct(), toast = useToast()
  const dirty = !done && (name !== (s?.name ?? '') || shared !== (s?.shared ?? false) || fresh), body = { name, page, shared, params: s && !fresh ? s.params : params }
  const save = async (close: () => void) => { if (await act.run(() => (s ? send('PUT', `/searches/${s.id}`, body) : send('POST', '/searches', body)))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const shown = new URLSearchParams(body.params)
  let shut = () => {}
  return (
    <Drawer title={s ? s.name : t('saveThisSearch')} dirty={dirty} onClose={onClose} actions={s && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="search-save" disabled={act.busy || !name.trim() || (!!s && !dirty)} onClick={() => save(close)}>{t('save')}</button></> }}>
      <div className="stack" data-tour-scope="search-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="search-name" autoComplete="off" maxLength={80} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
        <dl className="props">{[...shown].map(([k, v]) => <div key={k}><dt>{k}</dt><dd className="mono">{v}</dd></div>)}{![...shown].length && <p className="faint" style={{ padding: '0 8px' }}>{t('noFilters')}</p>}</dl>
        {s && params !== s.params && <Switch label={t('useCurrentFilters')} tour="search-refresh" on={fresh} onChange={setFresh} />}
        <Switch label={t('shareWithAll')} tip={t('shareWithAllTip')} tour="search-shared" on={shared} onChange={setShared} /></div>
      {del && <Confirm text={tf('deleteSearch', { name: s!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/searches/${s!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}
