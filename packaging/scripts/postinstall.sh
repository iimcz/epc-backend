#!/bin/sh
# Runs after the payload is unpacked (deb: postinst configure, rpm: %post).

# Persistent state is not part of the package: create it and hand it to the service
# account. When upgrading a station that was previously run as root, adopt the tree
# once so the service can write to it again.
if [ ! -d "$DATA_DIR" ]; then
    install -d -m 0750 -o "$PKG_USER" -g "$PKG_GROUP" "$DATA_DIR"
elif [ "$(stat -c '%U' "$DATA_DIR" 2>/dev/null || echo '')" != "$PKG_USER" ]; then
    chown -R "$PKG_USER:$PKG_GROUP" "$DATA_DIR"
    chmod 0750 "$DATA_DIR"
fi

if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then
    systemctl daemon-reload || true
    systemctl enable "$SERVICE_UNIT" >/dev/null 2>&1 || true
    # 'restart' also starts an inactive unit, so this covers fresh installs and
    # upgrades alike. Active stream sessions are interrupted by an upgrade.
    if ! systemctl restart "$SERVICE_UNIT"; then
        echo "warning: $SERVICE_UNIT failed to start — check 'journalctl -u $SERVICE_UNIT'" >&2
    fi
fi

exit 0
