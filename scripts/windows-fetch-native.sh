#!/usr/bin/env bash
# Fetches the native libraries the Windows app needs and lays them out per runtime
# under windows/native/<rid>/. The files are not committed: this script pins each
# download to a SHA-256 and also checks Ghostty's minisign signature when minisign
# is installed.
#
#   windows/native/win-arm64/ghostty-vt.dll (+ .pdb)
#   windows/native/win-x64/ghostty-vt.dll   (+ .pdb)
#   windows/native/osx-arm64/libghostty-vt.dylib   (Mac only: runs the engine tests on the Mac)
#
# ConPTY (conpty.dll + OpenConsole.exe) comes from the Microsoft.Windows.Console.ConPTY
# NuGet package that the Core project references, so it is not fetched here.
set -euo pipefail

cd "$(dirname "$0")/.."

VT_VERSION=1.0.2
VT_BASE="https://release.files.ghostty.org/libghostty-vt/$VT_VERSION"
# The key that signs Ghostty and libghostty-vt releases (PACKAGING-LIBGHOSTTY.md).
GHOSTTY_MINISIGN_KEY="RWQlAjJC23149WL2sEpT/l0QKy7hMIFhYdQOFy0Z7z7PbneUgvlsnYcV"

# name sha256 (from the signed SHA256SUMS of libghostty-vt 1.0.2)
FILES=(
    "ghostty-vt-$VT_VERSION-aarch64-windows-gnu.zip 463f092cd94540580b1e4d3b3e57661b60eceafbf9f74f53ecb2db5eb05cbdd9"
    "ghostty-vt-$VT_VERSION-x86_64-windows-gnu.zip f16ec4c167631e7feb24b9793d1f4b8e9b922e959c900dee984b111bb94a8fa8"
    "ghostty-vt-$VT_VERSION.xcframework.zip 15477209ce86ad1c944f217e925c84acf796ecc51aba7a935aaa1a7769890bd6"
)

OUT=windows/native
CACHE=windows/native/.download
mkdir -p "$CACHE"

fetch() {
    local name=$1 sum=$2 path="$CACHE/$1"
    if [ ! -f "$path" ] || ! echo "$sum  $path" | shasum -a 256 -c - >/dev/null 2>&1; then
        echo "==> download $name"
        curl -sSfL -o "$path.part" "$VT_BASE/$name"
        mv "$path.part" "$path"
    fi
    if ! echo "$sum  $path" | shasum -a 256 -c - >/dev/null; then
        echo "checksum mismatch: $name" >&2
        rm -f "$path"
        exit 1
    fi
    if command -v minisign >/dev/null 2>&1; then
        curl -sSfL -o "$path.minisig" "$VT_BASE/$name.minisig"
        minisign -q -V -P "$GHOSTTY_MINISIGN_KEY" -m "$path" -x "$path.minisig"
    fi
}

for entry in "${FILES[@]}"; do
    # shellcheck disable=SC2086
    fetch $entry
done

unpack_windows() {
    local arch=$1 rid=$2 work
    work=$(mktemp -d)
    unzip -q -o "$CACHE/ghostty-vt-$VT_VERSION-$arch-windows-gnu.zip" -d "$work"
    mkdir -p "$OUT/$rid"
    cp "$work/ghostty-vt-$VT_VERSION-$arch-windows-gnu/bin/ghostty-vt.dll" "$OUT/$rid/"
    cp "$work/ghostty-vt-$VT_VERSION-$arch-windows-gnu/bin/ghostty-vt.pdb" "$OUT/$rid/"
    cp "$work/ghostty-vt-$VT_VERSION-$arch-windows-gnu/LICENSE" "$OUT/$rid/ghostty-vt-LICENSE.txt"
    rm -rf "$work"
    echo "==> $OUT/$rid/ghostty-vt.dll"
}

unpack_windows aarch64 win-arm64
unpack_windows x86_64 win-x64

# The Apple build ships only a static library. Link it into a dylib so the engine
# tests also run on the Mac.
if [ "$(uname -s)" = Darwin ]; then
    work=$(mktemp -d)
    unzip -q -o "$CACHE/ghostty-vt-$VT_VERSION.xcframework.zip" -d "$work"
    mkdir -p "$OUT/osx-arm64"
    clang -dynamiclib -arch arm64 \
        -o "$OUT/osx-arm64/libghostty-vt.dylib" \
        -install_name @rpath/libghostty-vt.dylib \
        -Wl,-all_load "$work/ghostty-vt.xcframework/macos-arm64_x86_64/libghostty-vt.a" -lc++
    rm -rf "$work"
    echo "==> $OUT/osx-arm64/libghostty-vt.dylib"
fi
