#!/bin/sh
# Installs the SyncSamurai Pro - Sync Backup Agent for the current Linux user (no root needed):
#   ~/.local/share/syncsamurai-agent/ssagent, a "ssagent" command in ~/.local/bin,
#   a systemd user service (or an autostart entry on desktops without systemd), and a menu entry.
# Usage: sh install.sh            (run it from the folder you extracted)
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
dest="$HOME/.local/share/syncsamurai-agent"
bin="$HOME/.local/bin"

if [ ! -f "$here/ssagent" ]; then echo "ssagent not found next to install.sh" >&2; exit 1; fi

# Stop a running copy so it can be replaced (settings in ~/.config/syncsamurai-agent are kept).
if command -v systemctl >/dev/null 2>&1; then systemctl --user stop syncsamurai-agent.service 2>/dev/null || true; fi
pkill -u "$(id -u)" -x ssagent 2>/dev/null || true
pkill -u "$(id -u)" -x ssagent-app 2>/dev/null || true

mkdir -p "$dest" "$bin"
cp -f "$here/ssagent" "$dest/ssagent"
chmod 755 "$dest/ssagent"
cp -f "$here/ssagent-app" "$dest/ssagent-app"
chmod 755 "$dest/ssagent-app"
[ -f "$here/uninstall.sh" ] && cp -f "$here/uninstall.sh" "$dest/uninstall.sh" && chmod 755 "$dest/uninstall.sh"
[ -f "$here/boot-start.sh" ] && cp -f "$here/boot-start.sh" "$dest/boot-start.sh" && chmod 755 "$dest/boot-start.sh"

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
ln -sf "$dest/ssagent" "$bin/ssagent"
echo "Installed to $dest"

# Menu entry: opens the agent's window. With start at sign-in, its tray icon starts then too.
apps="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
mkdir -p "$apps"
cat > "$apps/syncsamurai-agent.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=SyncSamurai Pro - Sync Backup Agent
Comment=Back up this computer to your SyncSamurai Pro PC
Exec="$dest/ssagent-app"
Terminal=false
Categories=Utility;Archiving;
EOF

tray="${XDG_CONFIG_HOME:-$HOME/.config}/autostart/syncsamurai-agent-tray.desktop"
rm -f "$tray"
if [ "$startup" = yes ]; then
    mkdir -p "$(dirname "$tray")"
    cat > "$tray" <<EOF
[Desktop Entry]
Type=Application
Name=SyncSamurai Pro - Sync Backup Agent (tray icon)
Exec="$dest/ssagent-app" --background
Terminal=false
NoDisplay=true
X-GNOME-Autostart-enabled=true
EOF
fi

started=no
if command -v systemctl >/dev/null 2>&1 && systemctl --user show-environment >/dev/null 2>&1; then
    unit="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
    mkdir -p "$unit"
    cat > "$unit/syncsamurai-agent.service" <<EOF
[Unit]
Description=SyncSamurai Pro - Sync Backup Agent
After=network-online.target

[Service]
ExecStart="$dest/ssagent" run
Restart=on-failure
RestartSec=30

[Install]
WantedBy=default.target
EOF
    systemctl --user daemon-reload
    if [ "$startup" = yes ]; then systemctl --user enable --now syncsamurai-agent.service; else systemctl --user start syncsamurai-agent.service; fi
    started=yes
    if [ "$startup" = yes ]; then echo "Starts automatically when you sign in (systemd user service 'syncsamurai-agent')."; else echo "Does not start automatically (change this in the agent's Settings)."; fi
    boot=no
    if [ "$startup" = yes ] && [ -t 0 ] && [ ! -f "${XDG_CONFIG_HOME:-$HOME/.config}/syncsamurai-agent/boot-start" ]; then
        printf "Also start it when the computer starts, before anyone signs in, for unattended backups (needs sudo)? [y/N] "
        read -r ans
        case "$ans" in y|Y|yes|YES) boot=yes ;; esac
    fi
    if [ "$boot" = yes ]; then sudo sh "$dest/boot-start.sh" enable || echo "Start at boot was not set up."; fi
    echo "Start at boot, before sign-in:  sudo sh \"$dest/boot-start.sh\" enable"
else
    auto="${XDG_CONFIG_HOME:-$HOME/.config}/autostart"
    mkdir -p "$auto"
    [ "$startup" = yes ] && cat > "$auto/syncsamurai-agent.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=SyncSamurai Pro - Sync Backup Agent (background)
Exec="$dest/ssagent" start
Terminal=false
X-GNOME-Autostart-enabled=true
NoDisplay=true
EOF
    "$dest/ssagent" start >/dev/null 2>&1 || true
    started=yes
    echo "Starts in the background when you sign in to the desktop."
fi

case ":$PATH:" in *":$bin:"*) ;; *) echo "Note: add $bin to your PATH to use the 'ssagent' command everywhere." ;; esac
echo
if [ -n "${DISPLAY:-}${WAYLAND_DISPLAY:-}" ]; then nohup "$dest/ssagent-app" >/dev/null 2>&1 & fi
echo "Next: pair with your SyncSamurai Pro PC in the agent's window:"
echo "  $dest/ssagent-app      (or 'SyncSamurai Pro - Sync Backup Agent' in your applications menu)"
echo "Without a desktop:  ssagent pair <pc-address> <6-digit code>, then ssagent add <name> <folder>"
