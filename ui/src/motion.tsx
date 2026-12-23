import { useEffect, useLayoutEffect, useRef, useState, type RefObject } from 'react'

const still = () => matchMedia('(prefers-reduced-motion: reduce)').matches

/** Seçili düğmenin zeminini kaydırır. Kap seçili olanın yerini --gx/--gy/--gw/--gh ile bilir; zemini app.css'teki .glide::before çizer. */
export function useGlide<T extends HTMLElement>(chosen = ':is([aria-selected="true"], [aria-pressed="true"])'): RefObject<T | null> {
  const ref = useRef<T>(null), last = useRef('')
  const place = () => {
    const box = ref.current, on = box?.querySelector<HTMLElement>(chosen)
    if (!box) return
    let x = 0, y = 0, el: HTMLElement | null = on ?? null
    while (el && el !== box) { x += el.offsetLeft; y += el.offsetTop; el = el.offsetParent as HTMLElement | null }
    const at = on && on.offsetWidth ? `${x} ${y} ${on.offsetWidth} ${on.offsetHeight}` : ''
    if (at === last.current) return
    // İlk yerleşimde ve gizliyken kaymaz, doğrudan yerine konur
    box.classList.toggle('moves', !!last.current && !!at)
    last.current = at
    box.classList.toggle('glide', !!at)
    if (at) at.split(' ').forEach((v, i) => box.style.setProperty(['--gx', '--gy', '--gw', '--gh'][i], v + 'px'))
  }
  useLayoutEffect(place)
  useEffect(() => { const o = new ResizeObserver(place); if (ref.current) o.observe(ref.current); return () => o.disconnect() }, [])
  return ref
}

/** Kapanan parçayı çıkış hareketi bitene kadar tutar. */
export function useLinger(open: boolean, ms = 120) {
  const [shown, set] = useState(open)
  useEffect(() => { if (open) { set(true); return } const x = setTimeout(() => set(false), still() ? 0 : ms); return () => clearTimeout(x) }, [open, ms])
  return { shown: open || shown, out: !open && shown }
}

/** Sayıyı eski değerinden yenisine yürütür. Sekme gizliyse ya da hareket kapalıysa doğrudan yazar. */
export function Count({ v, f }: { v: number; f: (v: number) => string }) {
  const [now, set] = useState(() => (still() || document.hidden ? v : 0)), from = useRef(now)
  useEffect(() => {
    let id = 0
    const a = from.current, end = () => { cancelAnimationFrame(id); from.current = v; set(v) }
    if (a === v) return
    if (still() || document.hidden || !Number.isFinite(v)) return end()
    const t0 = performance.now(), whole = Number.isInteger(v)
    id = requestAnimationFrame(function tick(t) {
      const p = Math.min(1, Math.max(0, t - t0) / 450), x = a + (v - a) * (1 - (1 - p) ** 3)
      if (p === 1) return end()
      from.current = whole ? Math.round(x) : x; set(from.current); id = requestAnimationFrame(tick)
    })
    const x = setTimeout(end, 700) // kare gelmezse de sayı doğru kalsın
    return () => { cancelAnimationFrame(id); clearTimeout(x) }
  }, [v])
  return <>{f(now)}</>
}

/** Canlı akış: yeni satırlar üstten girerken eskiler yerinden aşağı kayar. Aşağı inmiş okuyucunun önü oynatılmaz. */
export function useArrivals(on: boolean, ids: string[]) {
  const ref = useRef<HTMLDivElement>(null), first = useRef<string | undefined>(undefined)
  useLayoutEffect(() => {
    const n = first.current ? ids.indexOf(first.current) : 0, box = ref.current
    first.current = ids[0]
    if (!on || !box || n < 1 || still() || document.hidden || (box.closest('main')?.scrollTop ?? 0) > 160) return
    const h = box.querySelector<HTMLElement>('button.log')?.offsetHeight ?? 28
    box.animate([{ transform: `translateY(${-h * Math.min(n, 12)}px)` }, { transform: 'none' }], { duration: 260, easing: 'cubic-bezier(.2, .8, .3, 1)' })
  }, [on, ids[0]]) // eslint-disable-line
  return ref
}
