# 06 — Game APIs, addons and Praetorium facts

## Praetorium identifiers

From XIVAPI v2 (`https://v2.xivapi.com/api/search`, 2026-12-23, response
`version` `a6763f1ad063eb10`, `schema` `exdschema@2:rev:e773c41a...`):
`ContentFinderCondition` row 16, Name `the Praetorium`, ContentType
`Dungeons` (row 2), TerritoryType row `1044` (`w1d5_re`), required level 50,
required item level 42. `ContentType` row 2 maps to AutoDuty `DutyMode.Regular`.

AutoDuty path at the pinned commit (`AutoDuty/Paths/(1044) The Praetorium.json`):
67 actions — 55 `None`, 9 `Comment`, 3 `W2W`. Contains `MoveTo`,
`KillInRange`, `Interactable` (Magitek Terminals `2012811`, `2012817`),
`WaitFor IsReady` / casting checks, `Boss` (Nero tol Scaeva, Gaius van
Baelsar), `Action`, `BLULoad` with Blue Mage job conditions. The 3 `W2W`
actions are:

| Index | Action | Arguments | Note |
| --- | --- | --- | --- |
| 8 | `StopForCombat` | `FALSE` | early trash |
| 13 | `Wait` | `2500` | conditional on Hydropull/status; BLU path segment |
| 26 | `StopForCombat` | `TRUE` | pre-boss |

**W2W nuance**: AutoDuty's `IsW2W()` (`ConfigurationProfileV2.cs`) returns
true when `DutyConfig.W2WJobs.HasJob(playerJob)` (default `Tanks`), or
`MultiboxUtility.Config.MultiBox`, or `Unsynced && TreatUnsyncAsW2W`.
`StageReadingPath` **skips** actions tagged `W2W` when `IsW2W` is false. With
AutoDuty multibox off, non-tank characters would skip those 3 steps. Echo can
override `DutyConfig.W2WJobs` to `All` (string `"All"` parses to the combined
`JobWithRole.All` enum) so all characters keep the same behavior as multibox
mode while staying on a synced Regular queue. Add `DutyConfig.W2WJobs=All` to
the session overrides (verify this property name on the installed AutoDuty
version via `/ad cfg list` / `GetConfig`).

## Duty lifecycle services (Dalamud API 15)

- `Svc.DutyState` (`IDutyState`):
  - `IsDutyStarted` bool
  - `ContentFinderCondition` `RowRef<ContentFinderCondition>`
  - events `DutyStarted`, `DutyWiped`, `DutyRecommenced`, `DutyCompleted`
    (all `IDutyStateEventArgs`).
  - `DutyStarted` triggers on duty start message/spawn ring removal; does not
    trigger on loading into an in-progress duty. `DutyCompleted` fires on
    successful completion; `DutyWiped` on full party death.
- `Svc.ClientState`: `TerritoryType` (`uint`), `IsLoggedIn`,
  `TerritoryChanged(uint)` event, `Login`/`Logout` events.
- `Svc.Condition`: `ConditionFlag` checks. Useful flags:
  `BetweenAreas`, `BetweenAreas51`, `BoundByDuty`, `InDutyQueue`,
  `WatchingCutscene`, `WatchingCutscene78`, `OccupiedInCutSceneEvent`,
  `InCombat`, `Unconscious`, `Jumping61`, `CarryingItem`, `CarryingObject`,
  `DutyRecorderPlayback`, `ParticipatingInCrossWorldPartyOrAlliance`.
- `Svc.PlayerState` (`IPlayerState`): `IsLoaded`, `ContentId` (ulong),
  `CharacterName`, `HomeWorld`, `CurrentWorld` (`RowRef<World>`), `ClassJob`,
  `Level`.
- `Svc.Party` (`IPartyList`): `Length`, `PartyLeaderIndex` (uint),
  `PartyId`, `IsAlliance`, indexer `IPartyMember`; each member should expose
  ContentId/name/world/level; verify exact member properties from
  `IPartyMember` at build time. ECommons `UniversalParty` builds a normalized
  list including self (ContentId, Name, HomeWorld/CurrentWorld, ClassJob)
  for same-world and cross-world parties; ECommons `PartyHelper` in the
  AutoDuty fork has `IsPartyMember(cid)`, `LeaveParty()`, `PartyDead()`.
  (Our ECommons NuGet/master copy may differ; prefer Dalamud `IPartyList`
  plus native calls, or ECommons only if exact members exist.)
- `Svc.UnlockState` (`IUnlockState`): `IsInstanceContentUnlocked(InstanceContent row)`.
  AutoDuty instead uses native `UIState.Instance()->IsInstanceContentCompleted(...)`
  for completion. For preflight, level >= 50 and duty unlocked are the hard
  gates; item level >= 42 is displayed/checked if easy, but the game/AutoDuty
  will fail queue if unmet.
- `Svc.Condition` does not directly expose "in a party"? Use `Svc.Party.Length`
  and/or `ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance`.

## Party invitation and acceptance

Native structures (verified in AutoDuty usage; check FFXIVClientStructs pinned
with SDK 15 for exact field names):

```csharp
using FFXIVClientStructs.FFXIV.Client.UI.Info;

// Leader, same world:
InfoProxyPartyInvite.Instance()->InviteToParty(cid, name, worldId);
// Leader, cross-world (v1 not required):
InfoProxyPartyInvite.Instance()->InviteToPartyContentId(cid, 0);

// Follower prompt inspection:
var invite = InfoProxyPartyInvite.Instance();
// invite->InviterName (Utf8String) and invite->InviterWorldId (ushort)
```

- The game shows a `SelectYesno` addon for incoming party invites. ECommons
  `AddonMaster.SelectYesno` exposes `Text`, `Yes()`, `No()`, `ButtonsVisible`.
  Use `TryGetAddonByName("SelectYesno", out AtkUnitBase* addon)` +
  `IsAddonReady(addon)`; click yes via `AddonMaster` or addon callback.
- Accept only if the inviter identity matches the expected leader (compare
  `InviterName` and world; do not trust localized prompt text only). If a
  prompt is from someone else, dismiss/click No and report.
- Party leave: `/leave` chat command via `Chat.ExecuteCommand("/leave")` (or
  native `InfoProxyPartyMember`/`InfoProxyCrossRealm` calls; ECommons
  `PartyHelper.LeaveParty()` exists in AutoDuty's fork). If in a duty, leaving
  is restricted by game; Echo only forms party in world.
- Party leader check: `Svc.Party.PartyLeaderIndex` identifies the leader slot
  (index into `Svc.Party`); compare that member's ContentId to the local
  player's ContentId. On leader instance the leader should be the local
  player. Verify exact `IPartyMember` member naming during implementation.

## Duty queue confirmation (accept pop)

- The popup addon is `ContentsFinderConfirm` (class `AddonContentsFinderConfirm`).
  ECommons `AddonMaster.ContentsFinderConfirm` exposes `Commence()`,
  `Withdraw()`, `Wait()` which click `Addon->CommenceButton` etc.
- AutoDuty's own QueueHelper fires callback:
  `AddonHelper.FireCallBack(addon, true, 8)` when
  `TryGetAddonByName("ContentsFinderConfirm", out addon) && IsAddonReady(addon)`.
  Either use ECommons `AddonMaster.ContentsFinderConfirm.Commence()` (simplest
  if ECommons dependency chosen) or replicate the callback with readiness
  checks; verify callback index against current game build.
- Check `ConditionFlag.InDutyQueue` / `ContentsFinderConfirm` readiness before
  clicking; click only once per pop (track addon generation/time) to avoid
  accidental actions.
- Leader queues through AutoDuty; no Echo ContentsFinder UI automation needed
  on leader. Followers only need the popup accept.

## Leaving a duty

AutoDuty's `ExitDutyHelper` does:

```csharp
AgentModule.Instance()->GetAgentByInternalId(AgentId.ContentsFinderMenu)->Show();
// when addon ContentsFinderMenu is ready:
AddonHelper.FireCallBack(addonContentsFinderMenu, true, 0);
AddonHelper.FireCallBack(addonContentsFinderMenu, false, -2);
// confirm SelectYesno callback 0
```

Echo's normal path relies on AutoDuty's `ExitDutyHelper` when
`AutoExitDuty=true` and `OnlyExitWhenDutyDone=true`. Echo may need a fallback
if AutoDuty fails to leave: either run AutoDuty's `/ad exitduty` command
(helper command exposed via AutoDuty's command list) or implement the same
addon sequence in Echo. Test in a real client before relying on callback
numbers; addon callback indices are game-version sensitive. Only leave when
not in combat; wait/retry.

## Territory / duty detection per instance

- In world: `ClientState.TerritoryType != 1044`, `!BoundByDuty`,
  `PlayerState.IsLoaded`, `Condition` not `BetweenAreas`.
- Loading: `BetweenAreas`/`BetweenAreas51` true or TerritoryChanged pending.
- In duty: `TerritoryType == 1044` and `ConditionFlag.BoundByDuty` (or DutyState
  content finder condition matches row 16); `DutyState.IsDutyStarted` true
  once started.
- Completion: `DutyState.DutyCompleted` event; `DutyCompleted` fires before
  leaving. Track event + local flag; on new run reset.
- Wipe/death: `DutyWiped` event; player `Unconscious` condition; AutoDuty's
  `DeathHelper` handles revive/return prompts and shortcut search.

## Addon access caveats

- All addon reads/clicks on the framework thread; verify addon ready
  (`IsAddonReady`) each tick; do not cache addon pointers across frames or
  zone changes.
- Localized UI text changes per game language; prefer addon callback indices
  documented by ECommons/verified build, or identity checks on native structs
  (`InfoProxyPartyInvite.InviterName`), not English strings.
- `YesAlready` / `PandorasBox` may also click prompts if installed. AutoDuty
  temporarily manages/restores YesAlready/Pandora settings via general
  settings overrides; Echo should not add competing auto-clickers for the same
  addons during a session. Coordinate: Echo only handles `ContentsFinderConfirm`
  and leader-invite `SelectYesno`; if YesAlready auto-accepts, Echo verifies
  the resulting party state and doesn't fight it.
