#!/bin/sh
set -eu

binary="$1"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

fail() { echo "FAILED: $1"; exit 1; }
ok() { echo "ok: $1"; }

case "$(uname -m)" in
  x86_64|amd64) arch=x64 ;;
  *) arch=arm64 ;;
esac

mkdir -p "$work/cdn" "$work/home"
cp "$binary" "$work/cdn/Ballast-linux-$arch"
(cd "$work/cdn" && sha256sum "Ballast-linux-$arch" | sed "s/Ballast-linux-$arch/Ballast-9.9-linux-$arch/" > SHA256SUMS.txt)

export HOME="$work/home"
if command -v curl >/dev/null 2>&1 || command -v wget >/dev/null 2>&1; then
  if command -v curl >/dev/null 2>&1; then
    BALLAST_BASE="file://$work/cdn" sh "$(dirname "$0")/../install.sh"
    ballast="$HOME/.local/bin/ballast"
    ok "installer"
    echo "0000  Ballast-9.9-linux-$arch" > "$work/cdn/SHA256SUMS.txt"
    if BALLAST_BASE="file://$work/cdn" sh "$(dirname "$0")/../install.sh" >/dev/null; then fail "bad checksum accepted"; fi
    ok "installer refuses a bad checksum"
  fi
fi
ballast="${ballast:-$work/cdn/Ballast-linux-$arch}"
chmod +x "$ballast"

"$ballast" version
"$ballast" | tee "$work/status"
grep -q "Memory" "$work/status" && grep -q "Disk" "$work/status" || fail "status"
ok "status"

"$ballast" tune | tee "$work/tune"
grep -q "Flag an app at" "$work/tune" && grep -q "usable" "$work/tune" || fail "tune"
"$ballast" tune --mode max | grep -q "Mode     max" || fail "tune max"
if "$ballast" tune --mode turbo; then fail "unknown mode accepted"; fi
ok "tune"

mkdir -p "$HOME/.cache/pip" "$HOME/code/site/.next" "$HOME/code/site/src" "$HOME/Documents/app/.next" "$HOME/outside"
for folder in .cache/pip code/site/.next code/site/src Documents/app/.next outside; do
  head -c 3000000 /dev/zero > "$HOME/$folder/blob"
done
ln -s "$HOME/outside" "$HOME/.cache/pip/link"
find "$HOME/.cache" "$HOME/code" "$HOME/Documents" -depth -exec touch -h -d "40 days ago" {} +

"$ballast" scan | grep -q "code/site/.next" || fail "scan"
ok "scan"
"$ballast" clean --dry-run | grep -q "Dry run" || fail "dry run"
[ -e "$HOME/.cache/pip/blob" ] || fail "dry run deleted"
ok "dry run"
if "$ballast" clean < /dev/null; then fail "cleaned without asking"; fi
[ -e "$HOME/.cache/pip/blob" ] || fail "deleted without asking"
ok "asks before cleaning"
"$ballast" clean --yes
[ ! -e "$HOME/.cache/pip" ] || fail "cache stayed"
[ ! -e "$HOME/code/site/.next" ] || fail "build stayed"
[ -e "$HOME/code/site/src/blob" ] || fail "source deleted"
[ -e "$HOME/Documents/app/.next/blob" ] || fail "Documents touched"
[ -e "$HOME/outside/blob" ] || fail "link followed"
ok "clean removes only caches"

cp "$(command -v sleep)" "$work/ballast-sleeper"
"$work/ballast-sleeper" 120 &
sleeper=$!
sleep 1
"$ballast" quit ballast-sleeper --yes || fail "quit"
wait "$sleeper" 2>/dev/null || true
if kill -0 "$sleeper" 2>/dev/null; then fail "still running"; fi
ok "quit"
if "$ballast" quit sh --yes; then fail "quit a shell"; fi
ok "leaves shells alone"
if "$ballast" nonsense; then fail "unknown command accepted"; fi
if "$ballast" clean --yse; then fail "unknown option accepted"; fi
ok "rejects typos"
export BALLAST_GATE_DIR="$work/gate"
"$ballast" gate status > /dev/null || fail "gate status"
code=0
"$ballast" gate --jobs 1 --load 100000 --free 0 -- sh -c 'exit 7' || code=$?
[ "$code" = 7 ] || fail "gate lost the exit code ($code)"
echo '{"tool_name":"Bash","tool_input":{"command":"ls"}}' | "$ballast" gate hook > "$work/hook.out" || fail "gate hook"
[ ! -s "$work/hook.out" ] || fail "hook held a light command"
if "$ballast" gate --jobs 0 -- true; then fail "gate accepted --jobs 0"; fi
ok "gate"
echo "all Linux checks passed"
