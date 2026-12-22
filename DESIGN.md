# IPAM.NET — Design Document & Requirements Traceability

A self-hosted web app that tracks which IP addresses are assigned to which device,
with automatic network discovery and port scanning.

## Stack & architecture choices

| Decision | Choice | Why |
|---|---|---|
| Language / framework | C# / ASP.NET Core **Blazor Web App, Interactive Server render mode**, **.NET 10 (LTS)** | User preference for C#/Blazor; .NET 8 is out of support, so net10.0 |
| Database | **SQLite via EF Core** (`Microsoft.EntityFrameworkCore.Sqlite`), single file at `DATA_PATH` | Zero-config, perfect for a small self-contained install |
| Real-time UI | Blazor Server circuit + 15 s refresh timers | No separate frontend; live updates after scans |
| Discovery | `BackgroundService` polling loop (`POLL_INTERVAL_SECONDS`) | Ping sweep + TCP port scan, **no elevated permissions**; ARP-table MAC discovery auto-activates when the host's ARP table is visible (`network_mode: host` or bare-metal) — reading `/proc/net/arp` needs no capabilities |
| Packaging | **Proxmox LXC** two ways: (A) `proxmox/ct-ipam.sh` on the host (whiptail GUI) creates the CT and invokes the installer inside; (B) user creates the LXC in the Proxmox UI, then runs `proxmox/install-ipam.sh` inside the container, which shows its own whiptail GUI (admin password, HTTP port, stable/beta channel) when run interactively, or takes `ADMIN_PASSWORD`/`IPAM_PORT`/`IPAM_RELEASE` env vars non-interactively. Both install the release binary as a systemd service + `ipam-update` (OS packages + app; API-rate-limit-safe via the releases Atom feed fallback). Or bare-metal systemd (`scripts/publish.sh` + `install/install.sh`). GitHub Actions (`.github/workflows/release.yml`) publishes self-contained single-file binaries as release assets on `v*.*.*` / `v*.*.*-*` tags; the installers download those. Repo: `github.com/JWolvers/ipam.net` | All unprivileged: `/proc/net/arp` is world-readable, ping uses unprivileged ICMP ping sockets (fallback: setcap'd system `ping`). A bridged LXC NIC (vmbr0) or running on the host is what enables MAC auto-discovery |
| Vendor lookup | Embedded IEEE OUI database (`Resources/oui.csv.gz`, ~424 KB, 40k vendors) | Works fully offline in the container |
| Admin auth | HMAC-signed cookie (`ipam_admin`) set by a plain HTML login page; state flows into the Blazor circuit via `PersistentComponentState` | Config page is behind `ADMIN_PASSWORD`; mutations guarded in-circuit + cookie-protected JSON API |

## License

AGPL-3.0-or-later (LICENSE), dependencies honored via NOTICE: Boxicons (vendored, OFL-1.1),
noVNC (vendored, MPL-2.0 — AGPL per MPL-2.0 §3.3, license/author files kept in-tree),
xterm.js + addon-fit (vendored, MIT), SSH.NET (NuGet, MIT), IEEE OUI data (attribution),
.NET/EF Core/SQLitePCLRaw (MIT/Apache-2.0), SQLite (public domain).

## Data model

- `Subnet` — Name, Network (CIDR, unique).
- `Device` — one row per normalized **MAC** (unique). Name (null = unnamed/discovered),
  IsHidden, IsDeleted/DeletedAt (recycle bin), LastSeenAt, and `GroupKey`
  (nullable TEXT): rows sharing a GroupKey are merged into **one logical device with
  multiple MACs** (user-initiated merge/split). Ungrouped rows (GroupKey NULL) are
  standalone devices. Name/hidden are kept in sync across all rows of a group.
- `DeviceIpAddress` — per-**MAC** IP: it references the `Device` row (the MAC), never a
  group — IPs stay linked to the MAC address, not to the merged device. SubnetId (nullable),
  Source (Discovered/Manual),
  `OwnerDeleted` (denormalized for the partial unique index), LastSeenAt,
  `OpenPorts` (comma-separated). (VncPassword/VncPort/Thumbnail/ThumbnailAt columns existed
  until beta.21 and are dropped by a startup migration in beta.22.)
- `AppSetting` — key/value store for `scan_ports`, `http_ports`, `vnc_ports`, `ssh_ports`.
- DB-level rule: partial unique index `DeviceIpAddresses(IpAddress) WHERE OwnerDeleted = 0`
  → an IP can never belong to two active devices, even under races.

## Requirements checklist

| # | Requirement (from user) | Implementation | Status |
|---|---|---|---|
| 1 | Dashboard: unnamed discovered devices at top | `Home.razor` "Discovered" section: unnamed devices + unclaimed online IPs shown as cards, only rendered when discoveries exist; inline rename / claim forms + Hide on each card | done |
| 1b | Dashboard: manual add-device not always visible | Floating action button (bottom-right, `bx-plus`) opens a modal popup with the add-device form | done |
| 2 | Dashboard: card per subnet with stats (online count etc.), click → subnet page | `Home.razor` subnet cards → `/subnet/{id}` (`SubnetDetails.razor`) | done |
| 3 | Dashboard: list of all devices (devices can be in multiple subnets) | `Home.razor` "Devices" table; membership computed per subnet | done |
| 3b | Sidebar menu: icons on every entry; subnet pages listed under Dashboard; Recycle bin + Configuration pinned to the bottom | `NavMenu.razor` (Boxicons v2.1.4 `<i class="bx …">` icons, self-hosted in `wwwroot/vendor/boxicons/`; `nav` + `nav-bottom` sections; `DeviceService.GetSubnetsAsync`) | done |
| 4 | Subnet page: 4 sections — Unnamed / Online / Offline / Hidden (collapsed) | `SubnetDetails.razor` via `DeviceTable.razor`; Hidden in `<details>` | done |
| 5 | Unnamed section: easy naming; discovery via ping (+ARP when available) | Ping sweep finds online IPs. If the host ARP table is readable (host network mode / bare metal — no capabilities needed), IPs→MACs auto-create unnamed devices; otherwise online IPs are *unclaimed* and claimed manually (enter MAC/name) or assigned to an existing device. Inline rename forms for unnamed devices | done |
| 6 | Online = ping polling, named only | `PingService` sweep each interval; online = LastSeenAt within `ONLINE_WINDOW_SECONDS` | done |
| 7 | Offline = named, seen before, not online now | `SubnetDetails.razor` Offline section | done |
| 8 | Hidden devices collapsed, named + unnamed | `IsHidden` flag, `<details>` section, Hide/Unhide buttons | done |
| 8b | Easy hide for unnamed discovered devices + unclaimed online IPs | Hide button on dashboard cards + subnet tables; hidden unclaimed IPs stored in AppSettings `hidden_unclaimed_ips`; hidden devices/IPs are only listed (collapsed, with Unhide) on the **subnet pages**, never on the dashboard | done |
| 9 | Config page behind admin password; add/remove subnets | `/config` gated by `AdminAuthState` + `/login` endpoint; add/remove via `DeviceService` | done |
| 10 | Discovered devices never auto-named | Discovery only sets Mac/IPs, never Name | done |
| 11 | Devices identified by MAC | `Device.Mac` unique index; discovery upserts by MAC | done |
| 12 | Discovered IPs auto added/removed | Changed with req. 5: ping-only discovery can't learn MACs, so online IPs are surfaced as *unclaimed* and claimed manually; ping still updates last-seen automatically | done (changed) |
| 13 | Edit devices: rename, manual add/remove IPs | `DeviceDetails.razor` + `DeviceService.RenameAsync/AddIpAsync/RemoveIpAsync` | done |
| 14 | Remove device only if offline | `DeviceService.DeleteAsync` throws if any IP online; UI disables button when online | done |
| 15 | Recycle bin for removed devices (restore / purge) | `IsDeleted` + `/recyclebin` page; restore re-checks IP conflicts | done |
| 16 | Same IP on two devices at once impossible | App-level check (`IpConflictException`) + partial unique DB index | done |
| 17 | Easy install without Docker | Proxmox LXC via `proxmox/ct-ipam.sh` (whiptail GUI), bare-metal via `install/install.sh`; release binaries on GitHub tags | done |
| 18 | C# / Blazor | Blazor Server, .NET 10 | done |
| 19 | Show manufacturer from MAC | Embedded IEEE OUI DB → `OuiLookupService`, shown in all device tables + device page | done |
| 20 | VNC thumbnails of devices running a VNC server | Still removed (a server-side screenshot needs the VNC password on the server, which is unsafe on a passwordless web service): `VncScreenshotService`, `/thumbnail/*`, `/api/vncinfo/*`, `/api/vnc/refresh/*`, `VncPassword`/`Thumbnail`/`ThumbnailAt` columns are gone for good (dropped by a startup migration in beta.22) | removed (beta.22, stays removed) |
| 21 | Live VNC console (noVNC) | Back in beta.24: `/console/{ipId}` with vendored noVNC, server-side `/ws/vnc?ipId=` WebSocket→TCP bridge that only pipes raw RFB bytes and only allows IPs of known non-deleted devices (VNC port = first open port in `vnc_ports`, fallback 5900). The VNC password is typed in the browser and used only there for the RFB handshake (`credentials` option of noVNC) | done (beta.24, bridge kept) |
| 22 | Per-device VNC password + default VNC password in config | Never stored: no `VncPassword` column, no `vnc_default_password` setting. Password lives only in the browser; "remember me" saves it to that browser's localStorage (`ipam.vnc.<ipId>`) only | done (browser-only, beta.24) |
| 33 | SSH terminal in the browser (xterm.js), no server-side credential storage | `/ssh/{ipId}` page with vendored xterm.js + fit addon; server-side `/ws/ssh?ipId=` bridge (SSH.NET 2026.0.1): the first WS message is JSON `{username,password,privateKey,cols,rows}` and is used **in-memory for that session only, never persisted**; later text messages `{"resize":{cols,rows}}` resize the pty; binary frames are terminal I/O. SSH port = first open port in `ssh_ports`, fallback 22. "Remember me" stores creds in the browser's localStorage only (`ipam.ssh.<ipId>`) | done (beta.24) |
| 23 | Scan other common ports | `PortScanService` over configurable `scan_ports`; open ports stored per IP and shown as badges | done |
| 24 | HTTP(S) button on devices hosting a web server | Web button (when an `http_ports` port is open) links directly to `http(s)://ip:httpPort`, always opened in a new tab (`target=_blank`); no iframe preview (removed — X-Frame-Options/CSP issues) | done |
| 25 | Config settings for scan / HTTP / VNC / SSH ports | Config page inputs for `scan_ports`, `http_ports`, `vnc_ports`, `ssh_ports` (comma lists, ranges `5900-5905` allowed) | done |
| 26 | Auto IP/device updating on scan | `ApplyDiscoveredAsync` reconcile: new IP for a known MAC is added and the old IP removed when the device is reachable via another IP (any subnet); an IP now seen on a different MAC is taken from the old device even if it is offline; an offline device left with zero IPs is auto-moved to the recycle bin; offline devices otherwise keep their IPs; manual devices without IPs are never auto-recycled | done |
| 27 | Multi-site, peer-to-peer (no master/slave, >2 sites) | `Site` table (one `IsLocal` row + peer rows with shared secret, status pending/confirmed); connect by URL (IPv4/IPv6) + secret, **confirmed on both sides** in the Configuration page; peer API `/api/peer/*` (request/accept/snapshot/edit fan-out) authed by `X-Ipam-Peer-Url`+`X-Ipam-Peer-Key`; each site keeps its own subnets/devices/IPs; UI merges snapshots: dashboard shows all devices (by MAC) + one subnet card per network labeled with all sites; subnet pages merged by network (`/subnet/n/{base64url(cidr)}`); app informational versions are exchanged and must match exactly during request/accept and via `X-Ipam-Peer-Version` on every authenticated peer call; mismatches are refused with HTTP 409, incompatible snapshots are never merged, and version/unreachable/other peer failures surface as global warning banners and per-site health badges; edits fan out to all confirmed peers; IPs unique per site — each site has its own DB, so the local `IX_DeviceIpAddresses_Ip_Active` on `IpAddress` *is* the per-site rule (remote IPs are merged in memory, never stored locally); devices global by MAC; subnets/site settings are site-local | done |
| 28 | A device can have multiple MAC addresses; IPs stay linked to the MAC, not the device; manual merge of MACs/devices into one device + split back; synced to all peer sites | `Device.GroupKey`: rows sharing a key form one device (`DeviceService.MapGroup`); `DeviceIpAddress.DeviceId` still points at the MAC row; `MergeByMacAsync`/`SplitByMacAsync` (group-wide name/hidden unify) fan out via `/api/peer/device/merge` + `/api/peer/device/split` (`PeerMerge`/`PeerSplit`, applied on every peer that knows the MACs); snapshots carry `Macs`+`GroupKey` per device so merged dashboards/subnet pages union groups across sites by shared MACs; UI: device page lists all MACs with per-MAC Split buttons + a searchable multi-select device picker for merging, MAC column shows all MACs, IP table shows the owning MAC; discovery reconcile (stale-IP removal, auto-recycle) is group-aware | done |
| 29 | Searchable tables everywhere + searchable merge picker | Search input above every device table (`DeviceTable.razor`, dashboard devices table, recycle bin) and above the unnamed/unclaimed card grids on subnet pages; filters name, all MACs, vendor, IPs, site names. Merge UX: device page shows a filterable table of all other devices with checkboxes + "Merge selected (n) into this device" (`MergeByMacsAsync`, fans out the full MAC list to peers) | done |
| 32 | Tables adapt to the page width | Content area is fluid (no max-width cap, `min-width: 0` on the flex child); every table sits in a `.table-wrap` horizontal-scroll container so wide tables scroll instead of breaking the layout on narrow screens; cells wrap long values (`overflow-wrap: anywhere`); below 900px the sidebar collapses to icons-only and padding shrinks | done |
| 31 | Unnamed-device and unassigned-IP cards of OTHER sites shown on every site's app | Peer snapshots now carry `unclaimedIps` (the peer's online, unowned, non-hidden IPs); the merged dashboard shows unnamed devices + unclaimed IPs from ALL sites as cards with site pills (`UnclaimedIpDto` tags the owning site; subnet pages include remote unclaimed IPs in the network too); Hide on a remote unclaimed IP fans out via `/api/peer/unclaimed/hide` so the owning site hides it (and its snapshot stops listing it); assigning a remote unclaimed IP to a device that only exists on a peer fans the IP add out instead of failing locally | done |
| 30 | Subnet page layout matches the dashboard | Unnamed devices and unassigned (unclaimed) online IPs render as dashboard-style cards (inline rename / create-or-assign forms, Edit/Hide/Remove actions) and their sections are hidden entirely when empty; online/offline stay sortable tables, hidden stays collapsed | done |

## Discovery pipeline (per scan) — unprivileged

1. Candidate IPs = all hosts of all configured subnets + all known device IPs.
2. Parallel ping sweep → online set (persisted to `AppSettings.last_online_ips` for the UI).
3. ARP table read (`/proc/net/arp` / `arp -a` / `ip neigh` — no capabilities needed) → IP→MAC for online
   IPs in subnets. Works fully when the app shares the host network namespace (`network_mode: host`,
   still unprivileged) or runs on the host; in bridge mode the table is near-empty and discovery
   falls back to ping-only.
4. `ApplyDiscoveredAsync`: upsert devices by MAC (never auto-named) + discovered IP rows; update
   `LastSeenAt`; then reconcile (req. 26): conflict-removal of IPs now on another MAC, stale-IP
   removal only when the device is online via another IP, auto-recycle of IP-less offline devices.
   Online IPs with no MAC/device → *unclaimed* list (claim with MAC/name in the UI, or assign to an
   existing device).
5. For online device IPs: TCP port scan over `scan_ports` → `OpenPorts`.

## HTTP API

Admin cookie required:
- `POST /admin/api/subnets` `{"name","network"}` / `DELETE /admin/api/subnets/{id}` / `POST /admin/api/scan`
- `GET /admin/api/sites` / `POST /admin/api/sites` `{"name","url","secret"}` / `POST /admin/api/sites/{id}/confirm` / `DELETE /admin/api/sites/{id}` (multi-site management)

Peer key + exact version required (`X-Ipam-Peer-Url`, `X-Ipam-Peer-Key` and `X-Ipam-Peer-Version` headers, confirmed peers only; request/accept bodies also carry the version):
- `POST /api/peer/request`, `POST /api/peer/accept` (connection handshake/confirm)
- `GET /api/peer/snapshot` (site name + subnets + devices/IPs for the merged UI)
- `POST /api/peer/device/update|delete`, `POST /api/peer/device/ip/add|remove` (edit fan-out)
- WebSocket bridges for the remote consoles (no admin cookie; restricted to IPs of known,
  non-deleted devices, 404 otherwise, 400 without a WebSocket upgrade):
  - `GET /ws/vnc?ipId={id}` — raw byte pipe to the device's detected VNC port; the VNC password
    never reaches the server (client-side RFB handshake only),
  - `GET /ws/ssh?ipId={id}` — first message must be JSON credentials, used in-memory for the
    session only and never persisted; `{"resize":{cols,rows}}` text messages resize the pty.

## Configuration

All runtime settings are stored in the DB (`AppSettings`) and edited on the Configuration page
(`Config.razor`), applied live via `DeviceService.ApplyDbSettingsAsync`:
`admin_password`, `admin_secret`, `poll_interval_seconds`, `online_window_seconds`,
`site_name`, `site_url`, `scan_ports`, `http_ports`, `vnc_ports`, `ssh_ports`.
Env vars (`ADMIN_PASSWORD`, `ADMIN_SECRET`, `SITE_NAME`, `SITE_URL`, `POLL_INTERVAL_SECONDS`,
`ONLINE_WINDOW_SECONDS`) only seed the DB on first run; `DATA_PATH` and `ASPNETCORE_URLS` are
bootstrap-only (DB location / listen address). Admin API: `GET/POST /admin/api/settings`.

## Known limitations

- MAC auto-discovery needs the machine's real ARP table: run on the host or in a **bridged** LXC
  (Proxmox `vmbr0`) — both unprivileged. Elsewhere, ping alone can't reveal MACs (L3 vs L2) —
  online IPs are claimed manually; everything stays unprivileged.
- Unprivileged ping needs `net.ipv4.ping_group_range` to cover the app user, or a setcap'd `ping`
  binary (automatic fallback in `PingService`).
- Schema changes are handled by `EnsureCreated` + lightweight `ALTER TABLE` migrations in `Program.cs`.
