#!/bin/sh
# Start the SyncSamurai Pro - Sync Backup Agent when the computer starts, before anyone signs in, for unattended backups:
#   sudo sh boot-start.sh enable      (and:  sudo sh boot-start.sh disable)
# The agent still runs as you, not as root. It turns on "lingering" for your account's systemd services, and allows
# your account to run exactly "shutdown -h now" and "shutdown -r now", for "shut down / restart after a backup".
set -eu
mode="${1:-}"
case "$mode" in enable|disable) ;; *) echo "Usage: sudo sh boot-start.sh enable|disable" >&2; exit 64 ;; esac
[ "$(id -u)" = 0 ] || { echo "Please run it with sudo." >&2; exit 1; }
user="${SUDO_USER:-}"
[ -n "$user" ] && [ "$user" != root ] || { echo "Run it with sudo from your own account, not as root." >&2; exit 1; }
home=$(getent passwd "$user" | cut -d: -f6)
uid=$(id -u "$user")
cfg="$home/.config/syncsamurai-agent"
sudoers=/etc/sudoers.d/syncsamurai-agent

as_user() { sudo -u "$user" XDG_RUNTIME_DIR="/run/user/$uid" "$@"; }

if [ "$mode" = enable ]; then
    command -v loginctl >/dev/null 2>&1 || { echo "This needs systemd (loginctl), which this system does not have." >&2; exit 1; }
    [ -f "$home/.config/systemd/user/syncsamurai-agent.service" ] || { echo "Install the agent first (sh install.sh)." >&2; exit 1; }
    loginctl enable-linger "$user"
    as_user systemctl --user enable syncsamurai-agent.service
    shutdown_bin=$(command -v shutdown || echo /sbin/shutdown)
    tmp=$(mktemp)
    echo "$user ALL=(root) NOPASSWD: $shutdown_bin -h now, $shutdown_bin -r now" > "$tmp"
    if visudo -cf "$tmp" >/dev/null; then install -m 440 "$tmp" "$sudoers"; fi
    rm -f "$tmp"
    sudo -u "$user" mkdir -p "$cfg"
    echo enabled | sudo -u "$user" tee "$cfg/boot-start" >/dev/null
    echo "Done: the agent now starts with the computer, before anyone signs in."
else
    loginctl disable-linger "$user" 2>/dev/null || true
    rm -f "$sudoers" "$cfg/boot-start"
    echo "Start at boot removed (the agent still starts when you sign in, if that is turned on)."
fi
