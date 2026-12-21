#!/usr/bin/env bash
# =============================================================================
# IPAM — in-container installer. Runs INSIDE the Proxmox LXC container
# (no Docker). Installs the self-contained binary as a systemd service.
# Normally invoked by proxmox/ct-ipam.sh on the host:
#   curl -fsSL https://raw.githubusercontent.com/JWolvers/ipam.net/main/proxmox/install-ipam.sh | bash -s -- "admin-password"
# =============================================================================
set -euo pipefail

ADMIN_PASSWORD="${1:-change-me}"
REPO="JWolvers/ipam.net"
RAW="https://raw.githubusercontent.com/${REPO}/main"
ARCH="$(dpkg --print-architecture)"          # amd64 | arm64
case "$ARCH" in
  amd64) RID="linux-x64" ;;
  arm64) RID="linux-arm64" ;;
  *)     RID="linux-$ARCH" ;;
esac
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1  # avoid needing libicu

echo "==> apt update + upgrade"
apt-get update -qq
DEBIAN_FRONTEND=noninteractive apt-get upgrade -y -qq
DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends ca-certificates curl systemd iputils-ping

# Ping discovery must work unprivileged: allow ICMP ping sockets for all groups
# (per-netns sysctl, writable in an unprivileged LXC) and give the ping binary
# cap_net_raw (file caps are honoured inside the container's user namespace).
echo 'net.ipv4.ping_group_range = 0 65534' > /etc/sysctl.d/99-ipam-ping.conf
sysctl -w net.ipv4.ping_group_range='0 65534' 2>/dev/null || true
getcap /usr/bin/ping 2>/dev/null | grep -q cap_net_raw || setcap cap_net_raw=ep /usr/bin/ping 2>/dev/null || chmod u+s /usr/bin/ping

echo "==> Creating ipam user + directories"
id ipam >/dev/null 2>&1 || useradd --system --home /opt/ipam --shell /usr/sbin/nologin ipam
mkdir -p /opt/ipam /var/lib/ipam

echo "==> Downloading IPAM release bundle ($RID)"
# IPAM_RELEASE pins a tag (e.g. v1.0.0-beta.6); otherwise newest stable, falling back to the
# newest release. The GitHub API is rate-limited (60 req/h unauthenticated per IP) — try it
# first, then fall back to the releases Atom feed (not rate-limited, newest-first).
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
  TAG=$(api_tag stable)
  [ -n "$TAG" ] || TAG=$(api_tag beta) # no stable release yet -> newest beta
  if [ -z "$TAG" ]; then
    echo "   (GitHub API unavailable/rate-limited — using the releases feed)"
    TAG=$(atom_tag stable)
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

if [ -n "$ASSET_URL" ]; then
  curl -fsSL "$ASSET_URL" -o /tmp/ipam-asset
  if [[ "$ASSET_URL" == *.tar.gz ]]; then
    # Release bundles: executable + staticwebassets manifest + wwwroot must sit together.
    tar -xzf /tmp/ipam-asset -C /opt/ipam
    chmod 755 /opt/ipam/Ipam
  else
    # Older releases shipped the bare single-file binary (no static assets).
    cp /tmp/ipam-asset /opt/ipam/Ipam
    chmod 755 /opt/ipam/Ipam
  fi
else
  echo "!! No prebuilt asset for $RID — building from source instead"
  DEBIAN_FRONTEND=noninteractive apt-get install -y -qq git
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  bash /tmp/dotnet-install.sh --channel 10.0 --install-dir /usr/share/dotnet
  export PATH="/usr/share/dotnet:$PATH"
  ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet
  git clone --depth 1 "https://github.com/${REPO}.git" /tmp/ipam-src
  dotnet publish /tmp/ipam-src/src/Ipam/Ipam.csproj -c Release -r "$RID" \
    --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o /tmp/ipam-pub
  cp -a /tmp/ipam-pub/. /opt/ipam/
  chmod 755 /opt/ipam/Ipam
fi

echo "==> Writing /etc/ipam.env"
if [ ! -f /etc/ipam.env ]; then
  cat > /etc/ipam.env <<EOF
ASPNETCORE_URLS=http://0.0.0.0:8080
DATA_PATH=/var/lib/ipam/ipam.db
ADMIN_PASSWORD=${ADMIN_PASSWORD}
ADMIN_SECRET=$(head -c 32 /dev/urandom | base64 | tr -d '\n')
POLL_INTERVAL_SECONDS=30
ONLINE_WINDOW_SECONDS=120
# All further settings (poll interval, ports, site name/URL, admin password, peers)
# are stored in the database and edited on the Configuration page.
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
EOF
  chmod 600 /etc/ipam.env
fi

echo "==> Installing systemd unit + update command"
curl -fsSL "${RAW}/install/ipam.service" -o /etc/systemd/system/ipam.service
curl -fsSL "${RAW}/proxmox/update-ipam.sh" -o /usr/local/bin/ipam-update
chmod 755 /usr/local/bin/ipam-update

chown -R ipam:ipam /opt/ipam /var/lib/ipam
systemctl daemon-reload
systemctl enable --now ipam.service
sleep 2

IP=$(ip -4 -o addr show dev eth0 2>/dev/null | awk '{print $4}' | cut -d/ -f1 | head -1 || true)
echo
echo "IPAM installed and running:  http://${IP:-localhost}:8080"
echo "Configuration page sign-in password: see ADMIN_PASSWORD in /etc/ipam.env"
echo "Update anytime with:  ipam-update   (or: ipam-update --beta)"
echo "From the PVE host instead:  pct exec <CT_ID> -- /usr/local/bin/ipam-update --beta"
