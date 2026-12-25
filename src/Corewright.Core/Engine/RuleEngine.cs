using Corewright.Core.Rules;

namespace Corewright.Core.Engine;

/// <summary>Writes slot values to real processes. Every call must verify the process identity (pid + creation time).</summary>
public interface IActuator
{
    /// <summary>Reads the current value so it can be restored later.</summary>
    bool TryRead(in ProcessKey key, Slot slot, out long value, out string? error);

    bool TryWrite(in ProcessKey key, Slot slot, long value, out string? error);

    /// <summary>A deferred write has not changed confirmed enforcement and must not be cached as a refusal.</summary>
    WriteResult Write(in ProcessKey key, Slot slot, long value, out string? error) =>
        new(TryWrite(key, slot, value, out error) ? WriteStatus.Succeeded : WriteStatus.Failed);

    /// <summary>The process exited or is no longer managed: release handles held for it.</summary>
    void Forget(in ProcessKey key);
}

public enum WriteStatus { Succeeded, Failed, Deferred }
public readonly record struct WriteResult(WriteStatus Status, long RetryAfterMs = 0);

public enum EngineEventKind { Applied, Reverted, Failed, Drift, Info }

public readonly record struct EngineEvent(
    EngineEventKind Kind, int Pid, string Process, string? Rule, string? Slot, string? Value, string? Message);

public interface IEngineEventSink
{
    void Emit(in EngineEvent e);
}

public interface IAppliedJournal
{
    bool BeforeApply(ProcessKey key, Slot slot, long original, long applied, long? previousApplied, RuleOrigin origin, out string? error);
    long OriginalOf(ProcessKey key, Slot slot, long current);
    void Reverted(ProcessKey key, Slot slot);
    void Forget(ProcessKey key);
}

public sealed record AppliedSlot(Slot Slot, long Value, string RuleId, string RuleName);

public sealed record ExplainEntry(
    string RuleId, string RuleName, int Priority, bool Matches, bool Active, string[] Won, string[] Lost, string? Unavailable = null, string? Reason = null);

/// <summary>
/// Evaluates compiled rules against processes and reconciles each slot: the highest-priority active rule
/// that sets a slot owns it; a slot nobody owns any more is restored to the value it had before the engine
/// first wrote it. Not thread-safe; the caller serializes access.
/// </summary>
public sealed class RuleEngine(IActuator actuator, IEngineEventSink sink, Func<long>? nowMs = null)
{
    private const int MaxDriftReapply = 3;
    private const int RestoreRetryMs = 60_000;
    private const int MaxInheritAttempts = 4;
    private readonly Func<long> _nowMs = nowMs ?? (static () => Environment.TickCount64);

    private readonly Dictionary<ProcessKey, ProcState> _states = [];
    private readonly List<ProcessKey> _gone = [];
    private readonly Tombstone[] _tombs = new Tombstone[256];
    private int _nextTomb;
    private long _tombsUntil;
    /// <summary>
    /// What a new process copies from its parent on Windows (checked on 26300 with own processes, 2026-12-25): CPU priority
    /// (idle and below normal only), cores, I/O priority and memory priority. Efficiency mode and GPU priority are not
    /// inherited. The position is the index in the per-process inheritance arrays; <see cref="InheritIndex"/> is its
    /// inverse, a switch because it runs for every setting of every process each tick.
    /// </summary>
    private static readonly Slot[] Inheritable = [Slot.CpuPriority, Slot.Affinity, Slot.IoPriority, Slot.MemoryPriority];
    private static int InheritIndex(int slot) => (Slot)slot switch
    {
        Slot.CpuPriority => 0, Slot.Affinity => 1, Slot.IoPriority => 2, Slot.MemoryPriority => 3, _ => -1,
    };

    /// <param name="Guard">The value came from a PM-49 core guard (isolation or core 0).</param>
    private readonly record struct Inheritance(long From, long Until, long Changed, long Value, long Previous, long Original, bool Guard = false);
    private readonly record struct Tombstone(ProcessKey Key, ProcessKey? Parent, string Name, Inheritance[] History, long Expires);
    private CompiledRuleSet _set = CompiledRuleSet.Empty;
    private int _version;
    private int _stateCapacity;
    private long _tick;

    public bool Paused { get; private set; }

    /// <summary>
    /// A process group freezes Autopilot (PM-39, e.g. during a measurement): Autopilot makes no new changes and keeps
    /// the ones it made on other processes as they are; nothing is reverted mid-run.
    /// </summary>
    public bool FreezeAutopilot { get; set; }
    public bool ObserveAutopilot { get; set; }
    public int AutopilotPlacementLimit { get; set; } = 40;
    public int AutopilotPlaced { get; private set; }
    public bool AutopilotCapped { get; private set; }
    private int _previewPlacements;
    private readonly HashSet<ProcessKey> _previewAllowed = [];

    /// <summary>Resolves "auto-…" affinity modes; without one they fall back to leaving affinity unchanged.</summary>
    public IAffinityPlacer? Placer { get; set; }
    public IAppliedJournal? Journal { get; set; }
    public int Version => _version;

    // ---- PM-49: isolated cores and "keep core 0 for Windows" --------------------------------------------------------

    public const string IsolationGuardId = "isolation-guard";
    public const string WindowsGuardId = "autopilot-windows-core";
    /// <summary>Claims affinity for processes no rule places while cores are isolated: every core except the isolated ones.</summary>
    public static readonly CompiledRule IsolationGuard = CompiledRule.Builtin(IsolationGuardId, "Isolation: kept off isolated cores", RuleOrigin.User);
    /// <summary>Autopilot's "keep core 0 for Windows": user rules win, the shell and protected processes keep core 0.</summary>
    public static readonly CompiledRule WindowsGuard = CompiledRule.Builtin(WindowsGuardId, "Autopilot: core 0 kept for Windows", RuleOrigin.Autopilot);

    /// <summary>Logical processors Autopilot keeps for Windows (physical core 0), 0 when off. Applied only while Autopilot is on.</summary>
    public ulong WindowsCoreMask { get; set; }

    /// <summary>The core-0 trim actually in force this tick: none while Autopilot is frozen or only observing.</summary>
    private ulong _windowsTrim;
    private ulong _lastReserved, _lastWindowsTrim;
    /// <summary>
    /// Bumped whenever what the guards remove may have changed (reserved cores, the core-0 trim in force, pause, resume,
    /// rule changes): every unowned process is read again once. Never a per-tick read.
    /// </summary>
    private int _guardVersion = 1;
    /// <summary>Processes of an isolation rule that refused their own write; a restarted process tries again (review M5).</summary>
    private readonly Dictionary<string, HashSet<ProcessKey>> _ownerFailed = new(StringComparer.Ordinal);

    /// <summary>Every logical processor an isolation holds; no other controllable process may run there.</summary>
    public ulong ReservedMask { get; private set; }

    /// <param name="Mask">The threads the isolated program runs on.</param>
    /// <param name="Reserved">Every thread no other process may use (whole cores).</param>
    public sealed record IsolationInfo(string RuleId, string RuleName, int Threads, ulong Mask, ulong Reserved, int Owners, int KeptOff, int Refused);

    private sealed class Reservation
    {
        public required string RuleId;
        public required string RuleName;
        public int Threads;
        public ulong Reserve, Mask;
        public long Tick;
        public int Owners;
        /// <summary>Owners this tick whose own write was refused.</summary>
        public List<ProcessKey> FailedOwners = [];
    }

    private readonly Dictionary<string, Reservation> _reservations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Version, string Why)> _isolationRefused = new(StringComparer.Ordinal);
    private readonly List<string> _released = [];
    private int _reservationVersion;
    public CompiledRuleSet Rules => _set;

    public void SetRules(CompiledRuleSet set)
    {
        var old = _set.Rules.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var unchanged = new HashSet<int>();
        foreach (var r in set.Rules)
            if (old.TryGetValue(r.Id, out var before) && before.Fingerprint == r.Fingerprint)
            { r.StateIndex = before.StateIndex; unchanged.Add(r.StateIndex); }
        var used = new HashSet<int>(unchanged);
        int next = 0;
        foreach (var r in set.Rules)
        {
            if (r.StateIndex >= 0) continue;
            while (used.Contains(next)) next++;
            r.StateIndex = next; used.Add(next);
        }
        foreach (int i in used) _stateCapacity = Math.Max(_stateCapacity, i + 1);
        _version++;
        foreach (var st in _states.Values)
        {
            st.Reset(_stateCapacity, _version);
            for (int i = 0; i < st.Active.Length; i++)
                if (!unchanged.Contains(i)) { st.ClearTiming(i); st.StaticCache[i] = 0; }
        }
        _set = set;
        _isolationRefused.Clear();
        _ownerFailed.Clear();
        _guardVersion++;
    }

    /// <summary>Once per tick, before any process: refresh the guard inputs and invalidate cached reads when they change.</summary>
    private void UpdateGuardInputs()
    {
        _windowsTrim = WindowsCoreMask != 0 && !FreezeAutopilot && !ObserveAutopilot && !Paused ? WindowsCoreMask : 0;
        if (_windowsTrim != _lastWindowsTrim || ReservedMask != _lastReserved)
        {
            _lastWindowsTrim = _windowsTrim;
            _lastReserved = ReservedMask;
            _guardVersion++;
        }
    }

    /// <summary>The guards claim this process's affinity this tick when its own mask overlaps what they remove for it.</summary>
    private bool GuardsClaim(ProcessInfo p, long ownMask) =>
        !Paused && p.GroupId is null && (ownMask & (long)(ReservedMask | (WindowsShell.Is(p.Name) ? 0 : _windowsTrim))) != 0;

    private EvalContext? _ctx;

    public void Evaluate(IReadOnlyList<ProcessInfo> processes, EvalContext ctx)
    {
        _ctx = ctx;
        _tick++;
        AutopilotPlaced = CountAutopilotPlaced();
        AutopilotCapped = AutopilotPlaced > AutopilotPlacementLimit;
        _previewPlacements = 0;
        _previewAllowed.Clear();
        UpdateGuardInputs();
        bool track = _set.Rules.Length > 0 || _states.Count != 0 || WindowsCoreMask != 0 || _nowMs() < _tombsUntil;
        if (track)
        {
            // Build the whole lineage first, then correct all originals before any parent is reconciled/reverted.
            foreach (var p in processes)
            {
                if (p.IsProtected) continue;
                if (!_states.TryGetValue(p.Key, out var st)) _states.Add(p.Key, st = new ProcState(p.Key, p.Name));
                st.Parent = p.Parent;
                st.Seen = _tick;
            }
            foreach (var p in processes)
                if (!p.IsProtected && _states.TryGetValue(p.Key, out var st)) UndoInherited(p, st);
            foreach (var p in processes)
            {
                if (p.IsProtected || !_states.TryGetValue(p.Key, out var st)) continue;
                if (Paused)
                {
                    for (int s = 0; s < Slots.Count; s++) if (st.Owned[s]) Revert(st, s);
                }
                else EvaluateProcess(p, st, ctx);
                if (st.PutBack != 0) ReportPutBack(st);
            }
        }

        foreach (var (key, st) in _states)
            if (st.Seen != _tick) _gone.Add(key);
        foreach (var key in _gone)
        {
            Remember(_states[key]);
            Journal?.Forget(key);
            actuator.Forget(key);
            _states.Remove(key);
            foreach (var failed in _ownerFailed.Values) failed.Remove(key);
        }
        _gone.Clear();
        ReleaseUnusedReservations();
        AutopilotPlaced = CountAutopilotPlaced();
    }

    /// <summary>An isolation lives while at least one process of its rule claims it; afterwards its cores are free again.</summary>
    private void ReleaseUnusedReservations()
    {
        if (_reservations.Count == 0) return;
        foreach (var (id, r) in _reservations)
            if (r.Tick != _tick || r.Owners == 0) _released.Add(id);
        if (_released.Count == 0) return;
        foreach (var id in _released)
        {
            var r = _reservations[id];
            _reservations.Remove(id);
            if (r.Tick == _tick)
            {
                // Its program runs but refused the write (protected, elevated, console mode): keeping everyone else off
                // cores it never uses would only cost them. Those processes are not retried; a new one tries again.
                if (!_ownerFailed.TryGetValue(id, out var keys)) _ownerFailed[id] = keys = [];
                foreach (var k in r.FailedOwners) keys.Add(k);
                sink.Emit(new EngineEvent(EngineEventKind.Failed, 0, "", r.RuleName, Slots.Name(Slot.Affinity), $"isolate:{r.Threads}",
                    "isolation not applied: the program itself could not be moved to its threads"));
            }
            else
                sink.Emit(new EngineEvent(EngineEventKind.Info, 0, "", r.RuleName, Slots.Name(Slot.Affinity), AffinityParser.Format(r.Reserve),
                    "isolation ended: these cores are available to every process again"));
        }
        _released.Clear();
        RecomputeReserved();
    }

    private void RecomputeReserved()
    {
        ulong mask = 0;
        foreach (var r in _reservations.Values) mask |= r.Reserve;
        if (ReservedMask != mask) { _guardVersion++; _lastReserved = mask; } // one re-read, not a second next tick
        ReservedMask = mask;
        _reservationVersion++;
    }

    /// <summary>
    /// The threads an "isolate:N" rule runs on. Chosen once by the placer (topology-aware) and kept while the rule has a
    /// process, so the isolated program never moves; every process of the rule shares them.
    /// </summary>
    private ulong Reserve(ProcessInfo p, ProcState st, CompiledRule rule, int threads, EvalContext ctx)
    {
        int a = (int)Slot.Affinity;
        if (_reservations.TryGetValue(rule.Id, out var r))
        {
            if (r.Threads == threads)
            {
                if (r.Tick != _tick) { r.Tick = _tick; r.Owners = 0; r.FailedOwners.Clear(); }
                // An owner whose write was refused does not keep the reservation alive (review M5).
                if (!(st.Failed[a] && st.FailedValue[a] == (long)r.Mask)) r.Owners++;
                else r.FailedOwners.Add(p.Key);
                return r.Mask;
            }
            _reservations.Remove(rule.Id); // The rule now asks for another count: pick again.
            RecomputeReserved();
        }
        if (Placer is null || (_ownerFailed.TryGetValue(rule.Id, out var failedKeys) && failedKeys.Contains(p.Key))) return 0;
        if (_isolationRefused.TryGetValue(rule.Id, out var refused) && refused.Version == _reservationVersion) return 0;
        ulong mask = Placer.PickIsolated(p, threads, ReservedMask, ctx, out ulong reserve, out var why);
        if (mask == 0 || (mask & ~reserve) != 0 || (reserve & ReservedMask) != 0)
        {
            why ??= "no cores free";
            _isolationRefused[rule.Id] = (_reservationVersion, why);
            sink.Emit(new EngineEvent(EngineEventKind.Failed, p.Key.Pid, p.Name, rule.Name, Slots.Name(Slot.Affinity), $"isolate:{threads}", why));
            return 0;
        }
        _isolationRefused.Remove(rule.Id);
        _reservations[rule.Id] = new Reservation { RuleId = rule.Id, RuleName = rule.Name, Threads = threads, Reserve = reserve, Mask = mask, Tick = _tick, Owners = 1 };
        RecomputeReserved();
        sink.Emit(new EngineEvent(EngineEventKind.Info, p.Key.Pid, p.Name, rule.Name, Slots.Name(Slot.Affinity), AffinityParser.Format(mask),
            reserve == mask ? "isolated: every other process is moved off these threads"
                : $"isolated: cores {AffinityParser.Format(reserve)} reserved (whole cores, so no other process shares them); every other process is moved off them"));
        return mask;
    }

    /// <summary>
    /// Keeps a process off isolated cores (always) and off core 0 (Autopilot, only where no user rule places it). A rule's
    /// mask loses the reserved cores; if nothing is left it gets every free core. Processes no rule places get every
    /// free core through a built-in guard rule, which reverts as soon as nothing is reserved.
    /// </summary>
    private void ApplyCoreGuards(ProcessInfo p, ProcState st, ref bool has, ref long value, ref CompiledRule? rule)
    {
        if (p.GroupId is not null) return; // Groups own their processes (PM-39).
        ulong isolated = ReservedMask;
        ulong windows = _windowsTrim != 0 && !WindowsShell.Is(p.Name) && (!has || rule!.IsAutopilot) ? _windowsTrim : 0;
        ulong trim = isolated | windows;
        if (trim == 0) return;
        int n = _ctx?.LogicalCount ?? 64;
        ulong all = n >= 64 ? ulong.MaxValue : (1UL << n) - 1;
        ulong free = all & ~trim;
        if (free == 0) return;
        if (has)
        {
            ulong kept = (ulong)value & ~trim;
            value = (long)(kept != 0 ? kept : free);
        }
        else
        {
            // Never widen (review H2): a process that runs on some cores keeps exactly those, minus the reserved ones.
            // Its own mask is the original the engine captured, or the current one, read once per guard change.
            int a = (int)Slot.Affinity;
            ulong own;
            if (st.Owned[a]) own = (ulong)st.Original[a];
            else
            {
                if (st.GuardVersion == _guardVersion) return; // already read: no overlap, or unreadable
                st.GuardVersion = _guardVersion;
                if (!actuator.TryRead(p.Key, Slot.Affinity, out long current, out _)) return;
                own = st.InheritedAs(InheritIndex(a), current) is { } original ? (ulong)original : (ulong)current;
            }
            if ((own & trim) == 0) return; // nothing to move; an owned slot reverts to its original
            ulong kept = own & ~trim;
            has = true;
            value = (long)(kept != 0 ? kept : free);
            rule = isolated != 0 ? IsolationGuard : WindowsGuard;
        }
    }

    /// <summary>Live isolations for the API, with how many other processes were moved off and how many refused.</summary>
    public List<IsolationInfo> GetIsolations()
    {
        var list = new List<IsolationInfo>(_reservations.Count);
        int a = (int)Slot.Affinity;
        foreach (var r in _reservations.Values)
        {
            int keptOff = 0, refused = 0;
            foreach (var st in _states.Values)
            {
                if (st.AppliedRule[a]?.Id == r.RuleId) continue;
                if (st.IsApplied[a] && (st.Applied[a] & (long)r.Reserve) == 0 && (ReferenceEquals(st.AppliedRule[a], IsolationGuard) || st.Original[a] != st.Applied[a])) keptOff++;
                else if (st.Failed[a] && (st.FailedValue[a] & (long)r.Reserve) == 0) refused++;
            }
            list.Add(new IsolationInfo(r.RuleId, r.RuleName, r.Threads, r.Mask, r.Reserve, r.Owners, keptOff, refused));
        }
        return list;
    }

    /// <summary>Processes Autopilot moved off core 0, and how many refused.</summary>
    public (int KeptOff, int Refused) GetWindowsCoreCounts()
    {
        int a = (int)Slot.Affinity, kept = 0, refused = 0;
        if (WindowsCoreMask == 0) return (0, 0);
        foreach (var st in _states.Values)
        {
            if (st.IsApplied[a] && (st.Applied[a] & (long)WindowsCoreMask) == 0 && (st.Original[a] & (long)WindowsCoreMask) != 0) kept++;
            else if (st.Failed[a] && (st.FailedValue[a] & (long)WindowsCoreMask) == 0) refused++;
        }
        return (kept, refused);
    }

    private int CountAutopilotPlaced()
    {
        int count = 0, s = (int)Slot.Affinity;
        foreach (var st in _states.Values) if (st.IsApplied[s] && CountsTowardCap(st.AppliedRule[s])) count++;
        return count;
    }

    /// <summary>The placement cap bounds background placement; the game is the one process Autopilot most wants to place
    /// (review M1), so its rule neither counts nor is declined. Nor are builds while gaming: a parallel build starts dozens
    /// of short compilers that would otherwise use up the cap and push learned background programs back.</summary>
    private static bool CountsTowardCap(CompiledRule? r) =>
        r is { IsAutopilot: true, Quiet: false } && !r.Id.Equals(Corewright.Core.Autopilot.AutopilotRules.GameRuleId, StringComparison.Ordinal) &&
        !r.Id.Equals(Corewright.Core.Autopilot.AutopilotRules.GameBuildsRuleId, StringComparison.Ordinal);

    private static bool IsListed(IReadOnlyList<ProcessInfo> processes, ProcessKey key)
    {
        for (int i = 0; i < processes.Count; i++)
            if (processes[i].Key == key) return true;
        return false;
    }

    /// <summary>Reverts every slot the engine applied and stops applying until <see cref="Resume"/>.</summary>
    public void Pause()
    {
        if (Paused) return;
        RevertAll();
        Paused = true;
        _guardVersion++;
        sink.Emit(new EngineEvent(EngineEventKind.Info, 0, "", null, null, null, "rules paused; releases requested"));
    }

    public void Resume()
    {
        if (!Paused) return;
        Paused = false;
        _version++;
        _guardVersion++;
        sink.Emit(new EngineEvent(EngineEventKind.Info, 0, "", null, null, null, "rules resumed"));
    }

    /// <summary>Retains failed restores for the sampler to retry. Shutdown reports the remaining ownership.</summary>
    public void RevertAll(bool stopping = false, Action<EngineEvent>? onUnrestored = null)
    {
        _guardVersion++;
        foreach (var st in _states.Values)
        {
            for (int s = 0; s < Slots.Count; s++)
                if (st.Owned[s]) Revert(st, s, stopping && s < 2);
            if (!HasOwned(st))
            {
                actuator.Forget(st.Key);
            }
            else if (stopping)
            {
                // The slot's failure event was emitted once. This summary reports what survives shutdown.
                for (int s = 0; s < Slots.Count; s++)
                    if (st.Owned[s])
                    {
                        var e = new EngineEvent(EngineEventKind.Info, st.Key.Pid, st.Name,
                            st.AppliedRule[s]?.Name, Slots.Name((Slot)s), Slots.FormatValue((Slot)s, st.Original[s]),
                            "shutdown: original value could not be restored; ownership remains unresolved");
                        sink.Emit(e);
                        onUnrestored?.Invoke(e); // Report inline; the bounded Activity ring may overwrite older entries.
                    }
            }
        }
        foreach (var key in _gone) _states.Remove(key);
        _gone.Clear();
    }

    private static bool HasOwned(ProcState st)
    {
        for (int s = 0; s < Slots.Count; s++)
            if (st.Owned[s]) return true;
        return false;
    }

    public List<AppliedSlot> GetApplied(ProcessKey key)
    {
        var list = new List<AppliedSlot>();
        if (!_states.TryGetValue(key, out var st)) return list;
        for (int s = 0; s < Slots.Count; s++)
        {
            var r = st.AppliedRule[s];
            if (st.IsApplied[s] && r is not null) list.Add(new AppliedSlot((Slot)s, st.Applied[s], r.Id, r.Name));
        }
        return list;
    }

    public List<(ProcessKey Key, string Name, long Mask, long Since, string Rule)> GetAutopilotAffinity()
    {
        var rows = new List<(ProcessKey, string, long, long, string)>();
        int s = (int)Slot.Affinity;
        foreach (var st in _states.Values)
            if (st.IsApplied[s] && st.AppliedRule[s] is { IsAutopilot: true, Quiet: false } r)
                rows.Add((st.Key, st.Name, st.Applied[s], st.ModifiedSince[s], r.Name));
        return rows;
    }

    /// <summary>
    /// Every slot an Autopilot rule holds right now, core guards included (PM-56: the dashboard lists everything Autopilot
    /// does, not only placements). Allocates per call; only the API calls it.
    /// </summary>
    public List<(ProcessKey Key, string Name, Slot Slot, long Original, long Applied, long SinceFt, CompiledRule Rule)> GetAutopilotActions()
    {
        var rows = new List<(ProcessKey, string, Slot, long, long, long, CompiledRule)>();
        foreach (var st in _states.Values)
            for (int s = 0; s < Slots.Count; s++)
                if (st.IsApplied[s] && st.AppliedRule[s] is { IsAutopilot: true } r)
                    rows.Add((st.Key, st.Name, (Slot)s, st.Original[s], st.Applied[s], st.ModifiedSince[s], r));
        return rows;
    }

    /// <summary>Slots whose last write to this process failed (with the value that was refused).</summary>
    public List<(Slot Slot, long Value)> GetFailed(ProcessKey key)
    {
        var list = new List<(Slot, long)>();
        if (!_states.TryGetValue(key, out var st)) return list;
        for (int s = 0; s < Slots.Count; s++)
            if (st.Failed[s]) list.Add(((Slot)s, st.FailedValue[s]));
        return list;
    }

    /// <summary>Slots whose write is postponed (network cleanup backoff): requested but not confirmed in Windows yet.</summary>
    public List<Slot> GetPending(ProcessKey key)
    {
        var list = new List<Slot>();
        if (!_states.TryGetValue(key, out var st)) return list;
        for (int s = 0; s < Slots.Count; s++)
            if ((st.Pending & (1 << s)) != 0 && !(st.IsApplied[s] && (st.RevertFailed & (1 << s)) != 0)) list.Add((Slot)s);
        return list;
    }

    public bool HasApplied(ProcessKey key)
    {
        if (!_states.TryGetValue(key, out var st)) return false;
        for (int s = 0; s < Slots.Count; s++)
            if (st.IsApplied[s]) return true;
        return false;
    }

    /// <summary>Which rules match a process right now and which slots each one wins or loses.</summary>
    public List<ExplainEntry> Explain(ProcessInfo p, EvalContext ctx)
    {
        var rules = _set.Rules;
        _states.TryGetValue(p.Key, out var st);
        var owner = new CompiledRule?[Slots.Count];
        var result = new List<ExplainEntry>(rules.Length);

        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            string? gate = Paused ? "engine paused" : p.IsProtected ? "protected process" :
                p.GroupId is not null && !r.GroupAware ? "grouped: only group-aware rules apply" :
                r.ForegroundDependent && !ForegroundSafe(p, ctx) ? "foreground/session safety guard" :
                r.UsesNetwork && !p.NetAvailable ? "network data unavailable; needs the installed service" : null;
            bool matches = r.Match(p, ctx);
            bool active = st is not null && st.Version == _version && r.StateIndex < st.Active.Length
                ? (r.SustainMs > 0 || r.ReleaseMs > 0 ? st.Active[r.StateIndex] : matches)
                : matches;
            bool frozen = FreezeAutopilot && r.IsAutopilot;
            if (gate is not null || frozen) active = false;
            var won = new List<string>();
            var lost = new List<string>();
            for (int s = 0; s < Slots.Count; s++)
            {
                if (r.Source.Actions.BackgroundMultiOnly && p.BackgroundVerdict != "multi" && s != (int)Slot.Affinity) continue;
                if (!r.Sets((Slot)s)) continue;
                bool retained = frozen && gate is null && p.GroupId is null && st is not null && st.IsApplied[s] && st.AppliedRule[s]?.Id == r.Id;
                if (!active && !retained) continue;
                if (owner[s] is null)
                {
                    owner[s] = r;
                    long value = r.Values[s];
                    if ((Slot)s == Slot.Affinity && AffinityModes.IsIsolate(value))
                    {
                        if (_reservations.TryGetValue(r.Id, out var res)) won.Add($"affinity (isolated: {AffinityParser.Format(res.Mask)})");
                        else lost.Add($"affinity (isolation: {(_ownerFailed.TryGetValue(r.Id, out var fk) && fk.Contains(p.Key) ? "the program could not be moved to its threads" : _isolationRefused.TryGetValue(r.Id, out var why) ? why.Why : "cores are picked on the next tick")})");
                    }
                    else if (!retained && (Slot)s == Slot.Affinity && AffinityModes.IsDynamic(value) && (Placer?.Resolve(p, value, ctx) ?? 0) == 0)
                        lost.Add("affinity (no placement: no useful safe mask)");
                    else if (!retained && (Slot)s == Slot.Affinity && CountsTowardCap(r) &&
                        (ObserveAutopilot ? _previewPlacements > AutopilotPlacementLimit && !_previewAllowed.Contains(p.Key) :
                            AutopilotPlaced >= AutopilotPlacementLimit && !(st?.IsApplied[s] == true && CountsTowardCap(st.AppliedRule[s]))))
                        lost.Add("affinity (placement cap reached)");
                    else if ((Slot)s == Slot.CpuPriority && r.Source.Actions.CpuPriorityLowerOnly && p.BasePriority != 0 && p.BasePriority < Slots.BasePriorityOf((CpuPriorityLevel)value))
                        lost.Add("cpuPriority (already lower; left alone)");
                    else won.Add(Slots.Name((Slot)s));
                }
                else lost.Add($"{Slots.Name((Slot)s)} (to {owner[s]!.Name})");
            }
            result.Add(new ExplainEntry(r.Id, r.Name, r.Priority, matches, active, [.. won], [.. lost],
                gate ?? (frozen ? "Autopilot frozen: confirmed values kept, new decisions suspended" : null),
                r.IsAutopilot && ObserveAutopilot ? "Observe: proposed only. " + (p.BackgroundReason ?? r.Name) : r.ForegroundDependent ? p.BackgroundReason : null));
        }
        int aff = (int)Slot.Affinity;
        bool isolationOwner = owner[aff] is { } o && AffinityModes.IsIsolate(o.Values[aff]) && _reservations.ContainsKey(o.Id);
        if (!Paused && !p.IsProtected && p.GroupId is null && !isolationOwner)
        {
            // A guard only "sets affinity" when it actually wrote this process (PM-54). Both trims are written as one
            // value under the isolation guard while an isolation exists, so the original and applied masks tell which
            // of the two removed something. A process that never ran on the trimmed cores is left alone.
            var appliedAff = st is not null && st.IsApplied[aff] ? st.AppliedRule[aff] : null;
            bool byIsolation = ReferenceEquals(appliedAff, IsolationGuard), byWindows = ReferenceEquals(appliedAff, WindowsGuard);
            ulong original = st is not null ? (ulong)st.Original[aff] : 0, applied = st is not null ? (ulong)st.Applied[aff] : 0;
            bool core0Removed = (byIsolation || byWindows) && (original & WindowsCoreMask) != 0 && (applied & WindowsCoreMask) == 0;
            bool reservedRemoved = byIsolation && (original & ReservedMask) != 0 && (applied & ReservedMask) == 0;
            var placedBy = owner[aff];
            // A rule that places this process keeps the slot, but the guards trim its mask (ApplyCoreGuards): that trim is
            // the guard's effect, so it counts only when the rule's mask really includes the trimmed cores (review P2).
            ulong placedMask = 0;
            if (placedBy is not null)
            {
                long v = placedBy.Values[aff];
                placedMask = (ulong)(AffinityModes.IsDynamic(v) ? Placer?.Resolve(p, v, ctx) ?? 0 : v);
            }
            if (ReservedMask != 0)
            {
                bool narrows = (placedMask & ReservedMask) != 0;
                bool won = narrows || (byIsolation && (reservedRemoved || !core0Removed));
                string why = $"Cores {AffinityParser.Format(ReservedMask)} are isolated for {string.Join(", ", _reservations.Values.Select(v => v.RuleName))}; every other process stays off them.";
                result.Add(new ExplainEntry(IsolationGuardId, IsolationGuard.Name, 0, won, true,
                    narrows ? [$"affinity (narrows {placedBy!.Name})"] : won ? ["affinity"] : [], [], null,
                    narrows ? $"{why} The cores {placedBy!.Name} sets lose the isolated ones."
                        : won ? why : $"{why} This process does not run on them, so nothing changes."));
            }
            bool userPlaced = placedBy is { IsAutopilot: false };
            bool shell = WindowsShell.Is(p.Name);
            if (WindowsCoreMask != 0 && !FreezeAutopilot && !ObserveAutopilot)
            {
                bool narrows = placedBy is { IsAutopilot: true } && !shell && (placedMask & WindowsCoreMask) != 0;
                bool won = narrows || byWindows || (byIsolation && core0Removed);
                string why = $"Core 0 (threads {AffinityParser.Format(WindowsCoreMask)}) is kept for Windows, interrupts and the shell.";
                // A user or group rule that places the process is exempt from the core-0 trim (ApplyCoreGuards): not matching.
                result.Add(new ExplainEntry(WindowsGuardId, WindowsGuard.Name, 0, won, !shell && !userPlaced,
                    narrows ? [$"affinity (narrows {placedBy!.Name})"] : won ? ["affinity"] : [], [], null,
                    shell ? "Part of the Windows shell: it may use core 0."
                        : userPlaced ? $"{why} {placedBy!.Name} places this process, so its cores stay as that rule sets them."
                        : narrows ? $"{why} The cores {placedBy!.Name} sets lose core 0."
                        : won ? why : $"{why} This process does not run on it, so nothing changes."));
            }
        }
        return result;
    }

    private void EvaluateProcess(ProcessInfo p, ProcState st, EvalContext ctx)
    {
        var rules = _set.Rules;
        if (st.Version != _version) st.Reset(_stateCapacity, _version);
        if (st.Program != p.Program || st.ServicesVersion != p.ServicesVersion)
        { st.Program = p.Program; st.ServicesVersion = p.ServicesVersion; Array.Clear(st.StaticCache); }

        Span<long> want = stackalloc long[Slots.Count];
        Span<int> wantRule = stackalloc int[Slots.Count];
        wantRule.Fill(-1);
        int claimed = 0;

        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            if (r.UsesNetwork && !p.NetAvailable) { st.ClearTiming(r.StateIndex); continue; }
            if (r.ForegroundDependent && !ForegroundSafe(p, ctx))
            { st.ClearTiming(r.StateIndex); continue; }
            if ((r.SlotMask & ~claimed) == 0)
            {
                // Every slot of this rule is already owned by a higher rule: skip the evaluation entirely.
                st.ClearTiming(r.StateIndex);
                continue;
            }
            // A grouped process belongs to the tool that registered it: only group-aware rules apply (PM-39).
            // While Autopilot is frozen, its rules make no new decisions.
            if ((p.GroupId is not null && !r.GroupAware) || (FreezeAutopilot && r.IsAutopilot))
            {
                st.ClearTiming(r.StateIndex);
                continue;
            }
            if (!IsActive(r, r.StateIndex, p, st, ctx)) continue;
            for (int s = 0; s < Slots.Count; s++)
            {
                int bit = 1 << s;
                if (r.Source.Actions.BackgroundMultiOnly && p.BackgroundVerdict != "multi" && s != (int)Slot.Affinity) continue;
                if ((r.SlotMask & bit) == 0 || (claimed & bit) != 0) continue;
                claimed |= bit;
                want[s] = r.Values[s];
                wantRule[s] = i;
            }
        }

        int aff = (int)Slot.Affinity;
        bool isolationOwner = false;
        if ((claimed & (1 << aff)) != 0 && AffinityModes.IsIsolate(want[aff]))
        {
            long mask = (long)Reserve(p, st, rules[wantRule[aff]], AffinityModes.ThreadsOf(want[aff]), ctx);
            if (mask == 0) claimed &= ~(1 << aff);
            else { want[aff] = mask; isolationOwner = true; }
        }

        for (int s = 0; s < Slots.Count; s++)
        {
            if (InheritIndex(s) is >= 0 and var k && st.InheritAttempts[k] is > 0 and < MaxInheritAttempts) continue;
            bool has = (claimed & (1 << s)) != 0;
            if (has && ObserveAutopilot && s == (int)Slot.Affinity && CountsTowardCap(rules[wantRule[s]]) &&
                (!AffinityModes.IsDynamic(want[s]) || (Placer?.Resolve(p, want[s], ctx) ?? 0) != 0))
            {
                if (++_previewPlacements > AutopilotPlacementLimit) AutopilotCapped = true;
                else _previewAllowed.Add(p.Key);
            }
            if (has && ObserveAutopilot && rules[wantRule[s]].IsAutopilot) has = false;
            // Frozen: what Autopilot set on a process outside any group stays exactly as it is.
            if (!has && !ObserveAutopilot && FreezeAutopilot && p.GroupId is null && st.IsApplied[s] && st.AppliedRule[s] is { IsAutopilot: true } frozen &&
                (!frozen.ForegroundDependent || ForegroundSafe(p, ctx)))
            {
                // Isolation is a user-tier rule: a frozen Autopilot mask still leaves isolated cores (review H4).
                if (s == aff && (st.Applied[s] & (long)ReservedMask) != 0)
                    Reconcile(p, st, s, true, st.Applied[s], frozen, skipCap: true);
                continue;
            }
            Reconcile(p, st, s, has, want[s], has ? rules[wantRule[s]] : null, isolationOwner);
        }
    }

    // Keep the creation-time provenance of the inheritable settings even after a put-back.
    private void Remember(ProcState st)
    {
        bool relevant = false;
        for (int k = 0; k < Inheritable.Length && !relevant; k++)
            relevant = st.History[k].From != 0 || FindInheritance(st.Parent, k, st.Key.CreateTime, out _, out _, out _);
        if (!relevant) return;
        _tombsUntil = _nowMs() + 30_000;
        _tombs[_nextTomb++ % _tombs.Length] = new(st.Key, st.Parent, st.Name, st.History, _nowMs() + 30_000);
    }

    /// <param name="k">Index into <see cref="Inheritable"/>.</param>
    /// <param name="at">When the value was handed down: the creation time of the ancestor's own child, not of the process
    /// asked about. A value that child set on itself later is not the ancestor's.</param>
    private bool FindInheritance(ProcessKey? parent, int k, long created, out Inheritance source, out string name, out long at)
    {
        source = default; name = ""; at = created;
        for (int depth = 0; depth < 32 && parent is { } key; depth++)
        {
            if (_states.TryGetValue(key, out var st))
            { source = st.History[k]; name = st.Name; parent = st.Parent; }
            else
            {
                bool found = false;
                foreach (var t in _tombs)
                    if (t.Key == key && t.Expires > _nowMs())
                    { source = t.History[k]; name = t.Name; parent = t.Parent; found = true; break; }
                if (!found) return false;
            }
            if (source.From != 0 && at > source.From && (source.Until == 0 || at <= source.Until)) return true;
            at = key.CreateTime;
        }
        return false;
    }

    private void UndoInherited(ProcessInfo p, ProcState st)
    {
        for (int k = 0; k < Inheritable.Length; k++)
        {
            if (st.InheritAttempts[k] >= MaxInheritAttempts) continue;
            if (!FindInheritance(p.Parent, k, p.Key.CreateTime, out var source, out var name, out long at))
            { st.InheritAttempts[k] = MaxInheritAttempts; continue; }
            st.InheritAttempts[k]++;
            long inherited = at < source.Changed ? source.Previous : source.Value;
            var slot = Inheritable[k];
            // Only what a rule took away is given back. A rule that left the value as it was changed nothing, and a parent that
            // was raised may hand that on, as with CPU priority (Windows itself passes on only the lowered classes).
            bool nothingLost = slot == Slot.Affinity ? inherited == source.Original : inherited >= source.Original;
            if (nothingLost || (slot == Slot.CpuPriority && !Slots.IsInheritedPriority(inherited))) { st.InheritAttempts[k] = MaxInheritAttempts; continue; }
            if (!actuator.TryRead(p.Key, slot, out long current, out var readError))
            {
                if (st.InheritAttempts[k] == MaxInheritAttempts)
                    sink.Emit(new(EngineEventKind.Failed, p.Key.Pid, p.Name, null, Slots.Name(slot), null,
                        $"inherited from {name}; could not inspect value after four attempts: {readError}"));
                continue;
            }
            if (current != inherited) { st.InheritAttempts[k] = MaxInheritAttempts; continue; }
            st.InheritedMask |= 1 << k;
            st.InheritedValue[k] = inherited;
            st.InheritedOriginal[k] = source.Original;
            // Carried provenance is useful even when this process has no rule, or its put-back fails.
            st.History[k] = new(p.Key.CreateTime, 0, p.Key.CreateTime, inherited, inherited, source.Original, source.Guard);
            // A child of a guarded parent would be put back and trimmed again in the same tick, with an Activity line per
            // process start (review M6). While guards run, keep the inherited trim; the guard claims it with the real
            // original (InheritedOriginal), so it is restored when the guard ends.
            if (slot == Slot.Affinity && source.Guard && GuardsClaim(p, source.Original))
            { st.InheritAttempts[k] = MaxInheritAttempts; continue; }
            if (!actuator.TryWrite(p.Key, slot, source.Original, out var error))
            {
                if (st.InheritAttempts[k] == MaxInheritAttempts)
                    sink.Emit(new(EngineEventKind.Failed, p.Key.Pid, p.Name, null, Slots.Name(slot),
                        Slots.FormatValue(slot, source.Original), $"inherited from {name}; put-back failed after four attempts: {error}"));
                continue;
            }
            st.History[k] = st.History[k] with { Until = DateTime.UtcNow.ToFileTimeUtc() };
            st.InheritAttempts[k] = MaxInheritAttempts;
            st.InheritedMask &= ~(1 << k); // from here on a value it has is its own
            st.PutBack |= 1 << k;
            st.PutBackFrom = name;
        }
    }

    /// <summary>
    /// One Activity line per setting put back, but not when a rule of the process took the setting again in the same tick:
    /// every compiler a build driver starts would otherwise add a "put back" line next to its "applied" line. The core guards
    /// write no "applied" line, so there the put-back is still reported.
    /// </summary>
    private void ReportPutBack(ProcState st)
    {
        for (int k = 0; k < Inheritable.Length; k++)
            if ((st.PutBack & (1 << k)) != 0 && !(st.IsApplied[(int)Inheritable[k]] && st.AppliedRule[(int)Inheritable[k]] is { Quiet: false }))
                sink.Emit(new(EngineEventKind.Reverted, st.Key.Pid, st.Name, null, Slots.Name(Inheritable[k]),
                    Slots.FormatValue(Inheritable[k], st.InheritedOriginal[k]), $"inherited from {st.PutBackFrom}; put back"));
        st.PutBack = 0;
        st.PutBackFrom = null;
    }

    private static bool IsActive(CompiledRule r, int i, ProcessInfo p, ProcState st, EvalContext ctx)
    {
        bool m;
        if (r.IsDynamic)
        {
            m = r.Match(p, ctx);
        }
        else
        {
            byte cached = st.StaticCache[i];
            if (cached == 0)
            {
                cached = r.Match(p, ctx) ? (byte)1 : (byte)2;
                st.StaticCache[i] = cached;
            }
            m = cached == 1;
        }

        if (r.SustainMs <= 0 && r.ReleaseMs <= 0) return m;

        long now = ctx.NowMs;
        bool active = st.Active[i];
        if (m)
        {
            st.FalseSince[i] = 0;
            if (!active)
            {
                if (st.TrueSince[i] == 0) st.TrueSince[i] = now;
                if (now - st.TrueSince[i] >= r.SustainMs) active = true;
            }
        }
        else
        {
            st.TrueSince[i] = 0;
            if (active)
            {
                if (st.FalseSince[i] == 0) st.FalseSince[i] = now;
                if (now - st.FalseSince[i] >= r.ReleaseMs) active = false;
            }
        }
        st.Active[i] = active;
        return active;
    }

    private static bool ForegroundSafe(ProcessInfo p, EvalContext ctx) => ctx.ForegroundKnown &&
        (p.SessionId == 0 || p.SessionId == ctx.ForegroundSessionId) && !ctx.IsForegroundApp(p) && !p.IsLauncher && !p.LatencyCritical && !p.IsGame;

    private void Reconcile(ProcessInfo p, ProcState st, int s, bool has, long value, CompiledRule? rule, bool isolationOwner = false, bool skipCap = false)
    {
        var slot = (Slot)s;
        if (has && slot == Slot.Affinity && AffinityModes.IsDynamic(value))
        {
            // The placer keeps a process where it is unless there is a strong reason to move it (cache locality).
            if (Placer is null || AffinityModes.IsIsolate(value)) has = false;
            else value = Placer.Resolve(p, value, _ctx ?? new EvalContext());
            if (value == 0) has = false;
        }
        bool wasAutopilot = slot == Slot.Affinity && st.IsApplied[s] && CountsTowardCap(st.AppliedRule[s]);
        if (has && !skipCap && slot == Slot.Affinity && CountsTowardCap(rule) &&
            ((!wasAutopilot && AutopilotPlaced >= AutopilotPlacementLimit) || (wasAutopilot && AutopilotPlaced > AutopilotPlacementLimit)))
        { AutopilotCapped = true; has = false; }
        // After the cap (review H3): a refused Autopilot candidate still leaves isolated cores through the guard.
        if (slot == Slot.Affinity && !isolationOwner) ApplyCoreGuards(p, st, ref has, ref value, ref rule);
        if (!has)
        {
            if (st.Owned[s]) Revert(st, s);
            return;
        }

        bool lowerOnly = slot == Slot.CpuPriority && rule!.Source.Actions.CpuPriorityLowerOnly;
        if (st.Failed[s] && st.FailedValue[s] == value) return;
        long? lowerOriginal = null;
        if (lowerOnly && !st.Owned[s])
        {
            if (!actuator.TryRead(p.Key, slot, out long current, out var readError))
            { Fail(p, st, s, value, rule!, readError); return; }
            if (current <= value) return;
            lowerOriginal = current;
        }
        if (lowerOnly && st.Owned[s] && st.Applied[s] != value)
        {
            if (!actuator.TryRead(p.Key, slot, out long held, out var error)) { Fail(p, st, s, value, rule!, error); return; }
            if (held <= value) { st.AppliedRule[s] = rule; return; }
        }

        if (st.IsApplied[s] && st.Applied[s] == value && (st.Pending & (1 << s)) == 0)
        {
            if (slot == Slot.Affinity && wasAutopilot != CountsTowardCap(rule)) AutopilotPlaced += CountsTowardCap(rule) ? 1 : -1;
            st.AppliedRule[s] = rule;
            if (slot == Slot.CpuPriority && p.BasePriority != 0 &&
                p.BasePriority != Slots.BasePriorityOf((CpuPriorityLevel)value) && st.DriftCount < MaxDriftReapply)
            {
                if (lowerOnly && p.BasePriority < Slots.BasePriorityOf((CpuPriorityLevel)value))
                {
                    // Leave a lower current class alone; the first original remains the restore/inheritance baseline.
                    return;
                }
                st.DriftCount++;
                bool ok = actuator.TryWrite(p.Key, slot, value, out var err);
                sink.Emit(new EngineEvent(EngineEventKind.Drift, p.Key.Pid, p.Name, rule!.Name, Slots.Name(slot),
                    Slots.FormatValue(slot, value),
                    ok ? $"process changed its priority; re-applied ({st.DriftCount}/{MaxDriftReapply})" : err));
            }
            return;
        }

        if (st.Failed[s] && st.FailedValue[s] == value) return;
        if ((st.Pending & (1 << s)) != 0 && _nowMs() < st.ApplyRetry[s]) return;

        long? previousApplied = st.IsApplied[s] ? st.Applied[s] : null;
        if (!st.Owned[s])
        {
            long original = lowerOriginal ?? 0;
            if (lowerOriginal is null && !actuator.TryRead(p.Key, slot, out original, out var readErr))
            {
                Fail(p, st, s, value, rule!, readErr);
                return;
            }
            long observed = original;
            original = st.InheritedAs(InheritIndex(s), original) ?? original;
            st.Original[s] = Journal?.OriginalOf(p.Key, slot, original) ?? original;
            if (st.Original[s] != observed) previousApplied = observed;
        }

        if (Journal is not null && !Journal.BeforeApply(p.Key, slot, st.Original[s], value, previousApplied, rule!.Source.Origin, out var journalError))
        { Fail(p, st, s, value, rule!, journalError); return; }
        var result = actuator.Write(p.Key, slot, value, out var err2);
        if (result.Status == WriteStatus.Deferred)
        {
            st.Owned[s] = true; // Preserve the first original, even before the first confirmed apply.
            st.Pending |= 1 << s;
            st.ApplyRetry[s] = result.RetryAfterMs;
        }
        else if (result.Status == WriteStatus.Succeeded)
        {
            if (slot == Slot.Affinity && wasAutopilot != CountsTowardCap(rule)) AutopilotPlaced += CountsTowardCap(rule) ? 1 : -1;
            long nowFt = DateTime.UtcNow.ToFileTimeUtc();
            // Inheritance bookkeeping: the modification interval starts when the slot first leaves its original and
            // only ends with a confirmed restore; a reapply of the same value after a failed restore keeps it.
            if (!st.IsApplied[s]) { st.ModifiedSince[s] = nowFt; st.PreviousApplied[s] = value; st.ChangedAt[s] = nowFt; }
            else if (st.Applied[s] != value) { st.PreviousApplied[s] = st.Applied[s]; st.ChangedAt[s] = nowFt; }
            if (InheritIndex(s) is >= 0 and var k)
            {
                var h = st.History[k];
                long from = st.IsApplied[s] && h.Until == 0 ? h.From : nowFt;
                st.History[k] = new(from, 0, nowFt, value, st.IsApplied[s] ? st.Applied[s] : value, st.Original[s], rule!.Quiet);
            }
            st.Owned[s] = true;
            st.IsApplied[s] = true;
            st.Applied[s] = value;
            st.AppliedRule[s] = rule;
            st.Failed[s] = false;
            st.Pending &= ~(1 << s);
            // Reapply does not complete an unresolved restore. Keep its deadline and once-only report.
            if (!rule!.Quiet)
                sink.Emit(new EngineEvent(EngineEventKind.Applied, p.Key.Pid, p.Name, rule.Name, Slots.Name(slot),
                    Slots.FormatValue(slot, value), null));
        }
        else
        {
            Fail(p, st, s, value, rule!, err2);
        }
    }

    private void Fail(ProcessInfo p, ProcState st, int s, long value, CompiledRule rule, string? error)
    {
        st.Failed[s] = true;
        st.FailedValue[s] = value;
        if (rule.Quiet) return; // Counted in status (isolations, windows core) instead of one Activity line per process.
        var slot = (Slot)s;
        // A setting that does not apply to this process (GPU priority without a GPU context) is not an error worth a log line.
        if (error is not null && error.StartsWith("not applicable", StringComparison.Ordinal)) return;
        sink.Emit(new EngineEvent(EngineEventKind.Failed, p.Key.Pid, p.Name, rule.Name, Slots.Name(slot),
            Slots.FormatValue(slot, value), error));
    }

    private void Revert(ProcState st, int s, bool force = false)
    {
        long now = _nowMs();
        if (!force && now < st.RestoreRetry[s]) return;
        var slot = (Slot)s;
        bool reported = (st.RevertFailed & (1 << s)) != 0;
        var result = actuator.Write(st.Key, slot, st.Original[s], out var err);
        bool ok = result.Status == WriteStatus.Succeeded;
        if (result.Status == WriteStatus.Deferred)
        {
            st.Pending |= 1 << s;
            st.ApplyRetry[s] = 0; // A rematch may replace the pending release, without performing backend I/O.
            st.RestoreRetry[s] = Math.Max(now + RestoreRetryMs, result.RetryAfterMs);
            return;
        }
        if ((ok || !reported) && st.AppliedRule[s] is not { Quiet: true })
            sink.Emit(new EngineEvent(ok ? EngineEventKind.Reverted : EngineEventKind.Failed, st.Key.Pid, st.Name,
                st.AppliedRule[s]?.Name, Slots.Name(slot), Slots.FormatValue(slot, st.Original[s]),
                ok ? null : $"revert failed: {err}"));
        if (!ok)
        {
            st.RevertFailed |= 1 << s;
            st.Pending |= 1 << s;
            st.ApplyRetry[s] = 0;
            st.RestoreRetry[s] = now + RestoreRetryMs;
            return; // Every slot keeps ownership and its first original until confirmed restoration or exit.
        }
        if (InheritIndex(s) is >= 0 and var k && st.History[k].From != 0)
            st.History[k] = st.History[k] with { Until = DateTime.UtcNow.ToFileTimeUtc() };
        st.RevertFailed &= ~(1 << s);
        if (slot == Slot.Affinity && st.IsApplied[s] && CountsTowardCap(st.AppliedRule[s])) AutopilotPlaced--;
        st.IsApplied[s] = false;
        st.Owned[s] = false;
        st.Pending &= ~(1 << s);
        st.RestoreRetry[s] = 0;
        st.AppliedRule[s] = null;
        Journal?.Reverted(st.Key, slot);
    }

    private sealed class ProcState(ProcessKey key, string name)
    {
        public readonly ProcessKey Key = key;
        public readonly string Name = name;
        public long Seen;
        public int Version = -1;
        public int DriftCount;
        public int RevertFailed;
        public int Pending;

        // Per rule (resized when the rule set changes).
        public byte[] StaticCache = [];
        public long[] TrueSince = [];
        public long[] FalseSince = [];
        public bool[] Active = [];

        // Per slot.
        public readonly bool[] IsApplied = new bool[Slots.Count];
        public readonly bool[] Owned = new bool[Slots.Count];
        public readonly long[] ApplyRetry = new long[Slots.Count];
        public readonly long[] RestoreRetry = new long[Slots.Count];
        public readonly long[] Applied = new long[Slots.Count];
        public readonly long[] Original = new long[Slots.Count];
        /// <summary>FILETIME (UTC) when the slot left its original value; children created after it may have inherited ours.</summary>
        public readonly long[] ModifiedSince = new long[Slots.Count];
        /// <summary>FILETIME (UTC) of the last change of the applied value, and the value before it.</summary>
        public readonly long[] ChangedAt = new long[Slots.Count];
        public readonly long[] PreviousApplied = new long[Slots.Count];
        /// <summary>Inheritance from a changed parent was checked (once per process).</summary>
        public ProcessKey? Parent;
        public string? Program;
        public int ServicesVersion;
        // Indexed like RuleEngine.Inheritable, and so are the bits of the two masks.
        public readonly Inheritance[] History = new Inheritance[Inheritable.Length];
        public readonly byte[] InheritAttempts = new byte[Inheritable.Length];
        public readonly long[] InheritedValue = new long[Inheritable.Length], InheritedOriginal = new long[Inheritable.Length];
        public int InheritedMask;
        /// <summary>Settings put back this tick, for one Activity line after the rules ran.</summary>
        public int PutBack;
        public string? PutBackFrom;

        /// <summary>The real original when <paramref name="current"/> is a value this process inherited from a changed parent.</summary>
        public long? InheritedAs(int k, long current) =>
            k >= 0 && (InheritedMask & (1 << k)) != 0 && current == InheritedValue[k] ? InheritedOriginal[k] : null;
        /// <summary>The guard version at which this unowned process's mask was last read (PM-49).</summary>
        public int GuardVersion;
        public readonly CompiledRule?[] AppliedRule = new CompiledRule?[Slots.Count];
        public readonly bool[] Failed = new bool[Slots.Count];
        public readonly long[] FailedValue = new long[Slots.Count];

        public void Reset(int ruleCount, int version)
        {
            Version = version;
            DriftCount = 0;
            if (StaticCache.Length < ruleCount)
            {
                int capacity = Math.Max(16, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)ruleCount));
                Array.Resize(ref StaticCache, capacity);
                Array.Resize(ref TrueSince, capacity);
                Array.Resize(ref FalseSince, capacity);
                Array.Resize(ref Active, capacity);
            }
            Array.Clear(Failed);
        }

        public void ClearTiming(int i)
        {
            TrueSince[i] = 0;
            FalseSince[i] = 0;
            Active[i] = false;
        }
    }
}
