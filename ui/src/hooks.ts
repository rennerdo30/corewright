import { useCallback, useEffect, useRef, useState } from 'react'

/** Shared in-memory cache seeded from the native host's parallel boot prefetch so first paint & tab switches are instant. */
const pollCache = new Map<string, { data: unknown; at: number }>()

const boot = window.__COREWRIGHT__?.initial
if (boot) {
  const at = boot.at ?? Date.now()
  if (boot.status) pollCache.set('status', { data: boot.status, at })
  if (boot.system) pollCache.set('system', { data: boot.system, at })
  if (boot.topology) pollCache.set('topology', { data: boot.topology, at })
  if (boot.devices) pollCache.set('devices:', { data: boot.devices, at })
  if (boot.processes) pollCache.set('processes:', { data: boot.processes, at })
}

/** True while the page is visible. Hidden pages do no work (hard CPU constraint). */
export function usePageVisible(): boolean {
  const [visible, setVisible] = useState(!document.hidden)
  useEffect(() => {
    const on = () => setVisible(!document.hidden)
    document.addEventListener('visibilitychange', on)
    return () => document.removeEventListener('visibilitychange', on)
  }, [])
  return visible
}

/**
 * Polls `load` every `intervalMs` while the page is visible. The next request starts only after the
 * previous one finished, so a slow service never gets a request pile-up.
 * When `cacheKey` is given, renders immediately from any recent value (including boot prefetch or
 * another page's poll) and avoids redundant immediate fetches when the cached data is still fresh.
 */
export function usePoll<T>(load: () => Promise<T>, intervalMs: number, enabled = true, cacheKey?: string) {
  const [data, setData] = useState<T | undefined>(() => (cacheKey ? (pollCache.get(cacheKey)?.data as T | undefined) : undefined))
  const [error, setError] = useState<string>()
  const visible = usePageVisible()
  const loadRef = useRef(load)
  loadRef.current = load
  const [nonce, setNonce] = useState(0)

  useEffect(() => {
    if (!visible || !enabled) return
    let stopped = false
    let timer: number | undefined
    const run = async () => {
      try {
        const value = await loadRef.current()
        if (cacheKey) pollCache.set(cacheKey, { data: value, at: Date.now() })
        if (!stopped) {
          setData(value)
          setError(undefined)
        }
      } catch (e) {
        if (!stopped) setError(e instanceof Error ? e.message : String(e))
      }
      if (!stopped) timer = window.setTimeout(run, intervalMs)
    }

    const cached = cacheKey ? pollCache.get(cacheKey) : undefined
    const age = cached ? Date.now() - cached.at : Infinity
    if (cached && nonce === 0 && age < intervalMs) {
      setData(cached.data as T)
      timer = window.setTimeout(run, Math.max(50, intervalMs - age))
    } else {
      run()
    }
    return () => {
      stopped = true
      window.clearTimeout(timer)
    }
  }, [visible, enabled, intervalMs, nonce, cacheKey])

  const reload = useCallback(() => setNonce((n) => n + 1), [])
  return { data, error, reload }
}
