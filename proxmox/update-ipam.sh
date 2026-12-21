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
# The GitHub API is rate-limited (60 req/h unauthenticated per IP) — try it first, then fall
# back to the releases Atom feed, which is not rate-limited and lists releases newest-first.
api_tag() { # $1: beta|stable — newest matching release tag via the API; empty on failure
  curl -fsSL "https://api.github.com/repos/${REPO}/releases" 2>/dev/null | awk -F'"' -v w="$1" '
    /"tag_name"/ { tag=$4 }
    /"prerelease"/ { pre=($4=="true") }
    /"created_at"/ && tag != "" { ts=$4; if ((w=="beta")==(pre=="true") && ts > best) { best=ts; t=tag } tag="" }
    END { print t }' || true
}
atom_tag() { # $1: beta|stable|any — newest matching tag from the releases Atom feed
  curl -fsSL "https://github.com/${REPO}/releases.atom" 2>/dev/null \
    | grep -oE '<title>v[^<]*</title>' | sed -E 's#</?title>##g' \
    | { case "$1" in
          beta) grep -- '-' | head -1 ;;
          stable) grep -v -- '-' | head -1 ;;
          *) head -1 ;;
        esac; } || true
}

if [ -n "${IPAM_RELEASE:-}" ]; then
  TAG="$IPAM_RELEASE"
else
  WANT="$([ "$BETA" -eq 1 ] && echo beta || echo stable)"
  TAG=$(api_tag "$WANT")
  if [ -z "$TAG" ] && [ "$BETA" -eq 0 ]; then TAG=$(api_tag beta); fi # no stable yet -> newest beta
  if [ -z "$TAG" ]; then
    echo "   (GitHub API unavailable/rate-limited — using the releases feed)"
    TAG=$(atom_tag "$WANT")
    [ -n "$TAG" ] || TAG=$(atom_tag any)
  fi
fi
[ -n "$TAG" ] || { echo "Could not determine the newest release tag." >&2; exit 1; }
echo "==> Release: ${TAG}"
# Prefer the tar.gz bundle; older releases shipped the bare single-file binary.
ASSET_URL="https://github.com/${REPO}/releases/download/${TAG}/ipam-${RID}.tar.gz"
if ! curl -fsSI "$ASSET_URL" -o /dev/null 2>/dev/null; then
  ASSET_URL="https://github.com/${REPO}/releases/download/${TAG}/ipam-${RID}"
fi
if ! curl -fsSI "$ASSET_URL" -o /dev/null 2>/dev/null; then
  echo "No ipam-${RID} asset found in release ${TAG} (release may still be building)." >&2
  exit 1
fi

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
