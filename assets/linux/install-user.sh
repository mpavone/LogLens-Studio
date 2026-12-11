#!/bin/sh
# Installs the MLogPad desktop entry and icons for the current user (no root needed).
# Usage: assets/linux/install-user.sh <path-to-mlogpad-gui>
# Undo: rm ~/.local/share/applications/mlogpad.desktop ~/.local/share/icons/hicolor/*/apps/mlogpad.png
set -eu
exe=$(readlink -f "${1:?usage: install-user.sh <path-to-mlogpad-gui>}")
here=$(dirname "$(readlink -f "$0")")
icons="$here/../icon"
data="${XDG_DATA_HOME:-$HOME/.local/share}"
for s in 16 24 32 48 64 128 256 512; do
  mkdir -p "$data/icons/hicolor/${s}x${s}/apps"
  cp "$icons/mlogpad-$s.png" "$data/icons/hicolor/${s}x${s}/apps/mlogpad.png"
done
mkdir -p "$data/applications"
sed "s|^Exec=.*|Exec=\"$exe\" %F|" "$here/mlogpad.desktop" > "$data/applications/mlogpad.desktop"
command -v update-desktop-database >/dev/null && update-desktop-database "$data/applications" || true
command -v gtk-update-icon-cache >/dev/null && gtk-update-icon-cache -q -t "$data/icons/hicolor" || true
echo "Installed: $data/applications/mlogpad.desktop"
