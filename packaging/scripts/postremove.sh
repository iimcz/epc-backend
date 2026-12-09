#!/bin/sh
# Runs after the package is removed (deb: postrm, rpm: %postun).

case "${1:-}" in
    remove|purge|0)
        if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then
            systemctl daemon-reload || true
        fi
        # Never delete downloaded packages automatically — a re-install picks them
        # up again. Point this out so a clean uninstall is a conscious decision.
        echo "note: downloaded packages and state were kept in $DATA_DIR."
        echo "note: remove that directory and the '$PKG_USER' user for a clean uninstall."
        ;;
esac

exit 0
