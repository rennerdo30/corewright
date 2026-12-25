namespace Corewright.Service;

/// <summary>
/// Runs the current thread above normal priority until disposed. For the engine tick and for API handlers, both of which
/// hold <c>Monitor.Sync</c>: some Windows calls (system times, per-processor counters) visit every logical processor in
/// turn, so on a busy PC a normal-priority thread queues behind other programs once per processor. Measured at 100 % load
/// on 32 processors: 330 ms median and 1.3 s at the 90th percentile per call, 0.3 ms with raised priority (PM-59). Rules
/// must keep working exactly then. The work is a few milliseconds, so nothing else notices.
/// <para>Only for synchronous code: dispose on the thread that created it, never across an await. The wait between two
/// ticks stays at normal priority, because its lateness is what the responsiveness meter measures (PM-51).</para>
/// </summary>
internal readonly struct RaisedPriority : IDisposable
{
    private readonly Thread _thread;
    private readonly ThreadPriority _before;

    public RaisedPriority()
    {
        _thread = Thread.CurrentThread;
        _before = _thread.Priority;
        _thread.Priority = ThreadPriority.Highest;
    }

    public void Dispose() => _thread.Priority = _before;
}
