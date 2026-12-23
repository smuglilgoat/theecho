# 03 — AutoDuty (active fork)

Primary source: `erdelf/AutoDuty` at commit
`322b439b8252352e874a2d6caac9da67ee69bba7` (2026-12-22), Dalamud API 15.
Archived `ffxivcode/AutoDuty` (`53f4e74`, 2026-01-24) was inspected only to
confirm older multibox code. **AutoDuty has no explicit license**
(default copyright) — do not copy its source into The Echo; interact through
its public Dalamud IPC and documented config behavior.

## What AutoDuty does by itself

- Loads duty metadata from Lumina (`ContentHelper.PopulateDuties`), maintains
  paths downloaded from
  `https://raw.githubusercontent.com/erdelf/AutoDuty/refs/heads/master/AutoDuty/Paths/`
  into its plugin config `paths/` directory (`FileHelper`/`Patcher`).
- Runs one or more loops (`Run(territoryType, loops, startFromZero, bareMode)`):
  - sets `AutoDutyMode.Looping`, `LoopTimes`, Stage `Looping`;
  - if not in duty: runs `Loop.Pre` actions and queues via `QueueHelper`;
  - waits for `IDutyState.IsDutyStarted` and vnavmesh ready, then navigates
    the AutoDuty path through vnavmesh;
  - on combat/death/revive handles path/wait, and through BossMod/Wrath IPC
    enables rotation/AI;
  - at path end (`DoneNavigating` → `CheckFinishing`) exits the duty if
    `AutoExitDuty` or more loops remain; after leaving, `TerritoryChanged`
    triggers next loop or final stop (`LoopsCompleteActions` → Stage
    `Stopped`).
- Needed plugins at runtime: BossMod, vnavmesh, and a rotation plugin
  (WrathCombo, RotationSolverReborn, or BossMod AutoRotation). The manifest
  description says so; `PreStageChecks` returns early if BossMod/vnavmesh IPC
  is missing.
- ECommons is used internally (its fork) for TaskManager, EzConfig, ImGui,
  addons, etc. We only consume the IPC/config surface.

## AutoDuty IPC provider (`AutoDuty/IPC/IPCProvider.cs`)

`EzIPC.Init(this)` default prefix is `AutoDuty` (`Svc.PluginInterface.InternalName`).
Registered gates (all in-process Dalamud IPC):

| Channel | Signature | Behavior |
| --- | --- | --- |
| `AutoDuty.Run` | `(uint territoryType, int loops = 0, bool bareMode = false) -> void` | Sets `AutoDutyMode.Looping`; calls `Plugin.Run(territoryType, loops, startFromZero: true, bareMode)`. With `territoryType > 0` and leveling disabled, selects that content; if already in duty (`InDungeon`), skips queue and waits DutyStarted/NavReady then starts navigation. `loops = 0` leaves existing `LoopTimes`. |
| `AutoDuty.Start` | `(bool startFromZero = true) -> void` | `Plugin.Run(Svc.ClientState.TerritoryType, 1, startFromZero)`. Useful when already in a duty; resets path index if `startFromZero` true. |
| `AutoDuty.Stop` | `() -> void` | Sets `Plugin.Stage = Stage.Stopped`; triggers `StopAndResetAll` (pops config overrides, releases Wrath lease, disables BossMod presets, stops helpers, restores general settings). |
| `AutoDuty.IsNavigating` | `() -> bool` | `States.HasFlag(PluginState.Navigating)` |
| `AutoDuty.IsLooping` | `() -> bool` | `States.HasFlag(PluginState.Looping)` |
| `AutoDuty.IsStopped` | `() -> bool` | `Stage == Stage.Stopped` |
| `AutoDuty.ContentHasPath` | `(uint territoryType) -> bool` | Path dictionary contains territory (file loaded). |
| `AutoDuty.GetConfig` | `(string config) -> string` | `ConfigHelper.GetConfig`: `FindConfig` on current `ConfigurationProfileV2`, returns `.ToString()`; empty string on failure/dangerous type. |
| `AutoDuty.SetConfig` | `(string config, object setting) -> void` | `ConfigHelper.ModifyConfig`: strings, `string[]`/`JArray` for lists; **calls `ConfigurationProfileV2.Save()`** (writes shared config file). Provider parameter is typed `object`, so cross-plugin caller must match `object` generic and the payload is JObject/string/string[] after serialization. |
| `AutoDuty.PushConfigOverrides` | `(object overrides) -> bool` | Accepts `Dictionary<string,string>` or `JObject`; uses `ConfigHelper.FindConfig` on current profile; stores previous values in static `Active`; sets new values; returns false and reverts if any key fails. Does **not** call Save. |
| `AutoDuty.PopConfigOverrides` | `() -> bool` | Restores previous values and clears overrides. AutoDuty calls this in `StopAndResetAll`. |
| `AutoDuty.ListConfig` | `() -> void` | Logs config list to Dalamud log; not needed. |
| `AutoDuty.SetLevelingMode` | `(int mode) -> void` | `0=None, 1=Support, 2=Trust_Group, 3=Trust_Solo`; call `0` to ensure normal duty selection. |
| `AutoDuty.PluginConfig` | `(string name, bool enable) -> void` | Activates/deactivates a cloned profile by plugin consumer name. |
| `AutoDuty.RunForPlugin` | `(string pluginName, uint territoryType, int loops = 0, bool bareMode = false) -> void` | Like `Run` with a dedicated profile. Not needed for Echo. |
| `AutoDuty.WrathComboCallback` | `(int reason, string s) -> void` | Wrath cancellations; internal. |

Notes:
- `FindConfig` traverses nested properties from the **current profile** only.
  It does not reach `ConfigurationMain.Instance.multibox` (which is on the
  root `ConfigurationMain`, not `ConfigurationProfileV2`), nor plugin-wide
  fields. Profile-addressable keys include e.g.
  `Meta.DutyModeEnum`, `Meta.LoopTimes`, `Meta.Unsynced`,
  `DutyConfig.OverridePartyValidation`, `DutyConfig.AutoExitDuty`,
  `DutyConfig.OnlyExitWhenDutyDone`,
  `DutyConfig.AutoManageRotationPluginState`,
  `DutyConfig.AutoManageBossModAISettings`,
  `DutyConfig.RotationPlugin`, `DutyConfig.Wrath.AutoSetupJobs`,
  `DutyConfig.BossMod.*`, `Loop.*`, `SelectedTrustMembers`.
- `ConfigHelper.ConvertConfigValue`: strings pass through; enums parse
  case-insensitively by name; nullable and `IConvertible` use invariant
  culture; string lists accept `set/add/del/insert` words in command form
  (when called through `SetConfig(config, string[])`). `PushConfigOverrides`
  does **not** support list properties (fails if a list config is overridden).
- ECommons.IPC in our read-only clone (`be22c407...`) contains a typed
  `AutoDutyIPC` subscriber class but is missing the newer override methods;
  older channel names/signatures in it match the provider. We can write our
  own small typed wrapper using Dalamud `GetIpcSubscriber` or ECommons EzIPC.

## AutoDuty config file and profile resolution

- EzConfig default factory is AutoDuty's `AutoDutySerializationFactory`, whose
  `DefaultConfigFileName` is `AutoDutyConfigV2.json`. It is saved under
  AutoDuty's `EzConfig.GetPluginConfigDirectory()` (Dalamud plugin config
  folder for InternalName `AutoDuty`).
- Root `ConfigurationMain` (`[JsonObject(MemberSerialization.OptIn)]`) has
  `profileData` (profiles with `Name`, `guid`, `CIDs`, `Config`),
  `DefaultConfigName`, `charByCID`, `playlists`, `dutyCountSinceReset`,
  `stats`, and `multibox`. Profile object `ConfigurationProfileV2` uses
  OptOut serialization and contains `Meta`, `DutyConfig`, `Loop`, `Overlay`,
  `Log`, `SelectedTrustMembers`.
- On login/start `SetProfileToDefault` picks the profile whose `CIDs` contains
  the local `Player.CID`, else `DefaultConfigName`, else bare profile. Thus
  the four characters can have different active profiles; Echo must apply its
  session values as per-process overrides (or set the same on every profile)
  rather than assuming one profile.
- `ConfigurationMain.Save()` returns without writing while
  `ConfigOverrideHelper.HasOverrides` is true. On `Stop()` overrides are popped
  and normal saving resumes. `SetConfig` (not override) saves immediately and
  triggers `ConfigurationProfileV2.Save()`, so Echo should avoid `SetConfig`
  on all four processes; use `PushConfigOverrides` (and fallback `/ad cfg`
  command only if needed).

## AutoDuty queue flow (`Helpers/ActiveHelpers/QueueHelper.cs`)

- `Plugin.Queue(content)` enqueues `QueueHelper.Invoke(content, Meta.DutyModeEnum)`.
- For `DutyMode.Regular`, `QueueRegular`:
  - computes `ShouldBeUnSynced` from `Meta.Unsynced` for Regular/Trial/Raid,
    sets `ContentsFinder.Instance()->IsUnrestrictedParty`;
  - opens `AgentContentsFinder.Instance()->OpenRegularDuty(_content.ContentFinderCondition)` if the contents finder addon is not open;
  - selects the matching duty list row via `AddonHelper.FireCallBack(..., 3, index)`;
  - checks `AgentContentsFinder.Instance()->SelectedDuty.Id` and selected
    content list; clicks join via `FireCallBack(addon, true, 12, 0)`;
  - if `MultiboxUtility.Config is { MultiBox: true, Host: true }`, calls
    `MultiboxUtility.Server.Queue()` to tell clients to accept the pop.
- `QueueHelper.InvokeAcceptOnly()` is used by AutoDuty multibox clients: sets
  `_dutyMode = None`, starts the helper; its update checks
  `ContentsFinderConfirm()` every 250ms (which fires callback 8 on
  `ContentsFinderConfirm`) even when `_dutyMode == None`, so it acts as a
  queue-pop accepter. **This is not exposed via IPC.** If Echo does not use
  AutoDuty multibox, Echo must accept the duty pop itself (see 06).
- `QueueHelper` stops when `InDungeon` or territory matches the queued
  content; otherwise stays running while queue UI is being worked.

## AutoDuty run/exit/reloop flow

- `Run` aborts its task manager, sets `Stage=Looping`, `States|=Looping`,
  calls `SetGeneralSettings(false)` (disables YesAlready/Pandora overrides
  as needed, sets BossMod basics via transient/config), `VNavmesh.SetMovementAllowed(true)`.
- `Run` if `InDungeon` already: skips queue/pre-loop entirely; enqueues waits
  for `DutyStarted` + `vnavmesh.Nav.IsReady`, then `StartNavigation`.
- After queue/duty start: waits, then `StartNavigation(startFromZero)` resets
  `indexer` to 0 if asked and begins navigation; `Stage` reads path actions.
- `StageReadingPath` handles action tags, conditions, movement, combat waits,
  BossMod range; `DeathHelper` handles death/revive and shortcuts; path
  end triggers `DoneNavigating()` → `CheckFinishing()`.
- `CheckFinishing`: if `AutoExitDuty || currentLoop < LoopTimes`, and not
  stopped/paused, and (`!OnlyExitWhenDutyDone || dutyState == DutyComplete`),
  and not navigating → `ExitDutyHelper.Invoke()` and disables rotation/BossMod
  preset. Else sets `Stage=Stopped`.
- `ExitDutyHelper`: opens `ContentsFinderMenu` agent and fires callbacks;
  `SelectYesno` callback confirms leave.
- On `TerritoryChanged` out of duty: if `currentLoop < LoopTimes` (or Playlist),
  it starts `LoopTasks` to requeue; else `LoopTasks(false)` runs termination
  and `SetStageStopped` via scheduler. `Loop.Pre/Between/Termination` actions
  are invoked unless `bareMode` disables them. `LoopsCompleteActions` runs
  termination actions and sets Stage Stopped.
- `Stage.Stopped` runs `StopAndResetAll`: pops overrides, deactivates
  plugin profile, restores bareMode flags, clears task manager, disables
  BossMod presets if managed, stops vnavmesh, stops active helpers, releases
  Wrath lease, resets action text.
- `DeathHelper` calls `MultiboxUtility.IsDead(...)`; with multibox off this is
  a no-op; AutoDuty's own death handling still works.

## AutoDuty multibox implementation (what is broken)

Source: `AutoDuty/Multibox/{MultiboxUtility.cs, NamedPipeTransport.cs,
TcpTransport.cs, MultiboxTransport.cs}` and call sites in `AutoDuty.cs`.

### Configuration

`MultiboxConfiguration` (on root `ConfigurationMain.Instance.multibox`):

| Member | Serialized? | Default | Meaning |
| --- | --- | --- | --- |
| `MultiBox` | **No** (`[JsonIgnore]` on property and backing field) | `false` | Per-session toggle; setter calls `MultiboxUtility.Set(value)`. |
| `Host` | yes (public property) | `false` | This instance is the pipe server/host. Persisted. |
| `SynchronizePath` | no (`internal`) | `true` | Host sends path actions to clients. |
| `PipeName` | yes | `"AutoDutyPipe"` | Named pipe name. |
| `ServerName` | yes | `"."` | Named pipe server name. |
| `TransportType` | yes | `NamedPipe` | `NamedPipe` or `Tcp`. |
| `ServerAddress` / `ServerPort` | yes | `"127.0.0.1"` / `1716` | TCP settings. |

- `MultiBox` is not persisted; after plugin load it is `false` (default).
  `Host` persists, so a previous host instance can come back with `Host=true`.
- `MultiboxUtility.Set(on)`:
  - if on, sets `Meta.DutyModeEnum = Regular`;
  - calls `Plugin.SetGeneralSettings(true)` (odd on enable: this restores
    general settings rather than applying run settings);
  - calls `Server.Set(on)` if Host, else `Client.Set(on)`.
- `SetGeneralSettings(true)` early-returns when `Meta.multibox.MultiBox` is
  true (`if (on && ConfigurationMain.Instance.multibox.MultiBox) return;`) so
  AutoDuty doesn't restore settings while multibox is active.
- `ClientState_TerritoryChanged`: when MultiBox on, client (non-host)
  automatically calls `Run(t, 1)` on entering any AutoDuty content; host
  calls `Server.ExitDuty()` on leaving any duty.
- `MultiboxUtility.Set` / config not exposed via IPC (`GetConfig`/`SetConfig`
  only see profile, not `ConfigurationMain.multibox`). Echo cannot reliably
  toggle it through IPC.

### Wire protocol

- Transport: named pipe default `AutoDutyPipe` (max 8 servers) or TCP
  loopback port 1716. `NamedPipeTransport` in the active fork creates
  `NamedPipeServerStream` instances with `PipeTransmissionMode.Message`;
  AutoDuty writes/reads its own 2-byte big-endian length + UTF-16
  (`UnicodeEncoding`) frame (`StreamString`), max 65535 bytes/message.
- Auth handshake: server sends `AD_Server_Auth!`, client responds
  `AD_Client_Auth!`, client sends
  `CLIENT_CID|<cid>|<name>|<worldId>`, server may reply `PARTY_INVITE`.
- Heartbeats: client sends `KEEP_ALIVE` every 10s; server replies
  `KEEP_ALIVE received`; server sends `KEEP_ALIVE` if a connection has been
  idle >15s. `DateTime` arrays track liveness but there is no explicit
  stale-disconnect enforcement beyond socket errors.
- Control messages: `DUTY_QUEUE`, `DUTY_EXIT`, `DEATH`, `UNDEATH`,
  `DEATH_RESET`, `PATH_STEPS|<json>`, `STEP_COMPLETED`, `STEP_START|<index>`,
  unknown messages echo back an error text.
- Server keeps `clients[index]`, `streams[index]`, per-client send queue and
  keeps `MAX_SERVERS=8` slots; `ConnectedClients` excludes null slots.

### Multibox behavior and defects observed at the pin

1. **Party invitation race / auto-leave bug**
   - On receiving `CLIENT_CID`, server sets `clients[index]` then schedules
     `InfoProxyPartyInvite.InviteToParty`/`InviteToPartyContentId` via
     `Framework.RunOnTick`; the scheduled lambda dereferences
     `clients[index]!` (can be null if the client disconnected) and sends
     `PARTY_INVITE` back on the client's stream.
   - Client's `PARTY_INVITE` handler schedules a repeating 500ms action (with
     no deschedule on failure) that:
     - checks `if (UniversalParty.Length > 1) { PartyHelper.LeaveParty(); return; }`
       — a duplicate invite message (or being in any party) makes the client
       **leave the party** instead of accepting;
     - only clicks Yes if `SelectYesno` is ready and its text contains the
       inviter's `Utf8String` name; otherwise clicks No (or waits/retries);
     - relies on `InfoProxyPartyInvite.Instance()->InviterName` and
       `InviterWorldId` state; name text comparison can fail on formatting.
   - `AllInParty()` exists but is unused; server never verifies all three
     clients are actually in the party before queueing.
   - No retry limit/backoff for invite failures; invite can happen while
     client is still loading/entering world, or when client already has a
     pending invite.
2. **Client path is lost/never loaded (PATH_STEPS race)**
   - `LoadPath()` on a multibox client with `MultiBox && SynchronizePath &&
     !Host` does **nothing**; the client clears nothing but never loads its
     local file and never receives the host's actions unless the one-shot
     `PATH_STEPS` message arrives after connection.
   - Host sends `PATH_STEPS` only once, inside `LoadPath()` after the host
     enters the duty, to currently connected clients; there is no ack, no
     re-send, no queue for late joiners. A client that enters the duty
     before the host, connects late, or misses the frame has empty
     `Actions`. `Run(t,1)` on territory change then waits for
     `DutyStarted`/`NavReady` and `StartNavigation` cannot navigate an empty
     path; the instance appears to "not launch the path at all".
   - Even if `PATH_STEPS` arrives later, there is no restart; client only
     restarts navigation on `STEP_START`.
3. **Step barrier deadlocks / incomplete-group false success**
   - `MultiboxBlockingNextStep` setter: host entering `Reading_Path` sets
     `stepBlock=true` and calls `CheckStepProgress`; clients entering
     `Reading_Path` send `STEP_COMPLETED`. Host unblocks when
     `ConnectedClients.All(x => stepConfirms[x.Index]) && stepBlock` (plus a
     treasure exception). "All" means **all currently connected clients**,
     not all three expected followers; `AllInParty`/party count is unused, so
     if one client failed to connect, host proceeds with 3 players or fewer;
     clients not connected never get path/step messages and never sync.
   - `CheckStepProgress` resets `stepConfirms` for all slots and sends
     `STEP_START|index`. If a client misses `STEP_COMPLETED` (or never reaches
     `Reading_Path` because it has no path), host stays at "Waiting for
     clients" indefinitely. No timeout.
   - `STEP_START` handler sets `indexer = step`, `stepBlock=false`,
     `Stage = Idle; Stage = Reading_Path`; depends on path already present.
   - The host sends path only after `LoadPath`; if clients enter duty at
     different times, the barrier can block before path delivery.
4. **Death sync is inverted**
   - `MultiboxUtility.IsDead(bool dead)` starts with
     `if (Config.MultiBox) return;` (both archived and active fork).
     Therefore when multibox is on, `DeathHelper` calls it and immediately
     returns; death/undearth messages are never sent/received for the entire
     session. The intended guard is the opposite (return when not
     multibox). This is a concrete source bug.
5. **Startup/shutdown races**
   - `Client.Set(on)` starts a background connection thread; no state
     machine prevents duplicate threads on rapid toggles; `clientCts` is not
     disposed. `NamedPipeTransport.ConnectToServerAsync` waits on pipe
     connection; if server never starts, client thread remains blocked until
     cancellation.
   - `Server.Set(true)` `StartServer`/`AcceptLoop`; `StopServer` cancels and
     disposes; `NamedPipeTransport.StopServer` uses `Task.WaitAll(connectTasks)`
     which can block if cancellation isn't observed; there is no clean
     reconnect/resync path.
   - Server's `PARTY_INVITE`/`CLIENT_CID` handler only triggers on client
     identity message; a client reconnecting does re-send identity, but
     stale client slots/step flags may persist until disconnect cleanup.
6. **Not controllable through IPC**
   - No IPC method reads or sets `MultiboxConfiguration`; `GetConfig` /
     `SetConfig` resolve on `ConfigurationProfileV2` only. The only ways to
     change multibox settings are AutoDuty's own UI or editing its config file
     while AutoDuty is not running. `MultiBox` is not serialized at all;
     `Host` is persisted and can be stale from a previous session.
   - `SetConfig` calls `ConfigurationProfileV2.Save()` (shared file write
     from four processes); avoid for multi-instance setup.

### Conclusion for The Echo

Do **not** rely on AutoDuty's multibox layer for party, queue, path or step
sync. Use AutoDuty as a per-instance path runner through its IPC:
`PushConfigOverrides` for profile settings, `Run(1044, 1, bareMode: true)`,
`Stop`, and state queries. The Echo owns the cross-process protocol, party
formation, duty-pop acceptance, synchronized AutoDuty start, exit/reloop and
stop conditions. See 05 for the proposed replacement and 07 for risks.

## Useful AutoDuty defaults observed

- `DutyMode` default in a new profile is `Support`; `AutoDutyMode` default is
  `Looping`; `LoopTimes` default `1`; `DutyConfig.AutoExitDuty` default
  `true`; `OnlyExitWhenDutyDone` default `false`;
  `AutoManageRotationPluginState` default `true`;
  `AutoManageBossModAISettings` default `true`;
  `OverridePartyValidation` default `false`; `Unsynced` default `false`;
  `RotationPlugin` default `All`.
- Default `bareMode` is false; Echo should pass `bareMode: true` to skip
  AutoDuty's Pre/Between/Termination loop actions (Echo runs its own loop).
  The `Run` IPC sets `startFromZero: true` unconditionally.
- Default profiles may have `Loop.Pre/Between/Termination` enabled; bareMode
  handles disabling them for the run and AutoDuty restores on stop.
