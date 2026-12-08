# Packaging

Builds the station into a `.deb` or `.rpm` from one shared payload: the same
published files, the same systemd unit, and the same maintainer scripts are
wrapped with the format-specific metadata only. Adding a new format means writing
one template, not duplicating the layout.

```
packaging/
  package.env                    # metadata + install paths (single source of truth)
  description.txt                # long description used by both formats
  build.sh                       # publish → stage → package (deb/rpm/both)
  emulation-station.service      # systemd unit, installed to /usr/lib/systemd/system
  emulation-station.env          # conffile, installed to /etc/emulation-station
  scripts/{preinstall,postinstall,preremove,postremove}.sh
  deb/control.in                 # Debian control template
  rpm/emulation-station.spec.in  # RPM spec template
  build/                         # generated: staged payload + per-format trees (git-ignored)
  dist/                          # generated: *.deb / *.rpm (git-ignored)
```

## Requirements

| Build | Needs |
|-------|-------|
| any | .NET SDK 10 (self-contained publish) |
| `.deb` | `dpkg-deb` (package `dpkg`) |
| `.rpm` | `rpmbuild` (package `rpm-build` / `rpm`) |

`fakeroot` is not needed (`dpkg-deb --root-owner-group`).

## Build

```sh
dotnet msbuild -t:PackageDeb    # → packaging/dist/emulation-station_<version>-<rev>_amd64.deb
dotnet msbuild -t:PackageRpm    # → packaging/dist/emulation-station-<version>-<rev>.x86_64.rpm
dotnet msbuild -t:Package       # both, published once
```

The same targets are MSBuild targets in `emulation-station.csproj` and shell out to
the standalone script, which can also be run directly:

```sh
./packaging/build.sh deb
./packaging/build.sh rpm
./packaging/build.sh clean
```

The version comes from `VERSION` if set, otherwise from the latest git tag,
otherwise `0.1.0`. `REVISION` defaults to `1`. Pre-release separators are
normalized for RPM (`.deb` would allow the `-`, RPM `Version` does not):

```sh
VERSION=1.4.0 REVISION=2 ./packaging/build.sh deb
VERSION=v1.4.0-rc1 ./packaging/build.sh rpm   # → Version: 1.4.0.rc1
```

The architecture follows `RID` (`linux-x64` → `amd64`/`x86_64`, `linux-arm64` →
`arm64`/`aarch64`); `DEB_ARCH`/`RPM_ARCH` override it if the mapping is ever wrong.

Only one of the two packagers is needed for a given format — on a Debian/Ubuntu
host `dotnet msbuild -t:PackageDeb` works out of the box; on Fedora/RHEL
`dotnet msbuild -t:PackageRpm` does.

### Building the RPM on a non-RPM host

`rpmbuild` is not available on Debian/Gentoo/Ubuntu. Publish once on the host, then
let a Fedora container do only the packaging step:

```sh
./packaging/build.sh publish
docker run --rm -v "$PWD:/src:ro" fedora:41 bash -c '
  dnf install -y -q rpm-build &&
  cp -a /src /work && cd /work &&
  NO_PUBLISH=1 ./packaging/build.sh rpm >&2 &&
  tar -cf - -C /work/packaging/dist .' | tar -xf - -C packaging/dist
```

The container builds in a private copy (`/work`) and streams the artifact back as a
tar, so nothing is written into the host tree and you do not end up with root-owned
files from a rootless container. Substitute `podman` for `docker` if you prefer.

If you run the build directly in a container with a writable bind mount instead, the
resulting `packaging/build/` and `packaging/dist/` will be owned by the container's
root — clean them from inside the container or with `sudo chown -R "$USER"`.

## What gets installed

| Path | Contents |
|------|----------|
| `/opt/emulation-station/` | self-contained app (binary, .NET runtime, `appsettings.json`) |
| `/opt/emulation-station/data/` | **state** — packages, kiosks, sessions, `station.json`, JWKS cache (created on install, never shipped or deleted) |
| `/etc/emulation-station/emulation-station.env` | site configuration (conffile: kept on upgrade, `%config(noreplace)` in the RPM) |
| `/usr/lib/systemd/system/emulation-station.service` | systemd unit |
| `/usr/bin/emulation-station` | convenience symlink |

The whole application and its data live under `/opt`, so the station is still a
single relocatable folder (plus the unit and env file).

Install/upgrade runs a `preinst` that creates the `emulation-station` system user
(and the `kvm` group if missing, adding the user to it) and a `postinst` that
creates `data/`, enables the service, and (re)starts it. Upgrading restarts the
service, so active stream sessions are interrupted.

Removing the package stops and disables the service but **keeps** `data/` and the
system user. A clean uninstall is explicit:

```sh
sudo apt remove emulation-station   # or: sudo dnf remove emulation-station
sudo rm -rf /opt/emulation-station /etc/emulation-station
sudo userdel emulation-station
```

## Configuration

`/etc/emulation-station/emulation-station.env` is read by systemd and then by the
app as ASP.NET Core configuration (`Section__Key=value`). It overrides the
shipped `/opt/emulation-station/appsettings.json`, which is replaced on upgrade.

The most important setting for a real deployment is the address clients use to
reach the station's stream ports:

```sh
LocalEmulation__StreamHost=192.168.1.50
```

Then `sudo systemctl restart emulation-station`. See the file itself for the
full annotated list (data directory, tms-backend registration, auth mode, QEMU
defaults).

## Verifying a build

```sh
dpkg-deb -I packaging/dist/*.deb          # metadata
dpkg-deb -c packaging/dist/*.deb | head   # payload
rpm -qip packaging/dist/*.rpm             # metadata
rpm -qlp packaging/dist/*.rpm             # payload
```

## Runtime notes

- Sessions need `qemu-system-x86_64` and `qemu-img` on `PATH`
  (`qemu-system-x86` + `qemu-utils` on Debian/Ubuntu, `qemu-system-x86-core` +
  `qemu-img` on Fedora). Both packages only *recommend* them
  (`Recommends:`/`%recommends`), because the agent itself works without them.
- `/dev/kvm` is `root:kvm 0660`. The package puts the service user in the `kvm`
  group; without KVM (`LocalEmulation__Qemu__Accelerator=tcg`) the unit still
  works, only much slower.
- The unit ships with `ProtectSystem=full`, so `/opt` (and therefore `data/`)
  stays writable while `/usr` and `/etc` are read-only. If you move
  `Station__DataDirectory` under `/home`, also drop `ProtectHome=yes`.
