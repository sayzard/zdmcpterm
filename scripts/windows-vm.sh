#!/usr/bin/env bash
# Builds and tests the Windows app (windows/) in a Windows VM over SSH. The Mac sends the sources; the VM
# builds with its own .NET SDK.
#
#   scripts/windows-vm.sh sync              send windows/ (sources and native/win-*) to the VM
#   scripts/windows-vm.sh build             sync, then dotnet build
#   scripts/windows-vm.sh test [args...]    sync, build, then run the Core tests (args go to the test exe)
#   scripts/windows-vm.sh launch <exe> [args]  start a GUI exe in the VM's signed-in desktop session
#   scripts/windows-vm.sh screenshot <png>  capture the VMware Fusion window from the Mac
#   scripts/windows-vm.sh ssh <command...>  run a command in the VM
#
# The VM comes from the environment or from windows/vm.local.env (git-ignored), never from this file:
#   ZD_WIN_VM    user@host of the VM's OpenSSH server
#   ZD_WIN_KEY   private key it accepts (default ~/.ssh/id_ed25519)
#   ZD_WIN_DIR   build directory in the VM (default C:/dev/zdmcpterm)
#   ZD_WIN_ARCH  the VM's architecture, arm64 or x64 (default arm64); builds target the host RID
set -euo pipefail

cd "$(dirname "$0")/.."
root=$PWD

if [ -f windows/vm.local.env ]; then
    # shellcheck disable=SC1091
    . windows/vm.local.env
fi
VM=${ZD_WIN_VM:-}
KEY=${ZD_WIN_KEY:-$HOME/.ssh/id_ed25519}
DIR=${ZD_WIN_DIR:-C:/dev/zdmcpterm}
ARCH=${ZD_WIN_ARCH:-arm64}
RID=win-$ARCH

need_vm() {
    if [ -z "$VM" ]; then
        echo "set ZD_WIN_VM=user@host (or put it in windows/vm.local.env)" >&2
        exit 2
    fi
}

ssh_vm() {
    need_vm
    ssh -i "$KEY" -o IdentitiesOnly=yes -o BatchMode=yes -o LogLevel=ERROR -o ServerAliveInterval=30 "$VM" "$@"
}

scp_to_vm() {
    need_vm
    scp -q -i "$KEY" -o IdentitiesOnly=yes -o LogLevel=ERROR "$1" "$VM:$2"
}

# Runs a PowerShell script in the VM; it stops at the first error.
pwsh_vm() {
    local script="\$ErrorActionPreference = 'Stop'; \$ProgressPreference = 'SilentlyContinue'; $1"
    local encoded
    encoded=$(printf '%s' "$script" | iconv -f UTF-8 -t UTF-16LE | base64 | tr -d '\n')
    ssh_vm "pwsh -NoLogo -NoProfile -NonInteractive -EncodedCommand $encoded"
}

sync() {
    if [ ! -f "windows/native/$RID/ghostty-vt.dll" ]; then
        echo "==> libghostty-vt for $RID"
        scripts/windows-fetch-native.sh
    fi
    work=$(mktemp -d)
    trap 'rm -rf "$work"' EXIT
    echo "==> sources to $VM:$DIR"
    COPYFILE_DISABLE=1 tar -cf "$work/windows.tar" \
        --exclude 'bin' --exclude 'obj' --exclude '.vs' --exclude 'TestResults' \
        --exclude 'vm.local.env' --exclude 'native/.download' --exclude 'native/osx-*' --exclude '.DS_Store' \
        windows
    scp_to_vm "$work/windows.tar" "$DIR.tar"
    # Replace the sources but keep bin/ and obj/ for incremental builds.
    pwsh_vm "
        \$dir = '$DIR'
        New-Item -ItemType Directory -Force \$dir | Out-Null
        if (Test-Path \"\$dir/windows\") {
            Get-ChildItem \"\$dir/windows\" -Recurse -File |
                Where-Object { \$_.FullName -notmatch '[\\\\/](bin|obj)[\\\\/]' } |
                Remove-Item -Force
        }
        tar -xf '$DIR.tar' -C \$dir
        if (\$LASTEXITCODE -ne 0) { throw \"tar failed: \$LASTEXITCODE\" }
        Remove-Item '$DIR.tar'
    "
}

build() {
    sync
    echo "==> dotnet build ($RID)"
    pwsh_vm "
        \$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; \$env:DOTNET_NOLOGO = '1'
        dotnet build '$DIR/windows/ZDMCPTerm.slnx' -warnaserror -nologo -v:minimal
        if (\$LASTEXITCODE -ne 0) { exit \$LASTEXITCODE }
    " | tr -d '\r'
}

run_tests() {
    build
    echo "==> tests ($RID)"
    local args="${*:-}"
    pwsh_vm "
        & '$DIR/windows/tests/ZDMCPTerm.Core.Tests/bin/Debug/net10.0/$RID/ZDMCPTerm.Core.Tests.exe' -noColor $args
        exit \$LASTEXITCODE
    " | tr -d '\r'
}

launch() {
    local exe=${1:?an exe path in the VM}
    shift
    local arguments="$*"
    # A scheduled task with an interactive principal runs in the signed-in user's desktop session, which
    # plain SSH cannot reach.
    pwsh_vm "
        \$action = New-ScheduledTaskAction -Execute '$exe' $( [ -n "$arguments" ] && printf "%s" "-Argument '$arguments'" )
        \$principal = New-ScheduledTaskPrincipal -UserId \$env:USERNAME -LogonType Interactive
        Register-ScheduledTask -TaskName zdmcpterm-launch -Action \$action -Principal \$principal -Force | Out-Null
        Start-ScheduledTask -TaskName zdmcpterm-launch
        Start-Sleep -Seconds 2
        Unregister-ScheduledTask -TaskName zdmcpterm-launch -Confirm:\$false
    "
}

screenshot() {
    local out=${1:?an output .png path}
    local id
    id=$(osascript -l JavaScript -e '
        ObjC.import("CoreGraphics");
        const windows = ObjC.deepUnwrap(ObjC.castRefToObject(
            $.CGWindowListCopyWindowInfo($.kCGWindowListOptionOnScreenOnly | $.kCGWindowListExcludeDesktopElements, 0)));
        const vm = windows
            .filter(w => w.kCGWindowOwnerName === "VMware Fusion" && w.kCGWindowLayer === 0)
            .sort((a, b) => b.kCGWindowBounds.Width * b.kCGWindowBounds.Height - a.kCGWindowBounds.Width * a.kCGWindowBounds.Height);
        vm.length ? String(vm[0].kCGWindowNumber) : "";
    ')
    if [ -z "$id" ]; then
        echo "no VMware Fusion window on screen" >&2
        exit 1
    fi
    screencapture -x -o -l"$id" "$out"
    echo "$out"
}

command=${1:-}
shift || true
case "$command" in
    sync) sync ;;
    build) build ;;
    test) run_tests "$@" ;;
    launch) launch "$@" ;;
    screenshot) screenshot "$@" ;;
    ssh) ssh_vm "$@" ;;
    *)
        sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'
        exit 2
        ;;
esac
