#!/bin/bash
# Builds Ballast.app, bundles its font, ad-hoc signs it and installs it.
#   ./build.sh            build and install to /Applications
#   ./build.sh --no-install  build into ./build only
set -euo pipefail
cd "$(dirname "$0")"

swift build -c release

APP="build/Ballast.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

cp .build/release/Ballast "$APP/Contents/MacOS/Ballast"

# ballast gate, the command-line tool, compiled ahead of time from linux/src/Ballast.Cli.
# Building it needs the .NET 10 SDK; without it the app is built without the tool.
if command -v dotnet >/dev/null; then
  case "$(uname -m)" in arm64) RID=osx-arm64 ;; *) RID=osx-x64 ;; esac
  mkdir -p build
  if ! dotnet publish ../linux/src/Ballast.Cli -c Release -r "$RID" -p:BallastMac=true -p:NetCoreTargetingPackRoot="$PWD/build/no-local-packs" -p:AllowMissingPrunePackageData=true -o build/cli >build/cli-publish.log 2>&1; then
    cat build/cli-publish.log
    echo "error: building the ballast command-line tool failed (it needs the .NET 10 SDK)" >&2
    exit 1
  fi
  mkdir -p "$APP/Contents/Helpers"
  cp build/cli/ballast "$APP/Contents/Helpers/ballast"
else
  echo "note: .NET SDK not found, so the ballast command-line tool is not bundled"
fi
cp Resources/Info.plist "$APP/Contents/Info.plist"
[ -f Resources/Ballast.icns ] && cp Resources/Ballast.icns "$APP/Contents/Resources/"

FONT="$HOME/Library/Fonts/AspektaVF.ttf"
if [ -f "$FONT" ]; then
  cp "$FONT" "$APP/Contents/Resources/AspektaVF.ttf"
  [ -f Resources/Aspekta-OFL.txt ] && cp Resources/Aspekta-OFL.txt "$APP/Contents/Resources/"
else
  echo "note: Aspekta not found, the app will fall back to the system font"
fi

# macOS refuses UserNotifications to ad-hoc signed apps, so prefer a real
# Developer ID identity when one is installed and fall back to ad-hoc.
IDENTITY="${BALLAST_SIGN_IDENTITY:-}"
if [ -z "$IDENTITY" ]; then
  IDENTITY=$(security find-identity -v -p codesigning 2>/dev/null \
    | grep "Developer ID Application" | head -1 | sed -E 's/.*"(.*)"/\1/' || true)
fi

HELPER="$APP/Contents/Helpers/ballast"
if [ -n "$IDENTITY" ]; then
  [ -f "$HELPER" ] && codesign --force --options runtime --timestamp=none --sign "$IDENTITY" "$HELPER" >/dev/null
  codesign --force --options runtime --timestamp=none --sign "$IDENTITY" "$APP" >/dev/null
  echo "signed as: $IDENTITY"
else
  [ -f "$HELPER" ] && codesign --force --sign - "$HELPER" >/dev/null
  codesign --force --sign - "$APP" >/dev/null
  echo "signed ad-hoc (notifications will use the scripting fallback)"
fi
codesign --verify --strict "$APP" && echo "signature verified"

if [ "${1:-}" != "--no-install" ]; then
  TARGET="/Applications/Ballast.app"
  if [ ! -w /Applications ]; then
    mkdir -p "$HOME/Applications"
    TARGET="$HOME/Applications/Ballast.app"
  fi
  pkill -x Ballast 2>/dev/null || true
  sleep 0.5
  rm -rf "$TARGET"
  cp -R "$APP" "$TARGET"
  echo "installed $TARGET"
fi
