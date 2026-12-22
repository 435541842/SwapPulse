#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source ops/env.sh
mkdir -p .run
out="$(mktemp -d .run/publish.XXXXXX)"
trap 'find "$out" -depth -delete' EXIT
dotnet publish -c Release --no-restore -p:UseSharedCompilation=false -p:UseAppHost=false -o "$out"
docker build -t swappulse-v14:local -f Dockerfile "$out"
