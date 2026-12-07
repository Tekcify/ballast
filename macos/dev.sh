#!/bin/sh
# The quick loop for UI work: a debug build, swapped into build/Ballast.app and
# relaunched. Seconds instead of the minute-plus of ./build.sh, which makes the
# optimised, signed app for installing. Not for shipping.
set -eu
cd "$(dirname "$0")"

swift build
[ -d build/Ballast.app ] || ./build.sh --no-install

cp .build/debug/Ballast build/Ballast.app/Contents/MacOS/Ballast
codesign --force --sign - build/Ballast.app >/dev/null 2>&1

pkill -x Ballast 2>/dev/null || true
sleep 0.5
open build/Ballast.app
echo "relaunched the debug build"
