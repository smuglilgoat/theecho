# The Echo — implementation plan

Status: v1 complete and live-validated (2026-12-23), release 1.0.0.
Knowledge base: [docs/kb/README.md](../kb/README.md).

## Goal and acceptance check

**Goal**: one Dalamud plugin, loaded in four clients, that takes over the
broken multi-instance side of an AutoDuty + Wrath Combo + BossMod Praetorium
farm: preflight/config, party formation, queue acceptance, synchronized
AutoDuty start, completion/exit/reloop, and the leader's stop conditions.

**Acceptance check**: on a machine with four logged-in clients, operator sets
`runs = N` on the leader Echo window, presses Start on three followers, then
Start on the leader. Without further input, Echo forms the party, queues and
enters The Praetorium (territory `1044`), AutoDuty navigates on all four,
all four leave after completion, the group requeues until `N` completed runs,
then all instances stop cleanly and produce a clear log/status summary. Any
failure (missing plugin, failed invite, missed queue, instance not navigating,
disconnect) is surfaced with the responsible character and stage.

## Core design decisions

1. **Echo owns cross-instance orchestration; AutoDuty multibox stays off.**
   AutoDuty's named-pipe multibox has documented races/inverted death sync
   and is not configurable through IPC (KB 03). Echo uses a new OS-level
   channel between Echo instances and drives local AutoDuty through its
   public Dalamud IPC. `AutoDuty.Run(1044, 1, bareMode: true)` per run;
   Echo counts runs, exits, requeues.
2. **Two layers per process**:
   - local: Dalamud services + AutoDuty IPC + addon clicks, always on the
     framework thread;
   - cross-instance: named pipe server (leader) ↔ three clients (followers)
     with length-prefixed UTF-8 JSON, heartbeat, session ID and acks.
3. **Leader is authoritative.** Leader holds stop conditions, session config,
   party/queue/loop decisions; followers execute commands and report state.
   Leader role is an in-memory per-window choice, not stored in shared config
   (four clients share plugin config files).
4. **Per-run AutoDuty setup via `PushConfigOverrides`** (in-memory, restored
   on stop; suppresses AutoDuty shared-config writes while active). Overrides:
   `Meta.DutyModeEnum=Regular`, `Meta.LoopTimes=1`, `Meta.Unsynced=false`,
   `DutyConfig.OverridePartyValidation=true`, `AutoExitDuty=true`,
   `OnlyExitWhenDutyDone=true`, `AutoManageRotationPluginState=true`,
   `AutoManageBossModAISettings=true`, `DutyConfig.W2WJobs=All`,
   `DutyConfig.Wrath.AutoSetupJobs=true` (confirm choices). Plus
   `AutoDuty.SetLevelingMode(0)` and pre-checks (`ContentHasPath(1044)`,
   `IsStopped()`).
5. **Followers accept queue pop themselves** (Echo watches
   `ContentsFinderConfirm`); **leader queues via AutoDuty**. Followers enter
   duty, report it, then Echo starts their local AutoDuty
   (`Run(1044, 1, bareMode: true)` when `InDungeon`), and verifies
   `IsNavigating`/path running.
6. **Dependencies**: Dalamud SDK `15.0.0`; `ECommons` (MIT, NuGet pinned,
   `3.2.1.x` line; use for AddonMaster/addon callbacks/ImGui helpers/config if
   needed) — decide in Phase 1 whether to use ECommons or raw Dalamud +
   ClientStructs; do not duplicate ECommons from AutoDuty's fork. No
   AutoDuty/Wrath/BossMod source copied; no Wrath/BossMod IPC mutation from
   Echo. Pure logic has no Dalamud dependency so it can be unit-tested.
7. **Target duty hardcoded/selected as Praetorium (1044)** for v1 in session
   config/UI (constant plus Lumina lookup for name/level validation), but
   handle other Regular duties cleanly if a selector is trivial later.

## Proposed repository layout

Keep it small, one project, tests separated only for pure logic:

```
The Echo.sln? (or single csproj; Dalamud doesn't require sln)
TheEcho/
  TheEcho.csproj                 Dalamud.NET.Sdk/15.0.0
  TheEcho.json                   manifest metadata (Name/Author/Punchline/Description; API 15)
  Plugin.cs                      IDalamudPlugin: lifecycle, commands, framework pump
  Configuration.cs               Echo config (defaults only; shared-safe)
  Windows/MainWindow.cs          ImGui window (leader/follower, status, start/stop)
  Local/
    AutoDutyClient.cs            typed local IPC wrappers (raw HasFunction/Invoke)
    GameStateReader.cs           Dalamud services snapshot, party/duty/condition
    AddonActions.cs              invite accept, ContentsFinder confirm, leave fallback
    LocalSession.cs              local phase state machine, applies leader commands
  Sync/
    Message.cs                   DTOs + length-prefixed JSON framing (pure)
    ITransport.cs                pipe/loopback abstraction (pure-ish)
    PipeTransport.cs             NamedPipeServer/Client streams
    PipeHost.cs / PipeClient.cs  accept loop, reconnect, heartbeat, dispatch
    LeaderSession.cs             authoritative aggregate state machine (pure-testable via transport)
    StopConditions.cs            run count + failure/time safety (pure)
  Tests/                         separate test project or testable pure classes (dotnet test)
docs/
  kb/...
  plans/echo-implementation-plan.md
```

Adjust names when bootstrapping; avoid over-abstracting. The key is that
`LeaderSession`, frame codec, stop conditions, and local phase transitions
can be tested without a game client.

## Phases

### Phase 0 — confirm assumptions (quick, mostly operator decisions)

- Confirm default answers to KB 01 open questions: N-runs-only vs extra stop
  conditions; role composition policy; same-world; post-stop party behavior;
  AutoDuty multibox off design; build environment/container.
- Probe the real installation (if available): AutoDuty IPC channel presence,
  `PushConfigOverrides` serialization from another plugin, `AutoDutyConfigV2.json`
  path/property names, ECommons NuGet version compatible with API 15, and
  whether `IPartyList`/ClientStructs members match references.
- Gate: no architecture change needed unless the operator insists on using
  AutoDuty's built-in multibox instead of Echo-owned sync (then revisit KB 05
  with hybrid design).

### Phase 1 — plugin skeleton, build and test harness

- Create `TheEcho.csproj` with `Dalamud.NET.Sdk/15.0.0`; manifest fields;
  `Plugin.cs` with `IDalamudPlugin`, `/theecho` command, window toggle,
  `Framework.Update` pump, proper disposal (unsubscribe command/UI/transport).
- Add minimal `Configuration.cs` (group name/default run count; no
  per-instance role persistence); logging with CID prefix.
- Add test project or verify how tests run on this host/container: build
  `dotnet restore/build/test`, fix target framework (`net10.0-windows` for
  plugin; pure logic tests may target `net10.0` if split). Since host lacks
  `dotnet`, settle container/CI command in this phase and record it.
- Add CI-style check command (`dotnet build`, `dotnet test`) to run later.
- Smoke test: load in dev client (when available), window opens, no errors on
  reload/unload, config path correct.

### Phase 2 — pure protocol and session state machine (unit-tested)

- Implement frame codec (4-byte LE length + UTF-8 JSON, max frame size,
  malformed frame handling) and message DTOs (`Hello`, `StateReport`,
  `SessionConfig`, `Command`, `Ack`, `Ping/Pong`).
- Implement `StopConditions` (completed runs >= target; max consecutive
  failures; optional wall-clock) with unit tests.
- Implement `LeaderSession` aggregate state machine and local phase
  transitions over an in-memory transport: tests for 1 leader + 3 followers:
  connect, arm, preflight fail, party formation/retry, queue, enter duty,
  start navigation, complete, exit, reloop, stop; plus disconnect, stale
  session, duplicate CID, missed ack, timeout, abort.
- Use deterministic injected clock/random/timers so tests are fast and not
  flaky.

### Phase 3 — local game/AutoDuty layer

- Implement `AutoDutyClient`: raw Dalamud IPC subscriber wrappers with
  existence checks and correct generic types; methods:
  `IsStopped/IsNavigating/IsLooping/ContentHasPath`, `Run(1044,1,bareMode:true)`,
  `Start`, `Stop`, `SetLevelingMode(0)`, `PushConfigOverrides`,
  `PopConfigOverrides` (plus `GetConfig` fallback checks). All invocations on
  framework thread; catch `IpcNotReadyError` and report.
- Probe/serialize `Dictionary<string,string>` to AutoDuty `PushConfigOverrides`
  at runtime; add fallback path if needed (do not default to `SetConfig` due
  to shared save side effect; only leader-time careful fallback).
- Implement `GameStateReader`: snapshot of `PlayerState` identity/level/job,
  `ClientState.TerritoryType`, `Condition` flags, `DutyState`, `IPartyList`
  members/leader, Wrath/BossMod/vnavmesh plugin presence and read-only IPC
  probes; PluginInterface.InstalledPlugins version check; path 1044 exists.
- Implement preflight report per instance: required plugins, AutoDuty state
  (stopped, no leveling mode, path exists, multibox warning via AutoDuty pipe
  detection/config Host), character level/unlock, vnavmesh ready, Wrath ready
  or AutoSetupJobs allowed, BossMod provider identified; party snapshot.
- Implement `AddonActions` on framework thread:
  - accept `ContentsFinderConfirm` via ECommons `AddonMaster.ContentsFinderConfirm.Commence()`
    or callback 8 with readiness guard and once-per-pop tracking;
  - follower accept `SelectYesno` only when `InfoProxyPartyInvite` inviter
    matches leader; dismiss others; timeout/retry; leave-party helper.
  - leave-duty fallback sequence only if AutoDuty fails to exit.
- Unit-test pure state logic; live-test addon calls in dev client if
  available (content finder pop with 2+ clients, party invite prompt, leave
  duty). Gate: at least single-instance queue/enter/exit via AutoDuty works
  from Echo controls without multibox.

### Phase 4 — cross-instance pipe transport

- Implement named pipe server (leader, one pipe per group, max 3 clients)
  and client (followers) using length-prefixed framing; reader/writer tasks;
  cancellation on Dispose; reconnect with backoff; duplicate CID handling;
  first-writer-wins/duplicate server check.
- Handshake: `Hello` with protocol version, ContentId/name/world, plugin
  versions, state snapshot; greet/reject response; heartbeat 1s; stale
  detection ~5s; hello timeout.
- Bridge loop: socket thread parses frames and enqueues `Action` on
  framework thread pump; framework thread executes local work and enqueues
  outbound messages; no game calls off-thread.
- Integration test in-process or with spawned test console processes:
  start leader pipe host, connect 3 clients, exchange hello/state/command/ack
  and heartbeat; kill a client, verify leader detects and rejects stale
  commands; reconnect works.
- Verify pipe works under the target runtime (Windows or Wine) separately.

### Phase 5 — leader/follower orchestration

- Leader Start handler:
  - require 3 followers connected/armed (followers pressed Start), preflight
    all green (including leader);
  - create SessionId, build SessionConfig with overrides/stop conditions;
    send `Prepare`; wait acks + verify each local AutoDuty override/prep; if
    any fail, abort session and show exact failure per instance.
  - party formation: inspect party on each; clean unexpected parties; leader
    invites missing followers sequentially with backoff; followers accept
    leader invites; verify all four CIDs + leader is party leader on every
    instance; timeout/abort with failing CID.
  - queue: leader calls `AutoDuty.Run(1044, 1, bareMode: true)`; followers
    arm queue-pop acceptance; verify leader AutoDuty is looping/queueing;
    handle queue timeout/cancel -> stop leader AutoDuty, retry per policy.
  - duty entry: followers report `InDuty`/`DutyStarted` on territory 1044;
    leader waits for all 4; sends `StartNavigation` (followers call
    `AutoDuty.Run(1044, 1, bareMode: true)` while InDungeon); verify each
    `IsNavigating()`/not stopped within bounded timeout; retry once via
    `Start(false)` only if clearly failed (log); if still not navigating,
    abort with instance error.
  - run monitoring: status reports; leader counts `DutyCompleted` when all
    see completion (or leader completion + all exit; define rule: require
    all four report completion; if one misses event but exits normally,
    decide fallback after observing). Wait all out of duty (`TerritoryType !=
    1044`, not BetweenAreas, loaded) and AutoDuty stopped; handle wipes via
    AutoDuty death helper + failure budget.
  - reloop: if stop conditions met → broadcast Stop/finish; each calls
    `AutoDuty.Stop()` + `PopConfigOverrides` if still active, clears local
    state; leader UI summary. Else next iteration (verify party still intact;
    quick preflight; queue again).
- Failure/disconnect policy: follower lost during session → leader stops
  leader AutoDuty and broadcasts stop to connected followers; abort session
  with clear error (v1; optional reconnect window later). Stop button on
  leader broadcasts stop; follower window also has local emergency Stop.
- Tests: extend simulated state machine tests to cover each branch; add
  timeout constants configurable/injectable.

### Phase 6 — Echo window

- Stock Dalamud ImGui window (dalamudimgui skill):
  - role selector Leader/Follower (in-memory); group name field; status
    indicator connection (leader listener active / follower connected);
  - follower view: connected to leader name, preflight checklist, armed
    state, Start button (arms + reports ready), local status/progress mirror,
    emergency Stop;
  - leader view: target completed runs input + (if chosen) failure/time
    limits, 4 member rows (self + 3 followers) with name@world, connection,
    preflight checks (plugins/version, AutoDuty config/path/multibox warning,
    vnavmesh, Wrath readiness, character level/unlock, party), Start/Stop,
    run progress (`completed / target`), current phase, last error per
    member;
  - show the preflight errors inline; no hidden auto-start.
- Keep it usable at a glance; no decorative polish before functionality.
- If config writes are used, only leader writes on explicit Start/settings
  change; avoid follower writes (shared file hazard).

### Phase 7 — verification / live four-client runbook

- Build/lint/typecheck in the chosen environment; run unit/integration tests;
  report exact commands and results.
- Dev-client single-instance checks:
  1. preflight with missing plugin/path shows correct failure; fixing it
     passes;
  2. party invite/accept between two clients works (accept only leader);
  3. leader queue pop and follower accept; follower AutoDuty starts in duty;
  4. completion exits and returns to world; stop cleans overrides/AutoDuty.
- Full four-client run:
  - single run to stop conditions = 1: verify all four finish and stop;
  - N ≥ 2 loop: verify party persists, queue re-pop accepted, reloop;
  - failure injection: one client declines/ignores invite; one misses queue
    pop; one client loading slowly; kill one client; wipe once; verify clear
    error/abort or recovery behavior;
  - observe Praetorium path timing and adjust timeouts (long cutscenes).
- Record results in docs/kb or a runbook; update plan status.

## Risks / limitations to keep visible

- No step-level AutoDuty sync in v1 (AutoDuty IPC has no step setter/queries);
  Echo can start/synchronize run-level phases and monitor, not force a
  client's path index. If real runs show divergence at Praetorium walls,
  revisit (e.g., optional AutoDuty multibox step-only mode or a separate
  checkpoint strategy).
- AutoDuty internal config/IPC keys may drift; preflight must fail closed on
  unknown/missing override keys.
- AutoDuty's root `multibox.multiBox` cannot be read/set via IPC; operator
  must leave it off. Warn/detect what is possible.
- Shared config/log files across four processes remain a general Dalamud
  hazard; minimize writes, use overrides.
- Addon callback indices and ClientStructs fields need runtime validation on
  the installed game build; code should isolate them for easy fixes.
- Build live verification depends on a dev environment not present in this
  shell (no `dotnet`); this is the main pending dependency.

## Current status and resolved operator decisions (2026-12-23)

Phase 0 decisions are settled:

- stop condition for v1 = `N` completed runs (keep technical failure/timeout
  abort only);
- any four jobs allowed (`DutyConfig.OverridePartyValidation=true`);
- same-world only for v1;
- final stop = stop AutoDuty and leave the duty only (keep party intact, no
  logout);
- AutoDuty built-in multibox stays OFF; Echo owns sync;
- build environment set up in Docker (`Dockerfile`, `scripts/dotnet.sh`) and
  Phase 1 skeleton built successfully (see README).
- Phase 2 completed: `TheEcho.Core` (protocol DTOs, frame codec, stop
  conditions, leader/follower session state machines) with 53 xUnit tests in
  `TheEcho.Tests`; `dotnet test` and plugin build pass (0 warnings).
- Phase 3 completed: `TheEcho/Local` — `AutoDutyClient` (raw IPC with
  availability/error distinction, override push/pop, Run/Start/Stop/state),
  `DutyTracker` (DutyCompleted event), `AddonActions` (ContentsFinderConfirm
  commence, leader-only SelectYesno invite accept, `/leave`, `/ad exitduty`
  fallback), `GameStateReader`/`LocalObservation` (party, duty, plugin probes,
  AutoDuty config inspection) and `CapturePreflight`; `/theecho preflight`
  runs it in-game. 60 xUnit tests pass; plugin builds 0 warnings. Live-client
  addon/IPC behavior not yet exercised.
- Phase 4 completed: named-pipe transport in `TheEcho.Core/Sync`:
  `PipeTransportOptions`/`PipeNames` validation, `PipeConnection` framing +
  heartbeat (1s)/stale (5s) + serialized writer, `PipeLeaderTransport`
  (FirstPipeInstance duplicate-server check, max 3 followers, Hello timeout,
  duplicate/full rejection, ContentId routing, disconnect callback),
  `PipeFollowerTransport` (Hello factory per connect, reconnect backoff,
  LastError), `FrameworkPump`; 69 xUnit tests pass including real named-pipe
  integration tests on Linux .NET (exchange, 3 followers/duplicate/fourth
  rejection, Hello timeout, stale silent client, reconnect/restart, duplicate
  leader, pump bridge). Windows/Wine pipe behavior still needs live check.
  Next: Phase 5 leader/follower host wiring and orchestration.
- Phase 5 completed: `TheEcho/Sync/EchoRuntime.cs` wires `LeaderSession` /
  `FollowerSession` to `PipeLeaderTransport` / `PipeFollowerTransport` through
  `FrameworkPump`, implements `ILeaderHost`/`IFollowerHost`, applies
  `PushConfigOverrides` + `SetLevelingMode(0)` + preflight on Prepare, runs
  leader party invites / follower invite acceptance + party cleanup on a
  200ms addon cadence, follower `ContentsFinderConfirm` acceptance while
  queuing, `AutoDuty.Run(1044, 1, bareMode=true)` on leader queue and follower
  StartNavigation, stop cleanup (`AutoDuty.Stop`, `PopConfigOverrides`,
  `/ad exitduty`), leader self-state publishing + `TickAsync` every 500ms,
  session recreation/replay for next batch, and `/theecho
  leader|follower|off|runs N|start|stop|status` test commands. Core additions:
  `LeaderSession.SetTargetRunsBeforeStart`, `FollowerSession` Welcome recovery
  from Faulted. 72 xUnit tests pass (including full one-run over real named
  pipes + FrameworkPumps); plugin builds 0 warnings. Live game/client wiring
  still unverified.
- Phase 6 completed: `TheEcho/Windows/MainWindow.cs` now takes `EchoRuntime`
  + `IPluginLog` and draws the full leader/follower UI (role + group controls,
  connection state, leader peer table with plugin versions/errors, target-runs
  input, completed/phase/session progress, last-session outcome, gated
  Start/Stop, follower run/target mirror, preflight checklist with refresh
  button, action/runtime errors). Runtime exposes `LeaderPeerView`,
  `GetLeaderPeerViews`, `RefreshPreflight`, `LastObservation`, connection/
  progress properties and last-session outcome; `PeerInfo` carries
  `WorldName`. Build succeeds 0 warnings; 72 tests pass. Live UI/client
  behavior (draw/reload, scaling, buttons, addon interactions) still needs a
  game client.
- Phase 7 (automated gates + runbook complete; live validated): `scripts/verify.sh`
  runs Debug build (0 warnings), tests, Release build, package content and
  manifest checks; all passed. Runbook at
  [echo-live-verification.md](echo-live-verification.md). Live four-client
  validation on 2026-12-23 completed cleanly, including a perfect 3-run loop,
  self/NPC auto repair before/after runs, trained-path transfer for reset
  followers, re-arm/reloop and completion notifications. Read-only install
  inspection confirmed Dalamud 15.0.4.3 matches the Docker pin, AutoDuty
  config path/override keys and `(1044)` paths exist, Wrath/BossMod/vnavmesh
  config folders exist, and `multibox.Host=true` is persisted (documented
  warning). Live client/four-client execution is now starting: first live run
  completed the dungeon and exposed an exit/reloop issue (two followers stuck
  inside; leader `LeavingDuty` timed out at 2 minutes; followers stayed
  `StartingNavigation`). Fix applied: runtime forces `AutoDuty.Stop` +
  `/ad exitduty` after a 2-second grace if still in 1044 or AutoDuty not
  stopped, retries every 2 seconds, advances follower phases to
  Navigating/Leaving, and re-applies session overrides before every
  QueueRun/StartNavigation. Needs live confirmation on N=1 and N=2.

## v1.0.0 closeout (2026-12-23)

- Version bumped to `1.0.0` in `TheEcho/TheEcho.csproj`.
- Added top-level README (requirements, install, usage, build, limitations).
- Updated runbook with validated results and Feature additions:
  - run completion system notification (togglable, includes stop-condition
    met/not-met state);
  - leader-window AutoDuty Praetorium path selector, file transfer to
    followers and preflight check;
  - auto repair check on all four clients before the first run and after
    every run, with trigger % and Self / Grand Company inn / repair NPC
    selection via AutoDuty `RepairHelper`.
- Release gate: `./scripts/verify.sh` passes (Debug/Release builds 0 warnings,
  79 tests, package/manifest checks); release artifacts under
  `TheEcho/bin/Release/TheEcho/`.
- `assets/` live debug logs are ignored by git.
- Optional failure-hardening validation matrix added to the live runbook
  (missed queue pop, follower disconnect mid-session, wipe/death once, repair
  failure no dark matter / bad NPC, UI scaling).
- Post-v1 UI dashboard: two-column leader workspace (session setup left,
  status/peers right), 4-client dependency matrix from preflight checks and
  gear percentages propagated on state reports, failure/detail lines, and a
  searchable repair NPC combo. 83 tests pass.
- v2 features (2.0.0): per-character settings JSON under
  `characters/<contentId>.json` (notification toggle, repair settings,
  selected duty/path, target runs, stop conditions); duty selector from
  AutoDuty path files plus optional time-limit/item-count stop conditions;
  reconnect grace for dropped followers (leader keeps slot, follower keeps
  local session, manual Retry/Resume preserves completed runs); cross-world
  invite path enabled; Repair all now button and per-peer gear %. Automated
  gate: 91 tests pass.

## Open questions blocking polish (not skeleton)

None blocking. Remaining optional work is lifecycle/UX polish and later
extensions (persisted settings, cross-world parties, failure-injection
hardening), not required for v1.
