# The Echo

FFXIV Dalamud plugin that coordinates four game clients to farm AutoDuty
duties (The Praetorium by default, or another duty with an AutoDuty path) with
Wrath Combo and BossMod: preflight/config, party formation, queue acceptance,
synchronized navigation start, exit/reloop, leader-configured repair checks,
and stop conditions (N completed runs, optional time limit or item count).

## Requirements

- Four logged-in FFXIV clients on one machine; same-world and cross-world
  party invites are supported.
- Dalamud API 15 (validated against 15.0.4.3).
- AutoDuty (its built-in multibox mode must stay **OFF**), Wrath Combo,
  BossMod/Reborn and vnavmesh loaded on every client.
- An AutoDuty Praetorium path file on the leader; Echo copies the selected
  path file to followers if they do not have it.

## Install

Build or extract the release package into a Dalamud dev plugin folder (e.g.
`%APPDATA%\XIVLauncher\devPlugins\TheEcho\`) and enable **The Echo** in
Dalamud. The release package is `TheEcho/bin/Release/TheEcho/latest.zip`
(contains `TheEcho.dll`, `TheEcho.json`, `ECommons.dll`).

## Usage

1. On the three followers: open `/theecho`, choose **Become follower**, then
   press **Start follower (arm)**.
2. On the leader: open `/theecho`, choose **Become leader**. The leader
   dashboard shows session setup on the left and live status/peers on the
   right, with a 4-client dependency matrix below (green `[OK]`, red `[FAIL]`,
   `[?]` unknown/operator check); hover a cell for detail or press
   **Refresh preflight**.
   - Choose the **Duty** (territories discovered from AutoDuty path files) and
     **AutoDuty path** (sent to all four clients).
   - Set **completed run(s) target**.
   - Optional stop conditions (0 = off): **time limit** in minutes and
     **item id / count** (item count stop uses the leader's inventory).
   - Optional: **Auto repair gear** (default ON), trigger `<= %`, and repair
     location (`Self repair`, `Grand Company inn`, or searchable AutoDuty city
     repair NPC list). Echo checks before the first run and after every run;
     **Repair all now** triggers the check on all connected clients immediately.
   - Optional: **Run completion notifications** (default ON) shows a Dalamud
     system notification after each run with the stop-condition state.
   - Settings are persisted per character under the plugin config directory
     (`characters/<contentId>.json`).
   - If a session aborts, **Retry / Resume** restarts with the completed-run
     count preserved; followers can reconnect after a transport drop without
     aborting the active run.
3. Press **Start leader**. Echo forms the party, queues, starts AutoDuty on
   all four, leaves duty after each run and requeues until the target is
   reached.
4. When the stop condition is met, Echo stops AutoDuty and leaves the duty;
   the party stays and no client logs out. **Stop session** / **Emergency stop**
   are available for manual abort.

Commands: `/theecho` toggles the window; `/theecho preflight|leader|follower|off|runs N|start|stop|status`.

Each completed run is logged on the leader as `Echo run completed: ...`.
Repair checks log `Repair check passed` / `Repair check triggered` /
`Repair completed`; path selection logs `Forced AutoDuty path selection ...`.
Use `/xllog` (Debug level) when inspecting live behavior.

## Docs

- [Knowledge base](docs/kb/README.md) — pinned sources, AutoDuty/Wrath/BossMod
  contracts, game APIs and design.
- [Implementation plan](docs/plans/echo-implementation-plan.md) — phases,
  architecture and decisions.
- [Live verification runbook](docs/plans/echo-live-verification.md) — test
  matrix, results and findings.

## Build

The build runs in Docker (`.NET 10 SDK` + pinned Dalamud dev libraries); the
host does not need `dotnet` installed.

```sh
./scripts/verify.sh               # Debug/Release build, tests, package checks
./scripts/dotnet.sh               # dotnet build TheEcho/TheEcho.csproj
./scripts/dotnet.sh test TheEcho.Tests/TheEcho.Tests.csproj
```

The wrapper builds the `theecho-build` image from `Dockerfile` (Dalamud
distribution pinned by commit + SHA-256) and mounts the repo at `/src`.
Release output is packaged under `TheEcho/bin/Release/TheEcho/`.

## Current state

v2 (2.0.0) builds on the live-validated v1: a 3-run loop completed cleanly,
including follower path transfer, re-arm/reloop, auto repair checks and run
completion notifications. v2 adds per-character persisted settings, duty
selector and extra time/item stop conditions, reconnect grace with local
session preservation, manual Retry/Resume, cross-world invite path, Repair
all now and per-peer lowest gear %. Automated gate: `./scripts/verify.sh`
passes with Debug/Release builds 0 warnings and 91 tests.

Known limitations:

- AutoDuty path progress is synchronized at run/phase level, not per path
  step.
- Auto repair and path overrides use reflection against the installed
  AutoDuty build (installed `0.0.0.409` API 15 fork); a missing NPC/helper or
  unsupported AutoDuty version is reported and aborts rather than silently
  desyncing.
- Cross-world invites use AutoDuty's `InviteToPartyContentId` path; service
  behavior needs live validation across worlds.
- Reconnect grace preserves the follower's local session for transport blips;
  a full client restart mid-run should use the leader's Retry / Resume after
  re-arming.
- Duty selector lists territories with AutoDuty path files; other duty modes
  (Trust/Support/Playlist) are not exposed.
