#!/usr/bin/env bash
# =============================================================================
# IPAM.NET — in-container installer. Runs INSIDE a Proxmox LXC container (no Docker).
# Installs the self-contained release binary as a systemd service.
#
# Option A (host-side GUI): run proxmox/ct-ipam.sh on the PVE host — it creates the
#   container and invokes this script inside it with the admin password as $1.
#
# Option B (container-side GUI): create the LXC yourself in the Proxmox UI
#   (unprivileged, bridged NIC on vmbr0, Debian template), start it, open its console
#   and run:
#     bash -c "$(curl -fsSL https://raw.githubusercontent.com/JWolvers/ipam.net/main/proxmox/install-ipam.sh)"
#   A whiptail GUI inside the container asks for admin password, HTTP port and
#   release channel.
#
# Non-interactive overrides (env vars): ADMIN_PASSWORD, IPAM_PORT, IPAM_RELEASE=<tag>.
# =============================================================================
set -euo pipefail

REPO="JWolvers/ipam.net"
RAW="https://raw.githubusercontent.com/${REPO}/main"
ARCH="$(dpkg --print-architecture)"          # amd64 | arm64
case "$ARCH" in
  amd64) RID="linux-x64" ;;
  arm64) RID="linux-arm64" ;;
  *)     RID="linux-$ARCH" ;;
esac
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1  # avoid needing libicu

[ "$(id -u)" = 0 ] || { echo "Run this as root inside the container." >&2; exit 1; }

# Args: $1 = admin password (positional, used by ct-ipam.sh) or --gui.
POS_PASSWORD=""
GUI=0
case "${1:-}" in
  --gui) GUI=1 ;;
  "") [ -t 0 ] && GUI=1 ;;   # interactive terminal and no password arg -> GUI
  *)  POS_PASSWORD="$1" ;;
esac

ADMIN_PASSWORD="${ADMIN_PASSWORD:-$POS_PASSWORD}"
IPAM_PORT="${IPAM_PORT:-8080}"
CHANNEL="stable"            # stable | beta   (IPAM_RELEASE pins an exact tag)
[ -n "${IPAM_RELEASE:-}" ] && CHANNEL="pin"

echo "==> apt update + upgrade"
apt-get update -qq
DEBIAN_FRONTEND=noninteractive apt-get upgrade -y -qq
DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends ca-certificates curl whiptail systemd iputils-ping

# Ping discovery must work unprivileged: allow ICMP ping sockets for all groups
# (per-netns sysctl, writable in an unprivileged LXC) and give the ping binary
# cap_net_raw (file caps are honoured inside the container's user namespace).
echo 'net.ipv4.ping_group_range = 0 65534' > /etc/sysctl.d/99-ipam-ping.conf
sysctl -w net.ipv4.ping_group_range='0 65534' 2>/dev/null || true
getcap /usr/bin/ping 2>/dev/null | grep -q cap_net_raw || setcap cap_net_raw=ep /usr/bin/ping 2>/dev/null || chmod u+s /usr/bin/ping

# ---------------------------------------------------------------- GUI (whiptail)
if [ "$GUI" -eq 1 ]; then
  whiptail --title "IPAM.NET installer" --msgbox \
"This installs IPAM.NET inside this container as a systemd service (no Docker, no privileges needed).

MAC auto-discovery works because the container's bridged NIC shares the LAN's ARP table.

Next: admin password, HTTP port, release channel." 15 72

  P1=$(whiptail --title "IPAM.NET installer" --passwordbox "Admin password for the web UI (Configuration page)" 10 72 3>&1 1>&2 2>&3 || true)
  [ -n "$P1" ] && ADMIN_PASSWORD="$P1"
  [ -n "$ADMIN_PASSWORD" ] || ADMIN_PASSWORD="change-me"

  P2=$(whiptail --title "IPAM.NET installer" --inputbox "HTTP port to listen on" 10 72 "$IPAM_PORT" 3>&1 1>&2 2>&3 || true)
  case "$P2" in ''|*[!0-9]*) ;; *) IPAM_PORT="$P2" ;; esac

  CH=$(whiptail --title "IPAM.NET installer" --menu "Release channel" 15 72 2 \
        stable "Latest stable release" \
        beta   "Latest beta / pre-release" 3>&1 1>&2 2>&3 || echo stable)
  [ -n "$CH" ] && CHANNEL="$CH"

  whiptail --title "IPAM.NET installer" --yesno \
"Summary:
  admin password : ${ADMIN_PASSWORD:+set}${ADMIN_PASSWORD:-<empty -> change-me>}
  HTTP port      : ${IPAM_PORT}
  release channel: ${CHANNEL}

Install IPAM.NET now?" 15 72 || { echo "Aborted."; exit 0; }
fi

echo "==> Creating ipam user + directories"
id ipam >/dev/null 2>&1 || useradd --system --home /opt/ipam --shell /usr/sbin/nologin ipam
mkdir -p /opt/ipam /var/lib/ipam

echo "==> Downloading IPAM release bundle ($RID)"
# IPAM_RELEASE pins a tag (e.g. v1.0.0-beta.6); otherwise the newest release of the chosen
# channel (stable, or beta with --beta/GUI), falling back to any release. The GitHub API is
# rate-limited (60 req/h unauthenticated per IP) — try it first, then fall back to the
# releases Atom feed (not rate-limited, newest-first).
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
  WANT="$CHANNEL"; [ "$WANT" = "pin" ] && WANT="stable"
  TAG=$(api_tag "$WANT")
  if [ -z "$TAG" ] && [ "$WANT" = "stable" ]; then TAG=$(api_tag beta); fi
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

echo "==> Writing /etc/ipam.env"
if [ ! -f /etc/ipam.env ]; then
  cat > /etc/ipam.env <<EOF
ASPNETCORE_URLS=http://0.0.0.0:${IPAM_PORT}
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
echo "IPAM installed and running:  http://${IP:-localhost}:${IPAM_PORT}"
echo "Configuration page sign-in password: see ADMIN_PASSWORD in /etc/ipam.env"
echo "Update anytime with:  ipam-update   (or: ipam-update --beta)"
echo "From the PVE host instead:  pct exec <CT_ID> -- /usr/local/bin/ipam-update --beta"
