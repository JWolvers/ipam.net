# IPAM — IP address & device tracker

A tool for keeping track of devices on my home network — which IP addresses are assigned
to which device, what's online, and what each thing is. Might also work for small businesses.

Self-hosted web app: C# / Blazor Server on .NET 10 with SQLite, fully unprivileged (no Docker
capabilities needed).

## Installing

Source: [github.com/JWolvers/ipam.net](https://github.com/JWolvers/ipam.net)

### Docker Compose (recommended)

Pre-built images are published to GHCR on every release tag. Save this as `docker-compose.yml`:

```yaml
services:
  ipam:
    image: ghcr.io/jwolvers/ipam.net:latest
    container_name: ipam
    restart: unless-stopped
    ports:
      - "8080:8080"
    environment:
      ADMIN_PASSWORD: change-me          # pick a real one
      ADMIN_SECRET: change-me-too       # used to sign the admin cookie
      # POLL_INTERVAL_SECONDS: "30"
      # ONLINE_WINDOW_SECONDS: "120"
    volumes:
      - ipam-data:/data
    # For automatic MAC discovery (reading the host's ARP table), uncomment and
    # remove the "ports:" section — still no capabilities needed:
    # network_mode: host

volumes:
  ipam-data:
```

```bash
docker compose up -d
# open http://localhost:8080  →  Configuration → sign in with ADMIN_PASSWORD → add your subnet(s)
```

To build from source instead of pulling the image, clone the repo and run `docker compose up -d --build`
with `build: .` instead of `image:` (a ready-made `docker-compose.yml` is in the repo).

### Proxmox LXC container (no Docker inside)

On the **Proxmox host** (community-scripts style):

```bash
bash -c "$(curl -fsSL https://raw.githubusercontent.com/JWolvers/ipam.net/main/proxmox/ct-ipam.sh)"
# optional env: CT_ID=120 ADMIN_PASSWORD=secret CT_STATIC_IP=192.168.1.50/24 CT_GW=192.168.1.1
```

This creates an **unprivileged** Debian 12 LXC with a bridged NIC on `vmbr0` — the container's own
ARP table sees the LAN, so MAC auto-discovery works — and installs IPAM as a systemd service from the
latest GitHub release binary (`proxmox/install-ipam.sh`). No Docker, no capabilities.

Inside the container, update the OS packages **and** the app anytime:

```bash
ipam-update            # latest stable release
ipam-update --beta      # latest beta release
```

### Native binary + systemd (Linux host/VM)

```bash
git clone https://github.com/JWolvers/ipam.net.git && cd ipam.net
./scripts/publish.sh                       # builds one self-contained file per platform into artifacts/
sudo ./install/install.sh artifacts/linux-x64/Ipam "your-admin-password"
```

### Run from source

```bash
dotnet run --project src/Ipam
```

## License

Licensed under **AGPL-3.0-or-later** (see [LICENSE](LICENSE), dependencies listed in
[NOTICE](NOTICE)) — network use counts as distribution, so if you run a modified
instance, you must offer the source. Vendored noVNC is MPL-2.0 (compatible, license kept
in-tree); .NET/EF Core/SQLite are MIT/Apache-2.0/public domain.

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
  settings (scan/VNC/HTTP port lists), default VNC password, view settings.
- Devices are identified by **MAC address**; the manufacturer is looked up from the
  embedded IEEE OUI database (works offline).
- **Port scanning**: every online device IP is TCP-scanned with a configurable port list.
  Ports from the HTTP(S) list get a **Web** button that embeds the device's page in an iframe
  (`/web/{ipId}`); ports from the VNC list get a live screen.
- **VNC support**: devices running a VNC server get a periodically refreshed **screen
  thumbnail** (server-side RFB capture → PNG, every 5 min) and a **live console**
  (`/console/{ipId}`, noVNC over a WebSocket→TCP bridge). Set a per-device VNC password on
  the device page, or a default one in Configuration.
- Devices can be **edited** (rename, manually add/remove IPs).
- Devices can only be **removed while offline**; removed devices land in a **recycle bin**
  where they can be restored or purged permanently.
- An **IP can only be assigned to one active device at a time** (enforced both in the
  service layer and by a partial unique index in SQLite).

## Discovery

Every `POLL_INTERVAL_SECONDS` (default 30) the app:

1. ping-sweeps every host of every configured subnet (plus all known device IPs) —
   **no elevated permissions required** (no `NET_RAW`/`NET_ADMIN`, plain bridge networking),
2. marks known device IPs online/offline (online = answered within `ONLINE_WINDOW_SECONDS`, default 120),
3. reads the local ARP table to map online IPs → MAC and auto-creates unnamed devices by MAC.
   This needs no capabilities either — but in bridge mode the container's ARP table only
   contains the gateway, so for real MAC discovery either run with `network_mode: host`
   (see docker-compose.yml — still no capabilities, it just shares the host's network
   namespace) or run the app directly on the host. Otherwise discovery is ping-only and
   online IPs show up as **unclaimed**,
4. TCP port-scans online device IPs (ports configurable in Configuration → "Port scanning"),
5. captures VNC framebuffer thumbnails for online IPs with a VNC port (stale > 5 min).

Unclaimed online IPs (ping found them, no device owns them) are listed on the dashboard and
subnet pages — claim them there by entering the device's MAC (and optional name), or assign
the IP to an existing device. Devices can also be added manually from the dashboard.

On a plain Linux host, unprivileged ping inside the container needs the host sysctl
`net.ipv4.ping_group_range="0 2147483647"` (Docker Desktop works out of the box).

## Install details

All options run **fully unprivileged** — no `cap_add`, no `--privileged`, no `NET_RAW`/`NET_ADMIN`.
(Reading `/proc/net/arp` is world-readable; ping uses unprivileged ICMP ping sockets, falling back
to the setcap'd system `ping` binary.)

### Native binary + systemd (Linux host/VM)

```bash
./scripts/publish.sh                       # builds one self-contained file per platform into artifacts/
sudo ./install/install.sh artifacts/linux-x64/Ipam "your-admin-password"
# -> installs to /opt/ipam, writes /etc/ipam.env, enables ipam.service; open http://localhost:8080
```

On the host itself, `/proc/net/arp` is the machine's real ARP table, so MAC auto-discovery works.
If ping finds nothing, run `sudo sysctl -w net.ipv4.ping_group_range="0 2147483647"` once.

### Docker: build from source

```bash
git clone https://github.com/JWolvers/ipam.net.git && cd ipam.net
ADMIN_PASSWORD=secret docker compose up -d --build   # open http://localhost:8080
```

Or pull a published image — CI builds and pushes on every `v*.*.*` tag to **both** registries:
`.github/workflows/docker-publish.yml` → GHCR (`ghcr.io/jwolvers/ipam.net`), and
`.forgejo/workflows/docker-publish.yml` → your Forgejo container registry (`<forgejo-host>/<owner>/ipam`):

```bash
docker login ghcr.io                                  # GitHub token with read:packages
docker pull ghcr.io/jwolvers/ipam.net:latest
# or from your Forgejo mirror:
docker login git.example.com                            # Forgejo token with read:packages
docker pull git.example.com/<owner>/ipam:latest

docker run -d --name ipam -p 8080:8080 \
  -e ADMIN_PASSWORD=secret \
  -v ipam-data:/data \
  ghcr.io/jwolvers/ipam.net:latest
```

Bridge mode is fine and unprivileged, but the container's ARP table only contains the gateway, so MAC
auto-discovery won't see LAN devices — use the unclaimed-IP claim flow instead. For automatic MAC
discovery in Docker, uncomment `network_mode: host` in docker-compose.yml (shares the host network
namespace — still no capabilities, just not isolated) and remove the `ports:` section.

#### Publishing the image (Forgejo)

Automatic: push a version tag and CI (GitHub Actions and/or Forgejo Actions, whichever remote you
push to) builds + pushes the image. Stable tags get `:latest`, beta tags get `:beta`:

```bash
git tag v1.0.0 && git push origin v1.0.0            # image: ghcr.io/jwolvers/ipam.net:1.0.0 and :latest
git tag v1.0.0-beta.1 && git push origin v1.0.0-beta.1   # image: ghcr.io/jwolvers/ipam.net:1.0.0-beta.1 and :beta
```

One-time setup: create a token with `write:packages` scope in Forgejo (Settings → Applications),
add it as an Actions secret named `FORGEJO_PACKAGES_TOKEN` (repo Settings → Actions → Secrets),
and set `REGISTRY` in `.forgejo/workflows/docker-publish.yml` to your Forgejo host.

Manual, from any machine with Docker:

```bash
# GitHub / GHCR (automatic via Actions on v*.*.* tags; manual example):
docker login ghcr.io              # your own credentials — never share them
docker build -t ghcr.io/jwolvers/ipam.net:latest -t ghcr.io/jwolvers/ipam.net:1.0.0 .
docker push ghcr.io/jwolvers/ipam.net --all-tags

# Forgejo registry (automatic via Forgejo Actions; manual example):
docker login git.example.com
docker build -t git.example.com/<owner>/ipam:latest -t git.example.com/<owner>/ipam:1.0.0 .
docker push git.example.com/<owner>/ipam --all-tags
```

### Run from source

```bash
dotnet run --project src/Ipam
```

## Configuration (environment variables)

| Variable | Default | Meaning |
|---|---|---|
| `ADMIN_PASSWORD` | `admin` | Password for the Configuration page |
| `ADMIN_SECRET` | `ipam-dev-secret-change-me` | Secret used to sign the admin cookie — change it |
| `DATA_PATH` | `ipam.db` (content root) / `/data/ipam.db` (Docker) | SQLite database file |
| `POLL_INTERVAL_SECONDS` | `30` | Discovery scan interval |
| `ONLINE_WINDOW_SECONDS` | `120` | "Online" window after last ping reply |

Port lists (`scan_ports`, `vnc_ports`, `http_ports`, e.g. `80,443,5900-5905`) and the
default VNC password are **not** env vars — they are stored in the database and edited on
the Configuration page.

## HTTP API (admin cookie required)

- `POST /admin/api/subnets` — body `{"name": "Home LAN", "network": "192.168.1.0/24"}`
- `DELETE /admin/api/subnets/{id}`
- `POST /admin/api/scan` — trigger a discovery scan immediately

Open endpoints: `GET /thumbnail/{ipId}` (PNG), `GET /api/vncinfo/{ipId}`,
`POST /api/vnc/refresh/{ipId}`, `GET /ws/vnc?ipId=` (WebSocket VNC bridge, restricted to
known device IPs).

## Layout

```
src/Ipam/
  Components/          Blazor pages (Dashboard, Subnet, Device, Recycle bin, Config, Console, Web preview)
  Data/                EF Core models + DbContext
  Services/            Discovery (ping + port scan), DeviceService, OUI lookup, VNC, admin auth
  Resources/oui.csv.gz Embedded IEEE OUI vendor database
Dockerfile, docker-compose.yml, DESIGN.md
```

## Permissions FAQ

- Reading `/proc/net/arp` (or `arp -a` / `ip neigh`) needs **no capability** — the file is
  world-readable in whatever network namespace the process is in. Capabilities (`NET_RAW`,
  `NET_ADMIN`) are only needed for raw sockets and for *modifying* the neighbor table.
- A Docker container in bridge mode has its own network namespace, so its `/proc/net/arp`
  only contains the gateway — that's namespace isolation, not a permission error, and
  bind-mounting the host's file does not change it (`/proc/net` resolves per reader).
- `network_mode: host` shares the host network namespace, so the container reads the host's
  ARP table as a normal user — still no `cap_add`/`--privileged`. The privileged approaches
  (`nsenter` into the host netns, `--privileged`) are only needed to read the host table while
  keeping a separate netns.
- Ping: .NET uses unprivileged ICMP ping sockets (`SOCK_DGRAM`), gated by the host sysctl
  `net.ipv4.ping_group_range`; if that's restrictive, the app falls back to the system `ping`
  binary, which is setcap `cap_net_raw` on most distros. No capability is ever required.
- Simplest option: skip Docker entirely — the native install (binary + systemd as an
  unprivileged user) reads the host ARP table directly.

## Known limitations

- MAC auto-discovery needs the machine's real ARP table: run on the host (binary/systemd/dotnet run)
  or in Docker with `network_mode: host`. In bridge mode, ping alone can't reveal MACs (L3 vs L2),
  so online IPs are claimed manually — everything stays fully unprivileged.
- Unprivileged ping needs the host sysctl `net.ipv4.ping_group_range` to cover the app user
  (`sudo sysctl -w net.ipv4.ping_group_range="0 2147483647"`), or a setcap'd `ping` binary
  (the app falls back to it automatically). Docker Desktop works out of the box.
- The HTTP iframe preview is blocked by devices that send `X-Frame-Options`/CSP
  `frame-ancestors` headers — use "Open in new tab" in that case.
