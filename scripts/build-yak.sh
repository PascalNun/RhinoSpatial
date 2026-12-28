#!/usr/bin/env bash

set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIGURATION="${1:-Release}"
PLATFORM="${2:-any}"
# Override FRAMEWORK and RHINO_APP to package for another Rhino version,
# e.g. FRAMEWORK=net10.0 RHINO_APP="/Applications/Rhino 9.app". The yak
# binary determines the distribution tag (rh8, rh9), so package with the
# yak of the Rhino version you target.
FRAMEWORK="${FRAMEWORK:-net7.0}"
RHINO_APP="${RHINO_APP:-/Applications/Rhino 8.app}"
YAK_BIN="$RHINO_APP/Contents/Resources/bin/yak"
PLUGIN_BUILD_DIR="$ROOT_DIR/RhinoSpatial/bin/$CONFIGURATION/$FRAMEWORK"
STAGING_DIR="$ROOT_DIR/package/staging/yak"
MANIFEST_SOURCE="$ROOT_DIR/package/yak/manifest.yml"

if [[ ! -x "$YAK_BIN" ]]; then
  echo "Yak CLI was not found at: $YAK_BIN" >&2
  exit 1
fi

dotnet build "$ROOT_DIR/RhinoSpatial.sln" -c "$CONFIGURATION"

rm -rf "$STAGING_DIR"
mkdir -p "$STAGING_DIR"

cp "$MANIFEST_SOURCE" "$STAGING_DIR/manifest.yml"
cp "$ROOT_DIR/package/food4rhino/PACKAGE_README.md" "$STAGING_DIR/README.md"
cp "$ROOT_DIR/CHANGELOG.md" "$STAGING_DIR/CHANGELOG.md"
cp "$ROOT_DIR/LICENSE" "$STAGING_DIR/LICENSE"
cp "$ROOT_DIR/THIRD-PARTY-NOTICES.md" "$STAGING_DIR/THIRD-PARTY-NOTICES.md"
cp "$ROOT_DIR/package/food4rhino/INSTALL.md" "$STAGING_DIR/INSTALL.md"
find "$PLUGIN_BUILD_DIR" -maxdepth 1 -type f \
  ! -name '*.pdb' \
  -exec cp {} "$STAGING_DIR/" \;

(
  cd "$STAGING_DIR"
  "$YAK_BIN" build --platform "$PLATFORM"
)

echo
echo "Yak package built in:"
echo "  $STAGING_DIR"
echo "Framework: $FRAMEWORK, yak: $RHINO_APP"
ls "$STAGING_DIR"/*.yak
