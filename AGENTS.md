Read E:/Development/AGENTS.md first. Linked worktrees read live repo rules from E:/Development/performance-manager/AGENTS.md.

# Corewright — Repo Rules

Windows process manager with a rule engine, Autopilot, local HTTP API, SYSTEM service, NativeAOT tray, and WebView2 dashboard.

## Reference Docs

| Topic | File |
|---|---|
| Full product, API, rule engine, Autopilot & UI spec | `docs/SPEC.md` |
| Engine restore & crash-journal design | `docs/ENGINE-RESTORE.md` |
| WFP/QoS network enforcement lifecycle | `docs/NETWORK-LIFECYCLE.md` |
| Service token & auth design | `docs/SERVICE-TOKEN-DESIGN.md` |
| Installation & release checklists | `docs/INSTALL.md`, `docs/RELEASING.md` |

## Hard Constraints & Performance Budgets (owner, 2026-11-02)

Every change is judged against very low memory and practically zero CPU. Drop or redesign features that violate these budgets:

| Process | When | CPU | Memory (private working set) |
|---|---|---|---|
| Service | idle, dashboard closed | <= 0.1% avg over 60 s; <= 1 wake/2 s | <= 30 MB (NativeAOT) |
| Service | dashboard open | <= 0.5% total CPU | <= 40 MB |
| Tray | always | 0% idle (event-driven, one-shot timers only) | <= 10 MB (NativeAOT) |
| Dashboard | window open only | suspended + polling stopped when minimized | exits completely on close |

- **No polling where an event exists; zero steady-state per-tick allocations.**
- **NativeAOT-compatible** in Core, Service, and Tray (`System.Text.Json` source gen, `LibraryImport`, no reflection/codegen, workstation non-concurrent GC + `ConserveMemory`; invariant globalization everywhere **except** Dashboard — WinForms needs keyboard-layout culture).
- **Minimal dependencies:** keep UI runtime deps to React, TanStack Virtual, and uPlot unless strongly justified.
- **Measure published binaries** over a fixed idle window before claiming a budget is met.

## Key Invariants

- **Local HTTP API only:** `127.0.0.1` only (default port `47830`), Bearer token in `endpoint.json` (never print or log tokens), reject non-loopback `Host`. **No CLI, no named pipes, no private dashboard side channel.**
- **Rule engine:** per-slot resolution (`groups` > `user` > `Autopilot`, then priority, then file order); always revert slots on release/pause/shutdown; verify `(pid, creationTime)` before every Win32 write; never touch `ProtectedProcesses.cs` or the service itself; atomic `rules.json` with `.bak`.
- **Native Windows 11 Fluent UI:** system light/dark + injected `AccentPalette`, Fluent controls, dark-mode tray menus. Rebuild `assets/corewright.ico` with `scripts/build-icon.ps1`.
- **Tests (owner, 2026-11-02):** **no unit-test project for now.** Verify by compiling and a short manual smoke run of service + API. When targeted tests are added later, prove each fails on broken code first.

## Repo Layout & Stack

- `.NET 10 SDK`, `Node 26`. Each C# project builds into its own `bin/` (shared output breaks incremental builds); `scripts/publish.ps1` assembles `artifacts/publish/`.
- `src/Corewright.Core` (pure rule model/compiler/engine, zero Win32)
- `src/Corewright.Service` (Kestrel minimal API, `NtQuerySystemInformation` sampler, Win32 actuator, Windows service host)
- `src/Corewright.Tray` (NativeAOT Win32 `Shell_NotifyIcon`, foreground reporting, dashboard launcher)
- `src/Corewright.Dashboard` (WinForms + WebView2 host)
- `ui/` (React + TypeScript + Vite -> builds into `src/Corewright.Service/wwwroot`, gitignored)

## Development & Smoke-Test Loop

- **Never touch the owner's running instance:** never use port `47830` or the default data dir in agent tests — set `Corewright__Port`, `Corewright__DataDirectory`, and `COREWRIGHT_ENDPOINT_FILE`. Never run `scripts/stop.ps1` against the owner's instance.
- **Never run elevated or install the service** (`scripts/install-service.ps1` is owner-only). Non-elevated console mode can act on processes the agent started itself (record PID, stop only that PID).
- **No load generators on the owner's PC** (contention tests belong on CI or a spare machine). Never live-smoke `isolate:N` on the owner's PC.

```powershell
# Dev loops
dotnet watch --project src/Corewright.Service              # console mode, non-elevated
npm run dev                                                # in ui/ (Vite proxy reads endpoint.json)
dotnet run --project src/Corewright.Tray                   # tray + dashboard

# Local publish bundle (does not install or publish remotely)
pwsh -File scripts/publish.ps1
```

- **Smoke check:** build, launch console service on an isolated port/data dir with a timeout, hit `/api/v1/status` and `/api/v1/processes`, stop recorded PID.

## Releases (Repo-Specific Standing Approval)

- **Standing owner approval (2026-11-02, Corewright only):** agents may auto-publish Corewright releases (tags, GitHub releases, website) without asking each time — betas freely, stable only after testing the beta it came from, with required reviews/checks passing.
- Bump `<Version>` in `Directory.Build.props`, tag `v<version>` -> `.github/workflows/release.yml` builds setup + `SHA256SUMS.txt` and publishes (pre-release for `-beta.N`).
- Update channels: Stable (`releases/latest`) and Beta (newest published). Website (`website/`, `https://corewright.renner.dev`) deploys via the manual "Website Pages" workflow.
