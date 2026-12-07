#!/usr/bin/env bash
# Builds and tests the Windows app (windows/) in a Windows VM over SSH. The Mac sends the sources; the VM
# builds with its own .NET SDK.
#
#   scripts/windows-vm.sh sync              send windows/ (sources and native/win-*), the shared string tables
#                                           and the shared test fixtures to the VM
#   scripts/windows-vm.sh build             sync, then dotnet build
#   scripts/windows-vm.sh test [args...]    sync, build, then run the Core tests (args go to the test exe)
#   scripts/windows-vm.sh test-desktop [args...]  the same in the signed-in desktop session, without
#                                           elevation as the app runs (an SSH session of an administrator is
#                                           elevated)
#   scripts/windows-vm.sh launch <exe> [args]  start a GUI exe in the VM's signed-in desktop session
#   scripts/windows-vm.sh screenshot <png>  capture the VMware Fusion window from the Mac
#   scripts/windows-vm.sh guest-screenshot <png>  capture the VM's desktop from inside the VM (works while
#                                           the VMware window is hidden, which stops it from repainting)
#   scripts/windows-vm.sh drive <steps...>  type into the running zdmcpterm window (tools/KeyDriver; steps
#                                           like text:dir key:Enter chord:Ctrl+C hangul:on keys:gks wait:500)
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

scp_from_vm() {
    need_vm
    scp -q -i "$KEY" -o IdentitiesOnly=yes -o LogLevel=ERROR "$VM:$1" "$2"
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
        windows Sources/ZDMCPTermCore/Resources Tests/Fixtures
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
        foreach (\$shared in 'Sources', 'Tests') {
            if (Test-Path \"\$dir/\$shared\") { Remove-Item -Recurse -Force \"\$dir/\$shared\" }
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
        # A running app built here locks its files (OpenConsole.exe); stop only copies started from this directory.
        \$built = (Resolve-Path '$DIR').Path
        Get-Process zdmcpterm, KeyDriver -ErrorAction SilentlyContinue |
            Where-Object { \$_.Path -and \$_.Path.StartsWith(\$built, [StringComparison]::OrdinalIgnoreCase) } |
            ForEach-Object { Write-Output \"stopping \$(\$_.Path) (\$(\$_.Id))\"; Stop-Process -Id \$_.Id -Force; \$_.WaitForExit(5000) | Out-Null }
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

run_tests_in_desktop() {
    build
    echo "==> tests in the desktop session, not elevated ($RID)"
    local log="$DIR-tests.log"
    local args="${*:-}"
    desktop_pwsh "
        \$integrity = (whoami /groups | Select-String 'Mandatory Level') -replace '^Mandatory Label\\\\(\\S+).*', '\$1'
        & '$DIR/windows/tests/ZDMCPTerm.Core.Tests/bin/Debug/net10.0/$RID/ZDMCPTerm.Core.Tests.exe' -noColor $args *> '$log'
        Add-Content '$log' \"integrity: \$integrity, exit: \$LASTEXITCODE\"
    "
    ssh_vm "type \"${log//\//\\}\"" | tr -d '\r'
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

# Runs a PowerShell script in the signed-in desktop session, with no window: a headless conhost hosts it, so
# nothing takes the foreground from the app being tested.
desktop_pwsh() {
    local encoded
    encoded=$(printf '%s' "$1" | iconv -f UTF-8 -t UTF-16LE | base64 | tr -d '\n')
    pwsh_vm "
        \$action = New-ScheduledTaskAction -Execute 'conhost.exe' -Argument '--headless powershell.exe -NoProfile -NonInteractive -EncodedCommand $encoded'
        \$principal = New-ScheduledTaskPrincipal -UserId \$env:USERNAME -LogonType Interactive
        Register-ScheduledTask -TaskName zdmcpterm-desktop -Action \$action -Principal \$principal -Force | Out-Null
        Start-ScheduledTask -TaskName zdmcpterm-desktop
        Start-Sleep -Seconds 1
        while ((Get-ScheduledTask -TaskName zdmcpterm-desktop).State -eq 'Running') { Start-Sleep -Milliseconds 200 }
        Unregister-ScheduledTask -TaskName zdmcpterm-desktop -Confirm:\$false
    "
}

drive() {
    local exe="$DIR/windows/tools/KeyDriver/bin/Debug/net10.0-windows/$RID/KeyDriver.exe"
    local log="$DIR-drive.log"
    local quoted=""
    local step
    for step in "$@"; do
        quoted+=" '${step//\'/\'\'}'"
    done
    desktop_pwsh "& '$exe' --log '$log'$quoted"
    ssh_vm "type \"${log//\//\\}\"" | tr -d '\r'
}

guest_screenshot() {
    local out=${1:?an output .png path}
    local shot="$DIR-screenshot.png"
    desktop_pwsh "
        Add-Type -AssemblyName System.Windows.Forms, System.Drawing
        Add-Type -Name Dpi -Namespace Zd -MemberDefinition '[DllImport(\"user32.dll\")] public static extern bool SetProcessDPIAware();'
        [void][Zd.Dpi]::SetProcessDPIAware()
        \$b = [System.Windows.Forms.SystemInformation]::VirtualScreen
        \$bitmap = New-Object System.Drawing.Bitmap \$b.Width, \$b.Height
        \$g = [System.Drawing.Graphics]::FromImage(\$bitmap)
        \$g.CopyFromScreen(\$b.Left, \$b.Top, 0, 0, \$bitmap.Size)
        \$bitmap.Save('$shot', [System.Drawing.Imaging.ImageFormat]::Png)
    "
    scp_from_vm "$shot" "$out"
    echo "$out"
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
    test-desktop) run_tests_in_desktop "$@" ;;
    launch) launch "$@" ;;
    screenshot) screenshot "$@" ;;
    guest-screenshot) guest_screenshot "$@" ;;
    drive) drive "$@" ;;
    ssh) ssh_vm "$@" ;;
    *)
        sed -n '2,24p' "$0" | sed 's/^# \{0,1\}//'
        exit 2
        ;;
esac
