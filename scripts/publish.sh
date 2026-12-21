#!/usr/bin/env bash
# Builds self-contained single-file binaries for the common platforms into artifacts/.
# Each artifact is one file you can copy to a machine and run directly (no .NET install needed).
set -euo pipefail
cd "$(dirname "$0")/.."

RIDS="linux-x64 linux-arm64 win-x64 osx-arm64"
mkdir -p artifacts
for rid in $RIDS; do
  echo "==> publishing $rid"
  dotnet publish src/Ipam/Ipam.csproj -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o "artifacts/$rid"
done
echo "Done. Artifacts in artifacts/<rid>/ (look for the 'Ipam' executable / Ipam.exe)."
