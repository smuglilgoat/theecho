# 01 — Goals, scope and target duty

## The goal

**The Echo** is a Dalamud plugin loaded in four game clients. It makes the
clients form one party and repeat **The Praetorium** (Praetorium, MSQ level 50
4-player dungeon) until the stop condition(s) configured on the party leader
are met.

User-facing contract:

1. On the party leader's Echo window: choose stop conditions (at minimum,
   number of completed runs) and press **Start**.
2. On the other three instances: press **Start** first (they arm/connect).
3. Leader presses Start last; from then on the user should not have to touch
   anything until the stop condition is met.
4. On the way the Echo ensures:
   - required plugins are loaded and ready on every instance;
   - AutoDuty configuration for the run is correct on every instance;
   - the four clients are in one party, with the leader as party leader;
   - the duty queue is started once, all clients accept the pop;
   - AutoDuty actually starts navigating on every client, not just the leader;
   - all clients complete the duty, leave, and the group requeues for the next
     run;
   - when the stop condition is met, all clients stop cleanly, exit the duty,
     and stop looping.

Acceptance check for a first usable version: with four logged-in characters
on one machine, the operator presses the three followers' Start buttons, sets
`runs = N` on the leader, presses leader Start, and returns later to find
exactly `N` completed Praetorium runs and all four clients idle in the world.

## Target duty

Verified via XIVAPI v2 on 2026-12-23 (response `version` `a6763f1ad063eb10`,
`schema` `exdschema@2:rev:e773c41a...`):

| Field | Value |
| --- | --- |
| Name | `the Praetorium` |
| `ContentFinderCondition` RowId | `16` |
| TerritoryType RowId | `1044` |
| `ContentType` | `2` — Dungeons |
| `ClassJobLevelRequired` | `50` |
| `ItemLevelRequired` | `42` |
| AutoDuty path file | `AutoDuty/Paths/(1044) The Praetorium.json` (67 actions, 3 `W2W` tags, 9 comments) |

It is a **Regular** duty in AutoDuty terms (`DutyMode.Regular`), requiring four
players for the intended flow. The AutoDuty path starts with `BLULoad`, has
interactive terminals and three bosses, ending at Gaius van Baelsar. It has no
`Revival` tags in the pinned file; death/revive handling is still present in
AutoDuty (`DeathHelper`), and cutscenes are long/unskippable in this MSQ duty.

## Non-goals / assumptions (chosen for the first version)

- **No game-client launching.** The Echo runs inside already-loaded clients
  and does not start/wait for the game processes. The operator launches four
  clients and logs in the four characters.
- **No new movement/rotation implementation.** AutoDuty + vnavmesh + Wrath
  Combo + BossMod remain the pathfinding/rotation stack. The Echo orchestrates
  them; it does not replace AutoDuty's path runner.
- **Same-machine, same-world party** for v1. All four instances share the
  Windows machine; cross-world party support is a later extension. (If the
  characters are on different worlds, the party invite path needs the
  cross-world variant; see 06.)
- **Leader is manually designated per client session** (in-memory UI toggle
  on the leader window), not stored in the shared plugin config because all
  four processes read the same Dalamud config files. See 07.
- **Regular (synced) duty queue**, not Unsynced/Trust/Support/Squadron.
  AutoDuty's `OverridePartyValidation` is forced on so an unusual 4-character
  composition (or same-role composition) does not block session start; the
  Echo does not otherwise enforce tank/healer/DPS roles unless asked.
- **AutoDuty's own multibox mode is OFF.** The Echo replaces its broken
  process-to-process synchronization with its own orchestration (reasoning in
  03 and 05). This is an explicit interpretation of "make sure AutoDuty
  multiboxing is correctly set on": the Echo makes multi-instance operation
  work; AutoDuty's built-in pipe layer is kept out of the way.
- **ECommons is allowed as a dependency** (MIT) if it makes addon callbacks,
  config windows or ImGui helpers shorter; see plan for the dependency choice.
  We will not copy code from AutoDuty (unlicensed/default copyright).

## Open questions for the operator

These do not block the knowledge base or the architecture skeleton, but should
be confirmed before the session-state polish:

1. **Stop conditions**: is "N completed runs" enough for v1, or do you also
   need time limit, item/level gates, or stop-on-failure budget? (Default plan:
   completed runs + a failure/timeout safety stop.)
2. **Role composition**: allow any four jobs (force
   `OverridePartyValidation=true`) or require tank + healer + 2 DPS?
3. **Cross-world or same-world** characters? Same-world assumed for v1.
4. **After the final stop**: should Echo leave the party / log out characters,
   or only stop AutoDuty and leave the duty? (Default: stop AutoDuty, exit
   duty, leave party untouched; operator can decide.)
5. **AutoDuty multibox off** acceptable as the design (Echo owns sync)?
6. **Build/verification environment**: the current host has no `dotnet` on
   PATH and no `DALAMUD_HOME`; where should builds run (container/dev client),
   and is a live four-client test scope included in the first pass?

## Terminology

- **Instance**: one running FFXIV game process with its own Dalamud and its
  own copy of every plugin.
- **Leader**: Echo instance on the party leader character; authoritative for
  session config, stop conditions, and commands.
- **Follower**: Echo instance on one of the other three characters; connects
  to the leader over the Echo transport and executes local commands.
- **Local IPC**: Dalamud's in-process `GetIpcProvider`/`GetIpcSubscriber`
  gates between plugins in the *same* game process (e.g. The Echo → AutoDuty).
- **Cross-instance transport**: the separate OS-level channel (named pipe)
  connecting The Echo instances across game processes.
- **Run / loop**: one queue → enter → navigate → complete → leave cycle.
- **AutoDuty multibox**: AutoDuty's built-in `MultiboxUtility` named-pipe
  feature (`ConfigTab.Multiboxing`), which Echo does not use.
