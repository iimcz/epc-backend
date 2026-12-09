#!/bin/sh
# Runs before the payload is unpacked (deb: preinst, rpm: %pre).
# Creates the unprivileged service account and gives it access to /dev/kvm.

if ! getent group "$PKG_GROUP" >/dev/null 2>&1; then
    groupadd --system "$PKG_GROUP"
fi

# /dev/kvm is root:kvm 0660 on most distros; without this group the station cannot
# start VMs with the KVM accelerator. Create it if the machine has none yet.
if ! getent group kvm >/dev/null 2>&1; then
    groupadd --system kvm
fi

if getent passwd "$PKG_USER" >/dev/null 2>&1; then
    usermod --append --groups kvm "$PKG_USER" || true
else
    # The nologin path differs between distros (and minimal images may lack it).
    login_shell=/usr/sbin/nologin
    [ -x "$login_shell" ] || login_shell=/sbin/nologin
    [ -x "$login_shell" ] || login_shell=/bin/false

    useradd --system \
        --gid "$PKG_GROUP" \
        --groups kvm \
        --home-dir "$INSTALL_DIR" \
        --no-create-home \
        --shell "$login_shell" \
        --comment "Emulation Station" \
        "$PKG_USER"
fi

exit 0
