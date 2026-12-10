#!/usr/bin/env bash
# Builds OstrichSetup-<version>.exe: publishes the server, collector and migrator as
# self-contained win-x64 apps, bundles TimescaleDB for Windows, and runs makensis.
# Needs: .NET 10 SDK, NSIS 3 (makensis), curl. Runs on Linux or in Git Bash/WSL.
set -euo pipefail
cd "$(dirname "$0")/.."

VERSION="${VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)}"
TIMESCALE_VERSION="${TIMESCALE_VERSION:-2.32.2}"
OUT="${OUT:-artifacts}"
STAGE="$OUT/stage"

rm -rf "$STAGE"
mkdir -p "$STAGE/setup" "$OUT"

publish() {
  dotnet publish "$1" -c Release -r win-x64 --self-contained true \
    -p:PublishSingleFile=false -p:DebugType=none -p:GenerateDocumentationFile=false \
    -p:Version="$VERSION" -o "$STAGE/$2"
}
publish src/Ostrich.Server server
publish src/Ostrich.Collector collector
publish src/Ostrich.Migrator migrator
publish src/Ostrich.Backup backup
publish tools/Ostrich.OpcUaSim opcua-sim
rm -f "$STAGE"/server/appsettings.Development.json "$STAGE"/collector/appsettings.Development.json "$STAGE"/backup/appsettings.Development.json

TS_ZIP="$OUT/timescaledb-$TIMESCALE_VERSION-pg17-windows-amd64.zip"
if [ ! -s "$TS_ZIP" ]; then
  curl -fsSL -o "$TS_ZIP" "https://github.com/timescale/timescaledb/releases/download/$TIMESCALE_VERSION/timescaledb-postgresql-17-windows-amd64.zip"
fi
cp "$TS_ZIP" "$STAGE/setup/timescaledb.zip"
printf '%s' "$TIMESCALE_VERSION" > "$STAGE/setup/timescaledb.version"

makensis -V2 -DVERSION="$VERSION" -DSTAGE="$(cd "$STAGE" && pwd)" \
  -DOUTFILE="$(cd "$OUT" && pwd)/OstrichSetup-$VERSION.exe" installer/ostrich.nsi
ls -la "$OUT/OstrichSetup-$VERSION.exe"
