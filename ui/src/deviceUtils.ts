import type { Page } from './App'
import { bytes } from './format'
import type { Device } from './types'

export const unavailable = 'not available'
export const rate = (n: number) => (n < 1024 ? `${Math.round(n)} B/s` : `${bytes(n)}/s`)
export const bits = (n: number) => {
  const b = n * 8
  return b >= 1e9 ? `${(b / 1e9).toFixed(1)} Gbps` : b >= 1e6 ? `${(b / 1e6).toFixed(1)} Mbps` : `${(b / 1e3).toFixed(0)} Kbps`
}
export const display = (n: number | undefined | null, format: (n: number) => string) => (n == null ? unavailable : format(n))

/** The device's chart: GPU load, or read + write (receive + send) per second. */
export function deviceSeries(d?: Device) {
  const h = d?.history
  return {
    time: h?.time ?? [],
    values:
      h?.primary.map((v, i) => (d?.kind === 'gpu' ? v : v == null || h.secondary[i] == null ? null : v + h.secondary[i]!)) ?? [],
  }
}

/** Short names for selectors: "Disk 0, Northstar N4 Pro (C:)", "GPU 1, Lumen Arc 24", "Wi-Fi". */
export const letters = (volumes?: string[]) => (volumes ?? []).filter((v) => /^[A-Z]:\\?$/i.test(v)).map((v) => v.replace(/\\$/, ''))

export const deviceLabel = (d: Device) =>
  d.kind === 'disk'
    ? `Disk ${d.index}, ${d.name}${letters(d.volumes).length ? ` (${letters(d.volumes).join(' ')})` : ''}`
    : d.kind === 'gpu'
      ? `GPU ${d.index ?? d.id.split(':')[1]}, ${d.name}`
      : d.alias || d.name

export type DeviceSection = 'cpu' | 'memory' | 'disk' | 'gpu' | 'network'
let pendingSection: DeviceSection | undefined

/** Opens Devices at one section (Overview card titles). */
export function openDeviceSection(section: DeviceSection, open: (p: Page) => void) {
  pendingSection = section
  open('devices')
}

export function takePendingDeviceSection(): DeviceSection | undefined {
  const s = pendingSection
  pendingSection = undefined
  return s
}
