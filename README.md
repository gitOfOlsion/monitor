# Peripheral Monitor

> Centralised, real-time peripheral, PC security, and endpoint monitoring for personal home/work PCs and multi-institution fleets — with browser-based remote desktop, installed software & open-port audits, live system metrics, application control, and reporting.

![.NET](https://img.shields.io/badge/.NET-10.0-purple)
![Platform](https://img.shields.io/badge/agent-Windows%20%7C%20Linux-blue)
![Deploy](https://img.shields.io/badge/deploy-Docker%20Compose-2496ED)

---

## Overview

Peripheral Monitor is a multi-tenant device monitoring and remote-access platform built for both **individuals** (home PCs, personal laptops, remote work computers) and **organisations** (schools, universities, companies, hospitals). A lightweight **Agent** runs as a service on each monitored machine and reports peripheral connect/disconnect events, live system metrics, security & software audits, and the logged-in user to a central **Server** over a persistent outbound SignalR connection. Users and administrators open a web **Dashboard** to view devices, approve agents, run `C:\` / system software & open-port audits, open browser-based remote desktop sessions, manage per-workspace/per-device features, and generate reports.

The platform runs as a set of Docker containers orchestrated with Docker Compose, behind a single Caddy reverse proxy.

---

## Architecture

The system is split into independently deployed tiers. **The web tier never touches the database directly** — it talks to the server tier over HTTP through a typed API client (`ServerApiClient`), and the server tier owns all data access.

```
                          Browser (desktop / mobile)
                                    │  HTTPS (TLS 1.2/1.3)
                          ┌─────────▼──────────┐
                          │   Caddy (pm_caddy) │   reverse proxy + auto-TLS
                          │  (/api & /seq 404) │
                          └───┬───────────┬────┘
             /  /download/*  │           │  /remote/*      /monitor (WSS)
        ┌────────────▼─────────┐   ┌─────▼──────┐               │
        │  Web  (pm_web :5001) │   │ Guacamole  │               │
        │  Blazor Server       │   │ (web RDP)  │               │
        └────────────┬─────────┘   └─────┬──────┘               │
                     │ HTTP + X-Internal-Key   │ RDP over tunnel│
        ┌────────────▼─────────────────────────▼────────────────▼──┐
        │             Server (pm_server :5000)                     │
        │  Internal REST API · MonitorHub (SignalR) ·              │
        │  TunnelManager · Metrics · Features · Auth · Reporting   │
        └───────┬──────────────────────────┬───────────────────────┘
                │ EF Core                  │ SignalR (outbound WSS tunnel)
        ┌───────▼────────┐        ┌────────▼──────────────────┐
        │ PostgreSQL     │        │  Agents (Windows / Linux) │
        │ (pm_db)        │        │  behind NAT, 0 inbound    │
        └────────────────┘        │  ports · 127.0.0.1 only   │
                                  └───────────────────────────┘
        (pm_seq runs on the internal Docker network only; never exposed publicly)
```

### Containers

| Container | Role |
|---|---|
| `pm_web` | Blazor Server dashboard (port 5001) |
| `pm_server` | ASP.NET Core REST API + SignalR hub (port 5000) |
| `pm_db` | PostgreSQL 17 |
| `pm_caddy` | Reverse proxy + automatic TLS |
| `pm_guacamole` / `pm_guacd` | Apache Guacamole — browser-based remote desktop |
| `pm_seq` | Structured log viewer |

---

## Key features

- **Real-time peripheral tracking** — USB, keyboard, mouse, audio, HID, Bluetooth, storage, display and more, with a durable event history that survives agent restarts and reconnects.
- **Live system metrics** — per-device CPU, RAM, disk activity and network throughput, sampled from Windows performance counters (Task-Manager-equivalent) with live gauges and sparklines, organised by institution.
- **Logged-in user visibility** — the agent runs as LocalSystem and uses the Windows Terminal Services API to report the interactive user on each machine.
- **Security & software audit** — scan installed applications and versions (`C:\` / Windows Uninstall registry + `winget` update checks; `dpkg`/`rpm` + `apt` on Linux), inspect every listening TCP/UDP port with close/restrict/keep recommendations, and score desktop PC security best practices (Firewall, Defender, UAC, SMBv1, RDP/NLA, BitLocker, auto-updates, disk space) in a printable report.
- **Browser-based remote desktop** — RDP/VNC through Apache Guacamole over an outbound reverse SignalR tunnel, so agents behind home routers or corporate NAT need zero inbound ports.
- **Personal workspaces & multi-tenant** — works equally well for a single user's home/work PCs or multi-institution deployments; SuperAdmin sees everything, workspace/institution admins see only their own machines, and Viewers are read-only.
- **Feature management (SuperAdmin)** — turn features (File Share, Remote Desktop, Restart/Shutdown, Security & Software Audit, Reports, Application Control) on or off per workspace/institution or per device, with a two-tier override model (device → workspace/institution → default).
- **Application Control** — a block model that prevents the logged-in user from running disallowed file types / applications on the device (Windows enforcement via a SYSTEM process watcher; clean removal when disabled).
- **Reporting** — filter device events by institution, device, date range, category, event type and user, then print or save to PDF from the browser. Gated as a feature and hidden until enabled.
- **File share** — upload, download and delete files in a per-device shared folder.
- **Audit log** — every administrative action is recorded.
- **Mobile-friendly** — the dashboard is responsive, with an off-canvas navigation drawer on small screens.

---

## Technology

- **.NET 10** across Agent, Server, Web and Shared projects.
- **Blazor Server** for the dashboard (`pm_web`).
- **ASP.NET Core** REST API + **SignalR** hub for agent/dashboard realtime (`pm_server`).
- **PostgreSQL 17** via **EF Core** for persistence.
- **Apache Guacamole** for clientless remote desktop.
- **Docker Compose** for orchestration; **Caddy** for TLS and routing.
- **Serilog** → **Seq** for structured logging.

---

## Repository layout

```
PeripheralMonitor/
├── Agent/            # Cross-platform monitoring agent (Windows service / Linux daemon)
│   ├── AgentWorker.cs             # SignalR client, heartbeat, metrics sampling
│   ├── Services/
│   │   ├── EventStore.cs          # Durable JSONL outbox + append-only history
│   │   ├── FileShareService.cs    # Shared-folder upload/download/delete
│   │   └── AppControlEnforcer.cs  # Application Control enforcement
│   └── Installers/install.ps1     # Windows service installer (LocalSystem)
├── Server/           # REST API + SignalR hub + data access
│   ├── Controllers/  # Agents, Events, Institutions, Users, Features, Auth …
│   ├── Services/      # AgentService, MetricsService, FeatureService, UserService …
│   ├── Hubs/MonitorHub.cs
│   └── Data/AppDbContext.cs
├── Web/              # Blazor Server dashboard
│   ├── Components/Pages/           # Index (public), Dashboard, Agents, Metrics, Analytics, Reports, Features …
│   └── Services/ServerApiClient.cs # The web tier's only path to the server
├── Shared/           # DTOs and models shared by all projects
├── Caddy/            # Reverse-proxy configuration
├── Guacamole/        # Remote desktop gateway configuration
└── docker-compose.yml
```

---

## Getting started

### Prerequisites

- A Linux host with **Docker** and **Docker Compose**.
- Ports 80/443 reachable (for Caddy/TLS) if deploying with a domain.
- For agents: Windows 10/11 or Windows Server (primary), or Linux (best-effort).

### Run the stack

```bash
git clone <your-repo> PeripheralMonitor
cd PeripheralMonitor
docker compose up -d --build
```

The public landing page is served at the site root; the authenticated dashboard lives at `/dashboard` after sign-in. In development Caddy listens on port 80; for production, point a domain at the host and Caddy provisions TLS automatically (see `Caddy/Caddyfile`).

### First login

Sign in with the seeded SuperAdmin account, then create institutions and users from the dashboard. Change the seeded password immediately.

### Install an agent

1. In the dashboard, open an institution and choose **Download Agent → Windows installer (.exe)**. The file is pre-configured with the institution's enrolment token.
2. On the target machine, double-click it and accept the administrator prompt. The agent installs as the `PeripheralMonitorAgent` service running as **LocalSystem** (required for Terminal Services session queries) and begins reporting. It appears in **Apps & features**, where it can be uninstalled.
3. Approve the machine in the dashboard if it appears as pending.

**Mass deployment (GPO, Intune, scripts):**

```powershell
PeripheralMonitorAgent-Setup-<institution>.exe install --quiet     # unattended install
PeripheralMonitorAgent-Setup-<institution>.exe install --dry-run   # show what it would do
"C:\PeripheralMonitor\PeripheralMonitor.Agent.exe" uninstall --quiet [--purge]
```

Running the same installer again upgrades in place and keeps the event history. Exit codes: `0` ok, `1` failed, `2` no institution config, `3` admin rights declined.

How it works: the agent `.exe` is its own installer. When you download it, the server appends the institution's settings to the end of the stock `.exe` (`InstallerConfigTrailer`), so every download is personalised without a rebuild. A `.zip` with `install.ps1` is still available for script-based installs.

**Linux** — choose **Download Agent → Linux installer (.run)**, then:

```bash
sudo sh PeripheralMonitorAgent-Setup-<institution>.run              # install or upgrade
sh PeripheralMonitorAgent-Setup-<institution>.run --dry-run         # check, change nothing
sudo bash /opt/peripheral-monitor/uninstall.sh [--purge]            # remove
```

The `.run` file is a short shell script followed by a `.tar.gz` holding the agent, `install.sh` and the institution's config. The server generates it on the fly (`AgentPackageService.WriteLinuxInstallerAsync`). It needs systemd, bash and tar, and works offline: the agent is self-contained, so no .NET runtime is installed.

**Security defaults:** the install folder and `C:\ProgramData\PeripheralMonitor` are readable only by SYSTEM and Administrators. RDP is enabled for the agent tunnel but **not** opened in the firewall (the tunnel connects to `127.0.0.1`). On Linux, x11vnc listens on `127.0.0.1` only. Pass `--allow-lan-rdp` (`-AllowLanRdp` for the script) only if you also want direct RDP from the LAN.

---

## How some pieces work

### Durable event delivery

The agent writes every event to two JSONL files under `C:\ProgramData\PeripheralMonitor\` (Windows) or `/var/lib/peripheralmonitor/` (Linux): an **outbox** that is drained as events are acknowledged, and an append-only **history** that is never deleted. Each event carries a client-generated GUID; the server enforces a unique index so reconnects and retries never create duplicates.

### Live metrics

On Windows the agent reads `Win32_PerfFormattedData_*` performance counters (the same source Task Manager uses) for CPU, disk activity and network throughput, plus memory from the OS. The server keeps a short rolling window per device to drive the live gauges and sparklines on the Metrics dashboard, which groups devices by institution.

### How the connection works (and how it compares to a VPN or Cloudflare Tunnel)

Peripheral Monitor is **not a traditional VPN** — it uses an **application-layer outbound reverse tunnel over HTTPS/WebSockets (TLS)**, very similar in concept to **Cloudflare Tunnel (`cloudflared`)** or SSH reverse port forwarding (`ssh -R`), except self-hosted on your own server and locked to a single allowlisted localhost port.

#### Connection paths

1. **Agent PC → Server (`monitorhubs.net`)**
   - The agent initiates an **outbound-only WSS (WebSocket over TLS 1.2/1.3)** connection on port `443` to Caddy, authenticated with a signed **HS256 JWT** scoped to a single workspace/institution (`MonitorHub`).
   - **Zero inbound ports** are opened on your home router, corporate firewall, or PC.
2. **Browser → Server (`monitorhubs.net`)**
   - Browsers connect over **HTTPS** with signed `Secure`, `SameSite=Lax` auth cookies, CSRF antiforgery tokens, and AES-256-GCM encrypted DataProtection keys.
   - Internal `pm_web ↔ pm_server` API traffic stays on the private Docker `internal` network and requires a constant-time verified `X-Internal-Key` header; `/api/*` and `/seq/*` return `404` on the public internet.
3. **Remote Desktop data path**
   - `Browser` ↔ *(HTTPS/WSS)* ↔ `Caddy` ↔ `Guacamole` ↔ *(Docker internal bridge)* ↔ `pm_server` (`TunnelManager`) ↔ *(WSS/SignalR)* ↔ `Agent` (`TunnelClient`) ↔ *(`127.0.0.1:3389` loopback only)* ↔ `Windows RDP` (or `127.0.0.1:5900`/`22` on Linux).
   - `TunnelClient` enforces a strict platform port allowlist (`3389` on Windows; `5900`/`22` on Linux) and connects **only to `127.0.0.1`**, so the tunnel cannot be abused to reach arbitrary ports or pivot to other devices on the LAN.

#### Comparison: VPN vs. Cloudflare Tunnel vs. Peripheral Monitor

| Aspect | Traditional VPN (WireGuard / OpenVPN) | Cloudflare Tunnel (`cloudflared`) | Peripheral Monitor Reverse Tunnel |
|---|---|---|---|
| **Network layer** | Layer 3 (virtual NIC + IP routing) | Layer 7 (outbound TLS/QUIC tunnel) | Layer 7 (outbound HTTPS/WSS tunnel) |
| **Inbound ports on PC / router** | Often requires a public UDP port or relay | **None** (outbound 443/7844 only) | **None** (outbound 443 only) |
| **LAN exposure** | Can expose the entire subnet if misconfigured | Scoped to configured internal host/ports | **None** — hard-locked to `127.0.0.1` allowlisted port on that single PC |
| **Trust / traffic broker** | Peer-to-peer encrypted (WireGuard) | Cloudflare terminates TLS at its edge | **Self-hosted** — your own VPS terminates TLS (no third-party cloud edge) |
| **Remote desktop client needed** | Yes (RDP/VNC client + VPN client) | Separate app or browser proxy | **No** — clientless RDP/VNC directly in the browser |

For home PCs, remote work laptops, and institutional labs, this design eliminates the #1 Windows attack vector (**direct internet-exposed RDP on port 3389**) and prevents LAN lateral movement while keeping all traffic on infrastructure you own.

### Feature flags

Features resolve in three tiers: an explicit **device** override wins over an **institution** override, which wins over the feature's **catalog default**. Only SuperAdmin manages flags; enforcement is applied server-side on every gated endpoint (not merely hidden in the UI). Feature-gated pages such as Reports stay hidden for an institution until enabled.

### Application Control

When enabled for a device, the agent enforces a block-list policy (blocked extensions, blocked name patterns, allowed-pattern exceptions, optional installer blocking). On Windows a SYSTEM process watcher terminates disallowed processes shortly after launch; a hard protected-process list ensures system, shell and agent processes are never touched. Turning the feature off removes enforcement cleanly.

---

## Managing the agent (Windows)

```powershell
Get-Service PeripheralMonitorAgent
Restart-Service PeripheralMonitorAgent
Get-Content "C:\PeripheralMonitor\logs\agent-$(Get-Date -Format 'yyyyMMdd').log" -Tail 50 -Wait
```

---

## Security notes

- **Your VPS is the trust root**: Because TLS terminates at Caddy and `pm_server` relays SignalR and Guacamole traffic, anyone with root SSH access to the VPS (or `JWT_SECRET` / `SuperAdmin` credentials) controls connected machines. Harden the VPS with SSH key-only auth, disabled root password login, `ufw` allowing only `22/80/443`, and unattended OS security updates.
- **Privileged agent (`LocalSystem` / `root`)**: Required on Windows for Terminal Services session queries, registry/BitLocker security audits, and Application Control enforcement. Protect dashboard accounts with strong passwords; adding TOTP 2FA is recommended for production deployments.
- **Encrypted secrets at rest**: Stored RDP credentials and ASP.NET Core DataProtection key rings are encrypted with **AES-256-GCM** (never stored in plaintext).
- **Internal-only API & logs**: Caddy blocks `/api/*` and `/seq/*` publicly (`404`); `pm_web` authenticates every internal server call with `X-Internal-Key`, and `pm_seq` runs exclusively on the private Docker `internal` network.
- **Revoking a lost or compromised PC**: Agent JWTs are stored in `appsettings.local.json` (protected by filesystem ACLs). If a machine is lost or compromised, immediately **Reject** or **Delete** it in the dashboard.
- **Server-side enforcement**: Feature flags, workspace/institution tenant isolation, and role checks (`SuperAdmin` / `InstitutionAdmin` / `Viewer`) are enforced server-side on every endpoint. Change all seeded credentials before production use.

---

## License

Proprietary — all rights reserved.
