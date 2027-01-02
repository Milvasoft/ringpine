import type { ReactNode } from 'react'
import { LANGS, setLang, t, useLang, type Lang } from '../i18n'
import { brand } from '../lib'
import { Icon, Logo, Select } from '../ui'
import type { ForestHandle } from './LoginForest'

/** Logodaki kütüğün kesiti: iç içe, hafif eğri yaş halkaları. Hareketsizdir. */
const rings = Array.from({ length: 15 }, (_, i) => {
  const r = 46 + i * 39 + Math.sin(i * 2.3) * 9, n = 72
  const at = Array.from({ length: n }, (_, k) => { const a = (k / n) * Math.PI * 2, w = r * (1 + .022 * Math.sin(a * 3 + i * .22) + .014 * Math.sin(a * 5 - i * .31) + .03 * Math.cos(a - .7)); return `${(w * Math.cos(a)).toFixed(1)} ${(w * Math.sin(a) * .96).toFixed(1)}` })
  return { d: `M${at.join('L')}Z`, w: 7 + ((i * 7) % 5) * 4.5 }
})
const Rings = () => <svg className="rings" viewBox="-640 -640 1280 1280" preserveAspectRatio="xMidYMid slice" aria-hidden="true">{rings.map((r, i) => <path key={i} d={r.d} strokeWidth={r.w} />)}<path className="mark" d={rings[10].d} strokeWidth={rings[10].w} pathLength="100" strokeDasharray="5 95" strokeDashoffset="-88" /></svg>

/** Giriş ve girişle ilgili tek formlu sayfalar. `forest` verilirse arkasında hareketli orman durur, yoksa form ortadadır. */
export function Shell({ onSubmit, scope, forest, children }: { onSubmit?: (e: React.FormEvent) => void; scope: string; forest?: ForestHandle; children: ReactNode }) {
  const lang = useLang(), live = !!forest?.on
  return (
    <div className={'login' + (live ? ' live' : '') + (forest?.entering ? ' entering' : '')}>
      {live ? <div className="sky" ref={forest.sky} aria-hidden="true" /> : <Rings />}
      <form className={live ? '' : 'card'} ref={forest?.form} onSubmit={onSubmit} inert={forest?.entering} data-tour-scope={scope}>
        <div className="brand" translate="no"><Logo />{brand.name}</div>
        {children}
        <div className="foot"><Select icon="globe" up label={t('language')} tour="login-language" value={lang} onChange={(v) => { setLang(v as Lang).catch(() => {}) }} options={LANGS.map((l) => ({ value: l.id, label: l.name }))} />{live && <button type="button" className="btn ghost still" aria-label={t('loginStill')} title={t('loginStill')} aria-pressed={forest.held} onClick={() => forest.hold(!forest.held)}><Icon n={forest.held ? 'play' : 'pause'} s={16} /></button>}</div>
      </form>
    </div>
  )
}
