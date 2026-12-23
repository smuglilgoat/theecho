# 02 — Dalamud foundation

Verified against the project's `dalamud` skill snapshot: Dalamud `43b3411`
(2026-11-10, 15.0.3.9, API 15), docs `3c7597d`, SamplePlugin `b8477da`.

## Project setup (API 15)

- SDK: `Dalamud.NET.Sdk/15.0.0` (SDK major == Dalamud API level).
- Target framework is supplied by the SDK: `net10.0-windows` (resolves to
  `net10.0-windows7.0` in the lock file; AutoDuty's active project sets
  `net10.0-windows8.0`). Requires .NET 10 SDK `10.0.101+`.
- `<AssemblyName>` is the plugin **InternalName** and must never change after
  release. The display `Name` is separate. The manifest must be accurate in
  API 15+ (the zip manifest is used as-is).
- Dalamud SDK provides references to `Dalamud`, `Dalamud.Bindings.ImGui`,
  `Lumina.Excel`, `FFXIVClientStructs`, `InteropGenerator.Runtime`,
  `Newtonsoft.Json`, and runs DalamudPackager.
- Local build needs XIVLauncher's dev hooks (`%AppData%\XIVLauncher\addon\Hooks\dev\`
  or `DALAMUD_HOME` on Linux/Wine). This repo provides them in Docker via
  `Dockerfile` + `scripts/dotnet.sh` (see 07); the host itself has no `dotnet`.

## Plugin lifecycle

```csharp
public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    public Plugin()
    {
        // constructor may run off the framework thread unless manifest sets
        // LoadSync + LoadRequiredState 0/1. Do not touch game state here.
        CommandManager.AddHandler("/theecho", new CommandInfo(OnCommand));
        Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Framework.Update -= OnUpdate;
        CommandManager.RemoveHandler("/theecho");
    }
}
```

- Exactly one type implementing `IDalamudPlugin` (or `IAsyncDalamudPlugin`).
- Constructor runs on a dedicated thread normally; `Dispose()` runs on the
  framework thread unless `CanUnloadAsync` is set. Register UI draw hooks on
  `PluginInterface.UiBuilder.Draw` and command handlers in the ctor.
- `IDalamudPluginInterface` exposes `UiBuilder`, `InstalledPlugins`,
  `ConfigDirectory`, `ConfigFile`, `GetPluginConfigDirectory()`.
- `PluginInterface.Reason` tells boot/install/update/reload.

## Threading rules (critical for Echo)

- The game is single-threaded around `Framework::Tick`. Game memory,
  `IObjectTable`, `StatusList`, ClientStructs calls, addon access, party
  state, and most service getters must run on the framework thread.
- `Framework.Update`, hooks, addon lifecycle callbacks and command handlers
  already run there. Plain background tasks, timers and constructor code do
  not.
- Use `IFramework.RunOnFrameworkThread` when already safe to run immediately
  or `RunOnTick`/`Run` for deferred work. Never block the framework thread with
  `.Wait()`/`.Result` inside a `Run` callback (deadlock).
- For Echo: the cross-process socket read loop runs on thread-pool threads;
  it may parse/validate messages and update thread-safe state, but **every
  Dalamud IPC call, AutoDuty call, addon click and game read must be marshalled
  to the framework thread** (e.g. queue `Action`s consumed once per frame in
  `Framework.Update`, or `Framework.RunOnTick`). Likewise handle AutoDuty
  responses/state snapshots on the framework thread.
- Use a throttle (e.g. 1s) for status polling; do not query IPC or scan addons
  every frame unnecessarily. Keep `Framework.Update` cheap.

## Local (in-process) IPC — exact limits

- `IDalamudPluginInterface.GetIpcProvider<T...>(name)` /
  `GetIpcSubscriber<T...>(name)` are **in-process call gates**. Each game
  instance is a separate process with its own Dalamud; these gates cannot
  connect two game clients. Cross-instance communication must use an OS-level
  transport (named pipe, TCP loopback, etc.).
- Calls are synchronous on the caller's thread. Missing provider throws
  `IpcNotReadyError`. Complex objects are serialized across plugin load
  contexts; share primitives, strings, tuples/collections of them, or types
  from Dalamud-loaded assemblies. Names are global strings; prefix own gates
  with own InternalName.
- EzIPC convention (ECommons): `[EzIPC]` methods register under
  `Prefix.MethodName`, default prefix = calling plugin `InternalName`. Thus
  AutoDuty's `[EzIPC] public void Run(...)` is `AutoDuty.Run`; WrathCombo
  registers `WrathCombo.<method>`; BossMod registers `BossMod.*`. ECommons
  `EzIPC.Init(this, "AutoDuty")` in a consumer class is the convenient typed
  way to call them, but raw `GetIpcSubscriber` works without ECommons.
- `ICallGateSubscriber` has `HasFunction`/`HasAction`; can check provider
  existence without invoking. Provider exceptions surface as `IpcError`
  subclasses; handle `IpcNotReadyError` when a plugin is unloading/reloading.

## Services The Echo will likely use

| Service | Use |
| --- | --- |
| `IPlayerState` | `IsLoaded`, `ContentId` (character identity for group membership/config), `CharacterName`, `HomeWorld`, `CurrentWorld`, `ClassJob`, `Level` |
| `IClientState` | `IsLoggedIn`, `TerritoryType`, `TerritoryChanged` event, login/logout events |
| `ICondition` | `ConditionFlag`s: `BetweenAreas`, `BetweenAreas51`, `BoundByDuty`, `InDutyQueue`, `WatchingCutscene`, `OccupiedInCutSceneEvent`, `InCombat`, `Unconscious`, etc. |
| `IDutyState` | `IsDutyStarted`, `ContentFinderCondition`, `DutyStarted` / `DutyCompleted` / `DutyWiped` / `DutyRecommenced` events |
| `IPartyList` | `Length`, `PartyLeaderIndex`, party member entries/ContentIds (`IPartyMember`) |
| `IObjectTable` | local player and world objects (movement/positions if needed) |
| `IPluginLog` | per-instance diagnostics |
| `ICommandManager` | `/theecho` window toggle / emergency stop command |
| `IUnlockState` | `IsInstanceContentUnlocked(InstanceContent row)` for duty access checks |
| ClientStructs `UIState` | duty/content completion checks, if needed |
| `FFXIVClientStructs` | `InfoProxyPartyInvite`, `AddonContentsFinderConfirm`, `AddonSelectYesno`, atk callbacks (via ECommons or minimal helpers) |

## Configuration model and the shared-file hazard

- Standard `IPluginConfiguration` config is saved as
  `<PluginInternalName>.json` under Dalamud's plugin config folder
  (`PluginInterface.ConfigFile`). Extra files go in
  `PluginInterface.ConfigDirectory` (folder named after InternalName).
- **Multiple game clients on the same machine share the same Dalamud
  `pluginConfigs` folder.** All four Echo instances read/write the same
  `TheEcho` config path. AutoDuty and other plugins have the same issue; many
  use per-character maps keyed by `ContentId` (e.g. AutoDuty's
  `profileByCID`).
- Consequences for Echo:
  - Do not store per-instance runtime role/state in the shared plugin config,
    or two processes will clobber each other. Keep Leader/Follower selection
    in process memory (or separate per-CID files if persistence is truly
    wanted). The leader is designated in its own window each session.
  - Avoid writing Echo config concurrently from four processes. If config is
    needed (defaults, group name), a single process (leader) or read-only
    defaults are safer. Save only on user action in the leader window.
  - AutoDuty's config is also shared across the four processes. Echo should
    use AutoDuty IPC **overrides** (`PushConfigOverrides`) rather than
    `SetConfig` (which calls `ConfigurationProfileV2.Save()` and writes the
    shared file). While AutoDuty overrides are active,
    `ConfigurationMain.Save()` is a no-op (`if (!ConfigOverrideHelper.HasOverrides)`)
    so AutoDuty's own saves are suppressed too (see 03/07 for the residual
    race after Pop).
- Own Echo config should be small: group/pipe name default, default stop
  settings, maybe last duty pick. No secrets.

## Addon and window APIs

- Preferred UI stack: stock dalamudimgui (`Dalamud.Bindings.ImGui`,
  `ImRaii` scopes, `Window`, `WindowSystem`) per the installed skills. ECommons
  `ImGuiEx`/AddonMaster are optional conveniences.
- Addon access must be on the framework thread; use
  `GenericHelpers.TryGetAddonByName`/`IsAddonReady` (ECommons) or native
  `AtkUnitBase` checks. Check addon readiness each tick; never retain addon
  pointers across frames/events.
- Duty pop addon: `ContentsFinderConfirm`, ECommons
  `AddonMaster.ContentsFinderConfirm.Commence()` (clicks enabled Commence
  button) or `AddonHelper.FireCallBack(addon, true, 8)` (AutoDuty's current
  method; verify callback index against pinned game build).
- Party invite addon: `SelectYesno`; ECommons `AddonMaster.SelectYesno`
  exposes `Text`, `Yes()`, `No()`. Validate inviter via
  `InfoProxyPartyInvite.Instance()->InviterName` / `InviterWorldId` rather
  than blindly clicking any Yes/No.
- Leave duty: `ExitDutyHelper` opens `ContentsFinderMenu` via
  `AgentModule.Instance()->GetAgentByInternalId(AgentId.ContentsFinderMenu)->Show()`
  then fires callbacks (AutoDuty implementation; reimplement from public
  clientstructs/known addon behavior if Echo needs its own fallback).

## Project constraints for tests

- No host `dotnet`; builds/tests run in Docker through `scripts/dotnet.sh`
  (Phase 1 skeleton built successfully; test project comes with Phase 2 pure
  logic).
- Design pure logic (message framing, session state machine, config
  serialization helpers, handshake/heartbeat/reconnect, stop-condition
  evaluation) so it can be unit-tested with `dotnet test` in CI/dev without
  game memory. Keep game/IPC calls behind a thin interface (`IGameBridge`,
  `ILocalAutoDuty`, transport) so tests can simulate 4 instances locally.
