#!/usr/bin/env bash
# Builds self-contained single-file binaries for the common platforms into artifacts/.
#
# Each release asset is a tar.gz (artifacts/ipam-<rid>.tar.gz) containing the whole publish
# output: the single-file executable PLUS Ipam.staticwebassets.endpoints.json and wwwroot/.
# Those sidecar files are NOT bundled into the single file, but MapStaticAssets() needs the
# manifest next to the executable at runtime — shipping only the bare binary makes the app
# crash on startup (and static files 404 without the manifest).
set -euo pipefail
cd "$(dirname "$0")/.."

RIDS="linux-x64 linux-arm64 win-x64 osx-arm64"
VERSION="${1:-}"
VERSION_ARGS=()
if [[ -n "$VERSION" ]]; then
  VERSION_ARGS=("-p:Version=$VERSION" "-p:InformationalVersion=$VERSION")
fi
mkdir -p artifacts
for rid in $RIDS; do
  echo "==> publishing $rid"
  dotnet publish src/Ipam/Ipam.csproj -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    "${VERSION_ARGS[@]}" \
    -o "artifacts/$rid"
  (cd "artifacts/$rid" && tar --exclude='*.pdb' -czf "../ipam-$rid.tar.gz" .)
done
echo "Done. Release assets: artifacts/ipam-<rid>.tar.gz (extract next to where you run the app)."
echo "Raw publish dirs are in artifacts/<rid>/ (look for the 'Ipam' executable / Ipam.exe)."
