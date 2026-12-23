# Phase 7 — live verification runbook

Status: **v1 validated** on a four-client machine (2026-12-23), including a
clean 3-run loop, path transfer, auto repair, notifications and re-arm/reloop.
Automated gates pass. The optional failure-injection validation matrix below
remains available for later hardening runs; record results in the table at the
bottom.

## Automated gates (run 2026-12-23)

```sh
./scripts/verify.sh
```

Result:

- `./scripts/dotnet.sh build TheEcho/TheEcho.csproj -v minimal` → 0 warnings,
  0 errors.
- `./scripts/dotnet.sh test TheEcho.Tests/TheEcho.Tests.csproj --nologo` →
  Passed 79, Failed 0.
- `./scripts/dotnet.sh build TheEcho/TheEcho.csproj -c Release -v minimal` →
  packaged `TheEcho/bin/Release/TheEcho/latest.zip` containing
  `TheEcho.dll`, `TheEcho.json`, `ECommons.dll`; manifest `InternalName=TheEcho`,
  `Name=The Echo`, `DalamudApiLevel=15`.

## Read-only installation checks already done

- Installed Dalamud dev hooks commit `ccac3bfac84ca2538148ede23ff390c1bf1197e9`
  is build **15.0.4.3** (2026-12-12), matching the Dalamud distribution pinned
  in `Dockerfile` (15.0.4.3). API level 15.
- AutoDuty config path resolved as
  `pluginConfigs/AutoDuty/AutoDutyConfigV2.json` (matches
  `AutoDutyConfigInspector.GetConfigPath`).
- AutoDuty config structure checked: root keys include `profileData`,
  `multibox`, `DefaultConfigName`, `charByCID`, `stats`; profile keys include
  `Meta`, `DutyConfig`, `Loop`, `Overlay`, `Log`; `DutyConfig` has all keys The
  Echo overrides (`OverridePartyValidation`, `AutoExitDuty`,
  `OnlyExitWhenDutyDone`, `AutoManageRotationPluginState`,
  `AutoManageBossModAISettings`, `RotationPlugin`, `W2WJobs`,
  `Wrath.AutoSetupJobs`); `multibox` has `Host`/`PipeName`/transports.
- **Live observation (first client run, 2026-12-23):** With AutoDuty
  Multiboxing unchecked in its UI, Windows still exposed an `AutoDutyPipe`
  (persisted `Host=true` / AutoDuty reload behavior), so pipe presence is
  **not** a reliable failure signal. The preflight `autoduty-multibox` item is
  now always informational (`ok=true`) with a reminder to confirm the UI
  toggle; it no longer blocks preflight. Treat any AutoDuty multibox conflict
  as an operator check, not an automatic FAIL.
- Current AutoDuty config has `multibox.Host = true` persisted
  (MultiBox itself is not serialized). Ensure AutoDuty's Multiboxing toggle is
  **off** in the AutoDuty window on all clients before starting. Do not leave
  AutoDuty multibox configured on.
- Current profile has `Meta.DutyModeEnum=Regular`, `Meta.LoopTimes=99`,
  `DutyConfig.RotationPlugin=RotationSolverReborn`, `W2WJobs=Tanks`.
  The Echo overrides these only for the session (in-memory
  `PushConfigOverrides`: Regular, LoopTimes=1, W2WJobs=All,
  RotationPlugin=All, etc.). Verify rotation behaves as expected with Wrath
  Combo/BossMod on the test characters; `RotationPlugin=All` tries Wrath first
  if ready/AutoSetupJobs succeeds.
- `pluginConfigs/AutoDuty/paths/` contains several `(1044)` Praetorium paths
  (`(1044) The Praetorium.json`, `(1044) The Praetorium_BLU.json`, W2W
  variants). `AutoDuty.ContentHasPath(1044)` should be true.
- Config folders exist for WrathCombo, BossMod, BossModReborn and vnavmesh.
  Both BossMod and BossModReborn are installed; Echo's preflight detects the
  loaded provider (shared `BossMod.*` IPC prefix).
- Not verified: actual IPC method execution, addon callbacks, party-list
  semantics and AutoDuty queue/navigation behavior — require a live client.

## Preconditions (four-client machine)

- Four game clients running (same machine), four characters logged in, same
  world (v1 requirement), in world and not in a duty.
- Characters level 50+, item level 42+, **The Praetorium unlocked**.
- Required plugins loaded on all four clients:
  - AutoDuty (active fork) with path `1044`;
  - Wrath Combo (job auto-rotation ready, or AutoDuty `Wrath.AutoSetupJobs`
    enabled);
  - BossMod (or BossModReborn) and vnavmesh;
  - The Echo (dev plugin or packaged build).
- AutoDuty **Multiboxing is OFF** on every client. Check the AutoDuty config
  tab; if `Host=true` is persisted, keep Multiboxing off in session. Ensure no
  stray `AutoDutyPipe` exists.
- All four clients use the same Echo group name (default `TheEcho`), and no
  other leader is already listening on that pipe.
- Note the game's current UI scale to test window scaling (100/150/200%).

## 1 — Single-client UI/dev checks

1. Load/reload The Echo; check `/xllog` for no errors on load, reload or unload.
   Open `/theecho`; close and reopen the window; verify the window title/tab
   `The Echo` draws with no ImGui scope imbalance.
2. Click **Refresh preflight**. Expected: PASS list with no failures. Known
   informational detail possible: AutoDuty Host=true warning and config file
   absent vs present; fix any FAIL before continuing.
   - Inspect each check: character/world/level/unlock, AutoDuty IPC/stopped/path,
     config readable, multibox pipe, vnavmesh mesh ready, BossMod IPC,
     WrathCombo IPC + job ready.
   - Invalid group names (space/slash/too long) show an Action error, not a
     crash.
3. Role/UI checks:
   - **Become leader** → role header shows listening and `0/3 followers
     connected` (or expected count); **Change role** returns to role selection
     and releases the pipe (restart leader succeeds).
   - **Become follower** → header shows `Waiting for leader...`; start a second
     leader on another client and verify it connects; duplicate leader on the
     same pipe must show an action error, not crash.
   - Target runs input is enabled only while leader session is Idle; entering
     0/negative clamps/rejects to >=1.
4. Command fallback still works: `/theecho status`, `/theecho preflight`,
   `/theecho runs 3`, `/theecho leader|follower|off|start|stop`.

## 2 — Pre-session multi-client checks (4 clients, before Start)

1. Leader client: Become leader; open window; confirm listener active.
2. Three followers: Become follower; verify `Connected — leader: <name>` and
   leader window shows them in the peer table as connected.
3. Followers click **Start follower (arm)**: leader table shows `Armed` for all
   three and leader counters `3/3 followers armed`; **Start leader** becomes
   enabled.
4. Duplicate/full checks (optional): a fourth follower on the same group should
   receive a Welcome error and not appear as an armed member; same CID duplicate
   rejected. Disconnect one follower and verify leader marks it offline; when
   reconnecting it must re-arm.

## 3 — Full four-client happy path

Recommended first run: `N = 1` target runs; second run: `N = 2` to verify
reloop.

1. Leader window: target `1`, preflight PASS, verify peer table shows all
   three followers connected and Armed; Start leader enabled.
2. Leader clicks **Start leader**. Watch:
   - followers receive config; Prepare runs; preflight on each (if a follower
     fails preflight, leader must abort with its name/error in Last session /
     Action/Runtime error; fix and re-arm).
   - party formation: leader sends invites; followers accept only the leader's
     invite; unexpected parties are cleaned; peer states advance to Queuing
     once all four are in the party with leader as party leader.
   - AutoDuty queue starts from leader; followers click Commence on
     `ContentsFinderConfirm`; all four enter territory `1044`.
   - leader sends StartNavigation; followers run `AutoDuty.Run(1044,1,true)`;
     all four report AutoDuty navigating; phase Navigating.
   - wait for completion; all four DutyCompleted; AutoDuty leaves and stops;
     phase LeavingDuty → Stopping (or Queuing for reloop).
3. For `N=1`: all four stopped, leader Completed, `Last session: Completed;
   runs: 1; stop: TargetReached`; all four AutoDuty stopped and out of duty.
4. For `N=2`: after first run phase returns to Queuing and repeats; verify
   completed count reaches 2 and stops. Party is kept (per decision); no
   logout.
5. After stop: verify AutoDuty overrides were popped/restored (AutoDuty config
   file not left with Echo's session overrides; profile values reappear),
   followers show Stopped/out of duty, leader can start a new batch after
   followers re-arm.
6. Check `/xllog` on all four clients for exceptions, IPC errors, addon
   callback errors, and no stickiness of AutoDuty Stage/Stop.

## 4 — Failure injection (do after happy path)

| Scenario | How to inject | Expected |
| --- | --- | --- |
| Missing plugin / missing path | Disable vnavmesh or remove/rename a `(1044)` path on one client | Preflight FAIL naming check + detail; leader aborts/nothing starts; no crash |
| AutoDuty multibox accidentally on | Toggle AutoDuty Multiboxing on one client (or create AutoDutyPipe) | Preflight pipe check FAIL or Host warning; session abort with clear error; turn off and recover |
| Party invite ignored/declined | On one follower dismiss/decline the leader invite (or disable Echo briefly) | Leader retries with throttle; if not formed before Party timeout → Aborted with error; no partial queue |
| Queue pop declined/missed | Follower closes ContentsFinderConfirm / ignore pop | Leader Queue timeout or follower not in duty → Aborted; leader AutoDuty stopped; re-arm and retry |
| Follower StartNavigation fails | Temporarily block AutoDuty IPC / start AutoDuty manually before session | Follower reports Faulted/error; leader aborts and sends Stop to remaining; all cleanup |
| Follower disconnect mid-run | Close/kill one follower client during Navigating/LeavingDuty | Leader detects disconnect, stops leader AutoDuty, broadcasts Stop to connected followers; disconnected client stops local AutoDuty on transport loss; error names follower |
| Wipe/death once | Die/party wipe in Praetorium (or use a test pull) | AutoDuty DeathHelper revives/returns; run continues; repeated failure/timeout hits safety abort |
| Target change while active | Try editing target runs input during Preparing/Navigating | Input disabled; `/theecho runs N` returns error; target unchanged until Idle |
| Duplicate leader / duplicate follower | Start two leader roles on same pipe; connect same character CID twice | Second leader action error; duplicate Welcome error/rejection; no crash |
| UI scaling | Set Dalamud UI scale 100/150/200%, open window | Table/preflight child/inputs remain readable/scoped; no clip or ImGui assertion |

## Optional validation matrix (failure hardening)

Run these only when hardening/re-validating after changes; they are not
required for v1 acceptance. Record each as a row in the results table below.

| Case | Setup / injection | Expected behavior | What to capture |
| --- | --- | --- | --- |
| Missed queue pop | On one follower, decline/close `ContentsFinderConfirm` (or block it) while the leader queues; allow timeout or retry | Follower never reports `InDuty`; leader's `Queuing` phase times out or aborts naming the missing peer; leader stops AutoDuty, broadcasts Stop to connected followers; no partial run is counted | Leader `Last session` phase/error, follower phase, `/xllog` around queue pop |
| Follower disconnect mid-session | Kill/close one follower during `Navigating` or `LeavingDuty` | Leader detects pipe disconnect, aborts session, stops its own AutoDuty and broadcasts Stop to connected followers; disconnected client cleans local AutoDuty/transport state; error names the lost follower; after reconnect it must re-arm and a new session starts cleanly | Leader error/phase, follower transport/local cleanup log, reconnect + re-arm result |
| Wipe / death once | Die or force one party wipe in Praetorium, then let AutoDuty death/revive handling recover (if wipe repeats beyond failure budget, expect safety abort) | AutoDuty's DeathHelper handles the single death/wipe and resumes path; Echo does not abort on one death; repeated deaths/timeouts eventually hit the failure/time safety path with clear stop reason | `DutyCompleted`, death/revive log lines, final `StopReason` |
| Repair failure — no dark matter | Set repair location to **Self repair**, set trigger above a damaged gear piece's condition, and use up/remove the required dark matter (or use a character that cannot self-repair) | AutoDuty repair helper cannot restore condition; Echo logs `Repair check triggered`, then `Repair failed: ...` or times out; peer reports `Faulted`; leader aborts/stops all clients instead of looping; no queued run | Lowest gear %, repair log lines, Faulted/Abort error, AutoDuty cleanup |
| Repair failure — bad/missing NPC | Choose a city repair NPC on the leader, then make it unavailable on one follower (e.g. follower AutoDuty repair-NPC list lacks that DataId or path/travel to NPC is blocked); or let travel/repair time out | Follower reports `AutoDuty repair NPC not found on this client: <name> (#id)` or repair timeout/condition-still-low error; leader aborts with the peer error and stops cleanly; no hang | NPC DataId/name, repair start/poll log, leader abort error |
| UI scaling | Test Dalamud window scale at 100%, 150% and 200% with the full leader dashboard open (two-column setup/status, dependency matrix 4-client columns with tooltips, searchable repair NPC combo, peer table, preflight child) | Controls and labels remain readable/clickable, combos/table/preflight scroll without clipping or overlap, no duplicate ImGui IDs/assertions in `/xllog` | Screenshot or note per scale; `/xllog` assertion check |

## 5 — Results record

Fill after running on the four-client machine:

| Date | Test | Client(s) | Result | Notes / log lines |
| --- | --- | --- | --- | --- |
| 2026-12-23 | Single-client load/reload/preflight | | PASS | |
| 2026-12-23 | Role selection/pipe/leader/follower | 4 | PASS | |
| 2026-12-23 | 4-client pre-session arm/table | 4 | PASS | |
| 2026-12-23 | Happy path N=1 | 4 | PASS | Completed + force exit verified |
| 2026-12-23 | Happy path N=3 reloop | 4 | PASS | 3 consecutive runs, no hiccups; follower re-arm fix verified |
| 2026-12-23 | Stop cleanup/overrides restored | 4 | PASS | |
| 2026-12-23 | AutoDuty selected path transfer | 4 | PASS | Leader W2W path delivered to reset followers |
| 2026-12-23 | Auto repair before/after each run | 4 | PASS | Trigger %, Self/NPC selection validated |
| 2026-12-23 | Run completion notifications | leader | PASS | Stop-condition met/not-met message |
| | Party invite failure/retry | | | |
| | Optional: missed queue pop | | | |
| | Optional: follower disconnect mid-session | | | |
| | Optional: wipe/death once | | | |
| | Optional: repair failure (no dark matter) | | | |
| | Optional: repair failure (bad/missing NPC) | | | |
| | Optional: UI scaling 100/150/200% | | | |

## Live findings (2026-12-23)

First four-client run completed the dungeon but exposed an exit/reloop bug:
two followers remained inside moving into walls after `DutyCompleted`, the
leader sat in `LeavingDuty` and timed out after two minutes, and followers
reported `StartingNavigation` throughout. Root cause: Echo waited for
AutoDuty's own path-finish exit; a stuck/out-of-sync AutoDuty path never
reaches `DoneNavigating`, so `CheckFinishing` never leaves. Also AutoDuty's
`StopAndResetAll` pops session config overrides, so a reloop needs to
re-push them.

Fixes applied in runtime:
- `PollLeader` / `PollFollower` track entry into `LeavingDuty` / local
  `Leaving` phase; if the instance is still in territory 1044 or AutoDuty is
  not stopped after a 2-second grace, Echo calls `AutoDuty.Stop` + the
  `/ad exitduty` fallback every 2 seconds until it leaves. Abort/Stop still
  works as a backstop.
- Follower state reports now advance `StartingNavigation` → `Navigating` →
  `Leaving` based on observed `AutoDutyNavigating` / `DutyCompleted` (instead
  of staying `StartingNavigation`).
- Session overrides are re-applied (in-memory `PushConfigOverrides` +
  `SetLevelingMode(0)`) before every leader queue and follower
  StartNavigation, because AutoDuty pops overrides on stop.
- Watch verification: rerun N=1 and N=2; confirm all four leave within a few
  seconds of completion, **Last session** reaches Completed/Queued, and the
  second run still has AutoDuty overrides active.

## Live finding 2 (2026-12-23) — path desync between leader and reset followers

Logs from `assets/` showed the four clients were on **different AutoDuty path
files**:

- Leader's older profile (`Migrated`) had `Meta.PathSelectionsByPath` for 1044
  selecting `(1044) The Praetorium - W2W 20241027 Ritsuko.json` for its job
  (`Selecting path 0 from 5`; first MoveTo `186.77, 186, -29.41`).
- Followers were reset to clean AutoDuty data. Their `paths/` only had the
  current upstream `(1044) The Praetorium.json` (the W2W files were removed
  upstream / absent after reset), and their fresh profile had no path mapping,
  so they selected the regular path (first MoveTo `159.29, 185.78, -4.95`).
- Leader pulled the first pack before followers reached their regular-path
  step; followers entered `Waiting For Combat` and stopped pathing. Party
  teleports/terminals then moved them physically ahead while their AutoDuty
  path index remained at old steps; they repeatedly tried to run back to old
  coordinates (vnavmesh pathfind from e.g. Y=76 or Y=-104 back to Y=185,
  `Stuck pathfinding`, navmesh rebuilds, `Return action not available`) and were
  minutes behind. Only after manual area teleports did they finish.
- Note: each client here used a separate data directory
  (`AltData/Alt1..3/pluginConfigs`) — plugin configs are not necessarily shared
  across instances.

Fix applied:
- New `AutoDutyPathSelector` (`TheEcho/Local`) uses ECommons
  `DalamudReflector` + reflection on AutoDuty's live `ConfigurationMain` /
  current profile `Meta.PathSelectionsByPath` to force territory `1044` to
  `(1044) The Praetorium.json` with `JobWithRole.All` for every job on every
  instance (auto duty IPC cannot set dictionary config values). The previous
  mapping is saved and restored on cleanup/role change.
- `EchoRuntime.ApplySessionOverrides` applies the path selector along with
  `PushConfigOverrides` + `SetLevelingMode(0)` before Prepare/QueueRun/
  StartNavigation; failure aborts with an explicit error instead of desyncing.
- Preflight adds `AutoDuty preferred path file present` checking the sibling
  `AutoDuty/paths/(1044) The Praetorium.json` file.
- Also `ECommonsMain.Init(..., ECommons.Module.DalamudReflector)` enabled so the
  reflector is initialized.
- Leader window adds an **AutoDuty path** dropdown listing the local
  `AutoDuty/paths/(1044)*.json` files (preferred regular path always listed).
  The choice is frozen into `SessionConfig.PathFileName` for the session and
  pushed to all four clients by `AutoDutyPathSelector`; changing it is disabled
  while a session is active, and preflight checks the selected file exists
  locally. The leader also sends the selected path JSON (base64 in
  `SessionConfig.PathFileBase64`); each follower writes it into its own
  `AutoDuty/paths/` before preflight/apply, so reset follower data directories
  no longer need the W2W path files preinstalled.
- Rerun N=1/N=2 live and confirm `/xllog` shows `Forced AutoDuty path selection
  for territory 1044: <selected path>` on all four clients and that
  all four follow the same first MoveTo/terminal sequence together.

## Additions for final validation (2026-12-23)

### Run completion system notifications
- Leader window checkbox **Run completion notifications** (default ON).
- After every completed run the leader shows a Dalamud system notification
  (`The Echo — Run X/Y completed — stop condition met (...)` or
  `... stop condition not met (N run(s) remaining).`) and logs
  `Echo run completed: ...`.
- Verify: toggle OFF → no system notification but log line still appears;
  toggle ON → one notification per completed run; final run reports
  `stop condition met (target runs reached)`.

### Auto repair check (leader → all four instances)
- Leader window controls: **Auto repair gear** checkbox (default ON), trigger
  slider `<= 0..99%`, and **repair location** combo (`Self repair`,
  `Grand Company inn`, or any AutoDuty city repair NPC with its territory).
- Session config carries `RepairSettings`; leader checks local lowest equipped
  gear condition before the first run (after party formation) and after every
  run (before next loop queue or final stop), and followers do the same from
  the same command. No repair runs when lowest gear % is above the trigger;
  otherwise Echo invokes AutoDuty's `RepairHelper` with the selected settings
  and waits until all four report `Repaired` before continuing.
- Verify: trigger with gear at 100% → all log `Repair check passed` and proceed
  immediately; lower a gear piece below trigger and run Self repair → all four
  log `Repair check triggered`, repair, log `Repair completed: lowest gear
  100%`; lower below trigger and choose a city NPC → AutoDuty travels and
  repairs, then queues next run; a missing NPC/no dark matter/no gil/timeout
  produces a visible failure/abort instead of hanging.

## Known limitations to watch during verification

- No step-level AutoDuty sync: run-level gating only; watch for a lagging
  follower at Praetorium walls/transitions. If it only starts late, Echo's
  StartNavigation gating should cover it; if it diverges mid-path, report.
- Leader may begin navigating slightly before followers finish loading
  (AutoDuty starts on its own DutyStarted); note if this matters.
- Addon callback indices / `InfoProxyPartyInvite` fields are pinned-source
  derived; if invite/queue acceptance misbehaves, capture `/xllog` and the
  addon names/state.
- `/ad exitduty` fallback for stop/abort must be verified live; AutoDuty
  command availability may differ from source.
- `PushConfigOverrides` payload serialization over `object` IPC must be
  verified live (if overrides don't apply, follower/leader preflight may still
  pass while AutoDuty uses wrong profile values — inspect AutoDuty config/stage).
- `IPartyList.PartyLeaderIndex`/self-inclusion semantics may differ from the
  assumed mapping; party formation timeout/Last session error will reveal it.
- Shared `pluginConfigs` writes: four processes share AutoDuty config; overrides
  suppress saves while active, but verify no concurrent-write errors in logs.
- Same-world only for v1; cross-world invite path is implemented as fallback
  but untested.
- Auto repair reuses AutoDuty's `RepairHelper` and `RepairNPCHelper.RepairNPCs`
  through reflection (same pattern as path override); verify the selected NPC
  list loads and `/xllog` shows expected `Repairing`/`Repaired` transitions.
- Repair after the final run happens before stopping, so a broken repair
  (missing dark matter / unreachable NPC) can delay or abort session stop.
