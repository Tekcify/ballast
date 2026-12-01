#!/bin/sh
set -eu

base="${BALLAST_BASE:-https://cdn.tekcify.com/ballast}"
bin="${BALLAST_BIN:-$HOME/.local/bin}"

[ "$(uname -s)" = "Linux" ] || { echo "This installer is for Linux and WSL."; exit 1; }
case "$(uname -m)" in
  x86_64|amd64) name="Ballast-linux-x64" ;;
  aarch64|arm64) name="Ballast-linux-arm64" ;;
  *) echo "There is no Ballast build for $(uname -m) yet."; exit 1 ;;
esac

fetch() {
  if command -v curl >/dev/null 2>&1; then curl -fsSL "$1" -o "$2"
  elif command -v wget >/dev/null 2>&1; then wget -qO "$2" "$1"
  else echo "Install curl or wget first."; exit 1
  fi
}

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

echo "Downloading $name"
fetch "$base/$name" "$work/$name"
fetch "$base/SHA256SUMS.txt" "$work/SHA256SUMS.txt"

expected="$(awk -v n="$name" '$2 ~ ("^Ballast-[0-9.]+-" substr(n, 9) "$") { print $1 }' "$work/SHA256SUMS.txt")"
actual="$(sha256sum "$work/$name" | cut -d' ' -f1)"
[ -n "$expected" ] && [ "$expected" = "$actual" ] || { echo "The download didn't match its checksum."; exit 1; }

mkdir -p "$bin"
chmod 755 "$work/$name"
mv -f "$work/$name" "$bin/ballast"

echo "Installed $("$bin/ballast" version) to $bin/ballast"
case ":$PATH:" in
  *":$bin:"*) echo "Run: ballast" ;;
  *) echo "Run: $bin/ballast"; echo "To type just ballast, add $bin to your PATH." ;;
esac
