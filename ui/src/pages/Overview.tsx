import { useEffect, useMemo, useRef, useState } from 'react'
import { api } from '../api'
import type { Page } from '../App'
import { Spark, niceCeil } from '../components/Spark'
import { DieMap } from '../components/DieMap'
import { PageHeader, plural } from '../components/PageHeader'
import { bytes, percent } from '../format'
import { useDescriptions } from '../host'
import { usePoll } from '../hooks'
import type { Device, Responsiveness as ResponsivenessInfo } from '../types'
import { deviceLabel, deviceSeries, display, openDeviceSection } from '../deviceUtils'

const rate = (n: number) => (n < 1024 ? `${Math.round(n)} B/s` : `${bytes(n)}/s`)
const bits = (n: number) => {
  const b = n * 8
  return b >= 1e9 ? `${(b / 1e9).toFixed(1)} Gbps` : b >= 1e6 ? `${(b / 1e6).toFixed(1)} Mbps` : `${(b / 1e3).toFixed(0)} Kbps`
}

export function Overview({ onOpen }: { onOpen: (p: Page) => void }) {
  const [selection, setSelection] = useState<Record<string, string>>(() => {
    try { return JSON.parse(localStorage.getItem('corewright.devices') ?? '{}') ?? {} } catch { return {} }
  })
  const historyQuery = Object.values(selection).filter((id) => id !== 'all').join(',')
  const devices = usePoll(() => api.devices(historyQuery), 1000, true, `devices:${historyQuery}`)
  const didMount = useRef(false)
  useEffect(() => {
    if (!didMount.current) {
      didMount.current = true
      return
    }
    devices.reload()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [historyQuery])
  const choose = (kind: string, id: string) => {
    const next = { ...selection, [kind]: id }; setSelection(next)
    localStorage.setItem('corewright.devices', JSON.stringify(next))
  }
  const selected = (kind: string) => devices.data?.devices.find(d => d.id === selection[kind])
  const individual = (kind: string) => !!selection[kind] && selection[kind] !== 'all'
  const picker = (kind: string, all: string) => {
    const list = devices.data?.devices.filter((d) => d.kind === kind && !(d.kind === 'network' && d.type === 'Virtual')) ?? []
    if (list.length < 2 && !individual(kind)) return undefined // one device: nothing to choose
    return (
      <select className="metric-pick" aria-label={`Show ${all.toLowerCase()} or one device`} value={selection[kind] || 'all'} onChange={(e) => choose(kind, e.target.value)}>
        <option value="all">{all}</option>
        {list.map((d) => (
          <option key={d.id} value={d.id}>
            {deviceLabel(d)}
          </option>
        ))}
        {individual(kind) && !selected(kind) && <option value={selection[kind]}>Device not found</option>}
      </select>
    )
  }
  const sys = usePoll(api.system, 1000, true, 'system')
  const procs = usePoll(api.processes, 2000, true, 'processes:')
  const topo = usePoll(api.topology, 600_000, true, 'topology')
  const s = sys.data

  const top = useMemo(() => (procs.data ?? []).filter((p) => p.pid !== 0).sort((a, b) => b.cpu - a.cpu).slice(0, 8), [procs.data])
  const managed = useMemo(() => (procs.data ?? []).filter((p) => p.applied?.length).length, [procs.data])
  // Only request file descriptions for the 8 visible rows, never all ~300 processes.
  const descriptions = useDescriptions(top.map((p) => p.path))

  useEffect(() => {
    if (!s || !window.__COREWRIGHT__?.perf) return
    window.chrome?.webview?.postMessage({ type: 'perf', mark: 'overview_data' })
    requestAnimationFrame(() => requestAnimationFrame(() => window.chrome?.webview?.postMessage({ type: 'perf', mark: 'overview_painted' })))
  }, [Boolean(s)])

  if (sys.error) return <div className="empty">{sys.error}</div>
  if (!s) return <div className="empty">Loading…</div>

  // Scales: percentages and memory have a real maximum; disk and network use a round number above the 5-minute peak.
  const max = (a: (number | null)[]) => a.reduce<number>((m, v) => (v != null && v > m ? v : m), 0)
  const disk = selected('disk'), gpu = selected('gpu'), adapter = selected('network')
  const series = (kind: string, device: Device | undefined, values: number[]) => individual(kind) ? deviceSeries(device) : { time: s.historyTime, values }
  const io = series('disk', disk, s.historyIo), graphics = series('gpu', gpu, s.historyGpu)
  const network = series('network', adapter, s.historyNetReceive.map((v, i) => v + (s.historyNetSend[i] ?? 0)))
  const total = (d?: Device) => d?.values.read == null || d.values.write == null ? undefined : d.values.read + d.values.write
  const gpus = devices.data?.devices.filter((d) => d.kind === 'gpu') ?? []
  const vramTotal = individual('gpu') ? gpu?.dedicatedMemory : gpus.reduce((sum, d) => sum + (d.dedicatedMemory ?? 0), 0) || undefined
  const vramUsed = individual('gpu') ? gpu?.values.dedicatedUsed : s.gpuMemory || undefined
  const vram =
    vramUsed == null
      ? 'video memory not reported'
      : vramTotal
        ? `${bytes(vramUsed).replace(/ GB$/, '')} of ${bytes(vramTotal, 0)} VRAM, ${Math.round((100 * vramUsed) / vramTotal)} %`
        : `${bytes(vramUsed)} VRAM in use`
  const peakCpu = max(s.historyCpu)
  const peakGpu = max(graphics.values), peakIo = max(io.values), peakNet = max(network.values)
  // Round in the unit the label shows (MB/s, Mbps), so the top line reads 100 MB/s, not 95.4 MB/s.
  const ioTop = niceCeil(Math.max((peakIo * 1.1) / 1048576, 1)) * 1048576
  const netTop = (niceCeil(Math.max((peakNet * 1.1 * 8) / 1e6, 1)) * 1e6) / 8

  return (
    <div className="page dense overview">
      <PageHeader title="Overview">
        {managed ? <>Corewright manages {plural(managed, 'process', 'processes')} right now.</> : <>Corewright is not changing any process right now.</>}
      </PageHeader>
      <div className="metric-grid">
        <Metric title="CPU" onDetails={() => openDeviceSection('cpu', onOpen)} value={percent(s.cpu)} sub={topo.data?.name} peak={`peak ${pct(peakCpu)} in 5 min`}>
          <Spark time={s.historyTime} values={s.historyCpu} colorVar="--chart-1" top={100} topLabel="100 %" midLabel="50 %" format={pct} />
        </Metric>
        <Responsiveness r={s.responsiveness} time={s.historyTime} values={s.historyResponsiveness} />
        <Metric
          title="Memory"
          onDetails={() => openDeviceSection('memory', onOpen)}
          value={bytes(s.memoryUsed)}
          sub={`of ${bytes(s.memoryTotal, 0)}, ${Math.round((100 * s.memoryUsed) / s.memoryTotal)} % in use`}
          peak={`${bytes(s.memoryTotal - s.memoryUsed)} free`}
        >
          <Spark time={s.historyTime} values={s.historyMemory} colorVar="--chart-2" top={100} topLabel={bytes(s.memoryTotal, 0)} midLabel={bytes(s.memoryTotal / 2, 0)} format={(v) => bytes((v / 100) * s.memoryTotal)} />
        </Metric>
        <Metric
          title="Disk"
          picker={picker('disk', 'All disks')}
          value={individual('disk') ? display(total(disk), rate) : rate(s.ioBytesPerSec)}
          sub={individual('disk') ? (disk ? [disk.bus, disk.volumes?.map((v) => v.replace(/\\$/, '')).join(' ')].filter(Boolean).join(', ') : 'device not found') : 'read and write, all disks'}
          peak={individual('disk') && !io.values.some((v) => v != null) ? '' : `peak ${rate(peakIo)} in 5 min`}
          onDetails={() => openDeviceSection('disk', onOpen)}
        >
          <Spark {...io} colorVar="--chart-3" top={ioTop} topLabel={rate(ioTop)} midLabel={rate(ioTop / 2)} format={rate} />
        </Metric>
        <Metric
          title="GPU"
          picker={picker('gpu', 'All GPUs')}
          value={individual('gpu') ? display(gpu?.values.load, percent) : percent(s.gpu)}
          valueLabel="load"
          sub={vram}
          peak={individual('gpu') && !graphics.values.some((v) => v != null) ? '' : `peak ${pct(peakGpu)} in 5 min`}
          onDetails={() => openDeviceSection('gpu', onOpen)}
        >
          <Spark {...graphics} colorVar="--chart-4" top={100} topLabel="100 %" midLabel="50 %" format={pct} />
        </Metric>
        <Metric
          title="Network"
          picker={picker('network', 'All adapters')}
          value={individual('network') ? display(total(adapter), bits) : bits(s.netReceive + s.netSend)}
          sub={
            individual('network')
              ? `\u2193 ${display(adapter?.values.read, bits)}   \u2191 ${display(adapter?.values.write, bits)}`
              : `\u2193 ${bits(s.netReceive)}   \u2191 ${bits(s.netSend)}`
          }
          peak={individual('network') && !network.values.some((v) => v != null) ? '' : `peak ${bits(peakNet)} in 5 min`}
          onDetails={() => openDeviceSection('network', onOpen)}
        >
          <Spark {...network} colorVar="--chart-5" top={netTop} topLabel={bits(netTop)} midLabel={bits(netTop / 2)} format={bits} />
        </Metric>
      </div>

      {topo.data && (
        <section className="card ov-map">
          <div className="card-head">
            <span>{topo.data.name}</span>
            <span className="secondary tiny">
              {topo.data.physical} cores, {topo.data.logical} threads
            </span>
          </div>
          <DieMap topo={topo.data} load={s.threadUsage} legend={false} />
        </section>
      )}

      <section className="card">
        <div className="card-head">
          <span>Top processes by CPU</span>
          <button className="link" onClick={() => onOpen('processes')}>
            All {s.processCount} processes · {managed} managed →
          </button>
        </div>
        <table className="mini">
          <tbody>
            {top.map((p) => (
              <tr key={p.pid}>
                <td>{(p.path && descriptions.get(p.path)) || p.name}</td>
                <td className="secondary">{p.name}</td>
                <td className="num">{percent(p.cpu)}</td>
                <td className="num secondary">{bytes(p.privateBytes)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>
    </div>
  )
}

/** PM-51: like Process Lasso's responsiveness line: 100 % = threads get a processor without delay. */
const CAUSES: Record<ResponsivenessInfo['cause'], string> = {
  none: 'no delay',
  scheduling: 'threads wake up late',
  cpu: 'too many threads waiting for a processor',
  interrupts: 'drivers keep a processor busy with interrupts',
  memory: 'paging: little free memory',
}

function Responsiveness({ r, time, values }: { r?: ResponsivenessInfo; time: number[]; values?: number[] }) {
  if (!r) return null
  const lowest = (values ?? []).reduce((m, v) => Math.min(m, v), 100)
  const why =
    r.cause === 'cpu' ? `${r.readyPerCpu.toFixed(1)} waiting threads per processor`
    : r.cause === 'interrupts' ? `CPU ${r.dpcIsrCpu}: ${r.dpcIsrPercent.toFixed(0)} % interrupts and DPCs`
    : r.cause === 'memory' ? `${r.hardFaultsPerSec.toFixed(0)} hard faults/s`
    : r.cause === 'scheduling' ? `woke up ${r.latenessMs.toFixed(0)} ms late`
    : `delay ${r.latenessMs.toFixed(0)} ms, ${r.readyPerCpu.toFixed(1)} waiting per processor`
  const stalls = r.stalls === 0 ? 'no stall since start' : `${plural(r.stalls, 'stall', 'stalls')}, last ${new Date(r.lastStall ?? 0).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}`
  return (
    <Metric
      title="Responsiveness"
      value={`${r.score} %`}
      valueLabel={r.stalled ? 'stall' : undefined}
      sub={r.cause === 'none' ? `${CAUSES.none}: ${why}` : `${CAUSES[r.cause]} (${why})`}
      peak={values?.length ? `lowest ${lowest.toFixed(0)} % · ${stalls}` : stalls}
    >
      <Spark time={time} values={values ?? []} colorVar={r.stalled ? '--critical' : '--success'} top={100} topLabel="100 %" midLabel="50 %" format={pct} />
    </Metric>
  )
}

function Metric({
  title,
  value,
  valueLabel,
  sub,
  peak,
  picker,
  onDetails,
  children,
}: {
  title: string
  value: string
  valueLabel?: string
  sub?: string
  peak?: string
  picker?: React.ReactNode
  onDetails?: () => void
  children: React.ReactNode
}) {
  return (
    <section className="card metric">
      <div className="metric-head">
        {onDetails ? (
          <button className="metric-title link-title" onClick={onDetails} title="Every device, with health and temperatures">
            {title}
            <span className="glyph">{''}</span>
          </button>
        ) : (
          <span className="metric-title">{title}</span>
        )}
        <strong>
          {value}
          {valueLabel && <span className="metric-unit">{valueLabel}</span>}
        </strong>
      </div>
      <div className="metric-sub secondary" title={sub}>
        {picker}
        <span className="metric-sub-text">{sub}</span>
      </div>
      {children}
      <div className="metric-foot">
        <span>5 min</span>
        <span>{peak}</span>
      </div>
    </section>
  )
}

const pct = (v: number) => `${v.toFixed(0)} %`
