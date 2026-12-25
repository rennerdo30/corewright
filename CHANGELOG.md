# Changelog

Release notes for every Corewright version, newest first. The release workflow publishes the section of a version
as its GitHub release notes.

## 0.1.0-beta.22

### Improved

- **New icon.** The Corewright mark now sits on an indigo plate with a white ring, so it stands out on light and dark
  taskbars, and every small size is drawn separately and stays sharp.
- **Half the work while you just use your PC.** Every window switch put the service into the mode it uses for an open
  dashboard. It no longer does: with a switch every 8 seconds the service uses half the CPU time and a third less
  memory.
- **Less memory with the dashboard open.** The service stays below 40 MB on every page; Processes and Autopilot used to
  reach 72 MB. It also releases what it no longer needs about a minute after it starts.
- **Steadier on a busy PC.** Two Windows calls Corewright makes all the time had to wait for every processor in turn,
  up to a second each at full load, before it could apply or release a setting. They no longer wait.

### Fixed

- **Low disk and memory priority no longer sticks to other programs.** Windows hands these settings from a program to
  everything it starts. Corewright put back CPU priority and cores for such programs, but not these two, so a program
  started by a compiler could stay at low disk priority until it was closed, even with Autopilot off.
- **Maximized windows are no longer mistaken for games** when the taskbar hides itself, or on a second monitor without a
  taskbar.
- **Autopilot no longer learns that a program is always in front** only because the program that started it has exited.

## 0.1.0-beta.21

### Improved

- **Much faster dashboard startup.** The Corewright window is now a pure Win32 NativeAOT executable (no .NET CLR,
  WinForms or GDI+ startup overhead, and no .NET 10 Desktop Runtime requirement). The window appears in ~30–90 ms
  and boots WebView2 with lean browser options in parallel with prefetching live status, system metrics, CPU topology
  and device data so the Overview paints immediately with no `Loading…` flash.
- **No UI-thread stalls for app names and icons.** Process icon extraction and friendly app descriptions now run
  entirely off the UI thread (with batched description requests and a persistent disk cache) so reopening the window
  never re-scans executable headers on disk.
- **Lighter, faster UI rendering.** Secondary pages are code-split on demand (cutting the initial JS bundle in half),
  Overview and Devices sparklines use a lightweight shared-observer Canvas renderer instead of heavy per-card chart
  instances, tab switches hydrate immediately from a shared in-memory cache, and hot-path allocations in Processes
  and the CPU map are eliminated.
- **Lower service idle memory and API overhead.** `GET /api/v1/system` supports incremental `?since=<ms>` history
  deltas (~95% smaller steady-state polls), API authentication and process include parsing avoid per-request heap
  allocations, and the service performs a one-shot compacting memory trim after dashboard sessions close.

## 0.1.0-beta.20

### New

- **Autopilot actions.** The Autopilot page's "Where things run" tab is now **Autopilot actions** and lists everything
  Autopilot does right now, not only which cores it gave a program. One block per Autopilot part (game, voice and
  streaming, out of the game's way, builds, compilers, held back for hogging the CPU, learned background programs,
  kept off core 0) shows how many processes it changes and what it changes for all of them; each row shows the
  process, its CPU use, what changed from what to what, why, and for how long. Busiest processes come first.
- **API:** `GET /api/v1/autopilot/actions` returns every setting Autopilot holds on every process: the setting, its
  original and current value, since when, and the reason for learned and balanced programs.

## 0.1.0-beta.19

### New

- **More process details.** The details panel shows the full command line (arguments first, with a copy button;
  long ones fold to four lines), when the process started, its parent (click to open it), the user and whether it
  runs as administrator, CPU time, peak memory, total disk reads and writes, and live CPU, memory, disk and GPU.
  One **Settings** list shows the process's current priority, cores, I/O, GPU and memory priority and efficiency
  mode, and marks every value a rule set, in that rule's colour.
- **API:** `GET /api/v1/processes/{pid}` returns one process with every detail.

### Fixed

- The details panel no longer says "Nothing applied" while listing "Isolation: kept off isolated cores — sets
  affinity", or "owned by a higher rule ()" with an empty list. The isolation and core-0 guards now count as applied
  only when they actually changed the process.

## 0.1.0-beta.18

### New

- **Responsiveness.** The Overview shows how responsive the PC is, from 100 % (programs get a processor without
  delay) down to 0 %, with a 5-minute chart and the reason when it drops: too many threads waiting for a processor,
  drivers keeping a processor busy with interrupts, paging with little free memory, or threads simply waking up late.
  Corewright measures this from what it already reads every tick, so it costs nothing extra.
- **Stall detection.** When responsiveness stays below 50 % for a moment, Corewright records a stall in Activity with
  its cause and length. Rules can react to it through the facts `system.stall`, `system.stallCause` and
  `system.responsiveness`.
- **Keep Windows responsive only when needed.** Autopilot's "Keep Windows responsive" has a new **When** setting:
  Always, as before, or **When the system stalls**: core 0 is then kept for Windows only after a stall caused by a
  crowded processor queue or driver interrupts, until 5 minutes after the last one.

## 0.1.0-beta.17

### New

- **Isolated cores.** A rule (or right-click → CPU cores → "Isolated: N threads of its own") can give a program a
  number of threads to itself. You choose how many; Corewright chooses which, based on the CPU. It takes the
  strongest whole cores, keeps them inside one CCD so the program's threads share their cache, and uses performance
  cores only on Intel hybrid CPUs. It never takes core 0, and it uses the game's CCD only when the program is the game.
  Every other process Corewright can reach moves off those cores while the program runs, and moves back when it
  exits. An odd count leaves the second thread of the last core idle, so nothing shares that core. The rule editor
  shows the live pick and how many processes were moved off. Windows itself, interrupts and protected processes can
  still use the cores.
- **Keep Windows responsive** (Autopilot, off by default). While Autopilot is on, every program moves off core 0,
  where Windows handles most interrupts, input and the desktop, games included. The desktop shell, input, audio,
  Task Manager and Windows' protected processes stay. Your own rules that set CPU cores win. The CPU map marks the
  core.

### Fixed

- The game and builds-while-gaming placements no longer count against Autopilot's placement limit in Explain and
  the Observe preview, matching what Autopilot actually does.

## 0.1.0-beta.14

### Fixed

- **Every process has an icon.** Programs without an icon of their own (`svchost.exe` and most services) showed a
  broken image in the details panel and nothing in the list; they now get Windows' default program icon, as in
  Explorer and Task Manager. Processes without a file (System, Registry) show a neutral app symbol.
- Long names in the details panel end with "…" instead of running under the close button; the full name is shown on
  hover.

## 0.1.0-beta.13

### New

- **Windows services in the process list.** Every `svchost.exe` now shows the service it runs, like
  "Service Host: Windows Update", and other service programs list their services too (Print Spooler, ...). The
  search box finds processes by service name or display name, the details panel lists the services, and a new
  Services column is available in the column chooser. Per-user services (Clipboard, Connected Devices, ...) are named
  without the code Windows adds at every sign-in.
- **Settings for one service.** Right-click a service host and pick a priority: the setting is saved for that
  service, not for every `svchost.exe`. "Create a rule" does the same, and rules have a new condition field,
  "Windows service" (name or display name). Most services have a process of their own, so the setting reaches only
  that service; where Windows still runs several services in one process, the menu and the details panel say so,
  because Windows sets priorities per process. Network settings work per program file in Windows, so they are not
  offered per service (they would reach every `svchost.exe`). A service setting beats an older setting for every
  `svchost.exe`.
- Faster start: one list of running services now serves every service process, instead of one query per svchost.

## 0.1.0-beta.12

### New

- **History page: which programs use your PC over hours and days.** For every program: its CPU time, its share of all
  the CPU time your processors had, its share of what your PC actually did, average cores, how long it ran, disk
  activity and average and peak memory. Pick Today, 24 hours, 7 days, 30 days or everything; click a program to see
  its hours next to the whole PC's in the chart. A virus scanner that keeps a core busy all day now stands out.
- **The history has a size limit** (64 MB by default, about half a year of hours on a typical PC; 8 MB to 1 GB). When it is full,
  the oldest hours are deleted first. Recording can be turned off, and the history cleared, on the same page.
- Recording reuses the measurements Corewright already takes every two seconds; it adds no system calls and no work
  per tick beyond adding up numbers. The current hour is saved every five minutes and at shutdown.
- API: `GET /api/v1/usage` and `DELETE /api/v1/usage`; settings gain `usage.enabled` and `usage.maxStorageMb`.

## 0.1.0-beta.11

- Game mode: remote desktop and virtual machine viewers are never games; graphics API labels corrected.

## 0.1.0-beta.10

Autopilot, version 3. Three independent reviews found that automatic core placement could slow builds and leave
programs confined; this release rebuilds it to be careful first.

### New

- **Autopilot has three modes: Off, Observe and On.** Observe shows what Autopilot would change, and why, without
  touching any process. New installations start in Observe; an Autopilot you had turned on stays on.
- **A limit on how many processes Autopilot places at once** (40 by default). Status shows how many are placed.
- **Crash recovery:** Corewright records what it changes before it changes it. If the service ever stops
  unexpectedly, the next start puts the affected programs back.

### Changed

- **Builds keep all their CPU cores.** Compilers and build tools only get lower CPU and disk priority, so builds no
  longer start on two threads.
- **Background placement is simpler:** a placed program may use every core except your strongest few (only while
  you are actively using something) and except the game's CCD while a game runs. No more per-program core packing.
- **Programs that start other programs** (terminals, editors, AI agents, build tools, launchers) are never placed
  by any Autopilot rule, so the programs they start are never confined.
- **No information, no placement:** when the tray is not running, the PC is locked or you have been away for 10
  minutes, Autopilot stops placing and stops learning until you are back.
- **Balancing** acts only when the PC is actually busy, measures load per core, and never raises a priority.
- **While gaming**, busy background work moves to the other CCD as a whole, only after it is 15 s old and busy for 5 s.
- **Several games can run at once**; game mode ends when the last one closes. Game launchers (Steam, Battle.net, EA,
  Epic, …) are no longer detected as games.
- **Your rules always beat Autopilot**, whatever their priority. Rule ids starting with `autopilot-` or `group-` are
  reserved.
- **Learning is more precise:** scripts, projects and Windows services are told apart, statistics keep their peaks
  and age while the PC is off, and programs not seen for 30 days are forgotten.
- Explain says when pause, a group, a freeze or the placement limit decides, and why a program counts as background.

### Fixed

- Programs started through a shell by a placed program, or by a parent that already exited, are put back too.
- A balancing threshold you had changed is converted to the new per-core setting instead of being reset.

### For integrations

- `/api/v1/settings`: `autopilot.mode` (`off`, `observe`, `on`) replaces `enabled` (still read, written as
  `mode == on`); `balance.cpuCores` replaces `balance.cpuPercent`. `/api/v1/status` adds `autopilotMode`,
  `autopilotPlaced`, `autopilotCapped` and `journalProblem`. New: `GET /api/v1/autopilot/preview`.

## 0.1.0-beta.9

### Fixed

- **Updates failed for standard users who approve the administrator prompt with another account.** The setup runs
  as that administrator and could not close the Corewright window, so it stopped. The window now lets administrators
  close it for an update. Because the window that is open during an update comes from your installed version, the
  first update to beta 9 may still fail: close Corewright (tray icon → Exit Corewright), then run the beta 9 setup from
  the website once.
- **Update errors showed the wrong line** of the setup log ("does not match the interactive session user"). The setup
  wrote its error lines over the start of its log; it now appends them, and the update message shows the actual error.

## 0.1.0-beta.8

### Fixed

- **Corewright did not reopen after an update when another account approved the administrator prompt** (a standard
  user with an administrator's password). Corewright Updater now reopens Corewright as the signed-in user. This works
  from the next update after installing beta 8.
- **The window said "The Corewright service is not running" right after an update** and told you to use start.bat,
  which only exists in a development copy. It now waits up to a minute for the service, and if it really is not
  running it explains how to start or repair the installed service and shows the last update error.

## 0.1.0-beta.7

### Fixed

- **The Corewright window crashed when the keyboard layout changed** ("Argument_CultureNotSupportedInInvariantMode,
  1031" with a German layout). The window now knows every Windows language.

### Changed

- **Processes:** the summary line above the list reads as one even sentence; only the numbers stand out.

## 0.1.0-beta.6

### New

- **Integrations → Recent API calls:** the last 100 calls that changed something (facts, rules, settings, groups)
  and every rejected call, with the program that made it, its result and how long it took. Reads are not listed.
  Also available as `GET /api/v1/api-calls`.

## 0.1.0-beta.5

### Fixed

- **In-app updates failed with "Corewright files are still in use"** and left Corewright closed. Corewright Updater
  ran from the install folder, and the setup refused to replace its files. The setup now moves the running updater
  aside. Updating from beta 3 or 4 works with this setup.

### Changed

- **Devices uses the width better:** processor and memory sit side by side, values no longer wrap into several
  lines, and volumes without a drive letter are counted instead of listed as long volume paths.

## 0.1.0-beta.4

### Fixed

- **Background placement no longer confines programs that start other programs**, such as AI agent hosts,
  terminals, editors and launchers. Their work runs in the programs they start, and those inherited the
  confinement for their first second, so short commands ran on two threads. Learned → "Left alone: starts other
  programs".

## 0.1.0-beta.3

### New

- **Devices shows the processor and memory:** CCDs with L3 cache and V-Cache, how busy each CCD is, the fastest
  cores; memory in use and free, and every installed module with slot, size, type and speed. A hint appears when a
  memory kit runs below its rated speed (EXPO or XMP off in the BIOS).
- **Overview cards open their section on Devices** when you click the card title.

### Changed

- **Updates ask for administrator rights as "Corewright Updater"** instead of Windows PowerShell, and **Corewright
  reopens after an update** instead of staying closed.
- **Devices comes after Processes** in the navigation.
- **A failed update says why** (for example another Corewright still running) instead of "exit 1".

### Fixed

- **The window showed the previous version's interface after an update** until it was reloaded. The start page is
  now always checked for changes.
- **Virtual network adapters** (VPN, Hyper-V, WSL) no longer fill the Devices page and the Overview network picker;
  a switch shows them.

## 0.1.0-beta.2

The first public beta.

### New

- **Network control per program:** block the network (both ways), limit upload speed in Mbps, and set network
  priority (Low, Normal, High, Highest). From a rule or with a right-click in the process list (Network). Blocks and
  limits disappear when Corewright stops, even after a crash. Download limits are not possible without a driver.
- **Network usage per process** as a column and as a rule condition.
- **Devices page:** every disk, graphics card and network adapter with live values, a health verdict, temperatures
  and SMART data (NVMe wear, spare, media errors, power-on hours). The Overview's Disk, GPU and Network cards can show
  one device or all, and the GPU card shows load and video memory of the total.
- **Process groups API** (`/api/v1/groups`) for tools such as build queues: exact process trees, the usual rule
  settings, `exclusive:N` cores and freezing Autopilot during measurements.
- **Rules show their recent history:** the last processes each rule changed, and which it still controls.
- **Mark a process as a game** (right-click, Game): always a game, never a game, or let Autopilot decide.
- **Appearance:** light, dark or the Windows theme, and an accent colour (Windows, ten presets or your own).
- **Window settings:** start minimized, close button keeps Corewright in the tray or exits it, minimize to the tray.
- **Update channels:** Stable or Beta in Settings, Updates. A beta install starts on Beta.

### Fixed

- **Programs started by a changed process no longer keep its cores or low priority.** Windows passes them on; they
  now get the original back. Under beta 1 this confined agent shells and their tools to two threads.
- **Background placement no longer treats your own apps as background** when the tray is not running; it only learns
  while it knows which window is in front, and never places processes younger than 15 seconds.
- **The tray always comes with the window,** whichever way Corewright was opened.
- **A setting that cannot be put back is retried** once a minute and reported once, instead of being forgotten.
- **Game detection:** screenshot tools such as ShareX are no longer taken for games.

### Installer

- The Corewright logo on the setup and in its pages.
- The setup says what it installs and asks before installing the service.
- A firewall rule blocks network access to the Corewright service from other machines.
- Uninstall keeps your rules and settings.

## 0.1.0-beta.1

Internal test build (not published).
