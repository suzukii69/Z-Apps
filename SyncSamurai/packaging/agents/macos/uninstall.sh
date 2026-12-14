#!/bin/sh
# Removes the SyncSamurai Pro - Sync Backup Agent for the current user. Backups already on the PC are not touched.
# What happens to the host information and settings (the PC it backed up to, the folders chosen, the pairing):
#   --keep-settings     keep them, so a later reinstall continues where this one left off
#   --save-copy         save the jobs to ~/Documents/SyncSamurai Agent Jobs, then remove the settings
#   --remove-settings   remove them without a copy
# Without one of these, and when run in a terminal, it asks.
set -u
app="$HOME/Library/Application Support/SyncSamurai Agent"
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

if [ "$mode" = "--save-copy" ]; then
    if "$app/bin/ssagent" save-settings; then mode="--remove-settings"; else echo "The copy could not be saved, so nothing was removed." >&2; exit 1; fi
fi

if [ -f "$app/boot-start" ]; then
    sudo sh "$app/bin/boot-start.sh" disable || { echo "Start at boot could not be removed, so nothing was removed." >&2; exit 1; }
fi

"$app/bin/ssagent" stop >/dev/null 2>&1 || true
launchctl bootout "gui/$(id -u)/com.syncsamurai.agent" 2>/dev/null || true
rm -f "$HOME/Library/LaunchAgents/com.syncsamurai.agent.plist"
# Also close an agent of this account started from any other folder (an earlier version, a download folder).
pkill -u "$(id -u)" -x ssagent 2>/dev/null || true
launchctl bootout "gui/$(id -u)/com.syncsamurai.agent.tray" 2>/dev/null || true
rm -f "$HOME/Library/LaunchAgents/com.syncsamurai.agent.tray.plist"
pkill -u "$(id -u)" -x ssagent-app 2>/dev/null || true
rm -rf "$HOME/Applications/SyncSamurai Pro - Sync Backup Agent.app"
[ -L "$HOME/.local/bin/ssagent" ] && rm -f "$HOME/.local/bin/ssagent"
rm -rf "$app/bin"
if [ "$mode" = "--remove-settings" ]; then rm -rf "$app"; echo "Removed the agent's host information and settings."; else echo "Kept the host information and settings."; fi
echo "SyncSamurai Pro - Sync Backup Agent removed."
