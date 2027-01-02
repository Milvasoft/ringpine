import { createContext, useCallback, useContext, useState } from 'react'
import { t, type Key } from './i18n'
import { api, type ApiError } from './lib'

export interface Me {
  id: string; userName: string; name: string; email: string; roles: { id: string; name: string }[]; permissions: string[]
  mustChange: boolean; hasPassword: boolean; fixedPassword: boolean; twoStep: boolean; recoveryLeft: number; passkeys: number; secondStepMissing: boolean; hide: string[]; links: string[]
}
export interface AuthState { brand: string; ready: boolean; setup: boolean; signedIn: boolean; passwordLogin: boolean; passkeys: boolean; minPassword: number; loginPage: 'forest' | 'classic'; sso: { id: string; name: string }[]; user: Me | null }

export const MeCtx = createContext<{ me: Me; sso: AuthState['sso']; minPassword: number; reload: () => void }>(null!)
export const useMe = () => useContext(MeCtx)
export const useCan = () => { const p = useMe().me.permissions; return (x: string) => p.includes(x) }

const BUILT_IN: Record<string, string> = { admin: 'Admin', member: 'Member', viewer: 'Viewer' }
/** Hazır roller adı değiştirilmedikçe arayüz dilinde gösterilir. */
export const roleName = (r: { id: string; name: string }) => (BUILT_IN[r.id] === r.name ? t(`role.${r.id}` as Key) : r.name)

/** Kaydetme düğmelerinin ortak hali: meşgul, hata ve tek seferde bir istek. */
export function useAct() {
  const [busy, setBusy] = useState(false), [err, setErr] = useState<ApiError>()
  const run = useCallback(async (f: () => Promise<unknown>) => { setBusy(true); setErr(undefined); try { await f(); return true } catch (e) { setErr(e as ApiError); return false } finally { setBusy(false) } }, [])
  return { busy, err, run, setErr }
}
export const send = <T = void>(method: 'POST' | 'PUT' | 'DELETE', path: string, body?: unknown) => api<T>(path, { method, body })
