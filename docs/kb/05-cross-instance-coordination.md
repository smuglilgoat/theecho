# 05 — Cross-instance coordination (The Echo's core)

## Why not Dalamud IPC?

Dalamud's `GetIpcProvider`/`GetIpcSubscriber` gates are **in-process only**.
Four game clients are four OS processes, each with its own Dalamud. They do
not share IPC gates, static state, plugins or `DataShare`.

Dalamud plugin config files and logs *are* shared (same user/machine), and
`PluginInterface.InstalledPlugins` can differ only by which client is loaded;
do not use files as a realtime bus.

So each Echo instance needs two layers:

1. **Local layer** (in-process): calls its own client's AutoDuty via Dalamud
   IPC, reads Dalamud services, clicks local addons. All on the framework
   thread.
2. **Cross-instance layer** (OS-level): a named pipe (or TCP loopback)
   between the leader Echo process and the three follower Echo processes.

## Transport choice for The Echo

Recommended: **Windows named pipes** with a fresh, simple framing protocol,
unique group name (e.g. `TheEcho.<group>`), leader = server, three followers
= clients.

Why named pipes over TCP:
- No port conflict/firewall prompt; pipe namespace is per machine/user.
- Same platform feature AutoDuty already relies on; the bugs in AutoDuty's
  multibox are in its protocol/threading, not proof that named pipes are
  unusable.
- Max 3 follower clients is fixed; use
  `NamedPipeServerStream(pipeName, PipeDirection.InOut, 3,
  PipeTransmissionMode.Byte, PipeOptions.Asynchronous)` and one server stream
  per accepted connection. (`PipeTransmissionMode.Message` is not needed;
  enforce our own length prefix, UTF-8 JSON.)
- Under Wine/Proton on Linux (if that is ever used), .NET named pipes work
  through wineserver; if it proves flaky, the transport interface can swap to
  loopback TCP later without changing the session state machine. Do not build
  both now.

Framing:
- 4-byte little-endian message length (max e.g. 64 KiB for state/config;
  reject larger) followed by UTF-8 JSON.
- One reader task per connection; one writer guarded by a `SemaphoreSlim` or
  single writer queue (never concurrent writes on a stream).
- `StreamReader`/`StreamWriter` with newline-delimited JSON is simpler but
  still needs a max length; length-prefix is unambiguous and mirrors
  AutoDuty's need without its UTF-16 quirks. Either is fine; pick one and
  unit test it.
- Never call `Wait()`/`Result` on the framework thread from the pipe loops.

## Roles and discovery

- Role (Leader/Follower) is chosen per running client in the Echo window and
  kept **in process memory** (shared config file hazard; see 02/07). The
  leader is the character that should be party leader.
- The leader Echo starts its pipe listener when the plugin loads (not only
  after pressing Start), so followers can connect and sit in "Ready/Waiting
  for leader". Group name defaults to `TheEcho` and can be edited in the
  window before connecting; all four must use the same group name.
- A follower can connect before the leader presses Start. On connect it
  sends a `Hello` with:
  - protocol version (e.g. `1`);
  - instance ID: `PlayerState.ContentId` (stable per character;
    `ulong` as string to avoid JSON precision issues), `CharacterName`,
    `HomeWorld`/`CurrentWorld` row IDs;
  - local plugin versions (Echo, AutoDuty, WrathCombo, BossMod/BossModReborn,
    vnavmesh) and capabilities;
  - current state (in world, territory, in party, AutoDuty stopped, etc.).
- Leader maintains map `ContentId -> Connection`. Duplicate ContentId:
  reject newest or replace stale connection (choose reject with clear error
  to avoid two windows fighting over one character). A leader encountering a
  second listener on the same pipe should fail fast (first instance owns the
  server) and tell the user.
- Follower reconnect loop with backoff (e.g. 1s, 2s, 5s, max 5s) while
  session not active; if a follower disconnects during an active session,
  leader marks it offline, stops issuing new queue/loop commands and either
  aborts session or waits a bounded reconnection window (v1: abort session /
  stop all, clear error). On reconnect, followers re-send Hello/State; leader
  can re-sync them to current session state if still active and epoch matches.

## Heartbeat and liveness

- Both sides send a small `Ping`/`Pong` or `State` every 1s while connected;
  leader marks a follower stale after e.g. 5s of no messages.
- Pipe reads/writes run on background tasks; dispatch parsed messages onto
  the framework thread (queue drained in `Framework.Update` or
  `Framework.RunOnTick`) before touching game state or AutoDuty.
- Leader UI shows each slot: name@world, Connected, Preflight status,
  Current phase, Last heartbeat age.

## Session context

- `SessionId` (Guid or monotonically increasing epoch) chosen by leader when
  Start is pressed. Every command includes `SessionId`; followers reject
  commands from stale sessions.
- Leader holds authoritative `SessionConfig`:
  - duty territory `1044`, DutyMode `Regular`, loops per queue = 1,
    `bareMode = true`;
  - stop conditions (v1: `TargetCompletedRuns`, safety: max elapsed / max
    consecutive failures — decide with operator);
  - AutoDuty config overrides dictionary (applied identically on all 4
    instances);
  - party list expectation (leader CID + 3 follower CIDs);
  - policy flags (e.g. leave party at end? default false).
- Follower UI is read-only for stop conditions; it shows "Leader controls
  session" and mirrors progress.

## Local AutoDuty overrides (applied on every instance at Prepare)

Use `AutoDuty.PushConfigOverrides(object)` with a `Dictionary<string,string>`
(or verify cross-plugin serialization and fall back to `/ad cfg` commands).
Values are temporary and restored by AutoDuty on stop / `PopConfigOverrides`.

Proposed minimal override set (verify exact enum/property names at runtime
with `/ad cfg list` / `GetConfig`):

| Key | Value | Why |
| --- | --- | --- |
| `Meta.DutyModeEnum` | `Regular` | Normal 4-player duty queue |
| `Meta.LoopTimes` | `1` | Echo owns looping/reloop |
| `Meta.Unsynced` | `false` | Synced Praetorium, not undersized |
| `DutyConfig.OverridePartyValidation` | `true` | Allow 4-character multibox setup; avoids AutoDuty UI/party-composition check |
| `DutyConfig.AutoExitDuty` | `true` | Leave after run so Echo can reloop |
| `DutyConfig.OnlyExitWhenDutyDone` | `true` | Do not leave before DutyCompleted event |
| `DutyConfig.AutoManageRotationPluginState` | `true` | Let AutoDuty manage Wrath lease/turn off on stop |
| `DutyConfig.AutoManageBossModAISettings` | `true` | Let AutoDuty manage BossMod presets/transients |
| `DutyConfig.RotationPlugin` | `All` (or as configured) | Keep default matching user's setup; check if Wrath+BossMod present |
| `DutyConfig.Wrath.AutoSetupJobs` | `true` (or operator choice) | Wrath job auto-ready if not already configured |
| `DutyConfig.W2WJobs` | `All` | AutoDuty skips `W2W`-tagged path steps unless the job is in `W2WJobs`; multibox mode made `IsW2W` true for everyone. Setting `All` preserves that behavior with AutoDuty multibox off (Praetorium path has 3 `W2W` steps). |
| `DutyConfig.LootTreasure` | leave as user/AutoDuty default or set false? | Praetorium chests: decide (loot can desync; simplest set false?) |

Notes:
- `PushConfigOverrides` can't set list properties; none above are lists.
  Enums use case-insensitive names; bools use `true`/`false` strings
  (`Convert.ChangeType` invariant).
- Avoid `SetConfig` (it calls `Save()` and writes shared config from all four
  processes). Overrides avoid writing; while overrides active AutoDuty's own
  Save() is a no-op (so stats/path updates are not persisted during the
  session — acceptable; restored on pop).
- Before pushing overrides, ensure AutoDuty is stopped (`IsStopped()` true;
  if not, `Stop()` and wait), leveling mode `None` (`SetLevelingMode(0)`),
  and `ContentHasPath(1044)` true.
- After session end, `AutoDuty.Stop()` pops overrides; alternatively call
  `PopConfigOverrides` explicitly after stopping if needed. Follow with a
  local cleanup check.

## AutoDuty multibox setting safety

Since AutoDuty's `MultiboxConfiguration.MultiBox` is not persisted (default
false after plugin load) and not readable/settable via IPC:

- Preflight on each instance should **require/verify AutoDuty multibox is
  off** by operator rule ("do not toggle AutoDuty Multiboxing"); document it
  prominently in Echo's UI/readme. If the leader process can detect the
  AutoDuty pipe server (`\\.\pipe\AutoDutyPipe` or configured pipe name via
  config file `Host`/`PipeName`), warn/block. Client-side multibox on with no
  server would leave AutoDuty client connection thread waiting and would
  change `LoadPath` on territory change; restarting AutoDuty plugin / game
  with multibox untoggled clears it. (Detailed risk in 07.)
- `Host` persists in AutoDuty config; if a stale `Host=true` is present, warn
  in preflight even with MultiBox off, because toggling AutoDuty multibox
  later would start a server.

## Party formation choreography

Goal: four clients in one party, leader character is party leader.

1. **Inspect/clean current party**
   - On every instance, read `Svc.Party.Length` and members'
     `ContentId`/names (or ECommons `UniversalParty` if used).
   - If already exactly the expected 4 CIDs and leader is party leader
     (`Svc.Party.PartyLeaderIndex` points to self on leader; verify follower
     sees same), skip invites.
   - If in an unexpected party (length >1 and member set differs), leave
     party (`/leave` command via chat/ECommons `PartyHelper.LeaveParty` on
     their fork or native `InfoProxyPartyMember`/chat `/leave`; fall back to
     clicking leave confirm if needed) and wait until solo. Do not leave if
     already all four correct.
2. **Invite** (leader only): for each missing follower CID:
   - same world: `InfoProxyPartyInvite.Instance()->InviteToParty(cid, name, worldId)`
     (signature seen in AutoDuty; verify ClientStructs pinned struct);
   - cross-world fallback: `InviteToPartyContentId(cid, 0)` (not required
     for v1 same-world, listed for completeness).
   - Pace invites (e.g. one every 1–2s) and verify party membership change
     after each; retry with backoff. Do not spam invites (game has invite
     cooldowns/pending prompt behavior).
   - Echo can also use chat `/invite Name@World` as a fallback if native call
     fails; prefer native API.
3. **Accept** (followers): check `SelectYesno` addon ready **and** inviter
   identity from `InfoProxyPartyInvite.Instance()->InviterName` (Utf8String)
   / `InviterWorldId` matches the leader; click `AddonMaster.SelectYesno.Yes()`
   (or callback). Never blindly accept unrelated invites; if a stale/other
   invite appears, close with No/escape and report. Handle the prompt
   appearing only after a short delay; poll each framework tick with a
   throttle, with timeout and retry.
4. **Verify**: wait until all four instances report `Party.Length == 4` and
   the set of member ContentIds equals expected and leader reports
   `PartyLeaderIndex == 0`? (index is 0-based; verify leader index maps to
   self) — use `IPartyList` / `IPartyMember.ContentId`. Timeout → abort with
   clear error naming the failing client.

## Queue and duty entry

1. **Leader queues**: call `AutoDuty.Run(1044, 1, bareMode: true)` on the
   leader only, after all preflight passed and party verified. AutoDuty's
   `QueueHelper` opens ContentsFinder, selects Praetorium and clicks join.
   (This requires no Echo-side contents-finder UI automation; AutoDuty does
   it.)
2. **Followers accept queue pop**: Echo on each follower watches for the
   `ContentsFinderConfirm` addon and clicks Commence
   (`AddonMaster.ContentsFinderConfirm.Commence()` or callback index 8; verify
   in pinned build). It should only click when:
   - a session is active and leader told it to expect a pop;
   - follower is in world/not in duty;
   - optionally `ContentsFinder.Instance()->InDutyQueue` / condition flags
     indicate a queue is active.
   Retry per tick; guard against clicking stale confirm prompts by checking
   addon ready/title or session timing; log.
   If a follower declines/queue times out, leader tells users; Echo stops
   queue (`AutoDuty.Stop` on leader) and retries or aborts per policy.
3. **Leader AutoDuty** already waits for `IsDutyStarted` and vnavmesh ready
   then navigates. Followers are in the duty (territory 1044) but AutoDuty was
   never started on them (AutoDuty multibox off). On entering duty:
   - follower Echo detects `ClientState.TerritoryType == 1044` (or
     `DutyStarted` event) and reports `InDuty` to leader;
   - leader waits until all four report in-duty (or sends `EnterDuty` once
     all in 1044) then tells followers `StartNavigation`;
   - follower Echo calls `AutoDuty.Run(1044, 1, bareMode: true)` on the
     framework thread (AutoDuty sees `InDungeon` true, skips queue, waits
     DutyStarted + vnavmesh ready, starts navigation).
   - Confirm via `AutoDuty.IsNavigating()`/`IsLooping()` and optionally
     `vnavmesh.Path.IsRunning()` that every instance actually started. If a
     follower is in duty but `IsNavigating()` stays false after a timeout
     (e.g. 15–30s), report error and retry `AutoDuty.Start(false)` once or
     restart `Run` (hole: no IPC to inspect path index; avoid excessive
     restarts).
4. **All-ready gate**: leader holds loop's next steps until all instances are
   in duty and AutoDuty started. Exact gating nuance: leader AutoDuty starts
   navigating as soon as its own duty starts (cannot pause via IPC). If
   needed, Echo could delay leader's queue? Not possible without duplicating
   queueing. Accept leader starts slightly earlier; followers start on entry.
   (Alternative: Echo could implement queueing itself and delay leader
   AutoDuty Run until all in duty; adds complexity. Not for v1.)

## Run monitoring and completion

Per instance, poll (~1s, framework thread):
- cycle phase: World / Queue / Loading / InDuty / Leaving;
- `ClientState.TerritoryType`, `Condition` flags (`BetweenAreas`,
  `BoundByDuty`, `InCombat`, `Unconscious`/dead), `PlayerState.IsLoaded`;
- `DutyState.IsDutyStarted`, `DutyState.ContentFinderCondition` (or
  territory 1044);
- `AutoDuty.IsStopped()`, `IsNavigating()`, `IsLooping()`;
- `vnavmesh.Nav.IsReady()` and optionally `Path.IsRunning()`, `NumWaypoints`;
- party membership/leader status;
- error strings / exceptions caught locally;
- events (DutyCompleted/DutyWiped/DutyStarted) captured on framework thread
  and reported immediately/next status.

Leader aggregates:
- Track `DutyCompleted` per instance: if all 4 see completion (or leader sees
  completion and all eventually leave; decide rule) increment `CompletedRuns`.
- Track `AutoDuty.IsStopped()` after exit; wait for all in world and
  `IsStopped()` true (or timer timeout). AutoDuty `Run` with LoopTimes=1
  exits and sets stage stopped after leaving; expect this automatically.
- Timeout/abort policy: if any instance fails to leave/return in a bounded
  time (e.g. 60s after completion), leader attempts recovery (stop AutoDuty,
  force leave duty via addon callbacks / AutoDuty ExitDutyHelper command) or
  aborts session. Wipes/deaths: AutoDuty handles revive; Echo counts repeated
  duty wipe/timeouts toward failure budget.

## Exit and reloop

- Normally AutoDuty exits after completion (`AutoExitDuty=true`,
  `OnlyExitWhenDutyDone=true`) and stops.
- Leader waits until all four are out of duty (territory != 1044, not
  `BetweenAreas`, player loaded) and `AutoDuty.IsStopped()` for each.
- Check stop condition:
  - met → broadcast `StopSession`; each instance calls `AutoDuty.Stop()`,
    ensures overrides popped (`PopConfigOverrides` if needed), clears session
    state, returns to Idle/Armed UI; leader optionally leaves party per
    policy.
  - not met → next loop: no need to repeat party formation (party persists);
    leader re-checks quick preflight (all in world/loaded/AutoDuty stopped/
    path/vnavmesh ready), then queues next run (`Run(1044,1,bareMode:true)`);
    reset per-run flags (DutyCompleted, etc.).
- If party dissolved unexpectedly between runs, run party formation again
  before queueing.

## Stop conditions (v1 proposal)

- Required: `CompletedRuns >= TargetRuns` (integer ≥ 1, default 1).
- Safety: abort session after `MaxConsecutiveFailures` (e.g. 3) where a
  failure is: queue timeout, missing preflight after start, duty not
  completed/left within timeout, or instance disconnect mid-run. Optionally
  max session wall-clock time.
- All conditions configured only on leader; sent in `SessionConfig` and
  displayed on followers.

## Local session state machine (both roles; leader adds orchestration)

Suggested local states:
`Disconnected/Idle -> Connected -> Armed -> Preflight -> Preparing ->
PartyFormed -> Queuing -> InDuty -> StartingNavigation -> Navigating ->
RunComplete -> Leaving -> AwaitingLoop / Stopping -> Idle`.

Leader adds aggregate states and run counter; followers report local state
and execute commands (`Prepare`, `FormParty`, `Invite`, `AcceptQueue`,
`StartNavigation`, `Stop`, etc.). Guard every transition with `SessionId`
and expected state; log rejected/stale commands.

## Protocol message sketch (JSON)

Use compact string enums and simple DTOs; avoid sharing assembly types.

- Follower→Leader: `Hello {Protocol, ContentId, Name, World, Versions}`,
  `StateReport {SessionId, LocalState, Territory, DutyStarted, DutyCompleted,
  AutoDutyNavigating, AutoDutyStopped, PartyMemberIds, Error, ...}`,
  `Ack {SessionId, CommandId}`, `Ping`.
- Leader→Follower: `SessionConfig {SessionId, DutyTerritory, TargetRuns,
  Overrides, Flags}`, `Command {SessionId, CommandId, Type, Args}` (e.g.
  `Prepare`, `LeaveParty`, `AcceptInvite`, `StartNavigation`, `Stop`,
  `ExitDuty`, `StartNextRun`), `Ping`.
- Every command carries `CommandId`; follower acks success/failure with
  detail; leader retries bounded times/timeouts. Leader never assumes a
  command succeeded without state verification.
- Keep all JSON responses/errors bounded and log per instance with CID tag.

## Failure modes to design for (from observed symptoms and source)

| Symptom reported | Likely AutoDuty cause | Echo handling |
| --- | --- | --- |
| AutoDuty refuses to invite party members | invite race, `UniversalParty.Length > 1` leave bug, name compare, missing retry | Echo forms party itself with CID-based verification and retry; follower accepts only leader inviter |
| Instances don't sync with party leader | step barrier waiting for all connected clients, missing party check, step/path race | Echo does not use AutoDuty step barrier; gates start on all in duty; monitors each local state; party verified before queue |
| Instances don't launch path at all | `LoadPath` skipped on multibox client + missing `PATH_STEPS`; empty Actions | AutoDuty multibox off; each client loads local `(1044) The Praetorium.json` via normal `Run`; Echo confirms `IsNavigating()`/path running on every instance before proceeding |
| Deaths desync / stuck | inverted `IsDead` guard (multibox death sync disabled) + step deadlock | independent AutoDuty death/revive works; Echo monitors and recovers/aborts on timeout |
| Queue pop not accepted / leader requeues alone | AutoDuty client accept depends on pipe message; timing | Echo clicks `ContentsFinderConfirm` on followers itself |

## Testability

Keep transport/messages, party state logic, stop-condition evaluator and
session state machine in plain C# classes independent of Dalamud. Provide an
in-memory transport for tests that runs 1 leader + 3 followers in-process and
simulates command/state flows; use pipe transport integration test separately.
