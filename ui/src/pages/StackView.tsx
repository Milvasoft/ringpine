import { useState, type ReactNode } from 'react'
import { t, tf } from '../i18n'
import { useApi, type Log } from '../lib'
import { useCan } from '../me'
import { Icon, Link, Segments } from '../ui'

interface Frame { text: string; file: string; line: number; column: number; function: string; own: boolean; mapped: boolean; from: number; context: string[] | null; url: string }
interface StackData { frames: Frame[]; hit: number; mapped: boolean; hint: '' | 'no_version' | 'no_map' | 'no_symbols' }

/** Kod yeri; depo adresi biliniyorsa o commit'teki satıra gider. */
export function CodeLink({ url, children }: { url?: string; children: ReactNode }) {
  return url && /^https?:\/\//.test(url) ? <a className="link" href={url} target="_blank" rel="noopener noreferrer">{children}</a> : <>{children}</>
}

/** Stack'in source map ve depo bağlantısıyla zenginleşmiş hali. Eklenecek bir şey yoksa ya da henüz gelmediyse "children", yani ham metin görünür. */
export function StackView({ log, children }: { log: Log; children: ReactNode }) {
  const r = useApi<StackData>(`/logs/${log.id}/stack`), can = useCan(), s = r.data, [view, setView] = useState('source'), [flipped, setFlipped] = useState<number[]>([])
  if (!s) return <>{children}</>
  const hint = s.hint && <p className="note">{s.hint === 'no_version' ? t('srcNoVersion') : s.hint === 'no_symbols' ? t('symMissing') : tf('srcNoMap', { v: log.version })}{s.hint !== 'no_version' && can('settings.manage') && <> <Link className="link" data-tour="stack-upload-maps" to="/settings/code?tab=maps">{t('srcHowUpload')}</Link></>}</p>
  if (!s.mapped && !s.frames.some((f) => f.url)) return <>{children}{hint}</>
  return <>
    {s.mapped && <div className="row"><Segments label={t('stack')} tour="stack-view" value={view} onChange={setView} items={[{ id: 'source', label: t('srcOriginal') }, { id: 'raw', label: t('srcAsSent') }]} /></div>}
    {s.mapped && view === 'raw' ? children : <div className="codebox srcstack" tabIndex={0}>{s.frames.map((f, i) => {
      const lines = f.context ?? [], open = lines.length > 0 && (i === s.hit) !== flipped.includes(i), css = i === s.hit ? 'frame hit' : f.file ? (f.own ? 'frame own' : 'frame') : ''
      return <div key={i}>
        <div className={css}>{lines.length > 0 && <button type="button" className="srcopen" aria-expanded={open} aria-label={tf('srcShowCode', { f: `${f.file}:${f.line}` })} onClick={() => setFlipped(flipped.includes(i) ? flipped.filter((x) => x !== i) : [...flipped, i])}><Icon n={open ? 'down' : 'right'} s={13} /></button>}<Where f={f} /></div>
        {open && <pre className="srclines">{lines.map((l, k) => <div key={k} className={f.from + k === f.line ? 'on' : ''}><i aria-hidden="true">{f.from + k}</i>{l || ' '}</div>)}</pre>}
      </div>
    })}</div>}
    {hint}
  </>
}
/** Haritayla çözülen satır baştan yazılır; diğerlerinde metnin kendisi durur, yalnızca dosya yeri bağlantı olur. */
function Where({ f }: { f: Frame }) {
  if (f.mapped) return <span>{f.function && `${f.function}  `}<CodeLink url={f.url}>{f.file}:{f.line}</CodeLink></span>
  const at = f.url ? f.text.indexOf(f.file) : -1, text = f.text.trim() || ' '
  if (at < 0) return <span>{text}</span>
  const end = at + f.file.length, tail = /^(:(line )?\d+(:\d+)?|", line \d+)/.exec(f.text.slice(end))?.[0] ?? ''
  return <span>{f.text.slice(0, at).trimStart()}<CodeLink url={f.url}>{f.file}{tail}</CodeLink>{f.text.slice(end + tail.length)}</span>
}
