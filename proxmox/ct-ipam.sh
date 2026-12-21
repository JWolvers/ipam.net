#!/usr/bin/env bash
# =============================================================================
# IPAM — Proxmox VE LXC installer (host-side, community-scripts style).
#
# Run ON THE PROXMOX HOST as root:
#   bash -c "$(curl -fsSL https://raw.githubusercontent.com/JWolvers/ipam.net/main/proxmox/ct-ipam.sh)"
#
# Optional env vars:
#   CT_ID=120  CT_HOSTNAME=ipam  CT_CORES=2  CT_MEMORY=1024  CT_DISK=8
#   CT_STORAGE=local-lvm  CT_BRIDGE=vmbr0
#   CT_STATIC_IP=192.168.1.50/24  CT_GW=192.168.1.1     (default: DHCP)
#   ADMIN_PASSWORD=change-me  ROOT_PASSWORD=...
#
# Creates an UNPRIVILEGED Debian 12 LXC with a bridged NIC (so the container's own
# /proc/net/arp sees the LAN and MAC auto-discovery works — no Docker, no caps),
# then installs IPAM as a systemd service from the latest GitHub release binary.
# Inside the container afterwards:  ipam-update  (or: ipam-update --beta)
# =============================================================================
set -euo pipefail

CT_ID="${CT_ID:-120}"
CT_HOSTNAME="${CT_HOSTNAME:-ipam}"
CT_CORES="${CT_CORES:-2}"
CT_MEMORY="${CT_MEMORY:-1024}"
CT_DISK="${CT_DISK:-8}"
CT_STORAGE="${CT_STORAGE:-local-lvm}"
CT_BRIDGE="${CT_BRIDGE:-vmbr0}"
CT_TEMPLATE_STORAGE="${CT_TEMPLATE_STORAGE:-local}"
ADMIN_PASSWORD="${ADMIN_PASSWORD:-change-me}"
ROOT_PASSWORD="${ROOT_PASSWORD:-}"
REPO_RAW="https://raw.githubusercontent.com/JWolvers/ipam.net/main"

[ "$(id -u)" -eq 0 ] || { echo "Run as root on the Proxmox host." >&2; exit 1; }
command -v pct >/dev/null || { echo "pct not found — run on a Proxmox VE host." >&2; exit 1; }

if pct status "$CT_ID" >/dev/null 2>&1; then echo "Container CT $CT_ID already exists." >&2; exit 1; fi

# Unprivileged ping inside the container (ping sockets) — widen the host range once.
sysctl -w net.ipv4.ping_group_range="0 2147483647" >/dev/null

echo "==> Ensuring a Debian 12 container template"
pveam update >/dev/null 2>&1 || true
TPL=$(pveam available --section system 2>/dev/null | grep -oE 'debian-12-standard_[^ ]*amd64\.tar\.(zst|gz)' | sort -V | tail -1)
if [ -z "$TPL" ]; then
  echo "No debian-12-standard amd64 template found; downloading ..."
  pveam download "$CT_TEMPLATE_STORAGE" "$(pveam available --section system | grep -oE 'debian-12-standard_[^ ]*amd64\.tar\.zst' | sort -V | tail -1)" || true
  TPL=$(pveam available --section system 2>/dev/null | grep -oE 'debian-12-standard_[^ ]*amd64\.tar\.(zst|gz)' | sort -V | tail -1)
fi
[ -n "$TPL" ] || { echo "Could not find/download a Debian 12 template." >&2; exit 1; }
pveam download "$CT_TEMPLATE_STORAGE" "$TPL" >/dev/null 2>&1 || true

echo "==> Creating unprivileged container CT $CT_ID ($CT_HOSTNAME)"
NET="name=eth0,bridge=${CT_BRIDGE},ip=dhcp"
if [ -n "${CT_STATIC_IP:-}" ]; then NET="name=eth0,bridge=${CT_BRIDGE},ip=${CT_STATIC_IP},gw=${CT_GW:-}"; fi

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

echo "==> Installing IPAM inside CT $CT_ID (downloads latest release binary; no Docker)"
pct exec "$CT_ID" -- bash -c "curl -fsSL '${REPO_RAW}/proxmox/install-ipam.sh' | bash -s -- '$ADMIN_PASSWORD'"

echo
echo "Done. IPAM is at  http://${IP:-<container-ip>}:8080"
echo "Admin sign-in (Configuration page) uses ADMIN_PASSWORD stored in /etc/ipam.env inside CT $CT_ID."
echo "Update the container + app later with:  pct exec $CT_ID -- ipam-update     (add --beta for pre-releases)"
