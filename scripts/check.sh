#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet build Laveyana.AI.slnx --configuration Release
status=0
for project in tests/*/*.csproj; do
  if ! dotnet run --configuration Release --no-build --project "$project"; then
    status=1
  fi
done
exit "$status"
