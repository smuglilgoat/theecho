# The Echo — knowledge base

Collected 2026-12-23. This is the working reference for building **The Echo**:
a Dalamud plugin that coordinates four FFXIV game clients to farm a duty
(The Praetorium / territory `1044`) with AutoDuty, Wrath Combo, BossMod and
vnavmesh.

Everything here is either verified from a pinned source tree, from Dalamud /
XivAPI snapshots, or marked as an assumption/open question. Read the
[implementation plan](../plans/echo-implementation-plan.md) after this index.

## Files

| File | What it answers |
| --- | --- |
| [01-goals-and-scope.md](01-goals-and-scope.md) | What The Echo must do, the target duty, the happy path, assumptions and open questions |
| [02-dalamud-foundation.md](02-dalamud-foundation.md) | Dalamud API 15 setup, plugin lifecycle, threading, in-process IPC limits, config paths, services and native APIs |
| [03-autoduty.md](03-autoduty.md) | AutoDuty active fork, IPC contract, config model, queue/run/exit loop, existing multibox implementation and defects |
| [04-wrath-bossmod-vnavmesh.md](04-wrath-bossmod-vnavmesh.md) | What AutoDuty expects from Wrath Combo, BossMod and vnavmesh, and what The Echo may/must not touch |
| [05-cross-instance-coordination.md](05-cross-instance-coordination.md) | Why Dalamud IPC cannot span game processes, proposed Echo transport, protocol, state machines and party/queue choreography |
| [06-game-apis-and-duties.md](06-game-apis-and-duties.md) | Praetorium IDs, duty/party/addon APIs, native party invite and duty-pop handling, condition flags |
| [07-risks-and-provenance.md](07-risks-and-provenance.md) | Licensing, version drift, shared-config hazards, runtime risks, source pins and references |

## Pinned sources used

All inspected on 2026-12-23 unless noted.

| Source | Revision | Notes |
| --- | --- | --- |
| `erdelf/AutoDuty` | `322b439b8252352e874a2d6caac9da67ee69bba7` (2026-12-22) | Active AutoDuty fork; manifest Dalamud API 15, version line 15.x |
| `ffxivcode/AutoDuty` | `53f4e7400f9791f4534f803a2ec2d2ff709375ba` (archived) | Archived upstream; only used to confirm older multibox code |
| `sproutwerk/skills` | `c98dd46b2a66dfd47d124bab99ba72fa7afeca8e` | Installed project skills: dalamud, dalamudimgui, clientstructs, ecommons, xivapi |
| Dalamud reference inside `dalamud` skill | Dalamud `43b3411`, API 15, 15.0.3.9 | Threading, IPC, services, config, project setup |
| WrathCombo snapshot inside `wrathcombo` skill | WrathCombo `a457838`, version `1.0.4.27`, API lib `0.5.8` | Provider channel and lease contract |
| BossMod snapshot inside `bossmod` skill | `c50e67f37aa22f86d064489913ec9887f116accf`, version `7.5.8.2` | `BossMod.*` IPC contract, preset/transient semantics |
| ECommons / ECommons.IPC (read-only research clones) | `ECommons` `19c57dbe...` (3.2.1.x line), `ECommons.IPC` `be22c407...` (2026-12-14) | Cross-check of EzIPC naming and typed IPC wrappers |
| XIVAPI v2 | response version `a6763f1ad063eb10`, schema `exdschema@2:rev:e773c41a...` | Praetorium row lookup |

Source clones live only in `/tmp/opencode/*` during research; the durable
references are the repositories/revisions above.

## One-paragraph summary

AutoDuty's active fork can run the Praetorium path alone, queue regular duties,
manage Wrath Combo leases and BossMod presets, exit, and stop after one loop.
Its optional multibox layer uses a custom named-pipe protocol between game
processes and is racy/buggy (party invitations, missing `PATH_STEPS`, step
barrier deadlocks, inverted death sync). The Echo will therefore **own the
multi-instance orchestration** with a new process-to-process protocol, while
driving each local AutoDuty instance through its public Dalamud IPC (`Run`,
`Stop`, state queries, config overrides). AutoDuty's own multibox mode stays
off. The leader Echo instance is authoritative for run count/stop conditions,
party, queue, entry gating, exit and reloop; follower Echo instances only
execute commands and report state.
