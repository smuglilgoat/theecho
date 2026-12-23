# 07 — Risks, licensing and provenance

## Licensing

- **AutoDuty** (`erdelf/AutoDuty`, `ffxivcode/AutoDuty`) is unlicensed /
  default copyright (README states "Unlicensed code, which follows default
  copyright law"). Do **not** copy source into The Echo. Interact only through
  its public Dalamud IPC channels, public config behavior and documented
  command surface. Reimplement any needed interaction code independently
  (reference the protocol facts for interoperability, not code).
- **Dalamud** is AGPL-3.0-only; its ImGui bindings are MIT. Using the plugin
  SDK/API does not change The Echo's own license, but distributing a plugin
  that links Dalamud assets follows the plugin ecosystem norm in this repo.
  Do not copy Dalamud source into The Echo; use the SDK/references.
- **ECommons** is MIT (some bundled files may have other terms; check
  `NOTICE.md` if distributing a copy). Prefer the NuGet package
  `ECommons` (`3.2.1.x` line; skill pins `3.2.1.26`; NuGet had `3.2.1.31` at
  research time) or a single pinned copy, not both. AutoDuty's fork is a
  different repository (`ffxivcode/ECommons`) and is not our dependency.
- **WrathCombo** skill notes BSD/AGPL/GPL components; Echo only uses its
  public IPC, not its code. **BossMod** skill notes BSD-3-Clause; same.
- **FFXIVClientStructs** is referenced through Dalamud SDK; follow its
  notices. **XIVAPI** data lookups are reference only.
- Project skills under `.agents/skills` from `sproutwerk/skills` are MIT
  authored guidance with bundled upstream files/notices; keep their NOTICE
  and LICENSE files with the skill folders (already copied by the skills CLI).

## Version drift / pinning

- AutoDuty active fork moves frequently (`erdelf/AutoDuty`, last commit
  2026-12-22 at research time). Its IPC method list, config property names
  and multibox internals can change. Echo must:
  - check `InstalledPlugins` for AutoDuty version and probe IPC channel
    existence (`HasFunction`/`HasAction`) at preflight;
  - verify the override keys/values via AutoDuty `GetConfig`/`ListConfig`
    or runtime test; if an override fails, abort preflight with the missing
    key instead of running partially configured;
  - avoid depending on AutoDuty private types or reflection into its
    assembly.
- WrathCombo and BossMod update often (skills reviewed 2026-11-13). Wrath
  API `0.5.x` and BossMod 7.5.x pins are reference points; do not embed
  WrathCombo.API unless needed (Echo doesn't need its lease types). BossMod
  `BossModReborn` uses the same `BossMod.*` prefix; detect which internal
  plugin is loaded before assuming `BossMod.Configuration` signatures.
- Dalamud API level: AutoDuty manifest and the pinned skills target API 15
  (`Dalamud 15.0.3.9`, SDK `Dalamud.NET.Sdk/15.0.0`). API 16 notes are
  provisional in the skill; target API 15 until the project decides to
  migrate.
- The Echo's own manifest must declare the same API level; if AutoDuty
  updates beyond Echo's assumptions, preflight should report an
  incompatibility rather than crash.

## AutoDuty multibox state hazards

- AutoDuty multibox cannot be read through IPC, and named-pipe presence is not
  reliable: a live client run (2026-12-23) showed `AutoDutyPipe` exposed while
  AutoDuty's Multiboxing UI toggle was off (persisted `Host=true`). Preflight
  now shows the multibox state as an informational operator check instead of
  failing on pipe/Host detection. Echo cannot programmatically guarantee the
  AutoDuty toggle; keep the UI instruction visible.
- `MultiboxConfiguration.MultiBox` is `[JsonIgnore]` and defaults to `false`
  on every plugin load, but `Host` is persisted. `SetGeneralSettings(true)`
  skips restoring general settings whenever MultiBox is true. If the
  operator toggles AutoDuty multibox in its UI during/around an Echo session,
  AutoDuty's own pipe threads / `ClientState_TerritoryChanged` hooks can run
  alongside Echo:
  - host mode: blocks at `MultiboxBlockingNextStep`, sends `DUTY_QUEUE`,
    `PATH_STEPS`, etc.;
  - client mode: `LoadPath` skips local path loading and relies on
    `PATH_STEPS`; `ClientState_TerritoryChanged` auto-calls `Run(t,1)`.
- Echo cannot read/set `MultiboxConfiguration` via AutoDuty IPC. Mitigation:
  - Preflight UI checklist + prominent message: AutoDuty "Multiboxing" must
    be off on all instances; restart the AutoDuty plugin/game if unsure.
  - Leader can try to detect a listening AutoDuty pipe server
    (`\\.\pipe\AutoDutyPipe`, or configured `Host` + `PipeName` from the
    AutoDuty config file read-only) and block start with an error.
  - Since AutoDuty config file is shared and `Host` is persisted, warn if
    `Host=true` even with MultiBox off (a later accidental toggle would start
    a server).
  - Detecting a *client* multibox toggle with no server is not reliable; if
    Echo observes a follower entering duty with AutoDuty path not starting or
    AutoDuty itself auto-running on territory change before Echo commands,
    treat as unexpected state and abort with a clear "turn off AutoDuty
    multibox" message.
- Do not edit AutoDuty config JSON while AutoDuty is running to turn things
  off; AutoDuty holds in-memory config and will overwrite; overriding via
  Echo IPC cannot reach root `multibox`.

## Shared config / IPC data hazards

- Four processes share `pluginConfigs` and (usually) the Dalamud log file.
  AutoDuty's `SetConfig` saves immediately; avoid it on all instances.
  `PushConfigOverrides` does not save, and suppresses AutoDuty's own
  `Save()` while active (including stats/path metadata saves). After Echo
  stops and pops overrides, AutoDuty's normal saves resume; auto path
  updates on startup still occur on next load.
- `PushConfigOverrides` payload serialization across plugin load contexts:
  AutoDuty's provider signature is `object overrides`; Echo must verify
  whether passing `Dictionary<string,string>` through Dalamud IPC arrives as
  `Dictionary<string,string>` or `JObject` (AutoDuty handles both). If
  serialization/typing fails, fallback to `AutoDuty.SetConfig` only on the
  leader/one process at a time or use `/ad cfg` local command dispatch
  (but `SetConfig` saves). Test this early with a real AutoDuty instance.
- AutoDuty's `GetConfig` returns string form; for JSON/array values it may
  be inconvenient. Preflight can verify override success via
  `PushConfigOverrides` returning `true` and optionally `GetConfig` on enum
  values.
- `BossMod.Configuration` writes are persistent if save semantics change;
  AutoDuty uses `save=false` mostly, and restores values via `RestoreValues`.
  Echo must not mutate BossMod config itself.

## Operational risks in the four-client flow

- **Queue pop timing**: followers must be at the character screen in world
  and ready; if a client is in a cutscene/loading, it may miss the pop.
  Echo watches and reports; leader abort/retry policy needed.
- **Praetorium cutscenes / long MSQ transitions**: movement and duty events
  can be delayed; timeouts must be generous (the path itself has waits and
  long walks). Set stuck/timeout thresholds from observed runs, not 5s
  guesses.
- **Leader starts AutoDuty before followers are in duty**: leader may begin
  path early; followers start on entry. Boss walls/combat mostly resync.
  v1 accepts this; if it causes issues, revisit Echo-side queueing or a
  delay. No AutoDuty IPC to pause at start.
- **No step-level barrier**: Echo does not reproduce AutoDuty's step
  synchronization. If one instance falls behind or dies, it catches up on
  its own path; Echo monitors state and can abort/retry but cannot jump
  another client's AutoDuty path index via IPC (`Run/Start` only reset to
  zero/current; no index setter). This is a known v1 limit; observe real
  runs before adding deeper path sync.
- **Duty unlock / level / ilvl / gear**: AutoDuty's IPC `Run` does not
  re-run all `CanRun` checks (the `/autoduty run` command does; IPC path
  mostly trusts content dictionary + `Run`). Preflight must check level ≥ 50,
  duty unlocked, item level ≥ 42 (if available via ECommons/native), and
  path existence. Characters must have completed MSQ through Praetorium
  unlock; Duty Finder otherwise rejects queue.
- **Party invite limits**: frequent invites/declines can hit game rate
  limits; Echo should invite sequentially with checks and backoff, not spam
  every frame. Existing stale party/invite prompts must be cleared.
- **Config file race on plugin shutdown**: all four processes writing
  auto-duty settings on exit could race; overrides active suppress AutoDuty
  saves, and Echo itself avoids saves during session. On stop, pop overrides
  once; do not trigger extra saves simultaneously. Note this is an inherent
  multi-instance Dalamud risk (AutoDuty stats writes etc.).
- **Localization**: addon callback indices / prompt matching not English
  only; prefer native state checks and verified callbacks. Test in the
  operator's game language.
- **Wine/Linux**: if the game runs under Wine/Proton, named pipes depend on
  wineserver; test there if that is the target. TCP loopback fallback can be
  swapped behind the same transport interface if needed.

## Build environment

Set up on 2026-12-23 in `Dockerfile` + `scripts/dotnet.sh` (container-first;
no host `dotnet` install).

- Image: `mcr.microsoft.com/dotnet/sdk:10.0` (pulled SDK `10.0.405`).
- Dalamud dev libraries: downloaded from `goatcorp/dalamud-distrib` pinned by
  commit `6325c2ca65e59584ca56a090f77c45ad6cd93b27` (`latest.zip`,
  version `15.0.4.3`, SHA-256
  `e91ca4fc52599221dd754f54c9c965b17ca8329479047b7da75f44082cdcea96`),
  unpacked to `/opt/dalamud`, exported as `DALAMUD_HOME`.
- `scripts/dotnet.sh` rebuilds the image if needed and runs `dotnet` in it
  as the host UID, mounting the repo at `/src` and a cache at
  `~/.cache/theecho-nuget`. Default invocation builds
  `TheEcho/TheEcho.csproj`.
- Verified commands:
  - `./scripts/dotnet.sh build TheEcho/TheEcho.csproj` → succeeds, 0 warnings,
    0 errors (Debug + Release).
  - `./scripts/dotnet.sh build TheEcho/TheEcho.csproj -c Release` → packaged
    output under `TheEcho/bin/Release/TheEcho/latest.zip`.
- Dependency baseline: `Dalamud.NET.Sdk/15.0.0`, `DalamudPackager 15.0.0`,
  `ECommons 3.2.1.31` (commit `19c57dbe69e6a578a2f9947163bcca6fb5d1772f`;
  NuGet, MIT) — `TheEcho/packages.lock.json` is committed.
- Plugin skeleton: `TheEcho/Plugin.cs` (`IDalamudPlugin`, `/theecho` command,
  window system, ECommons init/dispose), `TheEcho/Windows/MainWindow.cs`,
  manifest from csproj (`InternalName=TheEcho`, API 15). Orchestration code is
  not implemented yet.

## Read-only installation checks (2026-12-23)

The Windows-side XIVLauncher install was inspected read-only without launching
the game:

- Dalamud dev hooks commit `ccac3bfac84ca2538148ede23ff390c1bf1197e9` is build
  `15.0.4.3` (2026-12-12), matching the pinned `latest.zip` (15.0.4.3) used in
  the Docker build.
- AutoDuty config exists at `pluginConfigs/AutoDuty/AutoDutyConfigV2.json`;
  root/profile keys match the KB and all Echo override keys exist. Current
  values checked: `Meta.DutyModeEnum=Regular`, `Meta.LoopTimes=99`,
  `DutyConfig.RotationPlugin=RotationSolverReborn`, `W2WJobs=Tanks`,
  `multibox.Host=true` (MultiBox absent/not serialized), paths include several
  `(1044)` files. The persisted `Host=true` is why preflight warns; keep
  AutoDuty Multiboxing off.
- Config folders exist for `WrathCombo`, `BossMod`, `BossModReborn`, `vnavmesh`.
- Live runbook and failure-injection checklist:
  [echo-live-verification.md](../plans/echo-live-verification.md).

## Verification limits (what we could not check here)

- No live FFXIV/Dalamud client; all game/IPC behavior is source-derived and
  pinned, not runtime-demonstrated. Build/package and pure tests were verified
  in Docker (Phase 1-3); live preflight/addon probes (`/theecho preflight`,
  invite accept, queue pop, AutoDuty IPC) still need a game client.
- Phase 3 local layer compiles against Dalamud SDK 15.0.0 + ECommons 3.2.1.31:
  `AddonActions` uses ECommons `AddonMaster.ContentsFinderConfirm` /
  `SelectYesno`, native `InfoProxyPartyInvite` (`InviterName`, `InviterWorldId`,
  generated `InviteToParty` overloads), and `Chat.ExecuteCommand`; leave-duty
  fallback uses AutoDuty's `/ad exitduty` command rather than raw addon
  callbacks (verify command availability live).
- `GameStateReader` party leader detection uses `IPartyList.PartyLeaderIndex`
  + member `ContentId`, and ensures self is included only when `PartyId != 0`;
  verify the exact party-list inclusion/index semantics on a live four-client
  party before relying on `PartyLeaderCid` for gate decisions.
- Phase 4 named-pipe transport is tested on Linux .NET (Unix named-pipe
  sockets in-process): framing, heartbeat/stale timing, duplicate/full peer
  rejection, Hello timeout, reconnect and duplicate-server checks all pass.
  Windows named-pipe behavior (including `PipeOptions.FirstPipeInstance` and
  `PipeOptions.Asynchronous` timing) still needs a live check in the game's
  Windows/Wine environment.
- Transport callbacks are invoked on background tasks; the `FrameworkPump`
  queue must be drained from `Framework.Update` by the Phase 5 host before
  touching game/Dalamud state. Callbacks must only enqueue onto that pump.
- Phase 5 host wiring (`TheEcho/Sync/EchoRuntime`) compiles and the protocol
  session runs over real named pipes + FrameworkPumps in tests, but its local
  actions have not run in a game client: verify `/theecho preflight`,
  `leader`/`follower`, `runs N`, `start` and `stop` live, especially
  `PushConfigOverrides` payload handling, AutoDuty queue/pop acceptance,
  party invite/accept/leave automations, and `/ad exitduty` cleanup. Runtime
  uses synchronous `GetAwaiter().GetResult()` on session/transport tasks that
  are designed to complete synchronously; if a future host/transport task does
  real async I/O, move it off the framework thread rather than blocking.
- Phase 6 UI (`MainWindow`) compiles cleanly but has not been rendered in a
  game client: verify window draw/reload, Dear ImGui table/child scopes,
  scaling at different UI scales, role switching/disposing transports, and
  button flows. The UI builds `GetLeaderPeerViews` per frame (4 rows) and may
  allocate small lists/dictionaries; monitor if needed.
- `AutoDuty.PushConfigOverrides` object payload serialization
  (`Dictionary<string,string>` through an `object` gate) still needs a live
  probe; `AutoDutyClient` reports OK/value/error separately so the fallback
  path can be chosen without guessing.
- AutoDuty config JSON property names for `multibox` (`Host`, `PipeName`,
  etc.) and `AutoDutyConfigV2.json` location assume EzConfig/Dalamud path
  behavior; verify on the operator's installation before relying on file
  detection.
- `InfoProxyPartyInvite` / `AddonContentsFinderConfirm` callback indices and
  `IPartyMember` properties need verification against the installed
  `FFXIVClientStructs`/Dalamud API 15 build.
- WrathCombo/BossMod provider behavior can change after the pinned review
  dates; runtime preflight must probe live channels.
- Live finding 2026-12-23 (path desync): leader profile selected an old W2W
  AutoDuty path while reset followers only had and selected the regular
  `(1044) The Praetorium.json` path; different first moves/combat timing
  caused followers to freeze during party combat, get moved by party area
  transitions while their path index stayed behind, then run back into walls.
  Fix: `AutoDutyPathSelector` (ECommons `DalamudReflector` reflection on
  AutoDuty's current profile `Meta.PathSelectionsByPath`) forces `1044` to
  `(1044) The Praetorium.json` for `All` jobs on every instance and restores
  the previous mapping on cleanup; preflight checks that path file exists.
  Confirm live: all four logs must show the same path selection and same first
  MoveTo/terminal sequence; no `Stuck pathfinding` path-index desync.
- Known remaining risk: if one follower still stalls behind while the party
  triggers a terminal, AutoDuty has no IPC step index to resync from; guide
  manual intervention only if logs show that after the path-unification fix.
- Additions 2026-12-23: leader completion system notification (togglable,
  includes stop-condition met/not-met state) and auto repair checks on all four
  clients before first run / after each run with trigger % and Self / Grand
  Company inn / AutoDuty repair NPC selection. Repair invokes AutoDuty's
  `RepairHelper` with a fresh `RepairLoopActionConfig` via reflection and reads
  `RepairNPCHelper.RepairNPCs`; gear condition is read from equipped items
  with `InventoryManager` (`Condition / 300f`).

## Source references (pinned)

- AutoDuty active: `https://github.com/erdelf/AutoDuty` commit
  `322b439b8252352e874a2d6caac9da67ee69bba7`
  - `AutoDuty/IPC/IPCProvider.cs`
  - `AutoDuty/Configurations/ConfigurationMain.cs`
  - `AutoDuty/Configurations/ConfigurationProfileV2.cs`
  - `AutoDuty/Helpers/ConfigHelper.cs`, `ConfigOverrideHelper.cs`
  - `AutoDuty/Helpers/ActiveHelpers/QueueHelper.cs`, `ExitDutyHelper.cs`
  - `AutoDuty/Multibox/MultiboxUtility.cs`, `NamedPipeTransport.cs`,
    `TcpTransport.cs`, `MultiboxTransport.cs`
  - `AutoDuty/AutoDuty.cs` (Run, LoopTasks, LoadPath, TerritoryChanged,
    SetRotationPluginSettings, SetGeneralSettings, CheckFinishing, StopAndResetAll)
  - `AutoDuty/Paths/(1044) The Praetorium.json`
  - `AutoDuty/Resources/AutoDuty.json`, `AutoDuty_Passive.json`
- AutoDuty archived: `https://github.com/ffxivcode/AutoDuty` commit
  `53f4e7400f9791f4534f803a2ec2d2ff709375ba` (old Config.cs multibox).
- Sproutwerk skills snapshot: `https://github.com/sproutwerk/skills` commit
  `c98dd46b2a66dfd47d124bab99ba72fa7afeca8e`.
- Dalamud reference inside `dalamud` skill: `goatcorp/Dalamud` `43b3411`
  (15.0.3.9, API 15).
- WrathCombo skill snapshot: `a457838`, WrathCombo `1.0.4.27`,
  `WrathCombo.API` `0.5.8`.
- BossMod skill snapshot: `awgil/ffxiv_bossmod`
  `c50e67f37aa22f86d064489913ec9887f116accf`, 7.5.8.2.
- ECommons: `NightmareXIV/ECommons` clone `19c57dbe...` (3.2.1.x line);
  ECommons.IPC clone `be22c40734df9d9da2338d93dc2abb6605195caa`
  (2026-12-14) for channel names.
- XIVAPI v2 lookup 2026-12-23, version `a6763f1ad063eb10`.
