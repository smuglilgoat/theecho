# The Echo

FFXIV Dalamud plugin that coordinates four game clients to farm **The
Praetorium** with AutoDuty, Wrath Combo and BossMod: preflight/config, party
formation, queue acceptance, synchronized navigation start, exit/reloop, and
leader-configured stop conditions (N completed runs).

## Docs

- [Knowledge base](docs/kb/README.md) — pinned sources, AutoDuty/Wrath/BossMod
  contracts, known multibox defects, game APIs and design.
- [Implementation plan](docs/plans/echo-implementation-plan.md) — phases,
  architecture and verification steps.

## Build

The build runs in Docker (`.NET 10 SDK` + pinned Dalamud dev libraries); the
host does not need `dotnet` installed.

```sh
./scripts/dotnet.sh                      # dotnet build TheEcho/TheEcho.csproj
./scripts/dotnet.sh build TheEcho/TheEcho.csproj -c Release
./scripts/dotnet.sh test TheEcho.Tests/TheEcho.Tests.csproj
```

The wrapper builds the `theecho-build` image from `Dockerfile` (Dalamud
distribution pinned by commit + SHA-256) and mounts the repo at `/src`.
Release output is packaged under `TheEcho/bin/Release/TheEcho/`.

## Current state

- Phase 1: plugin skeleton and build container (done).
- Phase 2: pure protocol/session core in `TheEcho.Core` + tests in
  `TheEcho.Tests` (done): frame codec, stop conditions, leader/follower
  session state machines, in-memory transport happy-path test.
- Phase 3: local layer in `TheEcho/Local` (done): AutoDuty IPC client, duty
  event tracker, party/queue/leave addon actions, game-state observation and
  per-instance preflight. `/theecho preflight` logs/shows the local report.
- Phase 4: named-pipe transport in `TheEcho.Core/Sync` (done): pipe server
  (FirstPipeInstance, max followers, Hello timeout, duplicate/full rejection,
  heartbeat + stale detection, content-id routing), follower client
  (reconnect/backoff, hello on every connect), `FrameworkPump` bridge.
- Phase 5: `TheEcho/Sync/EchoRuntime` host wiring (done): leader/follower
  session lifecycle, `ILeaderHost`/`IFollowerHost` adapters, framework pump
  drain, 500ms state publish + leader tick, 200ms addon automation (party
  invites/accept/leave, `ContentsFinderConfirm`), AutoDuty overrides/Run/Stop,
  follow-up session recreation, `/theecho leader|follower|off|runs N|start|stop|status`
  commands.
- Phase 6: `MainWindow` UI (done): leader/follower role selection with group
  name, connection/listening status, leader peer table (name@world, link,
  state, plugin versions/errors), target-runs input, completed/phase/session
  progress, last-session outcome, Start/Stop buttons with arming/follower
  gating, follower view (leader, phase, session, run/target mirror, state
  error), shared preflight checklist with Refresh button, action/runtime error
  lines. Commands remain as live-test fallback.
- Phase 7 automation: `scripts/verify.sh` passes (Debug/Release build,
  72 tests, release package/manifest checks) and
  `docs/plans/echo-live-verification.md` is the four-client runbook. Live
  game-client checks remain pending because this environment has no
  interactive FFXIV/Dalamud client; read-only install/config checks were
  recorded (Dalamud 15.0.4.3 matches Docker pin, AutoDuty config/paths/keys
  confirmed, Host=true warning present).
