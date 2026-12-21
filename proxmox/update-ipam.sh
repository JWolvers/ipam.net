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
case "$ARCH" in
  amd64) RID="linux-x64" ;;
  arm64) RID="linux-arm64" ;;
  *)     RID="linux-$ARCH" ;;
esac
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1

echo "==> Updating OS packages (container)"
apt-get update -qq
DEBIAN_FRONTEND=noninteractive apt-get upgrade -y -qq
# Re-assert unprivileged ping (apt upgrades may drop file capabilities)
echo 'net.ipv4.ping_group_range = 0 65534' > /etc/sysctl.d/99-ipam-ping.conf
sysctl -w net.ipv4.ping_group_range='0 65534' 2>/dev/null || true
getcap /usr/bin/ping 2>/dev/null | grep -q cap_net_raw || setcap cap_net_raw=ep /usr/bin/ping 2>/dev/null || chmod u+s /usr/bin/ping

echo "==> Finding newest IPAM release (${BETA:+beta}${BETA:-stable})"
# Resolve to ONE release's API URL first (the /releases list mixes all releases, and grepping
# the whole list can match an older release's asset), then pick the asset from that release,
# preferring the tar.gz bundle over legacy bare binaries.
if [ -n "${IPAM_RELEASE:-}" ]; then
  API="https://api.github.com/repos/${REPO}/releases/tags/${IPAM_RELEASE}"
elif [ "$BETA" -eq 1 ]; then
  # The /releases list is NOT reliably newest-first (observed lexicographic by tag),
  # so pick the release with the newest created_at instead of taking the first entry.
  TAG=$(curl -fsSL "https://api.github.com/repos/${REPO}/releases" | awk -F'"' '
    /"tag_name"/ { tag=$4 }
    /"created_at"/ && tag != "" { ts=$4; if (ts > best) { best=ts; t=tag } tag="" }
    END { print t }')
  API="https://api.github.com/repos/${REPO}/releases/tags/${TAG}"
else
  API="https://api.github.com/repos/${REPO}/releases/latest"
  # no stable release yet? fall back to the newest release (may be a beta)
  if ! curl -fsSL "$API" -o /dev/null 2>/dev/null; then
    TAG=$(curl -fsSL "https://api.github.com/repos/${REPO}/releases" | awk -F'"' '
      /"tag_name"/ { tag=$4 }
      /"created_at"/ && tag != "" { ts=$4; if (ts > best) { best=ts; t=tag } tag="" }
      END { print t }')
    API="https://api.github.com/repos/${REPO}/releases/tags/${TAG}"
  fi
fi
REL_JSON=$(curl -fsSL "$API")
ASSET_URL=$(echo "$REL_JSON" | grep -oE '"browser_download_url": *"[^"]*ipam-'"${RID}"'\.tar\.gz"' | cut -d'"' -f4 | head -1 || true)
[ -n "$ASSET_URL" ] || ASSET_URL=$(echo "$REL_JSON" | grep -oE '"browser_download_url": *"[^"]*ipam-'"${RID}"'"' | cut -d'"' -f4 | head -1 || true)
[ -n "$ASSET_URL" ] || { echo "No ipam-${RID} asset found in release." >&2; exit 1; }

echo "==> Downloading $ASSET_URL"
systemctl stop ipam.service
curl -fsSL "$ASSET_URL" -o /tmp/ipam-asset.new
if [[ "$ASSET_URL" == *.tar.gz ]]; then
  # Release bundles: executable + staticwebassets manifest + wwwroot must sit together.
  tar -xzf /tmp/ipam-asset.new -C /opt/ipam
  chmod 755 /opt/ipam/Ipam
else
  # Older releases shipped the bare single-file binary.
  mv /tmp/ipam-asset.new /opt/ipam/Ipam
  chmod 755 /opt/ipam/Ipam
fi
chown -R ipam:ipam /opt/ipam
systemctl start ipam.service
sleep 2
systemctl --no-pager -l status ipam.service | head -6 || true
echo "==> Done. Container and IPAM are up to date."
