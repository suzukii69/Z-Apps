#!/bin/sh
# Removes the SyncSamurai Pro - Sync Backup Agent for the current user. Backups already on the PC are not touched.
# What happens to the host information and settings (the PC it backed up to, the folders chosen, the pairing):
#   --keep-settings     keep them, so a later reinstall continues where this one left off
#   --save-copy         save the jobs to ~/Documents/SyncSamurai Agent Jobs, then remove the settings
#   --remove-settings   remove them without a copy
# Without one of these, and when run in a terminal, it asks.
set -u
dest="$HOME/.local/share/syncsamurai-agent"
cfg="${XDG_CONFIG_HOME:-$HOME/.config}"
mode="${1:-}"

if [ -z "$mode" ] && [ -t 0 ]; then
    echo "What should happen to the agent's host information and settings?"
    echo "  [1] Keep them (recommended)"
    echo "  [2] Save a copy to my Documents folder, then remove them"
    echo "  [3] Remove them without a copy"
    printf "Choose 1, 2 or 3: "
    read -r c
    case "$c" in 2) mode="--save-copy" ;; 3) mode="--remove-settings" ;; *) mode="--keep-settings" ;; esac
fi
[ -z "$mode" ] && mode="--keep-settings"

# A copy first: if it can't be made, nothing is removed.
if [ "$mode" = "--save-copy" ]; then
    if "$dest/ssagent" save-settings; then mode="--remove-settings"; else echo "The copy could not be saved, so nothing was removed." >&2; exit 1; fi
fi

# Start at boot, if set up, is removed first (needs sudo); without that, nothing else is removed.
if [ -f "$cfg/syncsamurai-agent/boot-start" ]; then
    sudo sh "$dest/boot-start.sh" disable || { echo "Start at boot could not be removed, so nothing was removed." >&2; exit 1; }
fi

"$dest/ssagent" stop >/dev/null 2>&1 || true
if command -v systemctl >/dev/null 2>&1; then
    systemctl --user disable --now syncsamurai-agent.service 2>/dev/null || true
    rm -f "$cfg/systemd/user/syncsamurai-agent.service"
    systemctl --user daemon-reload 2>/dev/null || true
fi
# Also close an agent of this account started from any other folder (an earlier version, a download folder).
pkill -u "$(id -u)" -x ssagent 2>/dev/null || true
pkill -u "$(id -u)" -x ssagent-app 2>/dev/null || true
rm -f "$cfg/autostart/syncsamurai-agent-tray.desktop"
rm -f "$cfg/autostart/syncsamurai-agent.desktop" "${XDG_DATA_HOME:-$HOME/.local/share}/applications/syncsamurai-agent.desktop"
[ -L "$HOME/.local/bin/ssagent" ] && rm -f "$HOME/.local/bin/ssagent"
rm -rf "$dest"
if [ "$mode" = "--remove-settings" ]; then rm -rf "$cfg/syncsamurai-agent"; echo "Removed the agent's host information and settings."; else echo "Kept the host information and settings."; fi
echo "SyncSamurai Pro - Sync Backup Agent removed."
