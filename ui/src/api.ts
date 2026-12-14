import type { UsageInfo, ApiCall, MemoryModule, RuleHit, AppSettings, BackgroundRow, DevicesInfo, EngineEvent, Placement, AutopilotAction, Explain, ImportResponse, ProcessRow, RuleSet, RulesResult, Status, SystemInfo, Topology } from './types'

declare global {
  interface Window {
    __COREWRIGHT__?: {
      token?: string
      accent?: string[]
      host?: string
      scheme?: string
      perf?: boolean
      window?: { maximized?: boolean; active?: boolean }
      initial?: {
        at?: number
        status?: Status
        system?: SystemInfo
        topology?: Topology
        devices?: DevicesInfo
        descriptions?: Record<string, string>
      }
    }
    chrome?: {
      webview?: {
        postMessage: (message: unknown) => void
        addEventListener: (type: 'message', listener: (e: { data: unknown }) => void) => void
        removeEventListener: (type: 'message', listener: (e: { data: unknown }) => void) => void
      }
    }
  }
}

export class ApiError extends Error {
  constructor(
    public status: number,
    public body: unknown,
  ) {
    super(status === 401 ? 'Not authorized: open Corewright from the tray.' : `Request failed (${status})`)
  }
}

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  // Screenshot mode (VITE_DEMO=1): made-up data, no service. A compile-time constant, so normal builds drop demo.ts.
  if (import.meta.env.VITE_DEMO === '1') return (await import('./demo')).demoRequest(method, path, body) as Promise<T>
  const headers: Record<string, string> = {}
  const token = window.__COREWRIGHT__?.token
  if (token) headers.Authorization = `Bearer ${token}`
  if (body !== undefined) headers['Content-Type'] = 'application/json'

  const res = await fetch(`/api/v1${path}`, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (res.status === 204) return undefined as T
  const text = await res.text()
  const data = text ? JSON.parse(text) : undefined
  if (!res.ok) throw new ApiError(res.status, data)
  return data as T
}

const HISTORY_CAP = 300
let lastSystem: SystemInfo | undefined = window.__COREWRIGHT__?.initial?.system

function appendCapped<T>(prev: T[] | undefined, next: T[] | undefined): T[] {
  if (!prev?.length) return next ?? []
  if (!next?.length) return prev
  const merged = prev.concat(next)
  return merged.length > HISTORY_CAP ? merged.slice(merged.length - HISTORY_CAP) : merged
}

async function fetchSystem(): Promise<SystemInfo> {
  const since = lastSystem?.historyTime.length ? lastSystem.historyTime[lastSystem.historyTime.length - 1] : undefined
  const data = await request<SystemInfo>('GET', since ? `/system?since=${since}` : '/system')
  if (since && lastSystem && data.historyTime.length < HISTORY_CAP) {
    const curLast = lastSystem.historyTime.length ? lastSystem.historyTime[lastSystem.historyTime.length - 1] : undefined
    if (data.historyTime.length === 0) {
      // No new points since `since`: keep our existing rolling window.
      data.historyTime = lastSystem.historyTime
      data.historyCpu = lastSystem.historyCpu
      data.historyMemory = lastSystem.historyMemory
      data.historyIo = lastSystem.historyIo
      data.historyGpu = lastSystem.historyGpu
      data.historyNetReceive = lastSystem.historyNetReceive
      data.historyNetSend = lastSystem.historyNetSend
      if (lastSystem.historyResponsiveness) data.historyResponsiveness = lastSystem.historyResponsiveness
    } else if (curLast !== undefined && data.historyTime[0] > since) {
      // Delta response: deduplicate against current tail in case another poll finished concurrently.
      let skip = 0
      while (skip < data.historyTime.length && data.historyTime[skip] <= curLast) skip++
      const slice = <T,>(arr: T[] | undefined) => (arr && skip > 0 ? arr.slice(skip) : arr)
      data.historyTime = appendCapped(lastSystem.historyTime, slice(data.historyTime))
      data.historyCpu = appendCapped(lastSystem.historyCpu, slice(data.historyCpu))
      data.historyMemory = appendCapped(lastSystem.historyMemory, slice(data.historyMemory))
      data.historyIo = appendCapped(lastSystem.historyIo, slice(data.historyIo))
      data.historyGpu = appendCapped(lastSystem.historyGpu, slice(data.historyGpu))
      data.historyNetReceive = appendCapped(lastSystem.historyNetReceive, slice(data.historyNetReceive))
      data.historyNetSend = appendCapped(lastSystem.historyNetSend, slice(data.historyNetSend))
      if (lastSystem.historyResponsiveness || data.historyResponsiveness)
        data.historyResponsiveness = appendCapped(lastSystem.historyResponsiveness, slice(data.historyResponsiveness))
    }
  }
  lastSystem = data
  return data
}

export const api = {
  status: () => request<Status>('GET', '/status'),
  system: fetchSystem,
  devices: (history = '', includeHidden = false) => request<DevicesInfo>('GET', `/devices?history=${encodeURIComponent(history)}&includeHidden=${includeHidden}`),
  processes: (include?: string) => request<ProcessRow[]>('GET', `/processes${include ? `?include=${include}` : ''}`),
  topology: () => request<Topology>('GET', '/topology'),
  memory: () => request<MemoryModule[]>('GET', '/memory'),
  settings: () => request<AppSettings>('GET', '/settings'),
  saveSettings: (s: AppSettings) => request<{ ok: boolean; settings: AppSettings }>('PUT', '/settings', s),
  usage: (from: number, to: number, program?: string) =>
    request<UsageInfo>('GET', `/usage?from=${from}&to=${to}&limit=200${program ? `&program=${encodeURIComponent(program)}` : ''}`),
  clearUsage: () => request<void>('DELETE', '/usage'),
  background: () => request<BackgroundRow[]>('GET', '/autopilot/background'),
  placements: () => request<Placement[]>('GET', '/autopilot/placements'),
  autopilotActions: () => request<AutopilotAction[]>('GET', '/autopilot/actions'),
  autopilotPreview: () => request<{ pid: number; process: string; rule: string; slot: string; value: string; reason: string }[]>('GET', '/autopilot/preview'),
  /** One process with every detail (PM-53): command line, user, start time, current settings. */
  process: (pid: number) => request<ProcessRow>('GET', `/processes/${pid}`),
  explain: (pid: number) => request<Explain>('GET', `/processes/${pid}/explain`),
  rules: () => request<RuleSet>('GET', '/rules'),
  saveRules: (set: RuleSet) => request<RulesResult>('PUT', '/rules', set),
  apiCalls: () => request<ApiCall[]>('GET', '/api-calls'),
  ruleHistory: (id: string) => request<RuleHit[]>('GET', `/rules/${encodeURIComponent(id)}/history`),
  validateRules: (set: RuleSet) => request<RulesResult>('POST', '/rules/validate', set),
  pause: () => request<void>('POST', '/engine/pause'),
  resume: () => request<void>('POST', '/engine/resume'),
  facts: () => request<Record<string, string>>('GET', '/facts'),
  setFact: (key: string, value: string) => request<void>('PUT', `/facts/${encodeURIComponent(key)}`, { value }),
  deleteFact: (key: string) => request<void>('DELETE', `/facts/${encodeURIComponent(key)}`),
  importLasso: (iniText: string | null, apply: boolean) =>
    request<ImportResponse>('POST', '/import/process-lasso', { iniText, apply }),
  events: (after: number) => request<{ last: number; events: EngineEvent[] }>('GET', `/events?after=${after}`),
}
