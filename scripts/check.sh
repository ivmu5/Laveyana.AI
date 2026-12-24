#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet build Laveyana.AI.slnx --configuration Release
for project in tests/*/*.csproj; do
  dotnet run --configuration Release --no-build --project "$project"
done
