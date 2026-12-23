# 04 — Wrath Combo, BossMod and vnavmesh contracts

The Echo should not reimplement rotation/UI fragments these plugins already
own. AutoDuty already manages them per its config; Echo's job is to verify
they are present/ready and avoid interfering.

## Wrath Combo

Pinned reference: `wrathcombo` skill snapshot (WrathCombo `main` at `a457838`,
version `1.0.4.27`, API library `0.5.8`, reviewed 2026-11-13).

- Provider registers `WrathCombo.<method>` through EzIPC. Important gates:
  - `IPCReady() -> bool`
  - `RegisterForLeaseWithCallback(string internalPluginName, string pluginName, string? ipcPrefixForCallback) -> Guid?`
  - `SetAutoRotationState(Guid lease, bool enabled) -> SetResult`
  - `GetAutoRotationState() -> bool`
  - `IsCurrentJobAutoRotationReady() -> bool`
  - `SetCurrentJobAutoRotationReady(Guid lease) -> SetResult`
  - `ReleaseControl(Guid lease) -> void`
- Leases identify the consumer plugin (`internalPluginName` must match loaded
  plugin's InternalName). AutoDuty uses `"AutoDuty"` as both name and prefix;
  Echo must **not** register a competing lease while AutoDuty owns rotation
  for the run.
- `SetResult` values and meanings (wrapper/API): `Okay=0`, `OkayWorking=1`,
  `IPCDisabled=10`, `InvalidLease=11`, `BlacklistedLease=12`,
  `Duplicate=13`, `PlayerNotAvailable=14`, `InvalidConfiguration=15`,
  `InvalidValue=16`, `IGNORED=-1`. AutoDuty checks these and disables its
  auto-manage on blacklist/manual cancel.
- Wrath auto rotation config options AutoDuty sets when AutoDuty manages it
  (`AutoManageRotationPluginState=true`): in-combat-only off, AutoRez true,
  AutoRezDPS true, IncludeNPCs true, OnlyAttackInCombat false, AutoCleanse
  true, DPS/healer targeting modes from AutoDuty config, AlwaysHardTarget
  true, UnTargetAndDisableForPenalty true, IgnoreRangeInBoss true, variant
  ready for job. It also calls `SetCurrentJobAutoRotationReady` if
  `DutyConfig.Wrath.AutoSetupJobs=true` and the job isn't already ready.
- The Wrath skill warns: `SetCurrentJobAutoRotationReady` is a broad job
  setup that can select Simple mode / enable many options; it needs an
  explicit product choice. AutoDuty's own `AutoSetupJobs=true` default does
  this when AutoDuty runs. Echo should surface that fact in preflight but let
  AutoDuty do it (or require jobs pre-configured before start if operator
  wants no automatic job setup).
- Wrath cancellation callback: AutoDuty registers a callback under its own
  prefix (`AutoDuty.WrathComboCallback`), handled internally by AutoDuty IPC
  provider. Echo doesn't need to subcribe.
- For preflight, Echo can call read-only `WrathCombo.IPCReady()` and
  `WrathCombo.IsCurrentJobAutoRotationReady()`. If false and AutoDuty's
  `AutoSetupJobs` is true, allow start and rely on AutoDuty; if false with
  AutoSetupJobs false, report preflight failure. Do not set options/leases
  directly from Echo unless explicitly changed later.

## BossMod (awgil / VBM)

Pinned reference: `bossmod` skill snapshot (`c50e67f`, version `7.5.8.2`,
reviewed 2026-11-13). Note there is also a `BossModReborn` fork registering
under the same `BossMod.` prefix; identify which plugin is loaded
(`BossMod` vs `BossModReborn` internal names) before assuming behavior.

- Provider registers `BossMod.*` via Dalamud IPC. Key gates:
  - query: `BossMod.HasModuleByDataId(uint) -> bool`,
    `BossMod.Configuration(IReadOnlyList<string> args, bool save) -> List<string>`,
    `BossMod.Configuration.LastModified() -> DateTime`,
    `BossMod.Configuration.DisableModule(string, bool) -> bool`,
    `BossMod.Rotation.GetActiveModules() -> List<string>`,
    `BossMod.Rotation.IsAutorotationActive() -> bool`,
    `BossMod.Rotation.IsAutoTargetActive() -> bool`,
    `BossMod.AI.IsEnabled` / `BossMod.AI.IsAutoTargetEnabled` (read-only).
  - presets: `BossMod.Presets.ListAll`, `Get`, `Create`, `Delete`,
    `GetActive`, `GetActiveList`, `SetActive`, `SetActiveList`, `Activate`,
    `Deactivate`, `ClearActive`, `GetForceDisabled`, `SetForceDisabled`.
  - transient strategies: `Presets.AddTransientStrategy(presetName,
    moduleTypeName, trackName, value)`, `AddTransientStrategyTargetEnemyOID`,
    `ClearTransientStrategy`, `ClearTransientModuleStrategies`,
    `ClearTransientPresetStrategies`.
- AutoDuty's BossMod subscriber (`BossMod_IPCSubscriber`) in the active fork:
  - checks readiness via `IsReady("BossMod")` or `IsReady("BossModReborn")`;
  - when AutoDuty manages BossMod (`AutoManageBossModAISettings=true`),
    `SetRotationPluginSettings` creates/activates presets **`AutoDuty`** and
    **`AutoDuty Passive`** (from embedded resource JSON) depending on whether
    BossMod also does rotation, and calls `Presets.ClearActive()` when done
    or stopped; disables presets in `CheckFinishing` and `StopAndResetAll`.
  - `SetBasicSettings` reads/writes `BossMod.Configuration` fields with
    save/restore: `ActionTweaksConfig.PreventMovingWhileCasting`,
    `GTMode`, `DashSafety`, `DashSafetyExtra`,
    `BossmoduleConfig.AllowAutomaticActions`,
    `AllowAutomaticInteract`; on BossModReborn it uses separate
    `Configuration_SetTransient`/`ClearTransient` methods.
  - transient strategies: sets `BossMod.Autorotation.MiscAI.StayCloseToTarget` /
    `NormalMovement` / `StayCloseToPartyRole` / `GoToPositional` on presets
    `AutoDuty`/`AutoDuty Passive`.
  - note in active fork source there is a mixed-case `BossmoduleConfig` field
    name in `SetBasicSettings` vs skill's `BossmoduleConfig` docs; verify
    against the installed BossMod version at runtime.
- `AutoDutyPassive` preset (resource) includes AI modules: `StayCloseToTarget`,
  `StayWithinLeylines`, `GoToPositional`, `StayCloseToPartyRole`,
  `NormalMovement`. `AutoDuty` preset includes AutoTarget + all job rotation
  modules (used when BossMod itself is the rotation plugin, or `RotationPlugin=All`
  depending on which engine actually activated first).
- BossMod has a preset named `VBM Multibox` in its defaults (per skill
  `Rotation.GetActiveModules` notes). Do not assume it is active; AutoDuty
  replaces active presets. Echo should not add its own BossMod preset unless
  later required; preflight just verifies plugin/IPC presence (e.g.
  `InstalledPlugins` and a harmless read such as `BossMod.Presets.GetActiveList`),
  and checks which provider (BossMod vs BossModReborn) is loaded.
- Right after the final stop, AutoDuty calls `Presets.ClearActive()` if it
  managed presets. That can clear a preset the user had active before the
  run (AutoDuty's own behavior); Echo should mention it or not add further
  changes on top.

## vnavmesh

- AutoDuty requires vnavmesh (`VNavmesh_IPCSubscriber.IsEnabled` checks
  ECommons.IPC `Vnavmesh` readiness; plugin InternalName `vnavmesh`).
  `PreStageChecks` returns early if vnavmesh IPC is not ready, which would
  leave AutoDuty idle. `Run`/loops wait for `vnavmesh.Nav.IsReady` before
  starting navigation.
- Exact channels from `ECommons.IPC/Subscribers/Vnavmesh/VnavmeshIPC.cs`
  (clone `be22c407...`):
  - `vnavmesh.Nav.IsReady() -> bool`
  - `vnavmesh.Nav.BuildProgress() -> float`, `.Reload()`, `.Rebuild()`
  - `vnavmesh.Nav.Pathfind(Vector3 from, Vector3 to, bool isFlying) -> Task<List<Vector3>>`
  - `vnavmesh.SimpleMove.PathfindAndMoveTo(Vector3, bool canFly) -> bool`
  - `vnavmesh.SimpleMove.PathfindInProgress() -> bool`
  - `vnavmesh.Path.Stop()`, `.IsRunning() -> bool`, `.MoveTo(List<Vector3>, bool fly)`,
    `.NumWaypoints() -> int`, `.GetMovementAllowed()/SetMovementAllowed(bool)`,
    `.GetAlignCamera()/SetAlignCamera(bool)`, `.GetTolerance()/SetTolerance(float)`
  - `vnavmesh.Query.Mesh.NearestPoint`, `Query.Mesh.PointOnFloor`.
- Preflight check: plugin `vnavmesh` loaded and `vnavmesh.Nav.IsReady()` true
  when in world (mesh may still build when first entering an area; wait up to
  a bounded timeout; show mesh build progress if available). Echo does not
  call movement itself; AutoDuty does. Echo can read `Path.IsRunning` as an
  extra signal that navigation actually started on an instance.

## Don't interfere

- Do not register a Wrath lease, BossMod preset, or vnavmesh path while
  AutoDuty is handling the run. Echo should only call AutoDuty IPC and read
  state.
- Use `AutoDuty.PushConfigOverrides` rather than editing Wrath/BossMod/other
  plugin configs directly.
- AutoDuty's `Run(..., bareMode: true)` disables AutoDuty's own Pre/Between/
  Termination loop actions; Echo's own stop conditions replace them.
