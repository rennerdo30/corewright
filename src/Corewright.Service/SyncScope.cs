namespace Corewright.Service;

/// <summary>
/// Holds <c>Monitor.Sync</c>, with the thread above normal priority for exactly that long (<c>using (monitor.Enter())</c>).
/// <para>Some Windows calls of the tick (system times, per-processor counters) visit every logical processor in turn, so on
/// a busy PC a normal-priority thread queues behind other programs once per processor. Measured at 100 % load on 32
/// processors: 330 ms median and 1.3 s at the 90th percentile per call, 0.3 ms with raised priority (PM-59). Rules must
/// keep working exactly then, and a request that is preempted while it holds the lock would hold up the tick the same
/// way. The lock is held for milliseconds, so nothing else notices.</para>
/// <para>Work outside the lock (reading files, building JSON) stays at normal priority, and so does the wait between two
/// ticks, because its lateness is what the responsiveness meter measures (PM-51). Never hold it across an await.</para>
/// </summary>
internal readonly struct SyncScope : IDisposable
{
    private readonly Lock _sync;
    private readonly Thread _thread;
    private readonly ThreadPriority _before;

    public SyncScope(Lock sync)
    {
        _sync = sync;
        _thread = Thread.CurrentThread;
        _before = _thread.Priority;
        _thread.Priority = ThreadPriority.Highest;
        sync.Enter();
    }

    public void Dispose()
    {
        _sync.Exit();
        _thread.Priority = _before;
    }
}
