#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
exec 9>/tmp/jellyfin-plugin-modern-search.lock
flock 9
dotnet build tests/Tests.csproj -c Release --no-restore
dotnet run --project tests/Tests.csproj -c Release --no-build
mkdir -p dist
zip -qj dist/ModernSearch.zip src/bin/Release/net10.0/Jellyfin.Plugin.ModernSearch.dll src/Data/LICENSE-*
sha256sum dist/ModernSearch.zip
