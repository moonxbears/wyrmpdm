#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APP_DIR="${1:-$SCRIPT_DIR}"
DESKTOP_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
ICON_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps"

mkdir -p "$DESKTOP_DIR" "$ICON_DIR"
if [[ -f "$APP_DIR/Assets/Square150x150Logo.scale-200.png" ]]; then
  cp "$APP_DIR/Assets/Square150x150Logo.scale-200.png" "$ICON_DIR/hackpdm-lite.png"
fi

sed "s|^Exec=HackPDM\.Lite$|Exec=\"$APP_DIR/HackPDM.Lite\"|" "$SCRIPT_DIR/hackpdm-lite.desktop" \
  > "$DESKTOP_DIR/hackpdm-lite.desktop"
chmod +x "$DESKTOP_DIR/hackpdm-lite.desktop"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$DESKTOP_DIR" || true
echo "Installed HackPDM Lite desktop entry at $DESKTOP_DIR/hackpdm-lite.desktop"
