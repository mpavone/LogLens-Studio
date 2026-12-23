#!/usr/bin/env bash
# Builds the release archives of LogLens and LogLens Studio, and of the LogGen test log generator.
#
#   build/package.sh VERSION [RID...]
#
# VERSION is the version without the leading "v", for example 0.3.0-alpha.3.
# RIDs default to: linux-x64 win-x64 osx-arm64 osx-x64.
# Output: artifacts/release-VERSION/ with one archive per program and platform (.tar.gz, or .zip for
# Windows) and SHA256SUMS.txt. The builds are self-contained single files: no .NET install needed.
# Every archive holds LICENSE and THIRD-PARTY-NOTICES.txt. The Linux archive of LogLens also holds
# install.sh, the desktop entry and the icons.
set -euo pipefail

version="${1:?usage: build/package.sh VERSION [RID...]}"
shift
rids=("$@")
[ ${#rids[@]} -gt 0 ] || rids=(linux-x64 win-x64 osx-arm64 osx-x64)

root=$(cd "$(dirname "$0")/.." && pwd)
out="$root/artifacts/release-$version"
stage="$out/stage"
rm -rf "$out"
mkdir -p "$stage"

publish() { # project rid output-dir [extra msbuild properties...]
  local project=$1 rid=$2 dir=$3
  shift 3
  dotnet publish "$root/$project" -c Release -r "$rid" --self-contained \
    -p:PublishSingleFile=true -p:DebugType=none -p:Version="$version" "$@" \
    -o "$dir" -v quiet -nologo
  find "$dir" -name '*.pdb' -delete
}

notices() { # folder: the MIT license of LogLens and the licenses of the software inside the programs
  install -m 644 "$root/LICENSE" "$root/THIRD-PARTY-NOTICES.txt" "$1/"
}

archive() { # rid folder-name
  local rid=$1 name=$2
  if [[ $rid == win-* ]]; then
    (cd "$stage" && zip -qr "$out/$name.zip" "$name")
  else
    tar -C "$stage" --owner=0 --group=0 --numeric-owner -czf "$out/$name.tar.gz" "$name"
  fi
}

for rid in "${rids[@]}"; do
  echo "== $rid"
  app="$stage/loglens-$version-$rid"
  # Native libraries (Terminal.Gui's libonigwrap, Avalonia's Skia and HarfBuzz) go inside the single
  # file, so each program is one file that install.sh can copy on its own.
  publish src/LogLens.Cli "$rid" "$app" -p:IncludeNativeLibrariesForSelfExtract=true
  publish src/LogLens.Gui "$rid" "$app" -p:IncludeNativeLibrariesForSelfExtract=true

  if [[ $rid == linux-* ]]; then
    install -m 755 "$root/assets/linux/install.sh" "$app/install.sh"
    install -D -m 644 "$root/assets/linux/loglens-studio.desktop" \
      "$app/share/applications/loglens-studio.desktop"
    for s in 16 24 32 48 64 128 256 512; do
      install -D -m 644 "$root/assets/icon/loglens-$s.png" "$app/share/icons/hicolor/${s}x${s}/apps/loglens.png"
    done
    install -D -m 644 "$root/assets/icon/loglens.svg" "$app/share/icons/hicolor/scalable/apps/loglens.svg"
  fi
  notices "$app"
  archive "$rid" "loglens-$version-$rid"

  publish tools/LogGen "$rid" "$stage/loggen-$version-$rid"
  notices "$stage/loggen-$version-$rid"
  archive "$rid" "loggen-$version-$rid"
done

leftovers=$(find "$stage" -mindepth 2 -maxdepth 2 -type f ! -iname 'loglens*' ! -iname 'loggen*' ! -name install.sh \\
  ! -name LICENSE ! -name THIRD-PARTY-NOTICES.txt)
if [ -n "$leftovers" ]; then
  echo "package.sh: unexpected files next to the programs:" >&2
  echo "$leftovers" >&2
  exit 1
fi
rm -rf "$stage"
(cd "$out" && shopt -s nullglob && sha256sum -- *.tar.gz *.zip > SHA256SUMS.txt)
echo "== done: $out"
ls -l "$out"
