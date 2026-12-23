#!/bin/sh
# Installs LogLens from an unpacked Linux release archive: the `loglens` and `loglens-studio` programs,
# the LogLens Studio desktop entry (application menu, dock icon, "Open with") and its icons.
#
#   ./install.sh               for the current user, no root needed: ~/.local/bin and ~/.local/share
#   sudo ./install.sh --system for every user: /usr/local/bin and /usr/local/share
#   ./install.sh --prefix DIR  programs in DIR/bin; desktop entry, icons and license in DIR/share
#   ./install.sh --uninstall   removes what the same command without --uninstall installed
#                              (combine with --system or --prefix DIR)
set -eu

usage() {
  sed -n '2,10s/^# \{0,1\}//p' "$0"
}

mode=user
prefix=
uninstall=0
while [ $# -gt 0 ]; do
  case "$1" in
    --system) mode=system ;;
    --prefix) prefix="${2:?--prefix needs a directory}"; mode=prefix; shift ;;
    --prefix=*) prefix="${1#--prefix=}"; mode=prefix ;;
    --uninstall) uninstall=1 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "install.sh: unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
  shift
done

case "$mode" in
  user)
    bindir="$HOME/.local/bin"
    datadir="${XDG_DATA_HOME:-$HOME/.local/share}" ;;
  system)
    bindir=/usr/local/bin
    datadir=/usr/local/share ;;
  prefix)
    case "$prefix" in /*) ;; *) prefix="$(pwd)/$prefix" ;; esac
    bindir="$prefix/bin"
    datadir="$prefix/share" ;;
esac

if [ "$mode" = system ] && [ "$(id -u)" -ne 0 ]; then
  echo "install.sh: --system needs root; run it with sudo" >&2
  exit 1
fi

here=$(dirname "$(readlink -f "$0")")
programs="loglens loglens-studio"
sizes="16 24 32 48 64 128 256 512"
apps="$datadir/applications"
icons="$datadir/icons/hicolor"
docs="$datadir/doc/loglens"
notices="LICENSE THIRD-PARTY-NOTICES.txt"

refresh_caches() {
  if command -v update-desktop-database >/dev/null 2>&1; then update-desktop-database -q "$apps" || true; fi
  if command -v gtk-update-icon-cache >/dev/null 2>&1; then gtk-update-icon-cache -q "$icons" 2>/dev/null || true; fi
}

if [ "$uninstall" -eq 1 ]; then
  for p in $programs; do rm -f "$bindir/$p"; done
  rm -f "$apps/loglens-studio.desktop" "$icons/scalable/apps/loglens.svg"
  for s in $sizes; do rm -f "$icons/${s}x${s}/apps/loglens.png"; done
  for n in $notices; do rm -f "$docs/$n"; done
  rmdir "$docs" 2>/dev/null || true
  refresh_caches
  echo "LogLens removed from $bindir and $datadir"
  exit 0
fi

for p in $programs; do
  if [ ! -f "$here/$p" ]; then
    echo "install.sh: $here/$p is missing; run install.sh from the unpacked release folder" >&2
    exit 1
  fi
done

mkdir -p "$bindir"
for p in $programs; do
  # Copy to a temporary name, then rename: replaces a running program without "Text file busy".
  cp "$here/$p" "$bindir/.$p.new"
  chmod 755 "$bindir/.$p.new"
  mv -f "$bindir/.$p.new" "$bindir/$p"
done

for s in $sizes; do
  mkdir -p "$icons/${s}x${s}/apps"
  cp "$here/share/icons/hicolor/${s}x${s}/apps/loglens.png" "$icons/${s}x${s}/apps/loglens.png"
done
mkdir -p "$icons/scalable/apps"
cp "$here/share/icons/hicolor/scalable/apps/loglens.svg" "$icons/scalable/apps/loglens.svg"

# The license of LogLens and of the software inside the programs.
mkdir -p "$docs"
for n in $notices; do
  if [ -f "$here/$n" ]; then cp "$here/$n" "$docs/$n" && chmod 644 "$docs/$n"; fi
done

if [ "$mode" = user ]; then
  # Entries left by earlier names of the product (MLogPad) and of the GUI executable (loglens-gui).
  rm -f "$apps/mlogpad.desktop" "$apps/loglens.desktop" "$icons"/*/apps/mlogpad.png
fi
mkdir -p "$apps"
sed "s|^Exec=.*|Exec=\"$bindir/loglens-studio\" %F|" "$here/share/applications/loglens-studio.desktop" \
  > "$apps/loglens-studio.desktop"
chmod 644 "$apps/loglens-studio.desktop"
refresh_caches

echo "Installed loglens and loglens-studio in $bindir"
echo "Installed the LogLens Studio desktop entry in $apps"
case ":$PATH:" in
  *":$bindir:"*) ;;
  *) echo "Note: $bindir is not on your PATH; add it to run loglens from a terminal." ;;
esac
