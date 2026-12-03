#!/usr/bin/env bash
# Builds the plugin and packages it for Jellyfin.
# Needs the .NET 10 SDK (https://dotnet.microsoft.com/download).
# Usage: ./build.sh [version] [jellyfin]   e.g. ./build.sh 1.1.2.12 12   or   ./build.sh 1.1.2.11 10.11
# The second argument picks the Jellyfin line to build for: 12 (default, .NET 10) or 10.11 (.NET 9).
set -euo pipefail
cd "$(dirname "$0")"

VERSION="${1:-1.0.0.0}"
JELLYFIN="${2:-12}"
case "$JELLYFIN" in
    12)    ABI="12.0.0.0" ;;
    10.11) ABI="10.11.0.0" ;;
    *) echo "Unknown Jellyfin line '$JELLYFIN' (use 12 or 10.11)"; exit 1 ;;
esac
OUT="dist/Pluto_TV_${VERSION}"
rm -rf "$OUT" "$OUT-build" "dist/pluto-tv_${VERSION}.zip"
mkdir -p "$OUT"

dotnet publish Jellyfin.Plugin.PlutoTV/Jellyfin.Plugin.PlutoTV.csproj -c Release \
    -p:JellyfinTarget="$JELLYFIN" -p:AssemblyVersion="$VERSION" -p:FileVersion="$VERSION" -o "$OUT-build"
cp "$OUT-build/Jellyfin.Plugin.PlutoTV.dll" "$OUT/"
rm -rf "$OUT-build"
cp assets/logo.png "$OUT/logo.png"

# meta.json lets Jellyfin show the logo on the Plugins page.
cat > "$OUT/meta.json" <<JSON
{
  "category": "LiveTV",
  "guid": "b3c1d0a2-6f7e-4c59-9a41-2d8e5f7a1c33",
  "name": "Pluto TV",
  "description": "Fetches Pluto TV channels and guide data directly inside Jellyfin, serves the M3U/XMLTV, keeps stream tokens fresh, and hides channels that are not really streaming video.",
  "overview": "Pluto TV live channels and guide for Live TV, with automatic stream health checks.",
  "owner": "tescophil",
  "targetAbi": "${ABI}",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "version": "${VERSION}",
  "status": "Active",
  "autoUpdate": true,
  "imagePath": "logo.png",
  "assemblies": [ "Jellyfin.Plugin.PlutoTV.dll" ]
}
JSON

# Release zip: files at the top level (what a Jellyfin plugin repository expects).
( cd "$OUT" && zip -r "../pluto-tv_${VERSION}.zip" . )
echo
echo "Built dist/pluto-tv_${VERSION}.zip for Jellyfin ${JELLYFIN}   (md5: $(md5sum "dist/pluto-tv_${VERSION}.zip" | cut -d' ' -f1))"
echo "Manual install: copy the folder $OUT into Jellyfin's plugins directory and restart Jellyfin."
