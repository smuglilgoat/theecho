# The Echo

FFXIV Dalamud plugin that coordinates four game clients to farm **The
Praetorium** with AutoDuty, Wrath Combo and BossMod: preflight/config, party
formation, queue acceptance, synchronized navigation start, exit/reloop, and
leader-configured stop conditions (N completed runs).

## Docs

- [Knowledge base](docs/kb/README.md) — pinned sources, AutoDuty/Wrath/BossMod
  contracts, known multibox defects, game APIs and design.
- [Implementation plan](docs/plans/echo-implementation-plan.md) — phases,
  architecture and verification steps.

## Build

The build runs in Docker (`.NET 10 SDK` + pinned Dalamud dev libraries); the
host does not need `dotnet` installed.

```sh
./scripts/dotnet.sh                      # dotnet build TheEcho/TheEcho.csproj
./scripts/dotnet.sh build TheEcho/TheEcho.csproj -c Release
```

The wrapper builds the `theecho-build` image from `Dockerfile` (Dalamud
distribution pinned by commit + SHA-256) and mounts the repo at `/src`.
Release output is packaged under `TheEcho/bin/Release/TheEcho/`.

## Current state

Phase 1 skeleton only: plugin entry point, `/theecho` window toggle, build
container and pinned dependency baseline. Orchestration is not implemented
yet; see the plan.
