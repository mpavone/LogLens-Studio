#!/bin/sh
# Installs the LogLens desktop entry and icons for the current user (no root needed).
# Usage: assets/linux/install-user.sh <path-to-loglens-gui>
# Undo: rm ~/.local/share/applications/loglens.desktop ~/.local/share/icons/hicolor/*/apps/loglens.png
set -eu
exe=$(readlink -f "${1:?usage: install-user.sh <path-to-loglens-gui>}")
here=$(dirname "$(readlink -f "$0")")
icons="$here/../icon"
data="${XDG_DATA_HOME:-$HOME/.local/share}"
# Remove the entry and icons installed under the product's former name (MLogPad, renamed 2026-12-11).
rm -f "$data/applications/mlogpad.desktop"
rm -f "$data"/icons/hicolor/*/apps/mlogpad.png
for s in 16 24 32 48 64 128 256 512; do
  mkdir -p "$data/icons/hicolor/${s}x${s}/apps"
  cp "$icons/loglens-$s.png" "$data/icons/hicolor/${s}x${s}/apps/loglens.png"
done
mkdir -p "$data/applications"
sed "s|^Exec=.*|Exec=\"$exe\" %F|" "$here/loglens.desktop" > "$data/applications/loglens.desktop"
command -v update-desktop-database >/dev/null && update-desktop-database "$data/applications" || true
command -v gtk-update-icon-cache >/dev/null && gtk-update-icon-cache -q -t "$data/icons/hicolor" || true
echo "Installed: $data/applications/loglens.desktop"
