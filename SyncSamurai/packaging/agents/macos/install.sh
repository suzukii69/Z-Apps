#!/bin/sh
# Installs the SyncSamurai Pro - Sync Backup Agent for the current Mac user (no administrator password needed):
#   ~/Library/Application Support/SyncSamurai Agent/bin/ssagent, started at login by a LaunchAgent.
# Usage: in Terminal, cd to the extracted folder and run:  sh install.sh
set -eu

# Start automatically when you sign in? (--no-startup says no without asking; --startup says yes)
startup=""
for a in "$@"; do
    case "$a" in --no-startup) startup=no ;; --startup) startup=yes ;; esac
done
if [ -z "$startup" ]; then
    startup=yes
    if [ -t 0 ]; then
        printf "Start the SyncSamurai Pro - Sync Backup Agent automatically when you sign in? [Y/n] "
        read -r ans
        case "$ans" in n|N|no|NO) startup=no ;; esac
    fi
fi

here=$(cd "$(dirname "$0")" && pwd)
dest="$HOME/Library/Application Support/SyncSamurai Agent/bin"
plist="$HOME/Library/LaunchAgents/com.syncsamurai.agent.plist"
label="com.syncsamurai.agent"
uid=$(id -u)

if [ ! -f "$here/ssagent" ]; then echo "ssagent not found next to install.sh" >&2; exit 1; fi

# Stop a running copy so it can be replaced (settings are kept).
launchctl bootout "gui/$uid/$label" 2>/dev/null || true
pkill -u "$uid" -x ssagent 2>/dev/null || true
launchctl bootout "gui/$uid/$label.tray" 2>/dev/null || true
pkill -u "$uid" -x ssagent-app 2>/dev/null || true

mkdir -p "$dest" "$HOME/Library/LaunchAgents"
cp -f "$here/ssagent" "$dest/ssagent"
chmod 755 "$dest/ssagent"
cp -f "$here/ssagent-app" "$dest/ssagent-app"
chmod 755 "$dest/ssagent-app"
[ -f "$here/uninstall.sh" ] && cp -f "$here/uninstall.sh" "$dest/uninstall.sh" && chmod 755 "$dest/uninstall.sh"

# Files downloaded from the internet are quarantined, and Apple silicon only runs signed code:
# clear the quarantine flag and give the program a local (ad-hoc) signature.
xattr -dr com.apple.quarantine "$dest" 2>/dev/null || true
if command -v codesign >/dev/null 2>&1; then codesign --force --sign - "$dest/ssagent" >/dev/null 2>&1 || true; codesign --force --sign - "$dest/ssagent-app" >/dev/null 2>&1 || true; fi
[ -f "$here/boot-start.sh" ] && cp -f "$here/boot-start.sh" "$dest/boot-start.sh" && chmod 755 "$dest/boot-start.sh"
echo "Installed to $dest"

# Jobs of an earlier installation: offer to save them or start fresh; or to import saved ones.
if [ -t 0 ]; then
    count=$("$dest/ssagent" jobs count 2>/dev/null || echo 0)
    if [ "$count" -gt 0 ] 2>/dev/null; then
        echo "Your jobs from the earlier installation were found ($count folder(s))."
        printf "Keep using them (k), or start fresh and import later (f)? [K/f] "; read -r ans
        case "$ans" in
            f|F) "$dest/ssagent" jobs fresh ;;
            *) printf "Save a copy of them? [Y/n] "; read -r ans
               case "$ans" in n|N|no|NO) ;; *) "$dest/ssagent" jobs save ;; esac ;;
        esac
    elif ! "$dest/ssagent" jobs list 2>/dev/null | grep -q "^No saved"; then
        echo "Saved jobs from an earlier installation were found:"
        "$dest/ssagent" jobs list | head -n 2
        printf "Import them? [Y/n] "; read -r ans
        case "$ans" in n|N|no|NO) ;; *) "$dest/ssagent" jobs import || true ;; esac
    fi
fi

cat > "$plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key><string>$label</string>
    <key>ProgramArguments</key>
    <array>
        <string>$dest/ssagent</string>
        <string>run</string>
    </array>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
    <key>ProcessType</key><string>Background</string>
    <key>StandardOutPath</key><string>/dev/null</string>
    <key>StandardErrorPath</key><string>/dev/null</string>
</dict>
</plist>
EOF
if [ "$startup" = yes ]; then
    launchctl bootstrap "gui/$uid" "$plist"
    echo "Starts automatically whenever you log in."
else
    rm -f "$plist"
    "$dest/ssagent" start >/dev/null 2>&1 || true
    echo "Does not start automatically (change this in the agent's Settings)."
fi

if [ "$startup" = yes ] && [ -t 0 ] && [ ! -f "$HOME/Library/Application Support/SyncSamurai Agent/boot-start" ]; then
    printf "Also start it when the Mac starts, before anyone logs in, for unattended backups (needs your password)? [y/N] "
    read -r ans
    case "$ans" in y|Y|yes|YES) sudo sh "$dest/boot-start.sh" enable || echo "Start at boot was not set up." ;; esac
fi

mkdir -p "$HOME/.local/bin" 2>/dev/null && ln -sf "$dest/ssagent" "$HOME/.local/bin/ssagent" 2>/dev/null || true
# An application to open the window from, and the tray icon at login.
bundle="$HOME/Applications/SyncSamurai Pro - Sync Backup Agent.app/Contents"
mkdir -p "$bundle/MacOS"
printf '#!/bin/sh\nexec "%s/ssagent-app"\n' "$dest" > "$bundle/MacOS/agent"
chmod 755 "$bundle/MacOS/agent"
cat > "$bundle/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
    <key>CFBundleName</key><string>SyncSamurai Pro - Sync Backup Agent</string>
    <key>CFBundleIdentifier</key><string>$label.app</string>
    <key>CFBundleExecutable</key><string>agent</string>
    <key>CFBundlePackageType</key><string>APPL</string>
</dict></plist>
EOF
tray="$HOME/Library/LaunchAgents/$label.tray.plist"
rm -f "$tray"
if [ "$startup" = yes ]; then
    cat > "$tray" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
    <key>Label</key><string>$label.tray</string>
    <key>ProgramArguments</key><array><string>$dest/ssagent-app</string><string>--background</string></array>
    <key>RunAtLoad</key><true/>
</dict></plist>
EOF
fi
sleep 2
nohup "$dest/ssagent-app" >/dev/null 2>&1 &
echo
echo "The agent's window is open: pair it with your SyncSamurai Pro PC there."
echo "Reopen it any time from your Applications folder:  SyncSamurai Pro - Sync Backup Agent"
echo
echo "macOS asks before apps read Desktop, Documents, Downloads, Photos or external drives. If a backup reports"
echo "'permission denied', open System Settings → Privacy & Security → Full Disk Access, press +, and add:"
echo "  $dest/ssagent"
