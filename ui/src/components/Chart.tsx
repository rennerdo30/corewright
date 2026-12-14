import { useEffect, useRef, useState } from 'react'
import uPlot from 'uplot'
import 'uplot/dist/uPlot.min.css'

interface Props {
  time: number[]
  values: number[]
  /** A CSS custom property such as "--chart-1"; resolved against the current theme. */
  colorVar: string
  height?: number
  max?: number
  format: (v: number) => string
  /** An optional second series drawn over the first (usage history: one program's share). */
  values2?: (number | null)[]
  colorVar2?: string
  /** Bars instead of an area: for hourly buckets. */
  bars?: boolean
}

let cachedStyleDark: boolean | undefined
const cssCache = new Map<string, string>()

const css = (name: string, dark: boolean) => {
  if (cachedStyleDark !== dark) {
    cachedStyleDark = dark
    cssCache.clear()
  }
  let v = cssCache.get(name)
  if (v === undefined) {
    v = getComputedStyle(document.documentElement).getPropertyValue(name).trim()
    cssCache.set(name, v)
  }
  return v
}

function withAlpha(color: string, alpha: number): string {
  const m = /^#([0-9a-f]{6})$/i.exec(color)
  if (!m) return color
  const n = parseInt(m[1], 16)
  return `rgba(${n >> 16}, ${(n >> 8) & 255}, ${n & 255}, ${alpha})`
}

const schemeQuery = matchMedia('(prefers-color-scheme: dark)')
const schemeListeners = new Set<(dark: boolean) => void>()
schemeQuery.addEventListener('change', () => {
  const d = schemeQuery.matches
  for (const fn of schemeListeners) fn(d)
})

/** Re-renders charts when Windows switches between light and dark (shared single MediaQueryList listener). */
function useScheme(): boolean {
  const [dark, setDark] = useState(schemeQuery.matches)
  useEffect(() => {
    schemeListeners.add(setDark)
    return () => {
      schemeListeners.delete(setDark)
    }
  }, [])
  return dark
}

/** A small live area chart. uPlot is created once per theme and only gets new data afterwards. */
export function Chart({ time, values, colorVar, height = 120, max, format, values2, colorVar2, bars }: Props) {
  const host = useRef<HTMLDivElement>(null)
  const plot = useRef<uPlot | null>(null)
  const formatRef = useRef(format)
  formatRef.current = format
  const dark = useScheme()

  useEffect(() => {
    const el = host.current
    if (!el) return
    const color = css(colorVar, dark) || '#60cdff'
    const axis = css('--text-2', dark)
    const grid = css('--divider', dark)
    const color2 = colorVar2 ? css(colorVar2, dark) || '#f7630c' : undefined
    let lastW = el.clientWidth
    const opts: uPlot.Options = {
      width: lastW,
      height,
      legend: { show: false },
      cursor: { points: { size: 6 }, drag: { x: false, y: false } },
      scales: { x: { time: true }, y: { range: (_u, _min, dataMax) => [0, max ?? Math.max(dataMax * 1.15, 1)] } },
      axes: [
        { stroke: axis, grid: { stroke: grid, width: 1 }, ticks: { show: false }, font: '12px "Segoe UI Variable Text", "Segoe UI"' },
        {
          stroke: axis,
          grid: { stroke: grid, width: 1 },
          ticks: { show: false },
          size: 64,
          font: '12px "Segoe UI Variable Text", "Segoe UI"',
          values: (_u, splits) => splits.map((v) => formatRef.current(v)),
        },
      ],
      series: [
        {},
        {
          stroke: color,
          width: bars ? 0 : 2,
          fill: withAlpha(color, bars ? 0.45 : 0.16),
          points: { show: false },
          paths: bars ? uPlot.paths.bars!({ size: [0.8, 40] }) : undefined,
          value: (_u, v) => (v == null ? '' : formatRef.current(v)),
        },
        ...(color2
          ? [{
              stroke: color2,
              width: bars ? 0 : 2,
              fill: withAlpha(color2, bars ? 0.9 : 0.2),
              points: { show: false },
              paths: bars ? uPlot.paths.bars!({ size: [0.5, 24] }) : undefined,
              value: (_u: uPlot, v: number | null) => (v == null ? '' : formatRef.current(v)),
            }]
          : []),
      ],
    }
    plot.current = new uPlot(opts, colorVar2 ? [[], [], []] : [[], []], el)
    const ro = new ResizeObserver(() => {
      const w = el.clientWidth
      if (w > 0 && w !== lastW) {
        lastW = w
        plot.current?.setSize({ width: w, height })
      }
    })
    ro.observe(el)
    return () => {
      ro.disconnect()
      plot.current?.destroy()
      plot.current = null
    }
  }, [colorVar, colorVar2, bars, height, max, dark])

  useEffect(() => {
    const t = time.map((x) => x / 1000)
    plot.current?.setData(colorVar2 ? [t, values, values2 ?? values.map(() => null)] : [t, values])
  }, [time, values, values2, colorVar2, dark])

  return <div ref={host} className="chart" />
}
