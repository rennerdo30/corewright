using System.Diagnostics;
using Corewright.Service.Windows;

namespace Corewright.Service;

/// <summary>
/// Splits one engine tick into named costs. Development only: build with <c>-p:TickProfile=true</c>; in every other
/// build the calls are removed by the compiler. Marks are flat and additive (never nested): each one charges the time
/// since the previous mark to its name, so the rows add up to the whole tick. Every row has two numbers: the CPU this
/// thread used (what the budget counts) and the elapsed time (what an API request waits for, because the tick holds
/// Monitor.Sync). Elapsed far above CPU means the thread was waiting for Windows or for a processor.
/// </summary>
internal static class TickProfile
{
    private const string Symbol = "TICK_PROFILE";
    private const int ReportEveryTicks = 10;

    private sealed class Row(string name)
    {
        public readonly string Name = name;
        public long Elapsed;
        public ulong Cycles;
    }

    private static readonly List<Row> Rows = [];
    private static long _last, _allocated, _allocatedBefore;
    private static ulong _lastCycles;
    private static int _ticks;
    private static readonly double CyclesPerMs = CalibrateCycles();

    [Conditional(Symbol)]
    public static void Begin()
    {
        _allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        Restart();
    }

    [Conditional(Symbol)]
    public static void Mark(string name)
    {
        Native.QueryThreadCycleTime(Native.GetCurrentThread(), out ulong cycles);
        long now = Stopwatch.GetTimestamp();
        Row? row = null;
        foreach (var r in Rows) if (ReferenceEquals(r.Name, name)) { row = r; break; }
        if (row is null) Rows.Add(row = new Row(name));
        row.Elapsed += now - _last;
        row.Cycles += cycles - _lastCycles;
        Restart();
    }

    [Conditional(Symbol)]
    public static void End(ILogger log, int processes)
    {
        _allocated += GC.GetAllocatedBytesForCurrentThread() - _allocatedBefore;
        if (++_ticks < ReportEveryTicks) return;
        double perMs = Stopwatch.Frequency / 1000.0;
        log.LogInformation("Tick profile: {Processes} processes, CPU {Cpu:0.00} ms, elapsed {Elapsed:0.00} ms, {Bytes} bytes allocated per tick; CPU/elapsed ms: {Rows}",
            processes, Rows.Sum(r => (double)r.Cycles) / CyclesPerMs / _ticks, Rows.Sum(r => r.Elapsed) / perMs / _ticks, _allocated / _ticks,
            string.Join(", ", Rows.Select(r => $"{r.Name} {r.Cycles / CyclesPerMs / _ticks:0.00}/{r.Elapsed / perMs / _ticks:0.00}")));
        Rows.Clear();
        _ticks = 0;
        _allocated = 0;
    }

    private static void Restart()
    {
        Native.QueryThreadCycleTime(Native.GetCurrentThread(), out _lastCycles);
        _last = Stopwatch.GetTimestamp();
    }

    /// <summary>Thread cycles count at the constant TSC rate; measured once against the clock over a short busy loop.</summary>
    private static double CalibrateCycles()
    {
        double best = 0;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Native.QueryThreadCycleTime(Native.GetCurrentThread(), out ulong from);
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 2) { }
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Native.QueryThreadCycleTime(Native.GetCurrentThread(), out ulong to);
            best = Math.Max(best, (to - from) / ms); // a preempted loop reads low
        }
        return best;
    }
}
