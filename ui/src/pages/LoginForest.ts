import { useEffect, useMemo, useRef, useState, type RefObject } from 'react'
import type { Forest } from './forest'

const FADE = 600, HELD = 'login-still', wasHeld = () => { try { return localStorage.getItem(HELD) === '1' } catch { return false } }
export interface ForestHandle { on: boolean; entering: boolean; held: boolean; hold: (on: boolean) => void; sky: RefObject<HTMLDivElement | null>; form: RefObject<HTMLFormElement | null>; pulse: () => void; fail: (on: boolean) => void; wait: (on: boolean) => void; enter: () => Promise<void> }

/** Orman formdan sonra iner; gelmezse ya da çizilemezse form düz zeminde çalışır. */
export function useForest(on: boolean): ForestHandle {
  const sky = useRef<HTMLDivElement>(null), form = useRef<HTMLFormElement>(null), scene = useRef<Forest>(null), canvas = useRef<HTMLCanvasElement>(null), [entering, setEntering] = useState(false), [held, setHeld] = useState(wasHeld)
  useEffect(() => {
    if (!on || !sky.current) return
    let gone = false
    const surface = document.createElement('canvas'), dark = () => document.documentElement.dataset.theme === 'dark'
    sky.current.append(surface); canvas.current = surface
    const themes = new MutationObserver(() => scene.current?.theme(dark()))
    themes.observe(document.documentElement, { attributeFilter: ['data-theme'] })
    import('./forest').then(({ createForest }) => { if (gone) return; scene.current = createForest(surface, dark(), () => form.current?.getBoundingClientRect()); if (wasHeld()) scene.current?.hold(true); surface.classList.add('in') }).catch(() => { /* form ormansız da çalışır */ })
    return () => {
      gone = true; themes.disconnect()
      const s = scene.current
      scene.current = null
      if (canvas.current === surface) { s?.stop(); surface.remove(); return }
      // Girişten sonra panelin üstünde kaybolana kadar yaşar
      requestAnimationFrame(() => requestAnimationFrame(() => surface.classList.add('gone')))
      setTimeout(() => { s?.stop(); surface.remove() }, FADE + 250)
    }
  }, [on])
  const calls = useMemo(() => ({
    pulse: () => scene.current?.pulse(), fail: (x: boolean) => scene.current?.fail(x), wait: (x: boolean) => scene.current?.wait(x),
    hold: (x: boolean) => { try { localStorage.setItem(HELD, x ? '1' : '') } catch { /* gizli sekme */ } setHeld(x); scene.current?.hold(x) },
    enter: async () => {
      const s = scene.current, surface = canvas.current
      if (!s || !surface || matchMedia('(prefers-reduced-motion: reduce)').matches) return
      setEntering(true)
      await s.enter()
      canvas.current = null
      surface.className = 'forest-leaving'
      document.body.append(surface)
    },
  }), [])
  return { on, entering, held, sky, form, ...calls }
}
