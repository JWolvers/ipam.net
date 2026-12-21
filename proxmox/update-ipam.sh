#!/usr/bin/env bash
# =============================================================================
# ipam-update — run INSIDE the Proxmox LXC container.
# Updates the container's OS packages AND the IPAM app to the newest GitHub release.
#   ipam-update            latest stable release
#   ipam-update --beta      latest pre-release (beta)
# =============================================================================
set -euo pipefail

BETA=0
[ "${1:-}" = "--beta" ] && BETA=1
REPO="JWolvers/ipam.net"
ARCH="$(dpkg --print-architecture)"
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1

echo "==> Updating OS packages (container)"
apt-get update -qq
DEBIAN_FRONTEND=noninteractive apt-get upgrade -y -qq

echo "==> Finding newest IPAM release (${BETA:+beta}${BETA:-stable})"
if [ "$BETA" -eq 1 ]; then
  API="https://api.github.com/repos/${REPO}/releases"
else
  API="https://api.github.com/repos/${REPO}/releases/latest"
fi
ASSET_URL=$(curl -fsSL "$API" | grep -oE '"browser_download_url": *"[^"]*ipam-linux-'"${ARCH}"'"' | cut -d'"' -f4 | head -1 || true)
[ -n "$ASSET_URL" ] || { echo "No ipam-linux-${ARCH} asset found in release." >&2; exit 1; }

echo "==> Downloading $ASSET_URL"
systemctl stop ipam.service
curl -fsSL "$ASSET_URL" -o /opt/ipam/Ipam.new
chmod 755 /opt/ipam/Ipam.new
mv /opt/ipam/Ipam.new /opt/ipam/Ipam
chown ipam:ipam /opt/ipam/Ipam
systemctl start ipam.service
sleep 2
systemctl --no-pager -l status ipam.service | head -6 || true
echo "==> Done. Container and IPAM are up to date."
