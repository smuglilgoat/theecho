#!/usr/bin/env sh
# Run a dotnet command against the repo in the build container.
# Usage: scripts/dotnet.sh [dotnet args...]   (default: build)
set -eu

ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
IMAGE=theecho-build
NUGET_CACHE=${XDG_CACHE_HOME:-"$HOME/.cache"}/theecho-nuget

docker build -q -t "$IMAGE" "$ROOT" >/dev/null
mkdir -p "$NUGET_CACHE"

if [ "$#" -eq 0 ]; then
    set -- build TheEcho/TheEcho.csproj
fi

docker run --rm \
    -u "$(id -u):$(id -g)" \
    -e HOME=/tmp \
    -e NUGET_PACKAGES=/tmp/nuget-packages \
    -v "$ROOT:/src" \
    -v "$NUGET_CACHE:/tmp/nuget-packages" \
    -w /src \
    "$IMAGE" dotnet "$@"
