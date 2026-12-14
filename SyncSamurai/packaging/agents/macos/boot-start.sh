#!/bin/sh
# Start the SyncSamurai Pro - Sync Backup Agent when the Mac starts, before anyone logs in, for unattended backups:
#   sudo sh boot-start.sh enable      (and:  sudo sh boot-start.sh disable)
# The agent still runs as you, not as root. It adds a LaunchDaemon, and allows your account to run exactly
# "shutdown -h now" and "shutdown -r now", for "shut down / restart after a backup".
# (With FileVault on, nothing runs after a restart until someone unlocks the disk.)
set -eu
mode="${1:-}"
case "$mode" in enable|disable) ;; *) echo "Usage: sudo sh boot-start.sh enable|disable" >&2; exit 64 ;; esac
[ "$(id -u)" = 0 ] || { echo "Please run it with sudo." >&2; exit 1; }
user="${SUDO_USER:-}"
[ -n "$user" ] && [ "$user" != root ] || { echo "Run it with sudo from your own account, not as root." >&2; exit 1; }
home=$(dscl . -read "/Users/$user" NFSHomeDirectory | awk '{print $2}')
app="$home/Library/Application Support/SyncSamurai Agent"
label="com.syncsamurai.agent.boot.$user"
plist="/Library/LaunchDaemons/$label.plist"
sudoers=/etc/sudoers.d/syncsamurai-agent

launchctl bootout "system/$label" 2>/dev/null || true
if [ "$mode" = enable ]; then
    [ -x "$app/bin/ssagent" ] || { echo "Install the agent first (sh install.sh)." >&2; exit 1; }
    cat > "$plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key><string>$label</string>
    <key>ProgramArguments</key><array><string>$app/bin/ssagent</string><string>run</string></array>
    <key>UserName</key><string>$user</string>
    <key>EnvironmentVariables</key><dict><key>HOME</key><string>$home</string></dict>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
    <key>StandardOutPath</key><string>/dev/null</string>
    <key>StandardErrorPath</key><string>/dev/null</string>
</dict>
</plist>
EOF
    chown root:wheel "$plist"
    chmod 644 "$plist"
    launchctl bootstrap system "$plist" 2>/dev/null || true
    tmp=$(mktemp)
    echo "$user ALL=(root) NOPASSWD: /sbin/shutdown -h now, /sbin/shutdown -r now" > "$tmp"
    if visudo -cf "$tmp" >/dev/null; then install -m 440 "$tmp" "$sudoers"; fi
    rm -f "$tmp"
    sudo -u "$user" mkdir -p "$app"
    echo enabled | sudo -u "$user" tee "$app/boot-start" >/dev/null
    echo "Done: the agent now starts with the Mac, before anyone logs in."
else
    rm -f "$plist" "$sudoers" "$app/boot-start"
    echo "Start at boot removed."
fi
