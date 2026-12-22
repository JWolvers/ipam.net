# IPAM.NET — IP address & device tracker

A tool for keeping track of devices on my home network — which IP addresses are assigned
to which device, what's online, and what each thing is. Might also work for small businesses.

Self-hosted web app: **C# / Blazor Server on .NET 10 with SQLite**. Runs fully **unprivileged** —
no root, no capabilities, no Docker. Source: [github.com/JWolvers/ipam.net](https://github.com/JWolvers/ipam.net)

## Features

- **Dashboard** — discovered (unnamed) devices and unclaimed online IPs as cards with inline
  claim/name, one card per configured subnet (click to open it), and a sortable, searchable
  table of all devices. A toolbar on top shows the page title plus actions (scan now, add device).
- **Subnet pages** — grouped into *unnamed devices*, *online*, *offline* and *hidden* (collapsed)
  sections, matching the dashboard style. Devices can be added manually from any page via the
  toolbar's add-device button.
- **Devices are identified by MAC address**, with the manufacturer looked up from an embedded
  IEEE OUI database (all three registries — 24/28/36-bit, longest-prefix match — so e.g.
  MA-M sub-assignments resolve correctly; works offline, refresh with `scripts/update-oui-db.ps1`).
  One device can have **several MACs** (merge/split in the UI),
  and IPs stay linked to the MAC they were seen on.
- **Discovery, fully unprivileged** — ping sweep of all configured subnets + known IPs, MAC
  discovery from the local ARP table, a TCP port scan of online IPs (configurable port
  lists), and reverse-DNS (PTR) **hostname detection** for online IPs. The scan runs
  automatically every 30 s; the status bar at the bottom shows the last scan (time, duration,
  online count) and the interval. Detected hostnames are shown as a hint on the unnamed/unclaimed
  cards (with a one-click "Use …" button) — they are **never** assigned automatically and
  never auto-create devices; naming stays manual.
- **Automatic reconciliation on every scan** — a device that moved to a new IP is updated (old IP
  removed when still reachable via another IP), an IP now seen on a different MAC is taken
  from the old device even if it's offline, and an offline device left with no IPs is moved to
  the recycle bin automatically.
- **Port scan buttons** — open ports in the HTTP(S) list get a **Web** button (opens in a new tab);
  VNC ports get a **VNC console**, SSH ports an **SSH terminal** (see below).
- **Remote consoles without stored credentials** — `/console/{ipId}` (noVNC) and `/ssh/{ipId}`
  (xterm.js) connect through the server's WebSocket bridges (`/ws/vnc`, `/ws/ssh`), which are
  restricted to IPs of known devices. The VNC password is used only inside your browser for the
  RFB handshake; SSH credentials are used in-memory for the live session only. Neither is ever
  stored on the server — "remember me" keeps them in that browser's localStorage only.
- **Editing & safety** — rename devices, manually add/remove IPs, hide devices, and remove them.
  A device needs a name plus at least a MAC or an IP — so you can add a device manually with just
  a name + IP (no MAC), or claim a discovered IP with just a name; the MAC column shows — for those.
  (only while offline) into a **recycle bin** (restore or purge). An IP can never belong to two
  active devices at once (enforced in the app *and* by a unique DB index).
- **Multi-site** — run one instance per site and connect them peer-to-peer (no master/slave,
  any number of sites). The dashboards merge all sites' devices; subnet pages merge overlapping
  subnets; an IP is unique per site; edits on any site fan out to all peers. Connect by URL
  (IPv4/IPv6) + shared secret, confirmed on both sides in the Configuration page.

## Installing

### Proxmox LXC — option A: host-side GUI installer (recommended)

On the **Proxmox host**, as root:

```bash
bash -c "$(curl -fsSL https://raw.githubusercontent.com/JWolvers/ipam.net/main/proxmox/ct-ipam.sh)"
```

A whiptail dialog asks for the container ID, hostname, bridge/storage, CPU/RAM/disk,
DHCP vs. static IP, and the admin password, then shows a summary to confirm.
(Non-interactive use via env vars also works: `CT_ID=120 ADMIN_PASSWORD=secret CT_STATIC_IP=192.168.1.50/24 CT_GW=192.168.1.1 bash -c "..."`.)

This creates an **unprivileged** Debian LXC with a bridged NIC on `vmbr0` — the container's own
ARP table sees the LAN, so MAC auto-discovery works — and installs IPAM.NET as a systemd
service from the latest GitHub release binary. No Docker, no capabilities.

### Proxmox LXC — option B: create the container yourself, install from inside it

Create the LXC in the Proxmox UI yourself (**unprivileged**, NIC bridged on `vmbr0`, Debian
template), start it, open its **console**, and run:

```bash
bash -c "$(curl -fsSL https://raw.githubusercontent.com/JWolvers/ipam.net/main/proxmox/install-ipam.sh)"
```

A whiptail **GUI inside the container** asks for the admin password, the HTTP port and the
release channel (stable / beta), shows a summary to confirm, installs IPAM.NET as a systemd
service from the GitHub release binary, and prints the URL to open.
(If `curl` is missing in the template: `apt-get update && apt-get install -y curl` first.)

Non-interactive variant (env vars instead of the GUI):
`ADMIN_PASSWORD=secret IPAM_PORT=8080 IPAM_RELEASE=v1.0.0-beta.33 bash -c "$(curl -fsSL …/install-ipam.sh)"`

### Updating a Proxmox container

Inside the container (or from the host via `pct exec <CT_ID> -- …`), update the OS packages
**and** the app anytime:

```bash
ipam-update            # latest stable release
ipam-update --beta     # latest beta release
```

### Native binary + systemd (any Linux host/VM)

```bash
git clone https://github.com/JWolvers/ipam.net.git && cd ipam.net
./scripts/publish.sh                       # builds self-contained bundles into artifacts/ipam-<rid>.tar.gz
sudo ./install/install.sh artifacts/ipam-linux-x64.tar.gz "your-admin-password"
# -> installs to /opt/ipam, writes /etc/ipam.env, enables ipam.service; open http://localhost:8080
```

Or grab a prebuilt bundle from the [GitHub releases](https://github.com/JWolvers/ipam.net/releases)
(`ipam-linux-x64`, `ipam-linux-arm64`, `ipam-osx-arm64`, `ipam-win-x64`) and run
`install/install.sh ipam-linux-x64.tar.gz "password"`.

### Run from source

```bash
dotnet run --project src/Ipam     # needs the .NET 10 SDK; open http://localhost:8080 (admin/admin initially)
```

## Configuration

**All settings live in the database and are edited on the Configuration page** (`/config`,
admin login): subnets, poll interval, online window, port lists (`scan_ports`, `http_ports`,
`vnc_ports`, `ssh_ports` — comma lists, ranges like `5900-5905` allowed; the scanner probes the
union of all four, deduplicated, so list a port only in its category), the admin password,
this site's name/URL, and the connected peer sites. Changes apply immediately and survive
restarts.

Only bootstrap values are environment variables — they seed the DB on first run only and the
Configuration page always wins afterwards:

| Variable | Default | Meaning |
|---|---|---|
| `ASPNETCORE_URLS` | `http://localhost:8080` | Listen address(es) |
| `DATA_PATH` | `ipam.db` (content root) / `/var/lib/ipam/ipam.db` (systemd) | SQLite database file (must be known before the DB is opened) |
| `ADMIN_PASSWORD` | `admin` | Initial admin password (first run only; change it on the Configuration page) |
| `ADMIN_SECRET` | random, stored in DB | Initial cookie-signing secret (first run only) |
| `SITE_NAME` / `SITE_URL` | hostname / first `ASPNETCORE_URLS` | Initial site identity for multi-site (first run only; editable on the Configuration page). `SITE_URL` must be reachable by peers, e.g. `http://192.168.1.10:8080` or IPv6 `http://[fd00::10]:8080` |

## Multi-site in detail

Run one instance per site/location and connect them peer-to-peer — **no master/slave**, any
number of sites (2, 3, …). Each site keeps its own subnets, devices and IPs and scans its own
network; the web UI merges everything:

- the dashboard shows **all devices from all sites** (devices are global, identified by MAC)
  and one subnet card per network, labeled with every site that has that subnet,
- subnet pages are **merged when networks overlap** (even identical ones), and all subnet pages
  of all sites are always in the menu,
- an IP is unique **per site** — two sites may assign the same IP to different devices,
- edits (rename, hide, remove, add/remove IP, merge/split) made on any site are applied there
  and **fanned out to all connected peers**, so you can manage any device from any site's UI,
- connecting: on site A, Configuration → "Add site" with B's URL (`http://10.0.0.5:8080` or IPv6
  `http://[fd00::10]:8080`) and a shared secret; on site B the incoming connection shows as
  *pending* → "Confirm" — **both sides must confirm**,
- remote devices/IPs show a site pill; their console and Web links open the owning site's page,
- peer traffic is authenticated with the per-pair shared secret (`X-Ipam-Peer-Url` +
  `X-Ipam-Peer-Key` headers) — only confirmed peers can exchange data.

## HTTP API

Admin cookie required:

- `POST /admin/api/subnets` — body `{"name": "Home LAN", "network": "192.168.1.0/24"}`
- `DELETE /admin/api/subnets/{id}`
- `POST /admin/api/scan` — trigger a discovery scan immediately

WebSocket bridges for the remote consoles (no admin cookie; restricted to IPs of known,
non-deleted devices):

- `GET /ws/vnc?ipId={id}` — pipes raw bytes between the browser and the device's detected VNC
  port. The VNC password never reaches the server; it is used only client-side in the RFB
  handshake (noVNC `credentials`).
- `GET /ws/ssh?ipId={id}` — the first WebSocket message must be JSON credentials
  `{"username","password","privateKey","cols","rows"}`; they are used **in-memory for that
  session only and never persisted**. Later text messages `{"resize":{...}}` resize the pty.

## Releases

Push a version tag and GitHub Actions (`.github/workflows/release.yml`) builds the
self-contained single-file bundles and attaches them to a GitHub release — these are what the
installers download:

```bash
git tag v1.0.0 && git push origin v1.0.0               # stable release with binaries
git tag v1.0.0-beta.1 && git push origin v1.0.0-beta.1 # pre-release (beta)
```

## Permissions FAQ — why no root/capabilities/Docker is needed

- Reading `/proc/net/arp` (or `arp -a` / `ip neigh`) needs **no capability** — the file is
  world-readable in whatever network namespace the process is in.
- Seeing the LAN's ARP table requires the app to be *in the LAN's network namespace*: run on
  the host, or in a **bridged** LXC (Proxmox `vmbr0`) — both unprivileged.
- Ping: .NET uses unprivileged ICMP ping sockets (`SOCK_DGRAM`), gated by the host sysctl
  `net.ipv4.ping_group_range`. On a plain Linux host widen it once for the app user
  (`sudo sysctl -w net.ipv4.ping_group_range="0 65534"`; the Proxmox installer does this
  automatically). If the range is restrictive, the app falls back to the system `ping` binary
  (setcap `cap_net_raw` on most distros) — no capability is ever *required*.

## Known limitations

- MAC auto-discovery needs the machine's (or bridged container's) real ARP table. If the app runs
  somewhere isolated, ping alone can't reveal MACs (L3 vs L2) — online IPs are then claimed
  manually as "unclaimed".
- Unprivileged ping needs the host sysctl above, or the setcap'd `ping` fallback.
- The remote consoles need the device to actually run a VNC (RFB) or SSH server on a scanned port.

## Repository layout

```
src/Ipam/
  Components/          Blazor pages + layout (toolbar/status bar in Layout/MainLayout.razor)
  Data/                EF Core models + DbContext
  Services/            Discovery (ping + ARP + port scan), DeviceService, peer sync, OUI lookup, …
  Resources/oui.csv.gz Embedded IEEE OUI vendor database
  wwwroot/             app.css + vendored assets (Boxicons, noVNC, xterm.js)
proxmox/               host-side GUI installer (ct-ipam.sh), in-container installer (install-ipam.sh), ipam-update
install/               bare-metal systemd installer (install.sh, ipam.service)
scripts/               publish.sh (self-contained single-file bundles)
.github/workflows/     release.yml (binaries on version tags)
DESIGN.md              design doc + requirements traceability
```

## License

Licensed under **AGPL-3.0-or-later** (see [LICENSE](LICENSE)) — network use counts as
distribution, so if you run a modified instance, you must offer the source. Dependencies are
listed in [NOTICE](NOTICE): .NET/EF Core/SQLite (MIT/Apache-2.0/public domain), vendored Boxicons
v2.1.4 (OFL-1.1), noVNC (MPL-2.0), xterm.js (MIT), SSH.NET (MIT) — licenses kept in-tree.
