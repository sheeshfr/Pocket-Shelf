#!/usr/bin/env bash
set -euo pipefail

REPO="${POCKETSHELF_REPO:-sheeshfr/Pocket-Stacks}"
INSTALL_DIR="${POCKETSHELF_INSTALL_DIR:-$HOME/.local/share/PocketShelf}"
LATEST_BASE="https://github.com/$REPO/releases/latest/download"

TMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/pocketshelf_install.XXXXXX")"
cleanup() {
  rm -rf "$TMP_DIR"
}
trap cleanup EXIT

echo "=== Pocket Stacks Linux Installer ==="
echo "Install target : $INSTALL_DIR"
echo "Library kept   : $INSTALL_DIR/library (untouched on upgrades)"

MANIFEST_PATH="$TMP_DIR/pocketshelf-manifest.json"
ASSET_NAME=""
EXPECTED_SHA=""
EXPECTED_VER=""

if curl -fsSL "$LATEST_BASE/pocketshelf-manifest.json" -o "$MANIFEST_PATH" 2>/dev/null; then
  EXPECTED_VER="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST_PATH" | head -n1)"
  ASSET_NAME="$(sed -n 's/.*"linuxAssetName"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST_PATH" | head -n1)"
  EXPECTED_SHA="$(sed -n 's/.*"linuxSha256"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST_PATH" | head -n1)"
fi

if [ -z "$ASSET_NAME" ]; then
  echo "ERROR: Could not resolve latest Linux release asset from $LATEST_BASE/pocketshelf-manifest.json" >&2
  exit 1
fi

[ -n "$EXPECTED_VER" ] && echo "Latest release : v$EXPECTED_VER ($ASSET_NAME)"

ARCHIVE_PATH="$TMP_DIR/$ASSET_NAME"
echo "Downloading $ASSET_NAME..."
curl -fsSL "$LATEST_BASE/$ASSET_NAME" -o "$ARCHIVE_PATH"

if [ -n "$EXPECTED_SHA" ] && command -v sha256sum >/dev/null 2>&1; then
  ACTUAL_SHA="$(sha256sum "$ARCHIVE_PATH" | awk '{print tolower($1)}')"
  LOWER_EXP="$(printf '%s' "$EXPECTED_SHA" | tr '[:upper:]' '[:lower:]')"
  if [ "$ACTUAL_SHA" != "$LOWER_EXP" ]; then
    echo "ERROR: SHA-256 verification failed! Expected $LOWER_EXP, got $ACTUAL_SHA" >&2
    exit 1
  fi
  echo "Verified SHA-256 checksum."
fi

STAGE_DIR="$TMP_DIR/stage"
mkdir -p "$STAGE_DIR"
tar -xzf "$ARCHIVE_PATH" -C "$STAGE_DIR"

if [ -f "$STAGE_DIR/PocketShelf" ]; then
  STAGE_ROOT="$STAGE_DIR"
else
  STAGE_ROOT="$(find "$STAGE_DIR" -mindepth 1 -maxdepth 2 -type f -name PocketShelf -printf '%h\n' | head -n1)"
fi

if [ -z "$STAGE_ROOT" ] || [ ! -f "$STAGE_ROOT/PocketShelf" ]; then
  echo "ERROR: Extracted archive did not contain PocketShelf binary." >&2
  exit 1
fi

mkdir -p "$INSTALL_DIR"
cp -a "$STAGE_ROOT"/. "$INSTALL_DIR"/
chmod +x "$INSTALL_DIR/PocketShelf" "$INSTALL_DIR"/*.sh "$INSTALL_DIR/Install Pocket Shelf.desktop" 2>/dev/null || true

if [ -f "$INSTALL_DIR/install.sh" ]; then
  "$INSTALL_DIR/install.sh"
fi

echo ""
echo "Done! Launch Pocket Stacks from your Applications menu, Desktop shortcut, or run:"
echo "  \"$INSTALL_DIR/launch_pocketshelf.sh\""
