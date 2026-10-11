# Emulation Station

Local backend for emulation-station-ui and gRPC agent for tms-backend remote control.

## Quick start

```sh
dotnet run
```

- HTTP API: http://localhost:5239
- gRPC (TmsAgent): http://localhost:6001

## What it does

1. **Registers** with tms-backend as a remote PC (see `TMS_AGENT.md` at the repo root).
2. **Receives** game/kiosk packages over gRPC (`import_game`/`import_kiosk`).
3. **Stores** them on local disk under `./data/` (no database needed).
4. **Serves** the game library to emulation-station-ui over HTTP.
5. **Launches** emulators for streaming (Linux-only).

## Self-contained Linux deployment

```sh
# Publish (on Linux or with cross-gen):
dotnet publish -c Release -r linux-x64 --self-contained true -o publish/linux-x64

# Install:
sudo mkdir -p /opt/emulation-station
sudo cp -r publish/linux-x64/* /opt/emulation-station/

# Run (data directory is created relative to cwd):
cd /opt/emulation-station
sudo ./emulation-station
```

The binary is self-contained — no .NET runtime install needed on the target.

## Configuration

Edit `appsettings.json` or use environment variables:

- `Station__DataDirectory` — where state lives (default `./data`)
- `Station__DeviceId` — machine ID (auto-derived if empty)
- `TmsBackend__BaseUrl` — tms-backend URL
- `TmsBackend__RegistrationSecret` — shared secret (must match tms-backend)
- `TmsBackend__AutoRegister` — set `false` to run offline
- `Auth__AdminPin` — PIN for the UI (empty = no auth, dev only)

See `AGENTS.md` for full documentation.
