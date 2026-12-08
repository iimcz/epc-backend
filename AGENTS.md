# AGENTS.md — Emulation Station

Local backend for **emulation-station-ui** and a **gRPC agent** (TmsAgent) remotely
controlled by **tms-backend**. Runs on the game machine itself: receives packages over
gRPC, stores them on local disk, and serves them to the local UI for streaming.

## Role in the system

```
tms-backend (central, has DB, RSA private key for JWT signing)
    │  gRPC (TmsAgent contract, port 6001)
    │  HTTP (JWKS endpoint: /.well-known/jwks.json — public key only)
    ▼
emulation-station (this project, on the game machine)
    │  HTTP (REST, port 5239, JWT bearer auth in Jwt mode)
    ▼
emulation-station-ui (SvelteKit, local browser)
```

- **No database.** All state lives as JSON files + downloaded content under a single
  data directory (default `./data`, configurable via `Station:DataDirectory`).
- **Offline-capable.** Once packages are downloaded, the station operates without
  internet. Registration with tms-backend is retried in the background and is not
  required for local operation. In JWT mode, the JWKS public key is cached locally so
  token verification keeps working when tms-backend is temporarily unreachable.
- **Self-contained deployment.** Published as a self-contained .NET binary (no separate
  runtime needed). Target: Linux (`linux-x64`), installs into `/opt/emulation-station`.

## Stack

- .NET 10, ASP.NET Core (minimal APIs for HTTP, gRPC server for the agent contract)
- gRPC server (`Grpc.AspNetCore`) — contract in `Protos/tms_agent.proto` (copied from
  `tms-backend/Protos/tms_agent.proto`; that file is the source of truth, keep in sync)
- JWT bearer auth (`Microsoft.AspNetCore.Authentication.JwtBearer`) — validates tokens
  issued by tms-backend using its RSA public key (fetched via JWKS, cached locally)
- File-based storage (no EF Core, no database)
- Self-contained publish: `<PublishSelfContained>` when a RuntimeIdentifier is set,
  target `linux-x64`

## Commands

```sh
dotnet build
dotnet run                                    # dev: HTTP on :5239, gRPC on :6001

# Self-contained Linux publish (run on Linux or with cross-compilation):
dotnet publish -c Release -r linux-x64 --self-contained true -o publish/linux-x64

# Install to /opt (Linux):
sudo mkdir -p /opt/emulation-station
sudo cp -r publish/linux-x64/* /opt/emulation-station/
sudo /opt/emulation-station/emulation-station   # data goes to ./data (cwd-relative)

# Distribution packages (deb + rpm from one shared payload, see packaging/README.md;
# MSBuild targets in emulation-station.csproj wrapping the standalone packaging/build.sh):
dotnet msbuild -t:PackageDeb                  # needs dpkg-deb
dotnet msbuild -t:PackageRpm                  # needs rpmbuild
```

## Layout

- `Program.cs` — composition root; DI extensions in `Extensions/ServiceCollectionExtensions.cs`
- `Protos/tms_agent.proto` — gRPC contract (source of truth lives in tms-backend; copy here)
- `Auth/` — authentication helpers:
  - `AppRoles.cs` — role constants (must match tms-backend)
  - `UserAccess.cs` — role extraction from ClaimsPrincipal + per-game access checks
- `Grpc/TmsAgentService.cs` — gRPC server implementing the TmsAgent service
- `Storage/` — file-based persistence:
  - `IPackageStore.cs` — file-management seam: record persistence + content provisioning
  - `LocalPackageStore.cs` — local `IPackageStore`: JSON-file store + download/extract provisioning
  - `PackageRecord.cs` / `KioskRecord.cs` — persisted record types
  - `PackageStateKind.cs` — state enums (mirror the proto enums)
- `Services/` — business logic:
  - `PackageManager.cs` — import/delete orchestration (upsert semantics per TMS_AGENT.md)
  - `IEmulationBackend.cs` — emulation seam: session lifecycle, stream outputs, session commands
  - `LocalEmulationBackend.cs` — local `IEmulationBackend`: launches one QEMU process per session (Linux-only)
  - `Qemu/` — the QEMU building block used by the local backend:
    - `QemuInstanceConfig.cs` — per-session VM config (fluent: drives, networking, audio, PCI passthrough, resources, extra args) rendered to a command line
    - `QemuLauncher.cs` — starts the QEMU process and captures its stdout/stderr to the log
    - `QemuProcess.cs` — process wrapper: pid, exit event, kill/dispose
  - `StreamSession.cs` — session/stream-output model shared by the backend and the API
  - `SessionExpiryService.cs` — stops sessions whose client-ping lease expired
  - `RegistrationService.cs` — registers with tms-backend, retries until success
  - `JwksCacheService.cs` — fetches/caches/refreshes the JWKS public keys from tms-backend
- `Endpoints/` — HTTP API for the UI:
  - `GameEndpoints.cs` — `GET /api/games`, `GET /api/games/{id}` (role-filtered in JWT mode)
  - `StreamEndpoints.cs` — `POST/GET /api/stream[?gameId=]`, `GET /api/stream/{sessionId}`, `POST /api/stream/{sessionId}/stop|/command|/ping` (role-checked in JWT mode)
  - `StationEndpoints.cs` — `GET /api/station/health` (anonymous), `GET /api/station/info`
  - `AuthEndpoints.cs` — `GET /api/auth/me` (introspection: auth mode + user roles)
- `Options/` — validated options classes:
  - `StationOptions.cs` — data directory, device ID, backend selection, session idle timeout
  - `LocalEmulationOptions.cs` — local backend: stream host (external IP/domain), stream ports
  - `QemuOptions.cs` — local backend: QEMU defaults for session VMs (bound to `LocalEmulation:Qemu`)
  - `TmsBackendOptions.cs` — registration config
  - `GrpcServerOptions.cs` — gRPC port
  - `AuthOptions.cs` — auth mode (`None`/`Jwt`) + JWT validation settings
- `packaging/` — distribution packaging; one staged payload wrapped as deb or rpm:
  - `package.env` — shared metadata (name, maintainer, deps) and install paths
  - `build.sh` — publish → stage → `dpkg-deb` / `rpmbuild` (standalone script; also wrapped by the `Package*` MSBuild targets in `emulation-station.csproj`)
  - `emulation-station.service` / `emulation-station.env` — systemd unit + site conffile
  - `scripts/` — preinst/postinst/prerm/postrm maintainer scripts, shared by both formats
  - `deb/control.in`, `rpm/emulation-station.spec.in` — format-specific metadata templates

## Data directory layout

```
{DataDirectory}/          (default: ./data, resolved to absolute at startup)
  station.json            — device ID (persisted across restarts)
  jwks-cache.json         — cached JWKS public keys (for offline JWT verification)
  packages/
    {id}.json             — PackageRecord metadata
    {id}/                 — downloaded package content (extracted)
  kiosks/
    {id}.json             — KioskRecord metadata
    {id}/                 — downloaded kiosk content (extracted)
  sessions/
    {sessionId}/          — ephemeral per-session qcow2 overlays (game.qcow2, kiosk.qcow2);
                            deleted when the session stops (swept at startup)
```

Everything the station needs lives under this one folder — the installation is fully
self-contained and can be relocated by moving the folder.

## Authentication

Two modes, toggled via `Auth:Mode` in appsettings:

### `None` (loginless — for offline deployments)

- No auth middleware, no authorization policies.
- All endpoints anonymous. All games visible to everyone.
- `GET /api/auth/me` returns `{ "authMode": "None", "roles": ["Administrator", "Researcher", "Guest"] }`.

### `Jwt` (validate tms-backend JWTs)

- JWT bearer auth validates tokens using tms-backend's **RSA public key** (no shared secret).
- Public keys are fetched from tms-backend's `/.well-known/jwks.json` on startup, cached
  to `data/jwks-cache.json`, and refreshed hourly in the background.
- If tms-backend is unreachable, the cached keys keep token verification working.
- The HTTP API requires an authenticated user except for `/api/station/health` and
  `/api/auth/me`.
- **Role-based game filtering**: the JWT carries role claims (`Administrator`, `Researcher`,
  `Guest`). Each game package has `AllowedRoles` (set at import time). A user sees a game
  if their roles intersect with `AllowedRoles`, **or** if they have the `Administrator`
  role (admin override). Unauthorized access returns 404 (not 403) to avoid revealing
  which games exist.
- The gRPC TmsAgent listener binds to loopback by default (port 6001). Its authorization
  policy accepts calls without a JWT only when both socket addresses are loopback.
  The registration secret authenticates the station's registration request to TMS.

### How the UI authenticates (JWT mode)

The SvelteKit server-side handles the JWT — the browser never sees it:

1. User submits login form → SvelteKit server action calls tms-backend `POST /api/auth/login`
2. SvelteKit stores `accessToken` + `refreshToken` in httpOnly cookies
3. SvelteKit server-side calls emulation-station API with `Authorization: Bearer {accessToken}`
4. On 401 (token expired after 15 min), SvelteKit calls tms-backend `POST /api/auth/refresh`
   and retries

## Conventions

- **Options classes** are validated with `AddOptionsWithValidateOnStart` + DataAnnotations.
- **Prefer minimal API endpoint groups** and `IServiceCollection` extension methods
  (`.AddX()`) for anything larger than a few lines.
- **Comments only for non-obvious information** (rationale, gotchas); no restating of names.
- **snake_case in proto** is intentional — the C# generator keeps valid identifiers as-is,
  so generated methods are e.g. `ImportGameAsync` (server) while the backend's client calls
  `import_gameAsync`.
- **Game JSON is stored verbatim.** Copy-from-PC relies on the exact JSON being returned
  from `list_meta_game`. Parse tolerantly, never re-serialize.
- **Import is an upsert.** Same ID = update (e.g. new URL), same URL = no-op (no redownload).
  Content is immutable per URL.
- **Device IDs are normalized** (trimmed, lower-invariant) and treated as immutable.
- **Role checks return 404, not 403** — don't reveal which games exist to unauthorized users.

## gRPC contract (TmsAgent)

See `../TMS_AGENT.md` for the full agent-side notes and `../tms-backend/Protos/tms_agent.proto`
for the wire contract. Summary of what tms-backend calls:

| Method | Purpose |
|--------|---------|
| `ping` | Cheap liveness probe (3s deadline from backend) |
| `import_game` | Download a game package; upsert semantics |
| `import_kiosk` | Download a kiosk; upsert semantics |
| `delete_game` / `delete_kiosk` | Remove by ID; `DELETE_NOT_FOUND` if absent |
| `list_meta_game` / `list_meta_kiosk` | Everything on the machine, with current state |

Error codes: `IMPORT_OK`, `IMPORT_URL_NOT_VALID` (stale URL / S3 unreachable from this machine).
`DELETE_OK`, `DELETE_NOT_FOUND`.

State kinds: `DOWNLOADING`, `WAITING_FOR_DEPENDENCIES`, `READY` (games);
`DOWNLOADING`, `READY` (kiosks). `progress_percent` (0–100) is set during downloads.

## Platform notes

- **Target: Linux.** The actual emulation (launching emulators) is Linux-only.
- **Development: Windows is fine.** The HTTP API, gRPC server, file storage, JWT auth,
  and registration all work on Windows. Only the local emulation backend's process
  launching is gated behind `OperatingSystem.IsLinux()` (`IEmulationBackend.IsSupported`).
- **Emulation backend** starts one QEMU process per stream session: the game package's
  qcow2 disk (drive id `game`) and a kiosk's qcow2 disk (drive id `kiosk`), each mounted
  through a per-session overlay so the shared base images stay read-only and concurrent
  sessions never collide. Each session gets its own host-forwarded ports (RDP/Sunshine/
  Sunshine API) allocated from `LocalEmulation:Qemu:PortRangeStart/End`, reported in the
  session's `ConnectionInfo`. Requires `qemu-system-x86_64` + `qemu-img` on PATH and the
  station user in the `kvm` group (`/dev/kvm` is `root:kvm`); set
  `LocalEmulation:Qemu:Accelerator=tcg` to run without KVM. WSL2 works (nested
  virtualization). Process exit maps to session Stopped/Failed; stop/expiry/shutdown
  kill the process and release its ports/overlays.
- **View-only browser console**: when `LocalEmulation:Qemu:EnableVncView` is true (default),
  each session also gets a VNC WebSocket listener. QEMU is launched with
  `-vnc 127.0.0.x:0,websocket=0.0.0.0:{wsPort}` — the raw VNC TCP binds to a per-session
  loopback address (the whole 127/8 block is loopback on Linux, so it's never reachable
  from the network; display 0 → TCP 5900 is safe because each session gets a distinct
  loopback IP via a counter). The WebSocket port comes from the host port pool and is
  reported as a `vnc-view` StreamOutput. The UI renders it with noVNC in view-only mode.
  Requires QEMU 6.0+ (`websocket=host:port` syntax). The WebSocket listener is
  unauthenticated — same trust model as the exposed RDP port (trusted LAN only).
- **WebSocket proxy for raw-TCP outputs (RDP)**: browsers can't open raw TCP, so outputs
  listed in `LocalEmulationBackend.WebSocketProxiedOutputs` (currently just `rdp`) are
  bridged by the station itself: `GET /api/stream/{sessionId}/ws/{outputId}` accepts a
  WebSocket and pipes it to the session's host-forwarded port on loopback. The `rdp`
  StreamOutput carries a `webSocketPath` connection-info key pointing at that route.
  To expose another port this way, add its output id + pool index to that table and a
  matching hostfwd entry next to it. VNC is not proxied this way — QEMU serves its
  WebSocket natively (see above). Same unauthenticated, trusted-LAN trust model; the
  route is `AllowAnonymous` (browsers can't send bearer headers on a WebSocket upgrade)
  and does the usual per-session access check itself, returning 404 on failure.
- **Audio rides the VNC connection**: when `LocalEmulation:Qemu:EnableAudio` is true
  (default), each session gets an emulated sound card (`AudioDevice`, default `intel-hda`
  paired with an `hda-duplex` codec) on a dedicated audiodev
  (`-audiodev {AudioDriver},id=audio0`; default driver `none` discards host-side output).
  The `-vnc` option references that audiodev (`…,audiodev=audio0`), so QEMU captures the
  guest's playback and streams it to VNC clients that advertise the audio pseudo-encoding
  (-259) on the same WebSocket connection as the framebuffer — no extra port or
  StreamOutput. The UI's noVNC wrapper (`qemu-sound.ts`) speaks that extension. Use e.g.
  `AudioDriver=pa` to also play audio on the host.
- **Self-contained publish** bundles the .NET runtime — no `dotnet` install needed on
  the target machine.
- **Distribution:** `.deb` and `.rpm` from `packaging/` (one payload + one systemd unit,
  format-specific metadata only). Installs to `/opt/emulation-station`, service user
  `emulation-station`, unit `emulation-station.service`, config in
  `/etc/emulation-station/emulation-station.env`, state in `/opt/emulation-station/data`.
  AppImage/Flatpak later.
  All cache and downloaded files go into the data directory under the install folder.

## Configuration

Key settings in `appsettings.json`:

| Section | Key | Purpose |
|---------|-----|---------|
| `Station:DataDirectory` | | Where all state lives (default `./data`) |
| `Station:DeviceId` | | Machine ID for registration (auto-derived if empty) |
| `Station:Backend` | | Station backend pair: `Local` (default), `Ovirt` (future) |
| `Station:SessionIdleTimeoutSeconds` | | Stop stream sessions with no client ping after N seconds (default 300, 0 = off) |
| `LocalEmulation:StreamHost` | | External IP/domain used in stream `ConnectionInfo` (never localhost) |
| `LocalEmulation:Qemu:*` | | QEMU defaults for session VMs: `BinaryPath`, `QemuImgPath`, `MachineType`, `Accelerator` (`kvm`/`tcg`), `CpuModel`, `MemoryMb`, `CpuCores`, `Display`, `GraphicsDevice` (`-device` graphics model, default `VGA`), `BootOrder`, `KioskId`, `GameDiskFileName`/`KioskDiskFileName`, `ExtraArgsFile`, `PciPassthroughDevices`, `EnableVncView` (per-session VNC WebSocket for view-only browser console, requires QEMU 6.0+), `EnableAudio` (emulated sound card per session, streamed to VNC clients over the same WebSocket via QEMU's -259 audio pseudo-encoding), `AudioDriver` (`-audiodev` driver spec, default `none` = host output discarded), `AudioDevice` (sound card model, default `intel-hda` + `hda-duplex` codec), `PortRangeStart`/`PortRangeEnd` (host port pool for per-session stream forwards) |
| `TmsBackend:BaseUrl` | | tms-backend URL to register with |
| `TmsBackend:RegistrationSecret` | | Shared secret (matches `PcRegistration:Secret` on tms-backend) |
| `TmsBackend:AutoRegister` | | Set false to run fully standalone/offline |
| `Grpc:AgentPort` | | gRPC listen port (default 6001, matches tms-backend's `Grpc:AgentPort`) |
| `Auth:Mode` | | `None` (loginless) or `Jwt` (validate tms-backend JWTs) |
| `Auth:Jwt:Issuer` | | Expected JWT issuer (must match tms-backend's `Jwt:Issuer`) |
| `Auth:Jwt:Audience` | | Expected JWT audience (must match tms-backend's `Jwt:Audience`) |
| `Auth:Jwt:JwksUrl` | | tms-backend's JWKS endpoint (public keys only) |
| `Kestrel:Endpoints` | | HTTP (5239) and gRPC (6001) listen URLs |

The Sunshine PIN on the stream page is **not** app auth — it's for pairing a Sunshine
streaming session: the client sends `{ "type": "pair", "pin": "..." }` to
`POST /api/stream/{sessionId}/command`, and the backend forwards it to the Sunshine
instance inside the running session.
