# Corewright — Product & Technical Specification

A Windows process manager in the spirit of Process Lasso, with a stronger rule engine and a local HTTP API for third-party integrations. A SYSTEM Windows service applies per-process CPU priority, affinity, I/O priority, GPU priority, memory priority, efficiency mode (EcoQoS), memory caps, and network controls from rules; a tray app and WebView2 dashboard manage it.

Companion documents:
- `AGENTS.md` — concise repo rules, budgets, development loop, and release policy
- `docs/ENGINE-RESTORE.md` — engine restore semantics
- `docs/NETWORK-LIFECYCLE.md` — WFP/QoS network enforcement lifecycle
- `docs/SERVICE-TOKEN-DESIGN.md` — HTTP API token design
- `docs/INSTALL.md` — installation notes
- `docs/RELEASING.md` — release checklist

---

## 1. Hard Performance Constraints (owner, 2026-11-02)

**The app itself must be high-performance: a very low memory footprint and practically zero CPU usage.** These are hard constraints, not goals. Every change is judged against them; a feature that cannot meet them is redesigned or dropped.

Working budgets (checkable targets; owner may tighten them):

| Process | When | CPU | Memory (private working set) |
|---|---|---|---|
| Service | idle, dashboard closed | <= 0.1% of total CPU averaged over 60 s; at most one wake-up per 2 s | <= 30 MB (NativeAOT publish) |
| Service | dashboard open | <= 0.5% of total CPU | <= 40 MB |
| Tray | always | 0% idle (event-driven, one-shot checks only) | <= 10 MB (NativeAOT publish) |
| Dashboard | only while window is open | suspended and polling stopped when minimized | exits completely on close |

Design rules:
- **No polling where an event exists.** Tray uses `SetWinEventHook` and WTS session notifications; its only timers are one-shot foreground recheck (3 s) and presence checks (10 min since input, stopping while idle until another foreground event). Service has one sampler tick loop: 1 s while an API client is active, 2 s otherwise. ETW process start events (future phase) replace 2 s new-process detection rather than adding to it.
- **No steady-state allocations per tick.** Reuse buffers, lists, and dictionaries; allocate only for new processes, events, and API responses. Process names and paths are read once per process lifetime.
- **Cheap rule evaluation.** Static-only rules (name, path, parent, pid, session) evaluate once per process and cache; only dynamic rules run every tick; rules whose slots are already claimed are skipped.
- **NativeAOT-compatible code** in Core, Service, and Tray: `System.Text.Json` source generation only, `LibraryImport` instead of `DllImport`, no `Expression.Compile`, no runtime codegen. Workstation non-concurrent GC with `ConserveMemory`; invariant globalization (NOT in Dashboard — WinForms needs keyboard layout culture; crashed 2026-11-02 on German PC).
- **No heavy dependencies.** Every new NuGet/npm package needs justification outweighing memory, CPU, and bundle cost. UI runtime dependencies stay minimal (React, TanStack Virtual, uPlot).
- **UI only costs while visible:** stops polling when `document.hidden`, suspends WebView2 when minimized, exits completely on close.
- **Measure before claiming a budget:** record private working set and CPU time of published binaries over a fixed idle window and state the build and numbers. `dotnet publish -p:TickProfile=true` builds a service that logs what each part of a tick costs (`TickProfile.cs`; compiled out otherwise). On a busy PC compare CPU cycles, not elapsed time.
- **The tick must not wait for a busy PC (PM-59, 2026-12-25).** Some Windows calls (`GetSystemTimes`, `SystemProcessorPerformanceInformation`) visit every logical processor, so at normal priority they queue behind other programs once per processor (330 ms median, 1.3 s at p90 per call at 100 % load on 32 processors). `Monitor.Sync` is therefore only taken through `Monitor.Enter()` (`SyncScope`), which raises the thread's priority exactly while the lock is held; work outside the lock and the timed wait between ticks stay at normal priority (its lateness feeds the responsiveness meter). `GetIfTable2` waits whatever the priority, so it runs on a pool thread and a later tick takes the result.
- **Short-lived objects are capped:** `System.GC.Gen0MaxBudget` = 2 MB in the service. Without it the GC sizes generation 0 by the L3 cache and an open dashboard took 58–72 MB. A one-shot trim runs 65 s after the start and after a client session. The tray's `/session/foreground` reports do not count as a client: they only wake the tick.

---

## 2. Game Mode & CPU Topology (owner, 2026-11-02)

- **Game detection** is a built-in system signal (`isGame` rule field; `game.active`, `game.name`, `game.pid` facts). Signals evaluated cheapest-first only on foreground change: user game list; Windows game list (`HKCU\System\GameConfigStore\Children`, `MatchedExeFullPath`); launcher library paths (Steam `steamapps\common`, Epic, GOG, `XboxGames`); full-screen/borderless foreground window (`SHQueryUserNotificationState`, window rect == monitor rect).
- **CCD awareness:** CCDs come from L3 cache groups (`GetLogicalProcessorInformationEx`, `RelationCache` level 3); larger L3 marks the V-Cache CCD on X3D parts. Affinity tokens: `ccd0`, `ccd1`, `vcache-ccd`, `frequency-ccd`, `game-ccd`, `non-game-ccd`.
- **Strongest cores (Ryzen Master parity):** rank logical processors by CPPC "Maximum performance percentage" in Kernel-Processor-Power event 55 (read once at start; confirmed on owner's Ryzen 9 9950X3D2: values 131–135; tied cores shown as tied), with hybrid `EfficiencyClass` as fallback. Affinity tokens: `best-cores:<n>`, `best-ccd`.

---

## 3. Integration HTTP API (owner, 2026-11-02)

**Local HTTP API only — no CLI, no named pipes.** Kestrel listens on `127.0.0.1` only (default port `47830`, `appsettings.json`). Every `/api` call requires `Authorization: Bearer <token>`; service generates a fresh token each start and writes token + URL to `endpoint.json` in its data directory (console mode: `%LOCALAPPDATA%\Corewright`, service mode: `%ProgramData%\Corewright`). Non-loopback `Host` headers are rejected (DNS rebinding protection). The dashboard uses the exact same API as third-party connectors — never add a private side channel. Never print or log the token.

### Endpoints (`/api/v1/...`)

- `status` (includes Autopilot mode, placed count, cap state, `isolations`, `windowsCore.byStall`, `responsiveness`)
- `system` (with 5-minute history and responsiveness, PM-51)
- `processes`, `processes?include=net`, `processes/{pid}` (full detail group: command line, user, start time, current settings; handle reads for that process only, PM-53), `processes/{pid}/explain` (built-in core guards list a slot only when they actually wrote it, PM-54)
- `rules` (GET/PUT — PUT validates and rejects on any error), `rules/validate`
- `settings` (GET/PUT — validates numeric fields individually, compiles resulting rules, returns placement warnings; saves automatically Windows Settings style)
- `engine/pause`, `engine/resume`, `app/shutdown` (console mode only; refused for installed service)
- `facts`, `facts/{key}` (connectors push context e.g. `obs.recording=true`; rules read via `fact` field; `game.*` and `system.*` are service-owned and overwritten every tick)
- `session/foreground` (tray reports foreground process + optional `sessionId` and `present`; caller identity verified via TCP ownership)
- `events?after=<seq>`
- `api-calls` (last 100 PUT/POST/DELETE calls and every 401/421 rejection, newest first, with calling process from TCP owner table; reads and tray foreground reports excluded; bodies and tokens never stored)
- `autopilot/preview`, `autopilot/placements`, `autopilot/background`, `autopilot/actions` (PM-56, owner 2026-11-15: every slot an Autopilot rule holds including core guards, with from, to, since, and learned reason)
- `usage?from=&to=&program=&limit=` (GET) and `DELETE /api/v1/usage` (PM-45)
- `devices`, `devices?history=disk:1` (comma-separated IDs or `*`, `includeHidden=true`)

### Process Groups (PM-39, owner decision 2026-11-02: generic, non-tool-specific)

- `PUT/GET/DELETE /api/v1/groups/{id}`, `GET /api/v1/groups`: register exact process trees (`roots: [{pid, creationTime}]`, FILETIME UTC ticks, `includeDescendants`, `ttlSeconds` 5–3600 renewed by PUT) and optional `actions` in rule actions schema.
- Affinity also supports `exclusive:N` (N whole cores reserved for the group, strongest first outside game CCD and isolated cores, fixed for its life, never used by Autopilot placements).
- `freezeAutopilot` freezes Autopilot while the group lives (fact `autopilot.frozen`).
- Compiles to rule `group-<id>` at priority 100; grouped processes are left alone by Autopilot and user rules unless naming `group`/`groupId`. PUT applies synchronously.
- Stable `error` codes: `root-not-found` (404), `placement-unavailable` (409), `engine-paused` / `cannot-control` / `pending` / `stopping` (503; group not kept; `pending` = requested network setting waiting for earlier cleanup), `invalid` (400), `unknown-group` (404). No tool-specific vocabulary in this API.

---

## 4. Usage History (PM-45, owner 2026-11-05)

- `UsageHistory` sums per program identity and UTC hour the exact CPU-time and I/O deltas the sampler already reads (`ProcessInfo.CpuDelta`/`IoDelta`, `GetSystemTimes` available/busy deltas), plus private-memory MB*s and peak. Zero extra syscalls, zero steady-state allocations (accumulator cached on process, re-looked-up per hour).
- Ticks with gaps > 30 s (sleep) are excluded from measured time.
- Finished hours append idempotently to `usage\yyyy-MM-dd.jsonl` (already-present hour skipped; torn tail starts on fresh line).
- `usage\current.json` holds unfinished hour (unfiltered) plus unwritten finished hours (bounded to 72, retained if disk write fails); saved every 5 minutes, on hour rollover, and at shutdown; resumes cleanly on restart.
- Folder cap: `settings.usage.maxStorageMb` (default 64, range 8–1024; PUT without `usage` preserves stored value) — prunes oldest days first, then oldest hours of last day.
- Queries stream files outside `Monitor.Sync`, returning per-program sums and hourly points. Programs below 1 CPU-s, 16 MB I/O, and 64 MB avg memory in an hour fold into "Everything else" (with interrupts and unsampled short processes). UI: History page.

---

## 5. Windows Services (PM-46, owner 2026-11-05)

- `IdentityProbe.Services` maintains one `EnumServicesStatusEx` snapshot (active Win32 + per-user services), throttled to <= 1/s; snapshots only answer for processes created before them (PID reuse safety). Consulted only for `ServiceCandidate` processes (`svchost.exe` or parent `services.exe`).
- `ServiceTracker` (before classifier) retries service-less candidates across up to 5 fresh snapshots, re-runs identity on list change, and refreshes candidates when a new snapshot arrives (no polling). `ServicesVersion` changes reset the engine's static cache.
- `ProcessInfo.Services` (key + display name, sorted by key, per-user `_<LUID>` suffix stripped) updates with `Program`. Static rule field `service` matches any hosted service by key or display name (`ne` = none matches). `/processes` rows expose `services`.
- Quick rules on service processes use id `quick~svc~<first service lowercased, non-ASCII/special UTF-16 as _xxxx>` (lossless, disjoint from exe quick ids) with `service eq <name>` at priority 61 (beats exe quick rule at 60).
- Network slots are per-exe in Windows (WFP/QoS), so service quick menus omit them. Priorities affect all services in a shared host (UI discloses this). Splitting a service (`sc config <svc> type= own`) is a persistent system change requiring owner decision.

---

## 6. Controlled Resources & Devices

### Devices Endpoint (`/api/v1/devices`)

- Returns `inventoryAt` (Unix ms), `sampling`, and `devices` (disks, GPUs, network interfaces). `?history=disk:1` (or comma-separated / `*`) returns up to 300 active-client samples (`time`, `primary`: disk read B/s / GPU % / net recv B/s, `secondary`: disk write / net send B/s; nulls for missing; resets after inactivity).
- IDs: physical disk index, GPU full LUID + physical index, network interface LUID (may change across reboot/replacement). Loopback/filter/pseudo interfaces hidden unless `includeHidden=true`; ordinary virtual adapters visible and labelled.
- `CM_Register_Notification` watches disk, volume, display-adapter, and network-interface classes to dirty inventory without polling. Enumerated lazily while an API client is active (failed retries bounded to 1/min). One event-signaled background worker owns disk/GPU enumeration, handles, and PDH (at most one outstanding pass; API requests never block on probing; handles close after 60 s idle; shutdown never waits on a stalled driver). `GetIfTable2` reconciles dirty network inventory.
- Storage health queried <= 1/min while active; missing fields = unavailable (no SATA vendor SMART). NVMe counters are lossless decimal strings (data units = 512,000 bytes). Each physical GPU in an LDA chain gets its own `LUID:physical` ID, PDH readings, and indexed D3DKMT requests (DXGI aggregate capacities omitted for linked physical rows). GPU power is % of limit; engine clock is node 0; ambiguous zero sensors report unavailable.

### Process Resource Slots

| Slot | Mechanism | Notes |
|---|---|---|
| `cpuPriority` | `SetPriorityClass` | Realtime requires rule `allowRealtime`. Re-asserted up to 3 times on drift, then left alone with drift event. |
| `affinity` | `SetProcessAffinityMask` | `all`, `p-cores`, `e-cores` (CPU Sets `EfficiencyClass`), `ccd*`, `vcache-ccd`, `frequency-ccd`, `game-ccd`, `non-game-ccd`, `best-cores:<n>`, `best-ccd`, `isolate:<n>`, `exclusive:<n>` (groups), or explicit list (`0-7,16`). Processor group 0 only (<= 64 logical processors); CPU Sets are the next step. |
| `ioPriority` | `NtSetInformationProcess(ProcessIoPriority)` | `veryLow`, `low`, `normal`, `high`. |
| `gpuPriority` | `D3DKMTSetProcessSchedulingPriorityClass` (gdi32) | Driver/HAGS-dependent. Realtime requires `allowRealtime`. |
| `memoryPriority` | `SetProcessInformation(ProcessMemoryPriority)` | `veryLow` to `normal`. |
| `efficiencyMode` | `SetProcessInformation(ProcessPowerThrottling)` | EcoQoS on/off; restore returns control to Windows. |
| `memoryLimitMb` | Job object `JOB_OBJECT_LIMIT_PROCESS_MEMORY` | **Hard** commit cap (allocations above cap fail; child processes join job). Processes cannot leave jobs; revert removes limit and keeps empty job. Scoped job names + non-inheritable query-only keeper allow crash journal recovery. |
| `workingSetLimitMb` | `SetProcessWorkingSetSizeEx` (`QUOTA_LIMITS_HARDWS_MAX_ENABLE`) | Soft physical-RAM cap (pages out instead of failing allocations). |
| `networkBlocked` | Dynamic WFP session (ALE connect & receive/accept IPv4/IPv6) | Blocks by exe path; existing connections may survive; filters disappear on stop/crash. |
| `uploadLimitMbps` | WMI COM `MSFT_NetQosPolicySettingData` (`ActiveStore`) | Upload only; 0 = none. Combined throttle/DSCP policy per exe path. |
| `networkPriority` | Same `ActiveStore` policy (`DSCPAction`) | DSCP 0–63 (router support required). Original = no Corewright policy. |

- **Network enforcement** requires admin rights. Claims are per process identity; Windows applies per exe path (any block, lowest nonzero upload cap, highest DSCP). Last claim release removes policy/filter. Startup cleans leftover `Corewright-*` `ActiveStore` policies after a crash without touching other policies. Download shaping requires a kernel driver and is out of scope without owner decision.
- **Per-process network traffic (`netSend`/`netReceive` B/s):** requested via `/processes?include=net`. Direct kernel-network ETW runs only for network clients (60 s grace) OR enabled compiled `netMBps` conditions (demand cached at compile time). Missing data disables the entire dependent rule (including negated conditions) and Explain reports why. Aggregates into preallocated PID dictionary with zero per-event allocations.

---

## 7. Rule Engine Invariants

- A rule has `when` (condition tree: `group` with `and`/`or`/`negate` + `cond` leaves `field op value`; empty group matches all) and `actions` (one value per slot).
- **Per-slot resolution:** ordered by origin (`groups` > `user` > `Autopilot`), then `priority` (higher first), then file order. User ids beginning `autopilot-` or `group-` are rejected. Each slot goes to the highest matching rule setting it; different rules can own different slots of one process.
- **Revert:** on first write to a slot, read and retain the original value; when no rule claims the slot, restore the original. Pausing, rule edits, and shutdown revert all engine changes.
- Unchanged rule id/content hashes retain timing and static caches across rebuilds via stable indices.
- `sustainSeconds` and `releaseSeconds` prevent flapping.
- **Process identity** is `(pid, creationTime)`; every Win32 handle verifies creation time before writing (prevents PID reuse errors).
- Failed writes (access denied / protected process) are reported once and not retried until rules change or process restarts.
- **Inheritance (v4):** Windows copies CPU priority (idle and below normal), affinity, I/O priority and memory priority to every new child (tested 2026-12-25; efficiency mode and GPU priority are not copied). Only what a rule lowered (or cores it changed) is given back; a raised value may be handed on. All four are corrected before capturing originals (including first-tick claims) by walking live ancestors, carried provenance, and bounded 30 s tombstones of exited parents; failed put-backs retry 4 ticks then report exhaustion. Bounded write-ahead applied-changes journal restores originals after a crash only if creation time and applied value still match. Shutdown always attempts affinity/priority restore despite backoff.
- **Foreground data:** optional `sessionId` and `present` (default true); reporter verified via TCP owner table and creation times checked against sampler. `EvalContext.ForegroundKnown` requires live reporter, live foreground, and presence. `sessionPresent` matches that session + session 0. Unknown/locked/idle sessions stop learning and immediately release foreground-dependent Autopilot rules (even during freeze). Recent-foreground clock counts present time only; background rules require age > 15 s.
- **Protected processes (`ProtectedProcesses.cs`):** never touch pid 0/4, `csrss`, `smss`, `wininit`, `winlogon`, `services`, `lsass`, `LsaIso`, `Registry`, `Memory Compression`, `Secure System`, `dwm`, `fontdrvhost`, or the service itself.
- **`rules.json`:** user data — atomic write, previous kept as `rules.json.bak`, unreadable file never overwritten.
- **Quick rules:** process context menu writes "always" settings to `quick-<name>` at priority 60 (above imports and examples).
- **Isolation (`isolate:N`, PM-49, owner 2026-11-12):** reserves N threads of dedicated whole cores per rule while claimed (`AffinityPlacer.PickIsolated`: strongest CPPC first, single CCD when possible — game CCD only for games, otherwise non-game CCDs first — P-cores only on hybrid, never physical core 0, outside other isolations and group cores, leaving >= 2 cores free; refused if physical-core boundaries unknown; odd N reserves idle SMT sibling too; `N <= logical - 2 * smtWidth`; `< 64` logical CPUs only). Every other non-protected ungrouped process loses reserved cores (rule mask narrowed; empty -> all free cores; unclaimed -> built-in `isolation-guard`, journaled without per-process Activity spam). Guards never widen and refresh only on `_guardVersion` changes. Refusing owners drop reservation for that process only. Verify offline with a fake actuator or spare machine — never live-smoke on owner's PC.
- **Keep core 0 for Windows (PM-49):** `autopilot.keepCoreZeroFree` (default off). Built-in `autopilot-windows-core` removes physical core 0 from non-protected processes (excluding `WindowsShell` in `ProcessInfo.cs` and user/group-placed processes; doesn't count toward placement limit). Trigger (`autopilot.keepCoreZeroTrigger`, PM-51): `always` (default) or `stall` (active while stalled with queue or DPC/ISR share >= 0.3, holding 5 min after last such tick; PUT without field keeps stored value; `/status` `windowsCore.byStall`).
- **Responsiveness & stalls (PM-51, owner 2026-11-13):** `ResponsivenessMeter` adds zero threads/timers/wake-ups; uses tick wake delay (unbiased interrupt time; sleep/standby resets clock; > 30 s backstop ignored), ready threads/logical CPU (`SystemProcessInformation`), busiest-CPU DPC+ISR share (`SystemProcessorPerformanceInformation`, sampled every tick), and hard faults/s (only at >= 90% memory in use). Linear 0..1 stall shares (delay 50->500 ms, queue 1->3/CPU, DPC/ISR 30->80%, faults 200->2000/s); `score = 100 - worstShare`; cause = largest named signal >= 0.3 (`interrupts`/`cpu`/`memory`), else `scheduling`. Stall starts at score < 50 for 1.5 s or single wake >= 1 s late; ends after 5 s at >= 70. Logs start/end to Activity; exposes `system.responsiveness`, `system.stall`, `system.stallCause`.

---

## 8. Autopilot (owner, 2026-11-02)

- Generates ordinary rules in its reserved origin tier; never calls actuator directly. User rules beat it per slot; groups beat both.
- **Modes: Off / Observe / On.** New installs start in **Observe** (learns & evaluates proposals for `/autopilot/preview` without applying; user/group rules work normally). Settings v5 migrates old enabled/disabled once with backup.
- **Authoritative game tree:** live game roots + descendants drive `isGame`, `game.active`, `game.name`, `game.pid`, and CCD protection. Always-games count even with Autopilot off; Never-games wins. Detection continues during group freeze. Game evidence invalidates on settings/foreground changes (including 3 s tray recheck). Library matches require a graphics module (D3D9/10/11/12, DXGI, Vulkan, OpenGL); fullscreen graphics or denied module read is weak evidence requiring 10 s. A maximized window with a caption is never full screen, even where it covers the monitor (hidden taskbar, second monitor without one). Modules are read only for a library path or a full-screen window, not on every window switch.
- **Game placement:** `auto` chooses V-Cache CCD on single-V-Cache parts, else fastest CCD, falling back to valid CCD (ultimately CCD 0). Invalid explicit placement keeps priority active and returns settings warning.
- **Foreground-dependent & build rules:** background, gaming-background, and balance rules require `sessionPresent` and release immediately on absence/foreground/launcher/critical/game transitions (bypassing hysteresis and freeze). Build tools get CPU + I/O priority only (never EcoQoS, no affinity outside games); during a game, `autopilot-game-builds` moves every listed build tool (launchers included, no load/age threshold, exempt from placement cap) to `non-game-ccd` (owner, 2026-11-08).
- **Launchers (`isLauncher`):** editable known list, live children for Node/`dotnet.exe`/Java/Gradle, child started within 10 min, or learned launch rate. Placement and balancing skip launchers.
- **Identity keys:** exe path + resolved host target/project/cwd with version segments normalized (4 retry attempts; unknown/inline shell hosts stay observing). Shared `svchost` enumerates hosted services once; any critical service protects host. App roots stop at launchers; same identity / uncertain ancestry protected as foreground-related; unmapped `ApplicationFrameHost` conservatively protects packaged apps.
- **Background stats v4:** retains v3 file, migrates load bands (including 1.25 cores), persists decay time and ages downtime. Foreground time counts only what was really in front (`IsInFront`); a process with a lost parent is protected as if it were (`IsForegroundApp`) but does not teach that. Placement requires avg >= 0.1 core or p95 >= 0.5. Single generic learned rule reads `backgroundVerdict`.
- **Affinity tokens:** `auto-background` = all cores minus strongest `KeepBestCoresFree` physical cores while foreground/game busy, active game CCD, and exclusive group cores (same loose mask for all placed programs; empty/full = no placement). `auto-game` = game CCD. `non-game-ccd` = full non-game pool (declines if overlapping exclusive reservations).
- **Thresholds & caps:** gaming-background requires age > 15 s and >= 0.5 core sustained 5 s (release 15 s). Balance defaults to >= 0.7 core sustained 2 s when total CPU >= 60% or foreground >= 0.5 core (release 30 s); `cpuPriorityLowerOnly` never raises priority. Placement cap defaults to 40 (`autopilotPlaced`/`autopilotCapped`).
- **Applied journal:** bounded (8,192 slots, 8 MB, compacted on changes), flushed before writes, completed on restore/exit; pending intents preserve last confirmed applied value; corrupt/unwritable journals decline new changes. Network slots keep separate machine-wide journal.

---

## 9. Monitoring Cost, UI, Autostart & Process Lasso Import

- **Monitoring cost:** `NtQuerySystemInformation` values cost zero extra. Handle-requiring per-process columns (affinity, priorities, command line, user, GDI objects) read only for active `/processes?include=` columns, <= every 3 s outside engine lock, cache dropped 30 s after last request. GPU PDH runs only while client active (closed 60 s after dashboard closes); network totals and per-logical-CPU load (PM-51) run every tick. Network totals read only the physical interfaces (`GetIfEntry2`) while no client is active, and the whole table (`GetIfTable2`, off the tick) while one is and once a minute. Every rule-modifiable setting is always shown as a process column; all Task Manager columns available in chooser.
- **Autostart:** "Start Corewright when I sign in" writes `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` `Corewright` = quoted tray path from dashboard (user context) and installer.
- **Native Windows 11 Fluent look (owner, 2026-11-02):**
  - Dashboard: system light/dark (`prefers-color-scheme`), injected `AccentPalette` (dark: Light 2, light: Dark 1), Windows 11 base colors + matching title bar (`DWMWA_USE_IMMERSIVE_DARK_MODE`, `DWMWA_CAPTION_COLOR`), Segoe UI Variable, Segoe Fluent Icons, WinUI-style controls (NavigationView, ToggleSwitch, MenuFlyout, ContentDialog). Logo is the only brand color.
  - Tray: Common Controls v6 manifest, PerMonitorV2, dark-mode-following menus (`SetPreferredAppMode`), real icon at system small-icon size.
  - Icons: `assets/corewright.ico` (16–256 px; 16, 20, 24, 32 and 48 px are drawn on the pixel grid in `corewright-mark-<size>.svg`), rebuilt with its copies via `scripts/build-icon.ps1`, then `scripts/build-installer-art.py`. Logo master: `assets/corewright-mark.svg` ("C-frame", owner pick 2026-11-02; redrawn on an indigo plate 2026-12-25, because the bare ring vanished on light taskbars).
- **Process Lasso import (owner, 2026-11-02):** Rules -> Import previews/imports `prolasso.ini` (`C:\ProgramData\ProcessLasso\config` or chosen file) in one click (`lasso-...`, priority 30 exact / 25 wildcard; re-import replaces prior import and keeps user rules; supports `MatchOnCommandLine` via on-demand `commandLine` field never stored; unsupported Lasso features listed as notes, never dropped silently).

---

## 10. Open Items

- ETW (`Microsoft-Windows-Kernel-Process`) for instant process start detection (direct consumption without TraceEvent to stay NativeAOT-friendly).
- CPU Sets for affinity on hybrid CPUs and machines with > 64 logical processors.
- Network elevated acceptance: WFP/QoS/ETW behavior, crash cleanup, and active ETW idle cost. Download shaping needs owner decision on kernel driver.
- Per-process GPU usage as a rule field (`D3DKMTQueryStatistics`, not PDH).
- Token file ACL in service mode: currently inherits default `ProgramData` read access for all local users; tighten to per-user tokens before public release.
- Formal trademark search on **Corewright** before public release.
