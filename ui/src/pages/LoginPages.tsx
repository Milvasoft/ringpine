import { t } from '../i18n'
import { Icon, InfoTip } from '../ui'

export type LoginPage = 'forest' | 'classic'
const pine = (x: number, base: number, s: number, tone: number) => Array.from({ length: 13 }, (_, i) => { const h = i / 12, f = (h * 4) % 1, w = (2 + 34 * (1 - h) * (.6 + .4 * (1 - f))) * s, y = base - (8 + h * 62) * s, cut = .3 + ((i * 37) % 10) / 22; return <path key={`${x}-${i}`} className={tone === 1 && i === 5 ? 'amber' : ''} opacity={tone} d={`M${x - w / 2} ${y}h${w * cut}M${x - w / 2 + w * cut + 2.5 * s} ${y}h${Math.max(.1, w * (1 - cut) - 2.5 * s)}`} strokeWidth={2.6 * s} /> })
/** Seçim yalnızca okunmasın, görülsün de: sayfanın küçük çizimi. */
const Picture = ({ page }: { page: LoginPage }) => <svg viewBox="0 0 200 112" aria-hidden="true">
  {page === 'forest' ? <>{pine(92, 96, .62, .3)}{pine(176, 98, .74, .35)}{pine(190, 92, .5, .2)}{pine(136, 108, 1.28, 1)}<Lines x={16} y={34} /></> : <>{[22, 38, 55, 73, 92, 112].map((r) => <ellipse key={r} cx="100" cy="56" rx={r} ry={r * .94} strokeWidth="5" opacity=".16" />)}<rect className="sheet" x="68" y="20" width="64" height="72" rx="6" /><Lines x={76} y={32} /></>}
</svg>
const Lines = ({ x, y }: { x: number; y: number }) => <g className="lines"><rect x={x} y={y} width="26" height="5" rx="2" className="strong" /><rect x={x} y={y + 13} width="48" height="8" rx="2.5" /><rect x={x} y={y + 25} width="48" height="8" rx="2.5" /><rect x={x} y={y + 38} width="48" height="9" rx="2.5" className="go" /></g>

export function LoginPages({ value, onChange }: { value: LoginPage; onChange: (v: LoginPage) => void }) {
  const all = [['forest', 'loginForest', 'loginForestText'], ['classic', 'loginClassic', 'loginClassicText']] as const
  const key = (e: React.KeyboardEvent<HTMLElement>) => { if (!/^Arrow/.test(e.key)) return; e.preventDefault(); onChange(value === 'forest' ? 'classic' : 'forest'); (e.currentTarget.querySelector('[aria-checked="false"]') as HTMLElement | null)?.focus() }
  return (
    <div className="card"><header><InfoTip text={t('loginPageTip')} /><h2 id="login-pages">{t('loginPageTitle')}</h2></header>
      <div className="body looks" role="radiogroup" aria-labelledby="login-pages" data-tour="general-login-page" onKeyDown={key}>{all.map(([id, name, text]) => <button type="button" key={id} role="radio" aria-checked={value === id} tabIndex={value === id ? 0 : -1} onClick={() => onChange(id)}><Picture page={id} /><span className="row"><b className="grow">{t(name)}</b>{value === id && <Icon n="check" />}</span><span className="soft">{t(text)}</span></button>)}</div></div>
  )
}
