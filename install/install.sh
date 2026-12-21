#!/usr/bin/env bash
# Easy install on a Linux host: copies the self-contained binary to /opt/ipam,
# creates /etc/ipam.env, and enables a systemd service running as an unprivileged user.
#
# Usage:
#   sudo ./install.sh [path-to-linux-x64-artifact] [admin-password]
#
# Example (after scripts/publish.sh):
#   sudo ./install.sh artifacts/linux-x64/Ipam my-secret-password
set -euo pipefail

ARTIFACT="${1:-artifacts/linux-x64/Ipam}"
ADMIN_PASSWORD="${2:-change-me}"

if [ ! -f "$ARTIFACT" ]; then
  echo "Artifact '$ARTIFACT' not found. Build it first: ./scripts/publish.sh" >&2
  exit 1
fi

if ! id ipam >/dev/null 2>&1; then
  useradd --system --home /opt/ipam --shell /usr/sbin/nologin ipam
fi

mkdir -p /opt/ipam
cp "$ARTIFACT" /opt/ipam/Ipam
chmod 755 /opt/ipam/Ipam
chown -R ipam:ipam /opt/ipam

if [ ! -f /etc/ipam.env ]; then
  cat > /etc/ipam.env <<EOF
ASPNETCORE_URLS=http://0.0.0.0:8080
DATA_PATH=/var/lib/ipam/ipam.db
ADMIN_PASSWORD=$ADMIN_PASSWORD
ADMIN_SECRET=$(head -c 32 /dev/urandom | base64 | tr -d '\n')
POLL_INTERVAL_SECONDS=30
ONLINE_WINDOW_SECONDS=120
EOF
  chmod 600 /etc/ipam.env
  mkdir -p /var/lib/ipam
  chown ipam:ipam /var/lib/ipam
  echo "Wrote /etc/ipam.env (change ADMIN_PASSWORD there if needed)."
fi

cp "$(dirname "$0")/ipam.service" /etc/systemd/system/ipam.service
systemctl daemon-reload
systemctl enable --now ipam.service

echo "Installed. IPAM is running on http://localhost:8080 (admin password is in /etc/ipam.env)."
echo "Tip: if ping finds nothing, run: sudo sysctl -w net.ipv4.ping_group_range=\"0 2147483647\""
