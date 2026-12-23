#!/usr/bin/env bash
# Usage: ./publish.sh [rid …]   e.g. ./publish.sh win-x64 osx-arm64 linux-x64
# Writes self-contained builds, which need no installed .NET, to artifacts/.
set -euo pipefail
cd "$(dirname "$0")"
[ $# -gt 0 ] || set -- win-x64 osx-arm64 osx-x64 linux-x64 linux-arm64
for rid in "$@"; do
  out="artifacts/$rid"
  rm -rf "$out"
  target="$out/CQLient"
  [[ $rid == osx-* ]] && target="$out/CQLient.app/Contents/MacOS"
  dotnet publish src/CQLient.App -c Release -r "$rid" --self-contained -p:DebugType=none -o "$target" -v q -clp:NoSummary
  find "$target" -name "*.pdb" -delete # native debug symbols, about 100 MB on Windows
  case $rid in
    osx-*)
      cp packaging/Info.plist "$out/CQLient.app/Contents/"
      mkdir -p "$out/CQLient.app/Contents/Resources"
      cp packaging/CQLient.icns "$out/CQLient.app/Contents/Resources/" ;;
    linux-*) cp packaging/cqlient.desktop packaging/cqlient.png "$target/" ;;
  esac
  # tar records the executable bit, which Windows file systems do not have.
  [[ $rid == win-* ]] || tar --mode=755 -czf "artifacts/CQLient-$rid.tar.gz" -C "$out" .
  echo "$rid done"
done
