#!/usr/bin/env sh
# Automated Phase 7 gates: builds, tests and release package/manifest checks.
set -eu

ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
cd "$ROOT"

echo "== Debug build =="
./scripts/dotnet.sh build TheEcho/TheEcho.csproj -v minimal

echo "== Tests =="
./scripts/dotnet.sh test TheEcho.Tests/TheEcho.Tests.csproj --nologo

echo "== Release build =="
./scripts/dotnet.sh build TheEcho/TheEcho.csproj -c Release -v minimal

ZIP="$ROOT/TheEcho/bin/Release/TheEcho/latest.zip"
MANIFEST="$ROOT/TheEcho/bin/Release/TheEcho/TheEcho.json"

echo "== Package checks =="
test -f "$ZIP"
test -f "$MANIFEST"
unzip -l "$ZIP" | grep -q 'TheEcho.dll'
unzip -l "$ZIP" | grep -q 'TheEcho.json'
unzip -l "$ZIP" | grep -q 'ECommons.dll'
grep -q '"InternalName": "TheEcho"' "$MANIFEST"
grep -q '"Name": "The Echo"' "$MANIFEST"
grep -q '"DalamudApiLevel": 15' "$MANIFEST"

echo "Verification passed."
