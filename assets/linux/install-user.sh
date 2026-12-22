#!/bin/sh
# Installs the LogLens Studio desktop entry and icons for the current user (no root needed).
# Usage: assets/linux/install-user.sh <path-to-loglens-studio>
# Undo: rm ~/.local/share/applications/loglens-studio.desktop ~/.local/share/icons/hicolor/*/apps/loglens.png
set -eu
exe=$(readlink -f "${1:?usage: install-user.sh <path-to-loglens-studio>}")
here=$(dirname "$(readlink -f "$0")")
icons="$here/../icon"
data="${XDG_DATA_HOME:-$HOME/.local/share}"
# Remove the entry and icons installed under the product's former name (MLogPad, renamed 2026-12-11).
rm -f "$data/applications/mlogpad.desktop"
rm -f "$data"/icons/hicolor/*/apps/mlogpad.png
# Remove the entry installed for the GUI's former executable name (loglens-gui, renamed 2026-12-11).
rm -f "$data/applications/loglens.desktop"
for s in 16 24 32 48 64 128 256 512; do
  mkdir -p "$data/icons/hicolor/${s}x${s}/apps"
  cp "$icons/loglens-$s.png" "$data/icons/hicolor/${s}x${s}/apps/loglens.png"
done
mkdir -p "$data/applications"
sed "s|^Exec=.*|Exec=\"$exe\" %F|" "$here/loglens-studio.desktop" > "$data/applications/loglens-studio.desktop"
command -v update-desktop-database >/dev/null && update-desktop-database "$data/applications" || true
command -v gtk-update-icon-cache >/dev/null && gtk-update-icon-cache -q "$data/icons/hicolor" 2>/dev/null || true
echo "Installed: $data/applications/loglens-studio.desktop"
