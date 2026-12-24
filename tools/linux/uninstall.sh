#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APPS_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
ICON_FILE="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps/pocketshelf.png"

rm -f "$APPS_DIR/pocketshelf.desktop" "$HOME/Desktop/Pocket Stacks.desktop" "$HOME/Desktop/Pocket Shelf.desktop" "$ICON_FILE"

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "$APPS_DIR" >/dev/null 2>&1 || true
fi

echo "Removed Pocket Stacks desktop menu entries and icon."
echo "Your app folder remains at: $DIR"
echo "Your portable library (if any) was kept untouched at: $DIR/library"
