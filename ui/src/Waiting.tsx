import type { AnimationItem } from 'lottie-web'
import { useEffect, useRef, useState } from 'react'
import { t } from './i18n'

const still = () => matchMedia('(prefers-reduced-motion: reduce)').matches
const REST = 900, FADE = 220 // logoda durma ve baştan başlamadan önce kaybolma süresi

/** Oynatıcı ayrı iner; gelene kadar, inemezse ya da hareket kapalıysa hareketsiz logo durur. */
function LogoMotion() {
  const box = useRef<HTMLDivElement>(null), stage = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (still()) return
    let gone = false, item: AnimationItem | undefined, timer = 0, resting = false
    const later = (f: () => void, ms: number) => { clearTimeout(timer); timer = window.setTimeout(f, ms) }
    // Son kareden boş kareye atlamasın diye kaybolup baştan başlar
    const again = () => { stage.current?.classList.add('out'); later(() => { box.current?.classList.add('plays'); stage.current?.classList.remove('out'); resting = false; item?.goToAndPlay(0, true) }, FADE) }
    const rest = () => { resting = true; stage.current?.classList.remove('out'); if (!document.hidden) later(again, REST) }
    const seen = () => { if (document.hidden) { clearTimeout(timer); item?.pause() } else if (resting) rest(); else item?.play() }
    const dark = document.documentElement.dataset.theme === 'dark'
    Promise.all([import('lottie-web/build/player/lottie_light.min.js'), dark ? import('./assets/logo-motion-dark.json') : import('./assets/logo-motion.json')]).then(([player, data]) => {
      if (gone || !box.current) return
      item = player.default.loadAnimation({ container: box.current, renderer: 'svg', loop: false, autoplay: false, animationData: structuredClone(data.default) })
      item.addEventListener('complete', rest)
      document.addEventListener('visibilitychange', seen)
      resting = true
      if (!document.hidden) again()
    }).catch(() => { /* hareketsiz logo kalır */ })
    return () => { gone = true; clearTimeout(timer); document.removeEventListener('visibilitychange', seen); item?.destroy() }
  }, [])
  return <div className="logomotion" ref={stage} aria-hidden="true"><div ref={box} /><img src="/symbol.svg" alt="" className="onlight" /><img src="/symbol-dark.svg" alt="" className="ondark" /></div>
}

/** Tam sayfa bekleme. Kısa beklemede görünmez; `now` verilirse hemen görünür. Sayfa içinde "yükleniyor" bilgisini Bar verir. */
export function Waiting({ on = true, now = false, full = false, text }: { on?: boolean; now?: boolean; full?: boolean; text?: string }) {
  const [late, setLate] = useState(false)
  useEffect(() => { if (!on || now) { setLate(false); return } const x = setTimeout(() => setLate(true), 250); return () => clearTimeout(x) }, [on, now])
  if (!on || !(now || late)) return null
  return <div className={'waiting' + (full ? ' full' : '')} role={full ? 'status' : undefined}><LogoMotion />{text ? <p className="soft">{text}</p> : full && <span className="vh">{t('loading')}</span>}</div>
}
