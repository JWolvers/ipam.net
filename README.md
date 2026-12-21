# IPAM.NET — IP address & device tracker

A tool for keeping track of devices on my home network — which IP addresses are assigned
to which device, what's online, and what each thing is. Might also work for small businesses.

Self-hosted web app: C# / Blazor Server on .NET 10 with SQLite. Runs fully unprivileged —
no root, no capabilities, no Docker.

## Installing

Source: [github.com/JWolvers/ipam.net](https://github.com/JWolvers/ipam.net)

### Proxmox LXC container (recommended) — with a GUI installer

On the **Proxmox host**, as root:

```bash
bash -c "$(curl -fsSL https://raw.githubusercontent.com/JWolvers/ipam.net/main/proxmox/ct-ipam.sh)"
```

A whiptail dialog asks for the container ID, hostname, bridge/storage, CPU/RAM/disk,
DHCP vs. static IP, and the admin password, then shows a summary to confirm.
(Non-interactive use via env vars also works: `CT_ID=120 ADMIN_PASSWORD=secret CT_STATIC_IP=192.168.1.50/24 CT_GW=192.168.1.1 bash -c "..."`.)

This creates an **unprivileged** Debian LXC with a bridged NIC on `vmbr0` — the container's own
ARP table sees the LAN, so MAC auto-discovery works — and installs IPAM.NET as a systemd service from the
latest GitHub release binary (`proxmox/install-ipam.sh`). No Docker, no capabilities.

#### Option B — create the container yourself, install from inside it

Create the LXC in the Proxmox UI yourself (**unprivileged**, NIC bridged on `vmbr0`, Debian template),
start it, open its **console**, and run:

```bash
bash -c "$(curl -fsSL https://raw.githubusercontent.com/JWolvers/ipam.net/main/proxmox/install-ipam.sh)"
```

A whiptail **GUI inside the container** then asks for the admin password, the HTTP port and the
release channel (stable / beta), shows a summary to confirm, and installs IPAM.NET as a systemd
service from the GitHub release binary — then prints the URL to open.
(If `curl` is missing in the template: `apt-get update && apt-get install -y curl` first.)

Non-interactive variant (env vars instead of the GUI):
`ADMIN_PASSWORD=secret IPAM_PORT=8080 IPAM_RELEASE=v1.0.0-beta.32 bash -c "$(curl -fsSL …/install-ipam.sh)"`

Inside the container afterwards, update the OS packages **and** the app anytime:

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

Or grab a prebuilt binary from the [GitHub releases](https://github.com/JWolvers/ipam.net/releases)
(`ipam-linux-x64`, `ipam-linux-arm64`, …) and use `install/install.sh <binary> "password"`.

### Run from source

```bash
dotnet run --project src/Ipam
```

## Releases

Push a version tag and GitHub Actions (`.github/workflows/release.yml`) builds the self-contained
single-file binaries and attaches them to a GitHub release — these are what the Proxmox/native
installers download:

```bash
git tag v1.0.0 && git push origin v1.0.0               # release v1.0.0 with binaries
git tag v1.0.0-beta.1 && git push origin v1.0.0-beta.1 # marked as pre-release
```

## License

Licensed under **AGPL-3.0-or-later** (see [LICENSE](LICENSE), dependencies listed in
[NOTICE](NOTICE)) — network use counts as distribution, so if you run a modified
instance, you must offer the source. .NET/EF Core/SQLite are MIT/Apache-2.0/public domain.
Vendored Boxicons v2.1.4 is OFL-1.1, noVNC is MPL-2.0, xterm.js is MIT, SSH.NET is MIT
(licenses kept in-tree / listed in NOTICE).

## Features

- **Dashboard** (`/`)
  - Manual "add device" form (MAC + optional name/IP).
  - Unnamed devices, with inline naming.
  - Discovered online IPs that belong to no device ("unclaimed") — claim them by entering
    the MAC/name, or assign the IP to an existing device.
  - A card per configured subnet (online/total/unnamed/unclaimed counts); click to open the subnet page.
  - A list of all devices — a device can appear in multiple subnets.
- **Subnet page** (`/subnet/{id}`), grouped in 4 sections:
  - *Unnamed devices* — not yet named, with inline naming, plus unclaimed online IPs found by ping.
  - *Online devices* — named and currently reachable via ping.
  - *Offline devices* — named, previously seen, currently unreachable.
  - *Hidden devices* — collapsed by default.
- **Configuration** (`/config`, behind the admin password): add/remove subnets, port-scan
  settings (scan/HTTP/VNC/SSH port lists), view settings, connected sites.
- Devices are identified by **MAC address**; the manufacturer is looked up from the
  embedded IEEE OUI database (works offline).
- **Port scanning**: every online device IP is TCP-scanned with a configurable port list.
  Ports from the HTTP(S) list get a **Web** button that opens the device's page in a new tab.
- **Remote consoles** (buttons on device IPs with a detected VNC/SSH port):
  - **VNC console** (`/console/{ipId}`, noVNC in the browser) through the server's `/ws/vnc`
    WebSocket→TCP bridge, which only pipes raw RFB bytes,
  - **SSH terminal** (`/ssh/{ipId}`, xterm.js) through the server's `/ws/ssh` bridge (SSH.NET).
  Credentials (VNC password, SSH username + password or private key) are **never stored on the
  server**: the VNC password is used only inside the browser for the RFB handshake, SSH
  credentials are used in-memory for the live session only. "Remember me" keeps them in that
  browser's localStorage only.
- Devices can be **edited** (rename, manually add/remove IPs).
- Devices can only be **removed while offline**; removed devices land in a **recycle bin**
  where they can be restored or purged permanently.
- An **IP can only be assigned to one active device at a time** (enforced both in the
  service layer and by a partial unique index in SQLite).

## Discovery

Every `POLL_INTERVAL_SECONDS` (default 30) the app:

1. ping-sweeps every host of every configured subnet (plus all known device IPs) —
   **no elevated permissions required** (unprivileged ICMP ping sockets, with a fallback
   to the setcap'd system `ping` binary),
2. marks known device IPs online/offline (online = answered within `ONLINE_WINDOW_SECONDS`, default 120),
3. reads the local ARP table (`/proc/net/arp` / `arp -a` / `ip neigh`) to map online IPs → MAC and
   auto-creates unnamed devices by MAC — the file is world-readable, no capabilities needed. This works
   when the app runs on the host itself or in a **bridged** LXC (Proxmox `vmbr0`), because then the
   app's network namespace *is* the LAN. Otherwise discovery is ping-only and online IPs show up
   as **unclaimed**,
4. TCP port-scans online device IPs (ports configurable in Configuration → "Port scanning").

Unclaimed online IPs (ping found them, no device owns them) are listed on the dashboard and
subnet pages — claim them there by entering the device's MAC (and optional name), or assign
the IP to an existing device. Devices can also be added manually from the dashboard.

### Automatic IP / device updating

Each scan reconciles automatically:

- a device that got a **new IP** (seen via its MAC) gets the new IP added and the old IP removed —
  but only when the device is still reachable via another IP (any subnet); if it is offline everywhere,
  its IPs are kept (it may just be offline),
- if an IP is now used by a **different device** (different MAC), it is removed from the old device —
  even if that device is offline,
- an offline device that ends up with **no IP addresses left** is moved to the **recycle bin**
  automatically (manually added devices without any IP are never auto-removed).

## Multi-site (connect several IPAM.NET instances)

Run one instance per site/location and connect them peer-to-peer — **no master/slave**, any number
of sites (2, 3, …). Each site keeps its own subnets, devices and IPs and scans its own network;
the web UI merges everything:

- the dashboard shows **all devices from all sites** (devices are global, identified by MAC) and
  one subnet card per network, labeled with every site that has that subnet,
- subnet pages are **merged when networks overlap** (even identical ones) and all subnet pages of
  all sites are always in the menu,
- an IP is unique **per site** — two sites may assign the same IP to different devices,
- edits (rename, hide, remove, add/remove IP, merge/split) made on any site are applied there and
  **fanned out to all connected peers**, so you can manage any device from any site's web UI,
- connecting: on site A open Configuration → "Add site" with B's URL (`http://10.0.0.5:8080` or
  IPv6 `http://[fd00::10]:8080`) and a shared secret; on site B the incoming connection shows as
  *pending* in Configuration → "Confirm" — **both sides must confirm**. The same page lists all
  connected sites and lets you remove them. Set this site's own name/URL there too
  (`SITE_NAME` / `SITE_URL` env vars).
- remote devices show a site badge; their Web links open the owning site's page.
- peer traffic is authenticated with the per-pair shared secret (`X-Ipam-Peer-Url` + `X-Ipam-Peer-Key`
  headers) — only confirmed peers can exchange data.

On a plain Linux host, unprivileged ping needs the sysctl
`net.ipv4.ping_group_range="0 65534"` to cover the app user
(`sudo sysctl -w net.ipv4.ping_group_range="0 65534"`, once; the Proxmox installer does this).

## Configuration

**All settings live in the database and are edited on the Configuration page** (admin login):
poll interval, online window, admin password, port lists (`scan_ports`,
`http_ports`, `vnc_ports`, `ssh_ports`, e.g. `80,443,5900-5905`), this site's
name/URL and the connected peer sites. Changes apply immediately and survive restarts.

Only bootstrap values are environment variables (they seed the DB on first run only —
the page always wins afterwards):

| Variable | Default | Meaning |
|---|---|---|
| `ASPNETCORE_URLS` | `http://localhost:8080` | Listen address(es) |
| `DATA_PATH` | `ipam.db` (content root) / `/var/lib/ipam/ipam.db` (systemd) | SQLite database file (must be known before the DB is opened) |
| `ADMIN_PASSWORD` | `admin` | Initial admin password (first run only; change it on the Configuration page) |
| `ADMIN_SECRET` | random, stored in DB | Initial cookie-signing secret (first run only) |
| `SITE_NAME` / `SITE_URL` | hostname / first `ASPNETCORE_URLS` | Initial site identity for multi-site (first run only; editable on the Configuration page). `SITE_URL` must be reachable by peers, e.g. `http://192.168.1.10:8080` or IPv6 `http://[fd00::10]:8080` |

## HTTP API (admin cookie required)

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

## Layout

```
src/Ipam/
  Components/          Blazor pages (Dashboard, Subnet, Device, Recycle bin, Config)
  Data/                EF Core models + DbContext
  Services/            Discovery (ping + ARP + port scan), DeviceService, OUI lookup, admin auth
  Resources/oui.csv.gz Embedded IEEE OUI vendor database
proxmox/               LXC installer (GUI), in-container installer, ipam-update
install/               bare-metal systemd installer (install.sh, ipam.service)
scripts/               publish.sh (self-contained single-file binaries)
.github/workflows/     release.yml (binaries on version tags)
DESIGN.md              design doc + requirements traceability
```

## Permissions FAQ

- Reading `/proc/net/arp` (or `arp -a` / `ip neigh`) needs **no capability** — the file is
  world-readable in whatever network namespace the process is in. Capabilities (`NET_RAW`,
  `NET_ADMIN`) are only needed for raw sockets and for *modifying* the neighbor table.
- Seeing the LAN's ARP table requires the app to be *in the LAN's network namespace*: run on the
  host, or in a **bridged** LXC (Proxmox `vmbr0`) — both unprivileged. A host-mode/namespace-sharing
  container would also work but is not needed here.
- Ping: .NET uses unprivileged ICMP ping sockets (`SOCK_DGRAM`), gated by the host sysctl
  `net.ipv4.ping_group_range`; if that's restrictive, the app falls back to the system `ping`
  binary, which is setcap `cap_net_raw` on most distros. No capability is ever required.

## Known limitations

- MAC auto-discovery needs the machine's (or bridged container's) real ARP table. If the app runs
  somewhere isolated, ping alone can't reveal MACs (L3 vs L2) — online IPs are then claimed manually.
- Unprivileged ping needs the host sysctl `net.ipv4.ping_group_range` to cover the app user, or a
  setcap'd `ping` binary (automatic fallback in the app).
- The HTTP iframe preview is blocked by devices that send `X-Frame-Options`/CSP
  `frame-ancestors` headers — use "Open in new tab" in that case.
