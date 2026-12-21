#!/usr/bin/env bash
# =============================================================================
# IPAM — Proxmox VE LXC installer (host-side, community-scripts style).
# Interactive GUI (whiptail) when run in a terminal; otherwise uses env vars.
#
# Run ON THE PROXMOX HOST as root:
#   bash -c "$(curl -fsSL https://raw.githubusercontent.com/JWolvers/ipam.net/main/proxmox/ct-ipam.sh)"
#
# Optional env overrides (used as GUI defaults / non-interactive values):
#   CT_ID=120 CT_HOSTNAME=ipam CT_CORES=2 CT_MEMORY=1024 CT_DISK=8
#   CT_STORAGE=local-lvm CT_BRIDGE=vmbr0
#   CT_STATIC_IP=192.168.1.50/24 CT_GW=192.168.1.1     (default: DHCP)
#   ADMIN_PASSWORD=change-me ROOT_PASSWORD=...
#
# Creates an UNPRIVILEGED Debian LXC (13 preferred, 12 fallback) with a bridged NIC (so the container's own
# /proc/net/arp sees the LAN and MAC auto-discovery works), then installs IPAM as a
# systemd service from the latest GitHub release binary. No Docker, no capabilities.
# Inside the container afterwards:  ipam-update  (or: ipam-update --beta)
# =============================================================================
set -euo pipefail

CT_ID="${CT_ID:-120}"
CT_HOSTNAME="${CT_HOSTNAME:-ipam}"
CT_CORES="${CT_CORES:-2}"
CT_MEMORY="${CT_MEMORY:-1024}"
CT_DISK="${CT_DISK:-8}"
CT_STORAGE="${CT_STORAGE:-}"   # auto-detected below (local-lvm on PVE-ISO installs, local on Debian installs)
CT_BRIDGE="${CT_BRIDGE:-vmbr0}"
CT_TEMPLATE_STORAGE="${CT_TEMPLATE_STORAGE:-local}"
ADMIN_PASSWORD="${ADMIN_PASSWORD:-change-me}"
ROOT_PASSWORD="${ROOT_PASSWORD:-}"
CT_STATIC_IP="${CT_STATIC_IP:-}"
CT_GW="${CT_GW:-}"
REPO_RAW="https://raw.githubusercontent.com/JWolvers/ipam.net/main"

[ "$(id -u)" -eq 0 ] || { echo "Run as root on the Proxmox VE host." >&2; exit 1; }
command -v pct >/dev/null || { echo "pct not found — run on a Proxmox VE host." >&2; exit 1; }

# ---------------------------------------------------------------- GUI (whiptail)
GUI=0
if [ -t 0 ] && [ -t 1 ]; then
  if ! command -v whiptail >/dev/null 2>&1; then
    apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq whiptail >/dev/null
  fi
  GUI=1
fi

if [ "$GUI" -eq 1 ]; then
  ask()     { whiptail --title "IPAM installer" --inputbox "$1" 10 70 "$2" 3>&1 1>&2 2>&3; }
  askpass() { whiptail --title "IPAM installer" --passwordbox "$1" 10 70 3>&1 1>&2 2>&3; }
  menu()    { whiptail --title "IPAM installer" --menu "$1" 16 70 6 "$@" 3>&1 1>&2 2>&3; }

  whiptail --title "IPAM installer" --msgbox \
"This creates an unprivileged LXC container on this Proxmox host and installs IPAM
(IP/device tracker) as a systemd service — no Docker, no special capabilities.
Bridged networking on $CT_BRIDGE means MAC auto-discovery works.

Answer a few questions to continue." 16 70

  NETMODE=$(menu "Container network" "DHCP" "DHCP — get an address automatically" "STATIC" "Static IP — enter IP and gateway")
  if [ "$NETMODE" = "STATIC" ]; then
    CT_STATIC_IP=$(ask "Container IP with prefix, e.g. 192.168.1.50/24" "${CT_STATIC_IP:-192.168.1.50/24}")
    CT_GW=$(ask "Gateway, e.g. 192.168.1.1" "${CT_GW:-192.168.1.1}")
  fi

  CT_ID=$(ask "Container ID (CTID)" "$CT_ID")
  CT_HOSTNAME=$(ask "Container hostname" "$CT_HOSTNAME")
  CT_BRIDGE=$(ask "Network bridge" "$CT_BRIDGE")
  CT_STORAGE=$(ask "Storage for the container rootfs" "$CT_STORAGE")
  CT_CORES=$(ask "CPU cores" "$CT_CORES")
  CT_MEMORY=$(ask "Memory (MB)" "$CT_MEMORY")
  CT_DISK=$(ask "Disk size (GB)" "$CT_DISK")
  ADMIN_PASSWORD=$(askpass "Admin password for the IPAM web UI (Configuration page)" )
  [ -n "$ADMIN_PASSWORD" ] || ADMIN_PASSWORD="change-me"
  ROOT_PASSWORD=$(askpass "Root password for the container (leave empty to skip)")

  SUMMARY="Container CT $CT_ID '$CT_HOSTNAME'
Bridge:   $CT_BRIDGE   Storage: $CT_STORAGE
Cores:    $CT_CORES   Memory: ${CT_MEMORY} MB   Disk: ${CT_DISK} GB
Network:  $([ -n "$CT_STATIC_IP" ] && echo "static $CT_STATIC_IP gw $CT_GW" || echo "DHCP")
Admin password for IPAM: ${ADMIN_PASSWORD:+set}${ADMIN_PASSWORD:-<empty>}
Root password: ${ROOT_PASSWORD:+set}${ROOT_PASSWORD:-<skipped>}

Create the container and install IPAM?"
  whiptail --title "IPAM installer" --yesno "$SUMMARY" 18 70 || { echo "Aborted."; exit 0; }

  [[ "$CT_ID" =~ ^[0-9]+$ ]] || { echo "CT ID must be numeric." >&2; exit 1; }
else
  echo "Non-interactive mode — using env/defaults: CT_ID=$CT_ID HOSTNAME=$CT_HOSTNAME BRIDGE=$CT_BRIDGE STORAGE=$CT_STORAGE NET=$([ -n "$CT_STATIC_IP" ] && echo "static $CT_STATIC_IP gw $CT_GW" || echo DHCP)"
fi

if pct status "$CT_ID" >/dev/null 2>&1; then echo "Container CT $CT_ID already exists." >&2; exit 1; fi

# Auto-detect a usable rootfs storage if not specified.
if [ -z "$CT_STORAGE" ]; then
  if pvesm status 2>/dev/null | grep -q '^local-lvm'; then CT_STORAGE=local-lvm; else CT_STORAGE=local; fi
fi

# Unprivileged ping inside the container (ping sockets) — widen the host range once.
sysctl -w net.ipv4.ping_group_range="0 2147483647" >/dev/null

echo "==> Ensuring a Debian container template (13 preferred, 12 fallback)"
pveam update >/dev/null 2>&1 || true
TPL=$(pveam available --section system 2>/dev/null | grep -oE 'debian-1[23]-standard_[^ ]*amd64\.tar\.(zst|gz)' | sort -V | tail -1)
if [ -z "$TPL" ]; then
  TPL="debian-13-standard_13.2-1_amd64.tar.zst"
  pveam download "$CT_TEMPLATE_STORAGE" "$TPL" >/dev/null 2>&1 || TPL="debian-12-standard_12.7-1_amd64.tar.zst"
fi
[ -n "$TPL" ] || { echo "Could not find/download a Debian template." >&2; exit 1; }
pveam download "$CT_TEMPLATE_STORAGE" "$TPL" >/dev/null 2>&1 || true

echo "==> Creating unprivileged container CT $CT_ID ($CT_HOSTNAME)"
NET="name=eth0,bridge=${CT_BRIDGE},ip=dhcp"
if [ -n "$CT_STATIC_IP" ]; then NET="name=eth0,bridge=${CT_BRIDGE},ip=${CT_STATIC_IP},gw=${CT_GW}"; fi

pct create "$CT_ID" "${CT_TEMPLATE_STORAGE}:vztmpl/${TPL}" \
  --hostname "$CT_HOSTNAME" \
  --cores "$CT_CORES" --memory "$CT_MEMORY" \
  --rootfs "${CT_STORAGE}:${CT_DISK}" \
  --net0 "$NET" \
  --features nesting=1,keyctl=1 \
  --unprivileged 1 \
  --start 1

if [ -n "$ROOT_PASSWORD" ]; then pct set "$CT_ID" --password "$ROOT_PASSWORD"; fi

echo "==> Waiting for the container network"
IP=""
for _ in $(seq 1 30); do
  IP=$(pct exec "$CT_ID" -- ip -4 -o addr show dev eth0 2>/dev/null | awk '{print $4}' | cut -d/ -f1 | head -1 || true)
  [ -n "$IP" ] && break
  sleep 2
done
echo "==> Container IP: ${IP:-<none — check DHCP>}"

echo "==> Installing IPAM inside CT $CT_ID (latest release binary, systemd service)"
# NOTE: a fresh container template has no curl/wget, so download on the host
# and push the installer in instead of piping curl inside the CT.
TMP_INSTALL="$(mktemp /tmp/ipam-install.XXXXXX.sh)"
curl -fsSL "${REPO_RAW}/proxmox/install-ipam.sh" -o "$TMP_INSTALL"
pct push "$CT_ID" "$TMP_INSTALL" /tmp/install-ipam.sh
rm -f "$TMP_INSTALL"
pct exec "$CT_ID" -- env IPAM_RELEASE="${IPAM_RELEASE:-}" bash /tmp/install-ipam.sh "$ADMIN_PASSWORD"

echo
echo "Done. IPAM is at  http://${IP:-<container-ip>}:8080"
echo "Admin sign-in (Configuration page) uses ADMIN_PASSWORD from /etc/ipam.env inside CT $CT_ID."
echo "Update the container + app later with:  pct exec $CT_ID -- /usr/local/bin/ipam-update     (add --beta for pre-releases)"
