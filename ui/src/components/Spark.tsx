import { useEffect, useRef, useState } from 'react'

/** 1, 2 or 5 × 10^n at or above v, so the top line is a round number with some headroom. */
export function niceCeil(v: number): number {
  if (v <= 0) return 1
  const p = 10 ** Math.floor(Math.log10(v))
  for (const m of [1, 2, 5, 10]) if (m * p >= v) return m * p
  return 10 * p
}

let cachedStyleDark: boolean | undefined
const cssCache = new Map<string, string>()

function resolveColor(name: string, dark: boolean): string {
  if (cachedStyleDark !== dark) {
    cachedStyleDark = dark
    cssCache.clear()
  }
  let v = cssCache.get(name)
  if (v === undefined) {
    v = getComputedStyle(document.documentElement).getPropertyValue(name).trim()
    cssCache.set(name, v)
  }
  return v || '#60cdff'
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

// Single shared ResizeObserver for all sparklines on the page (avoids N observers and batches layout reads).
const resizeCallbacks = new WeakMap<Element, (width: number) => void>()
let sharedObserver: ResizeObserver | undefined
function observeWidth(el: Element, cb: (width: number) => void): () => void {
  if (!sharedObserver) {
    sharedObserver = new ResizeObserver((entries) => {
      for (let i = 0; i < entries.length; i++) {
        const e = entries[i]
        resizeCallbacks.get(e.target)?.(Math.round(e.contentRect.width))
      }
    })
  }
  resizeCallbacks.set(el, cb)
  sharedObserver.observe(el)
  return () => {
    resizeCallbacks.delete(el)
    sharedObserver?.unobserve(el)
  }
}

export interface SparkProps {
  time: number[]
  values: (number | null)[]
  colorVar: string
  /** The top of the scale: the real maximum (100 %, total memory) or a rounded peak. */
  top: number
  /** Labels for the top and middle guide lines, e.g. "100 %" / "50 %" or "61 GB" / "31 GB". */
  topLabel: string
  midLabel: string
  format: (v: number) => string
  height?: number
}

/**
 * Lightweight, zero-layout-thrash Canvas sparkline for Overview and Devices cards.
 * Keeps uPlot out of the initial bundle and draws all 6 overview charts in < 2 ms total.
 */
export function Spark({ time, values, colorVar, top, topLabel, midLabel, height = 84 }: SparkProps) {
  const hostRef = useRef<HTMLDivElement>(null)
  const canvasRef = useRef<HTMLCanvasElement>(null)
  const widthRef = useRef(0)
  const hoverRef = useRef<number | null>(null)
  const dark = useScheme()

  const draw = useRef<() => void>(() => {})
  draw.current = () => {
    const canvas = canvasRef.current
    const w = widthRef.current
    if (!canvas || w <= 0) return
    const dpr = window.devicePixelRatio || 1
    const pw = Math.round(w * dpr)
    const ph = Math.round(height * dpr)
    if (canvas.width !== pw || canvas.height !== ph) {
      canvas.width = pw
      canvas.height = ph
    }
    const ctx = canvas.getContext('2d')
    if (!ctx) return
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0)
    ctx.clearRect(0, 0, w, height)

    const n = Math.min(time.length, values.length)
    if (n < 2) return

    const t0 = time[0]
    const span = time[n - 1] - t0
    if (span <= 0) return

    const color = resolveColor(colorVar, dark)
    const fill = withAlpha(color, 0.22)
    const scaleTop = top > 0 ? top : 1
    const plotTop = 1.5
    const plotH = height - plotTop

    const xOf = (i: number) => ((time[i] - t0) / span) * w
    const yOf = (v: number) => plotTop + plotH * (1 - Math.max(0, Math.min(1, v / scaleTop)))

    // Draw contiguous non-null runs as filled area + top stroke.
    ctx.lineWidth = 1.5
    ctx.lineJoin = 'round'
    ctx.strokeStyle = color
    ctx.fillStyle = fill

    let i = 0
    while (i < n) {
      while (i < n && values[i] == null) i++
      if (i >= n) break
      const start = i
      const xStart = xOf(start)
      ctx.beginPath()
      ctx.moveTo(xStart, yOf(values[start]!))
      i++
      while (i < n && values[i] != null) {
        ctx.lineTo(xOf(i), yOf(values[i]!))
        i++
      }
      const end = i - 1
      if (end > start) {
        ctx.stroke()
        ctx.lineTo(xOf(end), height)
        ctx.lineTo(xStart, height)
        ctx.closePath()
        ctx.fill()
      } else {
        ctx.fillStyle = color
        ctx.beginPath()
        ctx.arc(xStart, yOf(values[start]!), 1.5, 0, Math.PI * 2)
        ctx.fill()
        ctx.fillStyle = fill
      }
    }

    // Hover hairline + point marker (matches uPlot cursor style).
    const hx = hoverRef.current
    if (hx != null) {
      const targetT = t0 + (hx / w) * span
      let lo = 0
      let hi = n - 1
      while (lo < hi) {
        const mid = (lo + hi) >> 1
        if (time[mid] < targetT) lo = mid + 1
        else hi = mid
      }
      if (lo > 0 && Math.abs(time[lo - 1] - targetT) < Math.abs(time[lo] - targetT)) lo--
      const v = values[lo]
      if (v != null) {
        const px = xOf(lo)
        const py = yOf(v)
        ctx.strokeStyle = withAlpha(color, 0.45)
        ctx.lineWidth = 1
        ctx.beginPath()
        ctx.moveTo(px, 0)
        ctx.lineTo(px, height)
        ctx.stroke()

        ctx.fillStyle = color
        ctx.beginPath()
        ctx.arc(px, py, 3, 0, Math.PI * 2)
        ctx.fill()
      }
    }
  }

  useEffect(() => {
    const el = hostRef.current
    if (!el) return
    return observeWidth(el, (w) => {
      if (w > 0 && w !== widthRef.current) {
        widthRef.current = w
        draw.current()
      }
    })
  }, [])

  useEffect(() => {
    draw.current()
  }, [time, values, top, colorVar, height, dark])

  return (
    <div
      className="spark"
      style={{ height }}
      onPointerMove={(e) => {
        const rect = e.currentTarget.getBoundingClientRect()
        hoverRef.current = Math.max(0, Math.min(rect.width, e.clientX - rect.left))
        draw.current()
      }}
      onPointerLeave={() => {
        hoverRef.current = null
        draw.current()
      }}
    >
      <div ref={hostRef} className="spark-plot">
        <canvas ref={canvasRef} style={{ display: 'block', width: '100%', height }} />
      </div>
      <div className="spark-line top">
        <span>{topLabel}</span>
      </div>
      <div className="spark-line mid">
        <span>{midLabel}</span>
      </div>
    </div>
  )
}
