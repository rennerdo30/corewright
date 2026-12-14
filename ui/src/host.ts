import { useEffect, useState } from 'react'

/** True inside the Corewright dashboard window (WebView2 host), false in a normal browser during development. */
export const isHost = !!window.chrome?.webview && window.__COREWRIGHT__?.host === 'dashboard'

export const post = (message: unknown) => window.chrome?.webview?.postMessage(message)

export interface WindowState {
  maximized: boolean
  active: boolean
}

/** Window state pushed by the host (maximized for the restore glyph, active to dim the title like Windows does). */
export function useWindowState(): WindowState {
  const [state, setState] = useState<WindowState>(() => ({
    maximized: !!window.__COREWRIGHT__?.window?.maximized,
    active: window.__COREWRIGHT__?.window?.active !== false,
  }))
  useEffect(() => {
    const wv = window.chrome?.webview
    if (!wv) return
    const on = (e: { data: unknown }) => {
      const d = e.data as { type?: string; maximized?: boolean; active?: boolean }
      if (d?.type === 'window') setState({ maximized: !!d.maximized, active: d.active !== false })
    }
    wv.addEventListener('message', on)
    return () => wv.removeEventListener('message', on)
  }, [])
  return state
}

export const iconUrl = (path?: string) =>
  isHost && path ? `https://corewright.host/icon?size=32&path=${encodeURIComponent(path)}` : undefined

const descriptions = new Map<string, string>()
const pending = new Set<string>()
const descListeners = new Set<() => void>()

// Seed from the native host's parallel boot prefetch so the initial Overview render already has friendly app names.
const bootDesc = window.__COREWRIGHT__?.initial?.descriptions
if (bootDesc) {
  for (const [k, v] of Object.entries(bootDesc)) descriptions.set(k, v)
}

/**
 * File descriptions ("Google Chrome") for exe paths, fetched in bounded batched background requests
 * from the host and cached for the session (plus persisted on disk by the host).
 */
export function useDescriptions(paths: (string | undefined)[]): Map<string, string> {
  const [, bump] = useState(0)

  useEffect(() => {
    const onUpdate = () => bump((n) => n + 1)
    descListeners.add(onUpdate)
    return () => {
      descListeners.delete(onUpdate)
    }
  }, [])

  let missing: string[] | undefined
  if (isHost) {
    let encodedLen = 0
    for (let i = 0; i < paths.length; i++) {
      const p = paths[i]
      if (!p || descriptions.has(p) || pending.has(p)) continue
      if (!missing) missing = []
      if (!missing.includes(p)) {
        const pieceLen = encodeURIComponent(p).length + 3
        if (missing.length > 0 && (missing.length >= 40 || encodedLen + pieceLen > 4000)) break
        missing.push(p)
        encodedLen += pieceLen
      }
    }
  }
  const missingKey = missing ? missing.join('\n') : ''

  useEffect(() => {
    if (!isHost || !missingKey) return
    const batch = missingKey.split('\n').filter((p) => p && !descriptions.has(p) && !pending.has(p))
    if (batch.length === 0) return
    for (const p of batch) pending.add(p)
    const qs = batch.map((p) => `p=${encodeURIComponent(p)}`).join('&')
    fetch(`https://corewright.host/describe-batch?${qs}`)
      .then((r) => (r.ok ? r.json() : {}))
      .then((map: Record<string, string>) => {
        for (const p of batch) descriptions.set(p, map[p] ?? '')
      })
      .catch(() => {
        for (const p of batch) descriptions.set(p, '')
      })
      .finally(() => {
        for (const p of batch) pending.delete(p)
        for (const fn of descListeners) fn()
      })
  }, [missingKey])
  return descriptions
}

const LEVEL_LABELS: Record<string, string> = {
  idle: 'Idle',
  belowNormal: 'Below normal',
  normal: 'Normal',
  aboveNormal: 'Above normal',
  high: 'High',
  realtime: 'Realtime',
  veryLow: 'Very low',
  low: 'Low',
  medium: 'Medium',
}

/** "belowNormal" → "Below normal". */
export const levelLabel = (v?: string | null) => (v ? LEVEL_LABELS[v] ?? v : '')
