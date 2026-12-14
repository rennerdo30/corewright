import { useVirtualizer } from '@tanstack/react-virtual'
import { useEffect, useMemo, useRef, useState } from 'react'
import { api } from '../api'
import { ContextMenu, type MenuEntry } from '../components/ContextMenu'
import { Dot, PageHeader, joinAnd } from '../components/PageHeader'
import { ProcessIcon } from '../components/ProcessIcon'
import { buildProcessMenu } from '../components/processMenu'
import { bytes, newId, percent } from '../format'
import { isHost, post, useDescriptions } from '../host'
import { usePoll } from '../hooks'
import { quickId, quickRule, quickSubject, setQuick } from '../quick'
import { isServiceHost, serviceHostLabel, serviceLines, serviceSearchText } from '../services'
import { isAutopilot, ownerOf } from '../roles'
import type { AppSettings, AppliedSlot, ExplainRule, ProcessRow, Rule, RuleSet, Topology } from '../types'
import { COLUMN_GROUPS, COLUMNS, type ColumnDef } from './processColumns'

type View = 'apps' | 'tree' | 'list'

/** One visible line: a single process, or an app group (all processes with the same exe name). */
interface Line {
  key: string
  items: ProcessRow[]
  p: ProcessRow // first process: used for name, icon, menus and details
  depth: number
  expandable: boolean
  expanded: boolean
  applied: AppliedSlot[]
  appliedBySlot?: Map<string, AppliedSlot>
}

function buildApplied(items: ProcessRow[]): { applied: AppliedSlot[]; appliedBySlot?: Map<string, AppliedSlot> } {
  let applied: AppliedSlot[] | undefined
  for (let i = 0; i < items.length; i++) {
    const a = items[i].applied
    if (!a?.length) continue
    if (!applied) applied = items.length === 1 ? a : [...a]
    else for (let j = 0; j < a.length; j++) applied.push(a[j])
  }
  if (!applied?.length) return { applied: EMPTY_APPLIED }
  const map = new Map<string, AppliedSlot>()
  for (let i = 0; i < applied.length; i++) if (!map.has(applied[i].slot)) map.set(applied[i].slot, applied[i])
  return { applied, appliedBySlot: map }
}
const EMPTY_APPLIED: AppliedSlot[] = []

const WIDTHS_KEY = 'corewright.processColumns.widths'
const VISIBLE_KEY = 'corewright.processColumns.visible'
const DEFAULT_VISIBLE = COLUMNS.filter((c) => c.visible).map((c) => c.id)

function load<T>(key: string, fallback: T): T {
  try {
    const raw = localStorage.getItem(key)
    return raw ? (JSON.parse(raw) as T) : fallback
  } catch {
    return fallback
  }
}

/** Value of a column for a line: one process, or the group aggregate (sum / max / same-or-Mixed). */
function cellValue(c: ColumnDef, l: Line): number | string | boolean | undefined {
  if (l.items.length === 1) return c.value(l.p)
  const values = l.items.map(c.value)
  if (c.id === 'network' && values.some((v) => typeof v === 'string')) return values.find((v) => typeof v === 'string')
  if (c.agg === 'sum') return values.reduce<number>((s, v) => s + (typeof v === 'number' ? v : 0), 0)
  if (c.agg === 'max') return values.reduce<number>((s, v) => Math.max(s, typeof v === 'number' ? v : 0), 0)
  const first = values[0]
  return values.every((v) => v === first) ? first : 'mixed'
}

export function Processes({ onCreateRule }: { onCreateRule: (r: Rule) => void }) {
  const [visible, setVisible] = useState<string[]>(() => {
    const saved = load(VISIBLE_KEY, DEFAULT_VISIBLE)
    if (localStorage.getItem('corewright.networkColumns.v1')) return saved
    const next = [...new Set([...saved, 'networkblocked', 'uploadlimit', 'netpriority'])]
    localStorage.setItem(VISIBLE_KEY, JSON.stringify(next)); localStorage.setItem('corewright.networkColumns.v1', '1')
    return next
  })
  const [widths, setWidths] = useState<Record<string, number>>(() => load(WIDTHS_KEY, {}))
  const columns = COLUMNS.filter((c) => c.id === 'name' || visible.includes(c.id))
  // Only ask the service for what visible columns need (handle reads cost CPU).
  const include = [...new Set(columns.map((c) => c.needs).filter(Boolean))].sort().join(',')

  const procs = usePoll(() => api.processes(include), 1000, true, `processes:${include}`)
  const sys = usePoll(api.system, 2000, true, 'system')
  const topo = usePoll(api.topology, 600_000, true, 'topology')
  const [search, setSearch] = useState('')
  const [view, setView] = useState<View>('apps')
  const [managedOnly, setManagedOnly] = useState(false)
  const [sort, setSort] = useState<{ id: string; desc: boolean }>({ id: 'cpu', desc: true })
  const [toggled, setToggled] = useState<Set<string>>(new Set())
  const [selected, setSelected] = useState<number>()
  const [menu, setMenu] = useState<{ x: number; y: number; p: ProcessRow; rules?: RuleSet; settings?: AppSettings }>()
  const [columnMenu, setColumnMenu] = useState<{ x: number; y: number }>()
  const [toast, setToast] = useState<string>()

  const list = procs.data ?? []
  const descriptions = useDescriptions(list.map((p) => p.path))
  const label = (p: ProcessRow) => serviceHostLabel(p) ?? ((p.path && descriptions.get(p.path)) || p.name)
  /** App groups: all svchost.exe together are "Service Host"; each child row names its service. */
  const groupLabel = (p: ProcessRow) => (isServiceHost(p) ? 'Service Host' : (p.path && descriptions.get(p.path)) || p.name)
  const width = (c: ColumnDef) => widths[c.id] ?? c.width

  const lines = useMemo<Line[]>(() => {
    const q = search.trim().toLowerCase()
    const shown = list.filter(
      (p) =>
        (!managedOnly || p.applied?.length) &&
        (!q || p.name.toLowerCase().includes(q) || String(p.pid) === q || p.path?.toLowerCase().includes(q) || label(p).toLowerCase().includes(q) || serviceSearchText(p).includes(q)),
    )
    const sortCol = COLUMNS.find((c) => c.id === sort.id) ?? COLUMNS[0]
    const cmp = (a: Line, b: Line) => {
      let r: number
      if (sortCol.id === 'name') r = label(a.p).localeCompare(label(b.p))
      else {
        const va = cellValue(sortCol, a)
        const vb = cellValue(sortCol, b)
        r = typeof va === 'number' && typeof vb === 'number' ? va - vb : String(va ?? '').localeCompare(String(vb ?? ''))
      }
      return sort.desc ? -r : r
    }
    const one = (p: ProcessRow, depth: number, expandable = false, expanded = false): Line => {
      const items = [p]
      const { applied, appliedBySlot } = buildApplied(items)
      return { key: `p${p.pid}`, items, p, depth, expandable, expanded, applied, appliedBySlot }
    }

    if (view === 'list') return shown.map((p) => one(p, 0)).sort(cmp)

    if (view === 'apps') {
      // Like Task Manager: processes with the same exe form one app line with a count; groups start collapsed.
      const groups = new Map<string, ProcessRow[]>()
      for (const p of shown) {
        const k = p.name.toLowerCase()
        const g = groups.get(k)
        if (g) g.push(p)
        else groups.set(k, [p])
      }
      const heads = [...groups.entries()].map(([k, ps]): Line => {
        if (ps.length === 1) return one(ps[0], 0)
        const { applied, appliedBySlot } = buildApplied(ps)
        return { key: `g${k}`, items: ps, p: ps[0], depth: 0, expandable: true, expanded: toggled.has(k), applied, appliedBySlot }
      })
      const out: Line[] = []
      for (const h of heads.sort(cmp)) {
        out.push(h)
        if (h.items.length > 1 && h.expanded) out.push(...h.items.map((p) => one(p, 1)).sort(cmp))
      }
      return out
    }

    // Tree by parent process; starts expanded.
    const pids = new Set(list.map((p) => p.pid))
    const byParent = new Map<number, ProcessRow[]>()
    const roots: ProcessRow[] = []
    for (const p of shown) {
      if (!q && !managedOnly && p.parentPid != null && pids.has(p.parentPid) && p.parentPid !== p.pid) {
        const arr = byParent.get(p.parentPid) ?? []
        arr.push(p)
        byParent.set(p.parentPid, arr)
      } else roots.push(p)
    }
    const out: Line[] = []
    const walk = (p: ProcessRow, depth: number) => {
      const kids = byParent.get(p.pid)
      const expanded = !toggled.has(`p${p.pid}`)
      out.push(one(p, depth, !!kids?.length, expanded))
      if (kids && expanded) for (const k of kids.map((x) => one(x, 0)).sort(cmp)) walk(k.p, depth + 1)
    }
    for (const r of roots.map((x) => one(x, 0)).sort(cmp)) walk(r.p, 0)
    return out
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [list, search, view, managedOnly, sort, toggled, descriptions.size])

  const scroller = useRef<HTMLDivElement>(null)
  const headRef = useRef<HTMLDivElement>(null)
  const virtual = useVirtualizer({ count: lines.length, getScrollElement: () => scroller.current, estimateSize: () => 30, overscan: 16 })

  const toggle = (l: Line) =>
    setToggled((s) => {
      const k = l.items.length > 1 ? l.p.name.toLowerCase() : l.key
      const n = new Set(s)
      if (n.has(k)) n.delete(k)
      else n.add(k)
      return n
    })

  const notify = (text: string) => {
    setToast(text)
    window.setTimeout(() => setToast(undefined), 2500)
  }

  const openMenu = async (e: React.MouseEvent, p: ProcessRow) => {
    e.preventDefault()
    setSelected(p.pid)
    setMenu({ x: e.clientX, y: e.clientY, p })
    // Autopilot's game lists, for the Game submenu.
    api.settings().then((settings) => setMenu((m) => (m && m.p.pid === p.pid ? { ...m, settings } : m))).catch(() => {})
    try {
      const rules = await api.rules()
      setMenu((m) => (m && m.p.pid === p.pid ? { ...m, rules } : m))
    } catch {
      /* the menu still works, without check marks */
    }
  }

  const saveSnapshot = () => {
    const blob = new Blob([JSON.stringify({ takenAt: new Date().toISOString(), processes: list }, null, 2)], { type: 'application/json' })
    const a = document.createElement('a')
    a.href = URL.createObjectURL(blob)
    a.download = `corewright-processes-${new Date().toISOString().replace(/[:.]/g, '-')}.json`
    a.click()
    URL.revokeObjectURL(a.href)
  }

  // ---- Columns: visibility (chooser) and widths (drag the header edge; double-click resets) ----

  const saveVisible = (next: string[]) => {
    setVisible(next)
    localStorage.setItem(VISIBLE_KEY, JSON.stringify(next))
  }

  const columnItems: MenuEntry[] = [
    ...COLUMN_GROUPS.flatMap((g): MenuEntry[] => [
      { type: 'head', label: g },
      ...COLUMNS.filter((c) => c.group === g && c.id !== 'name').map(
        (c): MenuEntry => ({
          type: 'item',
          label: c.label,
          checked: visible.includes(c.id),
          onClick: () => saveVisible(visible.includes(c.id) ? visible.filter((v) => v !== c.id) : [...visible, c.id]),
        }),
      ),
    ]),
    { type: 'sep' },
    { type: 'item', label: 'Reset columns', glyph: '\uE777', onClick: () => { saveVisible(DEFAULT_VISIBLE); setWidths({}); localStorage.removeItem(WIDTHS_KEY) } },
  ]

  const startResize = (c: ColumnDef, e: React.PointerEvent) => {
    e.preventDefault()
    e.stopPropagation()
    const startX = e.clientX
    const startW = width(c)
    const min = c.id === 'name' ? 160 : 48
    document.body.classList.add('resizing')
    const move = (ev: PointerEvent) => setWidths((w) => ({ ...w, [c.id]: Math.max(min, Math.round(startW + ev.clientX - startX)) }))
    const up = () => {
      window.removeEventListener('pointermove', move)
      window.removeEventListener('pointerup', up)
      document.body.classList.remove('resizing')
      setWidths((w) => {
        localStorage.setItem(WIDTHS_KEY, JSON.stringify(w))
        return w
      })
    }
    window.addEventListener('pointermove', move)
    window.addEventListener('pointerup', up)
  }

  const resetWidth = (c: ColumnDef) =>
    setWidths((w) => {
      const next = { ...w }
      delete next[c.id]
      localStorage.setItem(WIDTHS_KEY, JSON.stringify(next))
      return next
    })

  const template = columns.map((c) => `${width(c)}px`).join(' ') + ' minmax(0, 1fr)'
  const tableWidth = columns.reduce((s, c) => s + width(c), 0)
  const s = sys.data
  const sel = list.find((p) => p.pid === selected)

  return (
    <div className="page split dense">
      <div className="split-main proc-wrap">
        <PageHeader title="Processes">
          <ProcessSummary rows={procs.data} />
        </PageHeader>
        <div className="toolbar">
          <div className="search-box">
            <span className="glyph">{'\uE721'}</span>
            <input placeholder="Search by name, PID or path" value={search} onChange={(e) => setSearch(e.target.value)} />
          </div>
          <div className="seg">
            {(['apps', 'tree', 'list'] as View[]).map((v) => (
              <button key={v} className={view === v ? 'on' : ''} onClick={() => setView(v)}>
                {v === 'apps' ? 'Apps' : v === 'tree' ? 'Tree' : 'List'}
              </button>
            ))}
          </div>
          <label className="check">
            <input type="checkbox" checked={managedOnly} onChange={(e) => setManagedOnly(e.target.checked)} /> Managed only
          </label>
          <div className="spacer" />
          <button className="btn subtle" onClick={(e) => setColumnMenu({ x: e.clientX, y: e.clientY })} title="Choose columns (or right-click a column header)">
            <span className="glyph">{'\uE8A4'}</span> Columns
          </button>
          <button className="btn subtle" onClick={saveSnapshot} title="Save the process list as JSON">
            <span className="glyph">{'\uE74E'}</span> Snapshot
          </button>
        </div>
        {procs.error && <div className="banner danger">{procs.error}</div>}
        <div className="ptable" style={{ '--cols': template, '--table-w': `${tableWidth}px` } as React.CSSProperties}>
          <div
            className="phead"
            ref={headRef}
            onContextMenu={(e) => {
              e.preventDefault()
              setColumnMenu({ x: e.clientX, y: e.clientY })
            }}
          >
            <div className="phead-inner">
              {columns.map((c) => (
                <div key={c.id} className="ph-cell">
                  <button
                    className={`ph ${c.num ? 'num' : ''} ${sort.id === c.id ? 'sorted' : ''}`}
                    title={c.label}
                    onClick={() => setSort((x) => ({ id: c.id, desc: x.id === c.id ? !x.desc : !!c.num }))}
                  >
                    {c.total && s && <span className="ph-total">{c.total(s)}</span>}
                    <span className="ph-label">
                      {c.label}
                      {sort.id === c.id && <span className="sort-glyph">{sort.desc ? '\uE70D' : '\uE70E'}</span>}
                    </span>
                  </button>
                  <span className="col-resize" title="Drag to resize, double-click to reset" onPointerDown={(e) => startResize(c, e)} onDoubleClick={() => resetWidth(c)} />
                </div>
              ))}
            </div>
          </div>
          <div className="pbody" ref={scroller} onScroll={(e) => headRef.current && (headRef.current.scrollLeft = e.currentTarget.scrollLeft)}>
            <div className="pbody-inner" style={{ height: virtual.getTotalSize() }}>
              {virtual.getVirtualItems().map((v) => {
                const l = lines[v.index]
                const p = l.p
                const group = l.items.length > 1
                return (
                  <div
                    key={l.key}
                    className={`prow ${v.index % 2 ? 'odd' : ''} ${l.depth > 0 && view === 'apps' ? 'child' : ''} ${selected === p.pid && !group ? 'sel' : ''} ${p.protected ? 'dim' : ''}`}
                    style={{ transform: `translateY(${v.start}px)` }}
                    onClick={() => setSelected(p.pid)}
                    onDoubleClick={() => l.expandable && toggle(l)}
                    onContextMenu={(e) => openMenu(e, p)}
                  >
                    {columns.map((c) => {
                      if (c.id === 'name')
                        return (
                          <div key={c.id} className="pc col-name" style={{ paddingLeft: 6 + l.depth * 20 }}>
                            <span
                              className="twisty"
                              onClick={(e) => {
                                e.stopPropagation()
                                if (l.expandable) toggle(l)
                              }}
                            >
                              {l.expandable ? (l.expanded ? '\uE70D' : '\uE76C') : ''}
                            </span>
                            <ProcessIcon path={p.path} />
                            <span className="pname" title={[p.name, p.path, ...(group ? [] : serviceLines(p))].filter(Boolean).join('\n')}>
                              {group ? groupLabel(p) : label(p)}
                              {group && <span className="pcount"> ({l.items.length})</span>}
                            </span>
                            {l.applied.length > 0 && (
                              <span className={`managed role-${ownerOf(l.applied[0].ruleId)}`} title={`Managed by ${[...new Set(l.applied.map((x) => x.ruleName))].join(', ')}`}>
                                {'\uE9F5'}
                              </span>
                            )}
                            {p.foreground && !group && <span className="tag">foreground</span>}
                          </div>
                        )
                      const raw = c.id === 'pid' && group ? undefined : cellValue(c, l)
                      const display = raw === 'mixed' ? 'Mixed' : c.format ? c.format(raw) : raw === undefined ? '' : String(raw)
                      const managedSlot = c.slot ? l.appliedBySlot?.get(c.slot) : undefined
                      const level = c.heat && typeof raw === 'number' ? c.heat(raw, s) : 0
                      // Defaults and zeros recede; real values and rule-set values stand out.
                      const quiet = !managedSlot && (raw === undefined || raw === '' || raw === 0 || (typeof raw === 'number' && parseFloat(display) === 0) || (c.defaultValue !== undefined && raw === c.defaultValue))
                      return (
                        <div
                          key={c.id}
                          className={`pc ${c.num ? 'num' : ''} ${c.heat ? 'heat' : ''} ${quiet ? 'quiet' : ''} ${managedSlot ? `set-by-rule role-${ownerOf(managedSlot.ruleId)}` : ''}`}
                          style={heat(level)}
                          title={managedSlot ? `${display}, set by ${managedSlot.ruleName}` : display}
                        >
                          {display}
                        </div>
                      )
                    })}
                  </div>
                )
              })}
            </div>
          </div>
        </div>
      </div>
      {sel && (
        <ProcessPanel
          key={sel.pid}
          p={sel}
          title={label(sel)}
          parent={sel.parentPid != null ? list.find((x) => x.pid === sel.parentPid) : undefined}
          onSelect={setSelected}
          onClose={() => setSelected(undefined)}
          onCreateRule={onCreateRule}
          onCopy={(text) => navigator.clipboard.writeText(text).then(() => notify('Copied'))}
        />
      )}
      {menu && (
        <ContextMenu
          x={menu.x}
          y={menu.y}
          onClose={() => setMenu(undefined)}
          items={buildProcessMenu(menu.p, quickRule(menu.rules, menu.p), topo.data, s?.cores.hybrid ?? false, {
            setAlways: (patch) =>
              setQuick(menu.p, patch)
                .then(() => notify(`Saved. Applies to ${quickSubject(menu.p).label} from now on.`))
                .catch((e) => notify(e instanceof Error ? e.message : String(e))),
            createRule: () => onCreateRule(ruleFor(menu.p)),
            showDetails: () => setSelected(menu.p.pid),
            reveal: isHost && menu.p.path ? () => post({ type: 'reveal', path: menu.p.path }) : undefined,
            copy: (text) => navigator.clipboard.writeText(text).then(() => notify('Copied')),
            gameKind: menu.settings ? gameKindOf(menu.settings, menu.p.name) : undefined,
            exeQuick: menu.p.services?.length ? menu.rules?.rules.find((r) => r.id === quickId(menu.p.name)) : undefined,
            setGame: menu.settings
              ? (kind) =>
                  setGameKind(menu.settings!, menu.p.name, kind)
                    .then(() => notify(kind === 'always' ? `${menu.p.name} always counts as a game.` : kind === 'never' ? `${menu.p.name} never counts as a game.` : `Autopilot decides whether ${menu.p.name} is a game.`))
                    .catch((e) => notify(e instanceof Error ? e.message : String(e)))
              : undefined,
          })}
        />
      )}
      {columnMenu && <ContextMenu x={columnMenu.x} y={columnMenu.y} onClose={() => setColumnMenu(undefined)} items={columnItems} keepOpen />}
      {toast && <div className="toast">{toast}</div>}
    </div>
  )
}

/** Task Manager style heat: the cell background gets stronger with the value (0..1). */
function heat(level: number): React.CSSProperties | undefined {
  const v = Math.max(0, Math.min(1, level))
  if (v < 0.02) return undefined
  return { background: `color-mix(in srgb, var(--heat) ${Math.round(12 + v * 58)}%, transparent)` }
}

/** "3 min ago", "2 h 5 min ago", "4 days ago". */
function ago(ms: number): string {
  const s = Math.max(0, Math.floor((Date.now() - ms) / 1000))
  if (s < 60) return 'just now'
  const m = Math.floor(s / 60)
  if (m < 60) return `${m} min ago`
  const h = Math.floor(m / 60)
  if (h < 10 && m % 60) return `${h} h ${m % 60} min ago`
  if (h < 48) return `${h} h ago`
  return `${Math.floor(h / 24)} days ago`
}

/** Start time: "14:02" today, otherwise the date too, plus how long ago. */
function startedText(ms: number): string {
  const d = new Date(ms)
  const today = d.toDateString() === new Date().toDateString()
  const at = today ? d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' }) : d.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })
  return `${at} · ${ago(ms)}`
}

/** Tile values: "552 MB", "6.2 MB", "1.4 GB" (a decimal only below 10). */
function compactBytes(n: number): string {
  if (n < 1024) return '0 MB'
  const units = ['KB', 'MB', 'GB', 'TB']
  let v = n / 1024
  let i = 0
  while (v >= 1000 && i < units.length - 1) {
    v /= 1024
    i++
  }
  return `${v < 10 ? v.toFixed(1) : Math.round(v)} ${units[i]}`
}

/** CPU time as "1 h 4 min", "3 min 12 s", "0.4 s". */
function cpuTime(ms: number): string {
  if (ms < 10_000) return `${(ms / 1000).toFixed(1)} s`
  const s = Math.floor(ms / 1000)
  if (s < 3600) return `${Math.floor(s / 60)} min ${s % 60} s`
  return `${Math.floor(s / 3600)} h ${Math.floor((s % 3600) / 60)} min`
}

/** The executable part of a command line (quoted or up to the first space), so the arguments can stand out. */
function splitCommandLine(cmd: string): [string, string] {
  const t = cmd.trimStart()
  const end = t.startsWith('"') ? t.indexOf('"', 1) + 1 : t.indexOf(' ')
  if (end <= 0) return [t, '']
  return [t.slice(0, end), t.slice(end)]
}

/** Settings rows: the six core ones always, caps and network only when something is set. */
const SETTING_COLUMNS = COLUMNS.filter((c) => c.slot)
const ALWAYS_SHOWN = new Set(['cpuPriority', 'affinity', 'ioPriority', 'gpuPriority', 'memoryPriority', 'efficiencyMode'])

function ProcessPanel({ p, title, parent, onSelect, onClose, onCreateRule, onCopy }: {
  p: ProcessRow
  title: string
  parent?: ProcessRow
  onSelect: (pid: number) => void
  onClose: () => void
  onCreateRule: (r: Rule) => void
  onCopy: (text: string) => void
}) {
  // One process with every detail group (PM-53); the list row fills in until the first answer arrives.
  const detail = usePoll(() => api.process(p.pid), 2000)
  // An answer counts only for the process the list shows under this PID (Windows reuses PIDs while the panel is open).
  const fresh = detail.data && detail.data.pid === p.pid && detail.data.name === p.name && detail.data.path === p.path ? detail.data : undefined
  const d = fresh ?? p
  const x = fresh?.ext
  const loaded = !!fresh
  // A new start time under the same PID is another process: the rule list starts over instead of showing the old one's.
  const started = x?.started
  const seen = useRef<number | undefined>(undefined)
  const [restarts, setRestarts] = useState(0)
  useEffect(() => {
    if (started === undefined) return
    if (seen.current !== undefined && seen.current !== started) setRestarts((n) => n + 1)
    seen.current = started
  }, [started])
  const applied = d.applied ?? []
  const settings = SETTING_COLUMNS.map((c) => {
    const raw = c.value(d)
    const a = applied.find((s) => s.slot === c.slot)
    return { c, raw, a, text: raw === undefined ? '–' : c.format ? c.format(raw) : String(raw), quiet: !a && raw === c.defaultValue }
  }).filter((s) => ALWAYS_SHOWN.has(s.c.slot!) || s.a || (s.raw !== undefined && !s.quiet))
  const setCount = new Set(applied.map((a) => a.slot)).size
  return (
    <aside className="panel">
      <div className="panel-head">
        <div className="panel-title">
          <ProcessIcon path={p.path} size={32} />
          <div>
            <h2 title={title}>{title}</h2>
            <div className="secondary tiny">
              {p.name} · PID {p.pid}
              {x?.bits ? ` · ${x.bits}-bit` : ''}
            </div>
          </div>
        </div>
        <button className="icon" onClick={onClose} aria-label="Close">
          {'\uE711'}
        </button>
      </div>
      {p.protected && <div className="banner warn">Protected system process. Corewright never changes it.</div>}

      <div className="pd-tiles">
        <div title="CPU now"><span>CPU</span><strong>{percent(d.cpu)}</strong></div>
        <div title={`Private memory: ${bytes(d.privateBytes)}`}><span>Memory</span><strong>{compactBytes(d.privateBytes)}</strong></div>
        <div title="Disk read and write now"><span>Disk/s</span><strong>{compactBytes(d.ioBytesPerSec)}</strong></div>
        <div title="GPU now"><span>GPU</span><strong>{x?.gpu !== undefined ? percent(x.gpu) : '–'}</strong></div>
      </div>

      {p.path && <div className="path" title="Program file">{p.path}</div>}
      <CommandLine value={x?.commandLine} path={p.path} loaded={loaded} unreadable={p.pid === 0 || p.pid === 4} onCopy={onCopy} />
      {p.services?.length ? <ServicesBlock p={p} /> : null}

      <div className="kv pd-facts">
        <span>Started</span>
        <strong>{x?.started ? startedText(x.started) : '–'}</strong>
        <span>Parent</span>
        <strong>
          {parent ? (
            <button className="link" onClick={() => onSelect(parent.pid)} title={parent.path ?? parent.name}>
              {parent.name} · {parent.pid}
            </button>
          ) : (
            'None running'
          )}
        </strong>
        <span>User</span>
        <strong title={x?.elevated ? 'Runs with administrator rights' : undefined}>
          {x?.user ?? '–'}
          {x?.elevated ? ' · admin' : ''}
          {` · session ${d.session}`}
        </strong>
        <span>CPU time</span>
        <strong>{x?.cpuTimeMs !== undefined ? cpuTime(x.cpuTimeMs) : '–'}</strong>
        <span>Working set</span>
        <strong>
          {bytes(d.workingSet)}
          {x?.peakWorkingSet ? <span className="secondary"> · peak {bytes(x.peakWorkingSet)}</span> : null}
        </strong>
        <span>Disk total</span>
        <strong>{x?.readBytes !== undefined ? `${bytes(x.readBytes)} read · ${bytes(x.writeBytes ?? 0)} written` : '–'}</strong>
        <span>Threads · handles</span>
        <strong>
          {d.threads.toLocaleString()} · {d.handles.toLocaleString()}
        </strong>
        {x?.gdiObjects || x?.userObjects ? (
          <>
            <span>GDI · USER objects</span>
            <strong>
              {(x.gdiObjects ?? 0).toLocaleString()} · {(x.userObjects ?? 0).toLocaleString()}
            </strong>
          </>
        ) : null}
      </div>

      <h3 className="pd-head">
        Settings
        <span className="secondary tiny">{setCount ? `${setCount} set by Corewright` : 'none set by Corewright'}</span>
      </h3>
      <div className="pd-settings">
        {settings.map((s) => (
          <div key={s.c.id} className={`pd-setting ${s.a ? `set role-${ownerOf(s.a.ruleId)}` : ''} ${s.quiet ? 'quiet' : ''}`}>
            <span>{s.c.label}</span>
            <strong>{s.text || '–'}</strong>
            {s.a && <em title={`Set by ${s.a.ruleName}`}>{s.a.ruleName}</em>}
          </div>
        ))}
      </div>

      <RuleEvaluation key={restarts} pid={p.pid} />

      {!p.protected && (
        <button className="btn primary wide" onClick={() => onCreateRule(ruleFor(p))}>
          Create a rule for {p.services?.length ? p.services[0].display : p.name}
        </button>
      )}
    </aside>
  )
}

/** The Windows services in this process (PM-46), and what a setting here reaches. */
function ServicesBlock({ p }: { p: ProcessRow }) {
  const list = p.services ?? []
  return (
    <>
      <h3>{list.length === 1 ? 'Windows service' : `${list.length} Windows services`}</h3>
      <div className="svc-list">
        {list.map((s) => (
          <div key={s.name} className="svc-row">
            <span>{s.display}</span>
            <span className="secondary mono">{s.name}</span>
          </div>
        ))}
      </div>
      <div className="secondary tiny svc-note">
        {list.length === 1
          ? 'This service has a process of its own, so CPU, I/O, GPU and memory settings here change only this service.'
          : 'These services share one process. Windows sets priorities per process, so a setting here applies to all of them.'}{' '}
        Network settings work per program file and would reach every {p.name}, so they are not offered per service.
      </div>
    </>
  )
}

/** Rules that set something on this process first, then matching-but-overruled ones, the rest collapsed. */
function RuleEvaluation({ pid }: { pid: number }) {
  const explain = usePoll(() => api.explain(pid), 2000)
  const rules: ExplainRule[] | undefined = explain.data?.pid === pid ? explain.data.rules : undefined
  const [showOthers, setShowOthers] = useState(false)
  if (!explain.data) return <><h3>Rules</h3><div className="secondary">Reading rules…</div></>
  if (!rules?.length) return <><h3>Rules</h3><div className="secondary">No enabled rules.</div></>
  const applied = rules.filter((r) => r.active && r.won.length > 0)
  const overruled = rules.filter((r) => r.matches && !(r.active && r.won.length > 0))
  const others = rules.filter((r) => !r.matches)
  return (
    <>
      <h3>Applied rules</h3>
      {applied.length ? (
        <ul className="explain">
          {applied.map((r) => (
            <li key={r.ruleId} className="on">
              <div>
                <span className="dot teal" />
                <strong>{r.ruleName}</strong>
              </div>
              <div className="tiny">sets {r.won.join(', ')}</div>
              {r.lost.length > 0 && <div className="tiny secondary">overruled by a higher rule: {r.lost.join(', ')}</div>}
            </li>
          ))}
        </ul>
      ) : (
        <div className="secondary">No rule changes this process.</div>
      )}
      {overruled.length > 0 && (
        <>
          <h3>Matching, but not applied</h3>
          <ul className="explain">
            {overruled.map((r) => (
              <li key={r.ruleId}>
                <div>
                  <span className="dot warn" />
                  {r.ruleName}
                </div>
                <div className="tiny secondary">
                  {r.unavailable ?? (!r.active ? (r.lost.length ? `overruled: ${r.lost.join(', ')}` : 'waiting for “apply after”') : r.lost.length ? `overruled: ${r.lost.join(', ')}` : r.reason ?? 'nothing to change')}
                </div>
              </li>
            ))}
          </ul>
        </>
      )}
      {others.length > 0 && (
        <button className="link others-toggle" onClick={() => setShowOthers((v) => !v)}>
          {showOthers ? 'Hide' : 'Show'} {others.length} other rule{others.length > 1 ? 's' : ''} that don't apply
        </button>
      )}
      {showOthers && (
        <ul className="explain others">
          {others.map((r) => (
            <li key={r.ruleId}>
              <span className="dot" />
              {r.ruleName}
              {r.unavailable && <span className="secondary tiny"> — {r.unavailable}</span>}
            </li>
          ))}
        </ul>
      )}
    </>
  )
}

/** The full command line, the program part dimmed so the arguments stand out; long ones fold to four lines. */
function CommandLine({ value, path, loaded, unreadable, onCopy }: { value?: string; path?: string; loaded: boolean; unreadable: boolean; onCopy: (text: string) => void }) {
  const [open, setOpen] = useState(false)
  if (unreadable) return null
  if (!value)
    return (
      <div className="pd-cmd empty secondary tiny">
        {loaded ? 'Command line not readable: a protected process, or another user’s without the installed service.' : 'Reading the command line…'}
      </div>
    )
  const [program, args] = splitCommandLine(value)
  if (!args.trim())
    return (
      <div className="pd-cmd empty secondary tiny" title={value}>
        Started without command-line arguments.
      </div>
    )
  // The program file is shown just above: here its name is enough, so the arguments get the space.
  const unquoted = program.replace(/^"|"$/g, '')
  const shownProgram = path && unquoted.toLowerCase() === path.toLowerCase() ? (unquoted.split('\\').pop() ?? unquoted) : program
  const long = shownProgram.length + args.length > 220
  return (
    <div className="pd-cmd">
      <div className="pd-cmd-head">
        <span className="secondary tiny">Command line</span>
        <button className="icon small" onClick={() => onCopy(value)} aria-label="Copy command line" title="Copy command line">
          {'\uE8C8'}
        </button>
      </div>
      <div className="path pd-cmd-text">
        <div className={long && !open ? 'clamped' : undefined}>
          <span className="secondary" title={program}>{shownProgram}</span>
          <span>{args}</span>
        </div>
      </div>
      {long && (
        <button className="link tiny" onClick={() => setOpen((v) => !v)}>
          {open ? 'Show less' : 'Show all'}
        </button>
      )}
    </div>
  )
}

function ruleFor(p: ProcessRow): Rule {
  const subject = quickSubject(p)
  return {
    id: newId(),
    name: p.services?.length ? `Rule for ${p.services[0].display}` : `Rule for ${p.name}`,
    enabled: true,
    priority: 50,
    sustainSeconds: 0,
    releaseSeconds: 0,
    allowRealtime: false,
    when: { type: 'group', combinator: 'and', children: [subject.cond] },
    actions: { cpuPriority: 'aboveNormal' },
  }
}

export type { Topology }

/** "312 processes. Your rules manage 12 of them and Autopilot 4. You are using Code." */
function ProcessSummary({ rows }: { rows?: ProcessRow[] }) {
  if (!rows) return <>Reading processes…</>
  let byRules = 0
  let byAutopilot = 0
  for (const p of rows) {
    const owners = (p.applied ?? []).map((a) => ownerOf(a.ruleId))
    if (owners.some((o) => !isAutopilot(o))) byRules++
    else if (owners.length) byAutopilot++
  }
  const fg = rows.find((p) => p.foreground)
  const parts: React.ReactNode[] = []
  if (byRules)
    parts.push(
      <Dot key="r" role="rule">
        <strong>{byRules}</strong> by your rules
      </Dot>,
    )
  if (byAutopilot)
    parts.push(
      <Dot key="a" role="background">
        <strong>{byAutopilot}</strong> by Autopilot
      </Dot>,
    )
  return (
    <>
      <strong>{rows.length}</strong> {rows.length === 1 ? 'process' : 'processes'} running.{' '}
      {parts.length ? <>Managed: {joinAnd(parts)}. </> : <>None of them is managed right now. </>}
      {fg ? (
        <>
          In front: <strong>{fg.name.replace(/\.exe$/i, '').replace(/(\w)\.(\w)/g, '$1 $2')}</strong>.
        </>
      ) : null}
    </>
  )
}

const sameName = (a: string, b: string) => a.toLowerCase() === b.toLowerCase()

/** Where a program stands in Autopilot's game lists. */
function gameKindOf(s: AppSettings, name: string): 'always' | 'never' | 'auto' {
  const g = s.autopilot.gameMode
  if (g.notGames.some((n) => sameName(n, name))) return 'never'
  if (g.games.some((n) => sameName(n, name))) return 'always'
  return 'auto'
}

/** Moves a program between "Always games", "Never games" and neither, and saves the settings. */
async function setGameKind(s: AppSettings, name: string, kind: 'always' | 'never' | 'auto') {
  const next = structuredClone(s)
  const g = next.autopilot.gameMode
  g.games = g.games.filter((n) => !sameName(n, name))
  g.notGames = g.notGames.filter((n) => !sameName(n, name))
  if (kind === 'always') g.games.push(name)
  if (kind === 'never') g.notGames.push(name)
  await api.saveSettings(next)
}
