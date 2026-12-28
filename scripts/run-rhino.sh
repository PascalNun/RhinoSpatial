#!/usr/bin/env bash
set -e

# Override FRAMEWORK and RHINO_APP to run another target, e.g.
# FRAMEWORK=net10.0 RHINO_APP="/Applications/Rhino 9.app".
FRAMEWORK="${FRAMEWORK:-net7.0}"
RHINO_APP="${RHINO_APP:-/Applications/Rhino 8.app}"

dotnet build RhinoSpatial/RhinoSpatial.csproj -f "$FRAMEWORK"

export RHINO_PACKAGE_DIRS="$PWD/RhinoSpatial/bin/Debug/$FRAMEWORK"

"$RHINO_APP/Contents/MacOS/Rhinoceros" \
  -runscript="_Grasshopper"
