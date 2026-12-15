#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."

usage() {
  cat <<'EOF'
Usage: scripts/release.sh [--upload | --upload-only] [--skip-mac]

Builds a signed, notarized universal Ballast.dmg, the Windows x64 and arm64
exes, the Linux x64 and arm64 binaries and the Chrome extension zip into
build/release, with SHA256SUMS.txt. --upload-only skips
the build and uploads what is already in build/release. --skip-mac releases
Windows and Linux only: the published Mac download stays as it is and Mac
users are not offered this version.

  BALLAST_NOTARY_PROFILE  notarytool keychain profile (required for the Mac build)
  BALLAST_SIGN_IDENTITY   Developer ID Application identity (default: first found)
  BALLAST_R2_ENV          env file with R2_ACCOUNT_ID, R2_ACCESS_KEY_ID,
                          R2_SECRET_ACCESS_KEY, R2_BUCKET, R2_PUBLIC_DOMAIN
                          (required with --upload)
  BALLAST_NOTES           one line shown with the update prompt in the apps

Uploading publishes ballast/latest.json last, which is what the apps check
to offer the update, so a half finished upload never offers a missing file.
EOF
}

UPLOAD=0
BUILD=1
MAC=1
for arg in "$@"; do
  case "$arg" in
    --upload) UPLOAD=1 ;;
    --upload-only) UPLOAD=1; BUILD=0 ;;
    --skip-mac) MAC=0 ;;
    -h|--help) usage; exit 0 ;;
    *) usage; exit 1 ;;
  esac
done

VERSION=$(plutil -extract CFBundleShortVersionString raw macos/Resources/Info.plist)
OUT="build/release"
WORK="build/release-work"

if [ "$BUILD" = 1 ]; then
rm -rf "$OUT" "$WORK"
mkdir -p "$OUT" "$WORK"

if [ "$MAC" = 1 ]; then
PROFILE="${BALLAST_NOTARY_PROFILE:?set BALLAST_NOTARY_PROFILE to a notarytool keychain profile}"
xcrun notarytool history --keychain-profile "$PROFILE" >/dev/null || { echo "notary profile $PROFILE does not work"; exit 1; }
IDENTITY="${BALLAST_SIGN_IDENTITY:-$(security find-identity -v -p codesigning \
  | grep "Developer ID Application" | head -1 | sed -E 's/.*"(.*)"/\1/')}"
[ -n "$IDENTITY" ] || { echo "no Developer ID Application identity found"; exit 1; }

echo "== Ballast $VERSION, signing as $IDENTITY"

swift build --package-path macos -c release --arch arm64 --arch x86_64
BIN="$(swift build --package-path macos -c release --arch arm64 --arch x86_64 --show-bin-path)/Ballast"
lipo -info "$BIN"
vtool -show-build "$BIN" | grep -q "minos 14.0" || { echo "binary does not target macOS 14"; exit 1; }

APP="$WORK/Ballast.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/Ballast"
cp macos/Resources/Info.plist "$APP/Contents/Info.plist"
cp macos/Resources/Ballast.icns "$APP/Contents/Resources/"
FONT="$HOME/Library/Fonts/AspektaVF.ttf"
if [ -f "$FONT" ]; then
  cp "$FONT" "$APP/Contents/Resources/AspektaVF.ttf"
  [ -f macos/Resources/Aspekta-OFL.txt ] && cp macos/Resources/Aspekta-OFL.txt "$APP/Contents/Resources/"
else
  echo "warning: Aspekta not found, the app will fall back to the system font"
fi

# ballast gate: one universal command-line tool, compiled ahead of time for both chips.
for RID in osx-arm64 osx-x64; do
  dotnet publish linux/src/Ballast.Cli -c Release -r "$RID" -p:BallastMac=true -p:NetCoreTargetingPackRoot="$PWD/build/no-local-packs" -p:AllowMissingPrunePackageData=true -o "$WORK/cli-$RID" >/dev/null
done
mkdir -p "$APP/Contents/Helpers"
lipo -create "$WORK/cli-osx-arm64/ballast" "$WORK/cli-osx-x64/ballast" -output "$APP/Contents/Helpers/ballast"
lipo -info "$APP/Contents/Helpers/ballast"
for ARCH in arm64 x86_64; do
  LINKED=$(otool -arch "$ARCH" -L "$APP/Contents/Helpers/ballast" | tail -n +2)
  if echo "$LINKED" | grep -vE '^[[:space:]]+(/usr/lib/|/System/)'; then
    echo "bundled ballast needs libraries that users' Macs do not have"; exit 1
  fi
done
"$APP/Contents/Helpers/ballast" gate --help >/dev/null || { echo "bundled ballast does not run"; exit 1; }
codesign --force --options runtime --timestamp --sign "$IDENTITY" "$APP/Contents/Helpers/ballast"

codesign --force --options runtime --timestamp --sign "$IDENTITY" "$APP"
codesign --verify --strict --deep "$APP"

ditto -c -k --keepParent "$APP" "$WORK/Ballast.zip"
xcrun notarytool submit "$WORK/Ballast.zip" --keychain-profile "$PROFILE" --wait
xcrun stapler staple "$APP"

STAGE="$WORK/dmg"
mkdir -p "$STAGE"
cp -R "$APP" "$STAGE/"
ln -s /Applications "$STAGE/Applications"
DMG="$OUT/Ballast-$VERSION-mac.dmg"
hdiutil create -volname "Ballast" -srcfolder "$STAGE" -ov -format UDZO "$DMG" >/dev/null
codesign --force --timestamp --sign "$IDENTITY" "$DMG"
xcrun notarytool submit "$DMG" --keychain-profile "$PROFILE" --wait
xcrun stapler staple "$DMG"

xcrun stapler validate "$DMG"
spctl -a -t open --context context:primary-signature -vv "$DMG"
spctl -a -t exec -vv "$APP"
fi

for RID in win-x64 win-arm64; do
  dotnet publish windows/src/Ballast/Ballast.csproj -c Release -r "$RID" -o "$WORK/$RID" -p:Version="$VERSION"
  cp "$WORK/$RID/Ballast.exe" "$OUT/Ballast-$VERSION-windows-${RID#win-}.exe"
done

for RID in linux-x64 linux-arm64; do
  dotnet publish linux/src/Ballast.Cli/Ballast.Cli.csproj -c Release -r "$RID" -o "$WORK/$RID" -p:Version="$VERSION"
  cp "$WORK/$RID/ballast" "$OUT/Ballast-$VERSION-$RID"
done

# The Chrome extension is the folder people load unpacked, without its tests,
# with the release's version in its manifest, as the Windows and Linux builds get.
mkdir -p "$WORK/chrome"
cp -R chrome/manifest.json chrome/icons chrome/src chrome/fonts chrome/licenses chrome/README.md "$WORK/chrome/"
sed -E -i '' "s/^(  \"version\": \")[^\"]*\"/\1$VERSION\"/" "$WORK/chrome/manifest.json"
grep -q "\"version\": \"$VERSION\"" "$WORK/chrome/manifest.json" || { echo "could not set the Chrome extension's version to $VERSION"; exit 1; }
(cd "$WORK/chrome" && zip -qrX "$OLDPWD/$OUT/Ballast-$VERSION-chrome.zip" manifest.json icons src fonts licenses README.md)

(cd "$OUT" && shasum -a 256 ./Ballast-* | sed 's# \./# #' > SHA256SUMS.txt)
if [ "$MAC" = 0 ]; then
  curl -fsS "https://cdn.tekcify.com/ballast/SHA256SUMS.txt" | grep -- '-mac\.dmg$' >> "$OUT/SHA256SUMS.txt"
fi
cat "$OUT/SHA256SUMS.txt"
fi

if [ "$UPLOAD" = 1 ]; then
  ENV_FILE="${BALLAST_R2_ENV:?set BALLAST_R2_ENV to the env file holding the R2 settings}"
  while IFS='=' read -r key value; do
    value="${value%\"}"; value="${value#\"}"
    export "$key=$value"
  done < <(grep -E '^R2_(ACCOUNT_ID|ACCESS_KEY_ID|SECRET_ACCESS_KEY|BUCKET|PUBLIC_DOMAIN)=' "$ENV_FILE")
  export AWS_ACCESS_KEY_ID="$R2_ACCESS_KEY_ID" AWS_SECRET_ACCESS_KEY="$R2_SECRET_ACCESS_KEY" AWS_DEFAULT_REGION=auto
  ENDPOINT="https://$R2_ACCOUNT_ID.r2.cloudflarestorage.com"

  [ -f "$OUT/SHA256SUMS.txt" ] || { echo "nothing built in $OUT"; exit 1; }
  (cd "$OUT" && shasum -a 256 --ignore-missing -c SHA256SUMS.txt)

  put() {
    aws s3 cp "$1" "s3://$R2_BUCKET/$2" --endpoint-url "$ENDPOINT" \
      --content-type "$3" --cache-control "$4" \
      --content-disposition "$5; filename=\"$(basename "$2")\"" --only-show-errors
    echo "https://$R2_PUBLIC_DOMAIN/$2"
  }

  for f in "$OUT"/*; do
    name=$(basename "$f")
    [ "$name" = "latest.json" ] && continue
    case "$name" in
      *.dmg) type="application/x-apple-diskimage"; stable="Ballast.dmg" ;;
      *-windows-x64.exe) type="application/vnd.microsoft.portable-executable"; stable="Ballast-windows-x64.exe" ;;
      *-windows-arm64.exe) type="application/vnd.microsoft.portable-executable"; stable="Ballast-windows-arm64.exe" ;;
      *-linux-x64) type="application/octet-stream"; stable="Ballast-linux-x64" ;;
      *-linux-arm64) type="application/octet-stream"; stable="Ballast-linux-arm64" ;;
      *-chrome.zip) type="application/zip"; stable="Ballast-chrome.zip" ;;
      SHA256SUMS.txt) type="text/plain; charset=utf-8"; stable="SHA256SUMS.txt" ;;
      *) echo "release.sh does not know where $name goes" >&2; exit 1 ;;
    esac
    case "$name" in *.txt) how="inline" ;; *) how="attachment" ;; esac
    put "$f" "ballast/$VERSION/$name" "$type" "public, max-age=31536000, immutable" "$how"
    put "$f" "ballast/$stable" "$type" "public, max-age=300" "$how"
  done

  put linux/install.sh "ballast/install.sh" "text/plain; charset=utf-8" "public, max-age=300" "inline"

  BALLAST_MAC="$MAC" BALLAST_VERSION="$VERSION" BALLAST_BASE="https://$R2_PUBLIC_DOMAIN/ballast/$VERSION" \
    python3 - "$OUT/SHA256SUMS.txt" "$OUT/latest.json" <<'PY'
import datetime, json, os, sys
sums = {}
for line in open(sys.argv[1]):
    digest, name = line.split()
    sums[name] = digest
version = os.environ["BALLAST_VERSION"]
base = os.environ["BALLAST_BASE"]
assets = {
    "mac": f"Ballast-{version}-mac.dmg",
    "windows-x64": f"Ballast-{version}-windows-x64.exe",
    "windows-arm64": f"Ballast-{version}-windows-arm64.exe",
    "linux-x64": f"Ballast-{version}-linux-x64",
    "linux-arm64": f"Ballast-{version}-linux-arm64",
}
manifest = {
    "version": version,
    "notes": os.environ.get("BALLAST_NOTES", "Fixes and improvements."),
    "published": datetime.date.today().isoformat(),
}
if os.environ["BALLAST_MAC"] == "0":
    del assets["mac"]
for key, name in assets.items():
    if name not in sums:
        sys.exit(f"{name} is missing from SHA256SUMS.txt")
    manifest[key] = {"url": f"{base}/{name}", "sha256": sums[name]}
json.dump(manifest, open(sys.argv[2], "w"), indent=2)
PY
  cat "$OUT/latest.json"
  put "$OUT/latest.json" "ballast/latest.json" "application/json" "public, max-age=60" "inline"
fi

echo "== done: $OUT"
