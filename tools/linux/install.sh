#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

chmod +x "$DIR/PocketShelf" "$DIR/launch_pocketshelf.sh" "$DIR/install.sh" "$DIR/uninstall.sh" "$DIR/Install Pocket Shelf.desktop" 2>/dev/null || true

APPS_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
DESKTOP_FILE="$APPS_DIR/pocketshelf.desktop"
ICON_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps"
ICON_FILE="$ICON_DIR/pocketshelf.png"

mkdir -p "$APPS_DIR" "$ICON_DIR"

if [ -f "$DIR/pocketshelf.png" ]; then
  cp -f "$DIR/pocketshelf.png" "$ICON_FILE"
  ICON_ENTRY="$ICON_FILE"
else
  ICON_ENTRY="applications-office"
fi

cat > "$DESKTOP_FILE" <<EOF
[Desktop Entry]
Version=1.0
Type=Application
Name=Pocket Stacks
GenericName=BOOX Picco Library Manager
Comment=Manage your BOOX Picco E-Ink library, covers, fonts, and sleep screens
Exec="$DIR/launch_pocketshelf.sh"
Path=$DIR
Icon=$ICON_ENTRY
Terminal=false
Categories=Utility;
StartupNotify=true
StartupWMClass=PocketShelf
EOF

chmod +x "$DESKTOP_FILE"

if [ -d "$HOME/Desktop" ]; then
  rm -f "$HOME/Desktop/Pocket Shelf.desktop"
  cp -f "$DESKTOP_FILE" "$HOME/Desktop/Pocket Stacks.desktop"
  chmod +x "$HOME/Desktop/Pocket Stacks.desktop"
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "$APPS_DIR" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache "${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor" >/dev/null 2>&1 || true
fi

echo "Pocket Stacks installed at: $DIR"
echo "Desktop entry registered: $DESKTOP_FILE"

if [ "${1:-}" = "--launch" ]; then
  if command -v notify-send >/dev/null 2>&1; then
    notify-send "Pocket Stacks Installed" "Added to your applications menu and launching now." >/dev/null 2>&1 || true
  fi
  nohup "$DIR/launch_pocketshelf.sh" >/dev/null 2>&1 &
fi
