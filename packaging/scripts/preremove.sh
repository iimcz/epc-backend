#!/bin/sh
# Runs before the package is removed (deb: prerm, rpm: %preun).

# Removal passes "remove"/"deconfigure" (deb) or "0" (rpm erase); upgrades pass
# "upgrade"/"1" and must leave the running service alone.
case "${1:-}" in
    remove|deconfigure|0)
        if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then
            systemctl stop "$SERVICE_UNIT" || true
            systemctl disable "$SERVICE_UNIT" >/dev/null 2>&1 || true
        fi
        ;;
esac

exit 0
