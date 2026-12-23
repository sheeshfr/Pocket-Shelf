#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$SCRIPT_DIR"

# Prefer user's .NET installation in $HOME/.dotnet if present, otherwise fall back to system dotnet (RollForward=LatestMajor)
if [[ -z "${DOTNET_ROOT:-}" && -x "${HOME}/.dotnet/dotnet" ]]; then
    export DOTNET_ROOT="${HOME}/.dotnet"
    export PATH="${DOTNET_ROOT}:${PATH}"
fi

BIN="$SCRIPT_DIR/app-linux/PocketShelf"
if [[ ! -x "$BIN" ]] && command -v dotnet >/dev/null 2>&1; then
    dotnet publish "$SCRIPT_DIR/src/PocketShelf.csproj" -c Release -r linux-x64 --self-contained false -o "$SCRIPT_DIR/app-linux"
fi

exec "$BIN" "$@"
