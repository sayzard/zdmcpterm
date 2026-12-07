#!/usr/bin/env bash
# Checks the Windows app's window in the VM: keys typed by tools/KeyDriver, judged by the window's --trace-ui log
# (docs/WINDOWS_PORT.ko.md, UI slices). Each run gets its own folder under C:/dev/zdmcpterm-ui with its own
# workspace file, so the real workspace is never touched. Prints one line per check; exits 1 if any failed.
#
#   scripts/windows-ui-check.sh [--no-build] [--shots <dir>]
#
# Screenshots that need a look (the disconnected banner, the screen after a clear and a resize) go to --shots
# (default: a new temporary folder). What only a mouse does stays a manual check.
set -uo pipefail

cd "$(dirname "$0")/.."
vm=scripts/windows-vm.sh
build=1
shots=
while [ $# -gt 0 ]; do
    case "$1" in
        --no-build) build=0 ;;
        --shots) shots=${2:?a folder}; shift ;;
        *) sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'; exit 2 ;;
    esac
    shift
done
if [ -f windows/vm.local.env ]; then
    # shellcheck disable=SC1091
    . windows/vm.local.env
fi
DIR=${ZD_WIN_DIR:-C:/dev/zdmcpterm}
RID=win-${ZD_WIN_ARCH:-arm64}
EXE="$DIR/windows/src/ZDMCPTerm.App/bin/Debug/net10.0-windows/$RID/zdmcpterm.exe"
RUNS=C:/dev/zdmcpterm-ui/check-$(date +%Y%m%d-%H%M%S)
shots=${shots:-$(mktemp -d)}
mkdir -p "$shots"
log=$(mktemp)
trap 'rm -f "$log"' EXIT
failures=0
mark=0
run=

ok() { echo "ok    $1"; }
fail() {
    echo "FAIL  $1${2:+: $2}"
    failures=$((failures + 1))
}

# A PowerShell script run in the VM (over SSH, not in the desktop session).
vm_ps() {
    local encoded
    encoded=$(printf '%s' "\$ProgressPreference = 'SilentlyContinue'; $1" | iconv -f UTF-8 -t UTF-16LE | base64 | tr -d '\n')
    "$vm" ssh "powershell -NoProfile -NonInteractive -EncodedCommand $encoded" < /dev/null 2>/dev/null | tr -d '\r'
}

# The running app's processes and their descendants (OpenConsole, the shells).
app_tree() {
    vm_ps "
        \$all = Get-CimInstance Win32_Process
        \$ids = @(\$all | Where-Object { \$_.ExecutablePath -eq '${EXE//\//\\}' } | ForEach-Object ProcessId)
        \$seen = @()
        while (\$ids.Count) {
            \$seen += \$ids
            \$ids = @(\$all | Where-Object { \$ids -contains \$_.ParentProcessId } | ForEach-Object ProcessId)
        }
        \$seen -join ','
    "
}

alive() {
    if [ -z "$1" ]; then echo "none"; return; fi
    vm_ps "@(Get-Process -Id $1 -ErrorAction SilentlyContinue).Count"
}

launch() {
    run=$RUNS/$1
    shift
    mark=0
    local running
    running=$(app_tree)
    if [ -n "$running" ]; then
        echo "the app is already running in the VM (processes $running); close it first" >&2
        exit 1
    fi
    "$vm" launch "$EXE" --store "$run/workspace.json" --log "$run/ui.log" --trace-ui "$@" < /dev/null > /dev/null
}

fetch() { "$vm" ssh "type \"${run//\//\\}\\ui.log\"" < /dev/null 2>/dev/null | tr -d '\r' > "$log" || true; }

# Lines written since the last step started.
new_lines() { tail -n +$((mark + 1)) "$log"; }

step() {
    fetch
    mark=$(wc -l < "$log" | tr -d ' ')
}

# Waits until a new line matches the pattern (ERE).
wait_for() {
    local pattern=$1 seconds=${2:-15}
    local deadline=$((SECONDS + seconds))
    while :; do
        fetch
        if new_lines | grep -qE "$pattern"; then return 0; fi
        if [ $SECONDS -ge $deadline ]; then return 1; fi
        sleep 1
    done
}

drive() {
    local out
    out=$("$vm" drive "$@" < /dev/null 2>&1 | tr -d '\r')
    if ! grep -q ' done$' <<< "$out"; then
        fail "keys $*" "$(grep -E 'STOPPED|error' <<< "$out" | head -1)"
        return 1
    fi
}

tree() { grep -E '\[ui\] group=' "$log" | tail -n 1; }
focus() { tree | sed -E 's/.* focus=([^ ]+).*/\1/'; }
tabs() { tree | sed -E 's/.* tabs=\[(.*)\] focus=.*/\1/'; }
# The tabs with the sessions' ids replaced by their names here (A, B, …): 1*((h A|C*)) 2(B).
shape() {
    local text name id
    text=$(tabs)
    for name in A B C D E F; do
        id=${!name:-}
        if [ -n "$id" ]; then text=${text//$id/$name}; fi
    done
    echo "$text"
}
tab_count() { tabs | grep -oE '(^| )[0-9]+\*?\(' | wc -l | tr -d ' '; }
selected_tab() { tabs | grep -oE '[0-9]+\*\(' | tr -d '*('; }

# Runs a shortcut and waits for the tree it changes.
shortcut() {
    local chord=$1 wait=${2:-800}
    step
    drive "chord:$chord" "wait:$wait" || return 1
    if ! wait_for "\[ui\] shortcut " 5; then fail "shortcut $chord" "the window did not log it"; return 1; fi
    wait_for '\[ui\] group=' 5 || true
}

expect() {
    local what=$1 actual=$2 expected=$3
    if [ "$actual" = "$expected" ]; then ok "$what: $actual"; else fail "$what" "$actual, expected $expected"; fi
}

# Types a marker as the focused session's title (cmd: title X; PowerShell: cmd /c title X) and checks that it
# became the title of exactly one session, the one the window's model had focused.
marker() {
    local shell=$1 name=$2 text
    if [ "$shell" = cmd ]; then text="title $name"; else text="cmd /c title $name"; fi
    step
    drive "text:$text" key:Enter || return 1
    if ! wait_for "\[ui\] title [^:]+: $name\$" 10; then fail "marker $name" "no session's title became it"; return 1; fi
    local result
    result=$(awk -v name="$name" '
        /\[ui\] group=/ { match($0, / focus=[^ ]+/); focus = substr($0, RSTART + 7, RLENGTH - 7) }
        /\[ui\] title / {
            line = $0; sub(/.*\[ui\] title /, "", line)
            session = substr(line, 1, index(line, ":") - 1); title = substr(line, index(line, ":") + 2)
            if (title == name) { count++; got = got " " session; if (session == focus) hits++; seen = focus }
        }
        END { printf "%d %d%s (focus %s)", count, hits, got, seen }' "$log")
    if [ "${result%% *}" = 1 ] && [ "$(cut -d' ' -f2 <<< "$result")" = 1 ]; then
        ok "marker $name reached only the focused session $(cut -d' ' -f3- <<< "$result" | sed 's/ (focus.*//')"
    else
        fail "marker $name" "title lines, on focus, sessions: $result"
    fi
}

shot() {
    "$vm" guest-screenshot "$shots/$1.png" < /dev/null > /dev/null 2>&1 && echo "shot  $shots/$1.png ($2)"
}

if [ "$build" = 1 ]; then
    echo "==> build"
    if ! out=$("$vm" build < /dev/null 2>&1); then
        grep -E 'error' <<< "$out" | sed 's/C:\\Users\\[^\\]*/C:\\Users\\USER/g' | head -20
        echo "the build failed; nothing was checked" >&2
        exit 1
    fi
fi
echo "==> runs in $RUNS"

# ---- Tabs, splits and where keys go ----
launch main --shell cmd.exe
if ! wait_for '\[ui\] focus ' 20; then fail "start" "no focus line in the log"; exit 1; fi
A=$(focus)
ok "start: focus $A"
marker cmd MKA1

shortcut Ctrl+Shift+T 4000
expect "new local tab: tabs" "$(tab_count)" 2
expect "new local tab: selected" "$(selected_tab)" 2
B=$(focus)
marker ps MKB1

shortcut Ctrl+Shift+Tab
expect "previous tab (Ctrl+Shift+Tab): selected" "$(selected_tab)" 1
expect "previous tab: focus" "$(focus)" "$A"
marker cmd MKA2

shortcut Ctrl+Tab
expect "next tab (Ctrl+Tab): focus" "$(focus)" "$B"
marker ps MKB2

shortcut Ctrl+Alt+1
expect "tab 1 (Ctrl+Alt+1): selected" "$(selected_tab)" 1
shortcut Ctrl+Shift+D 2500
C=$(focus)
expect "split right (Ctrl+Shift+D)" "$(shape)" "1*((h A|C*)) 2(B*)"
marker cmd MKC1

shortcut 'Ctrl+Shift+['
expect "previous pane (Ctrl+Shift+[)" "$(shape)" "1*((h A*|C)) 2(B*)"
marker cmd MKA3

shortcut Ctrl+Shift+W 1200
expect "close pane (Ctrl+Shift+W)" "$(shape)" "1*(C*) 2(B*)"
marker cmd MKC2

shortcut Ctrl+Alt+Shift+D 2500
D=$(focus)
expect "split down (Ctrl+Alt+Shift+D)" "$(shape)" "1*((v C/D*)) 2(B*)"
marker cmd MKD1

# A syllable being composed when the pane changes is committed to the pane it was typed in.
step
drive hangul:on keys:gk wait:300 || true
shortcut 'Ctrl+Shift+]'
drive hangul:off || true
expect "next pane (Ctrl+Shift+]) while composing" "$(shape)" "1*((v C*/D)) 2(B*)"
marker cmd MKC3
# The 하 committed to D stays on D's input line; Esc clears a cmd line.
shortcut 'Ctrl+Shift+]'
drive key:Escape || true
marker cmd MKD2

# Letter shortcuts while the IME composes.
step
drive hangul:on keys:gk wait:300 || true
shortcut Ctrl+Shift+T 4000
drive hangul:off || true
expect "new tab in Hangul mode: tabs" "$(tab_count)" 3
E=$(focus)
marker ps MKE1
drive hangul:on || true
shortcut Ctrl+Shift+D 4000
drive hangul:off || true
F=$(focus)
if [ "$F" != "$E" ]; then ok "split in Hangul mode: new pane $F"; else fail "split in Hangul mode" "focus stayed on $E"; fi
marker ps MKF1
shortcut Ctrl+Shift+W 1200
expect "close pane" "$(shape)" "1((v C/D*)) 2(B*) 3*(E*)"

# ---- A terminal that ends, and restarting it ----
step
drive "text:exit 3" key:Enter || true
if wait_for "\[ui\] status $E: disconnected 3" 10; then ok "exit 3: $E disconnected 3"; else fail "exit 3" "no status line"; fi
sleep 1
shot banner "the disconnected banner of $E"
shortcut Ctrl+Shift+R
if wait_for "\[ui\] status $E: running" 10; then ok "reconnect (Ctrl+Shift+R): $E running"; else fail "reconnect" "no running status"; fi
sleep 3
marker ps MKE2

# ---- Clear, then a command and a resize ----
step
drive "text:echo BEFORE-CLEAR" key:Enter wait:500 chord:Ctrl+Shift+K wait:800 "text:echo AFTER-CLEAR" key:Enter wait:500 size:1100x760 wait:1500 || true
shot clear-pwsh "PowerShell after Ctrl+Shift+K, a command and a resize: BEFORE-CLEAR should be gone"
shortcut Ctrl+Alt+1
step
drive key:Escape "text:echo BEFORE-CLEAR" key:Enter wait:500 chord:Ctrl+Shift+K wait:800 "text:echo AFTER-CLEAR" key:Enter wait:500 size:1000x700 wait:1500 || true
shot clear-cmd "cmd after Ctrl+Shift+K, a command and a resize: cmd has no clear key, ^L shows in the line (47)"

# ---- Closing the window ----
processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
if wait_for 'closed:' 10; then ok "Alt+F4: the window logged closed"; else fail "Alt+F4" "no closed line"; fi
sleep 2
left=$(alive "$processes")
expect "Alt+F4: processes left of $(tr ',' '\n' <<< "$processes" | wc -l | tr -d ' ')" "$left" 0

# ---- A first terminal that cannot start ----
launch nosuch --shell nosuch.exe
if wait_for '\[ui\] alert: ' 20; then ok "nosuch.exe: $(new_lines | grep -m1 '\[ui\] alert: ' | sed 's/.*\[ui\] alert: //' | cut -c1-80)"; else fail "nosuch.exe" "no alert"; fi
processes=$(app_tree)
if [ -n "$processes" ]; then ok "nosuch.exe: the window is still up"; else fail "nosuch.exe" "the app is gone"; fi
[ -n "$processes" ] && vm_ps "Stop-Process -Id $processes -Force -ErrorAction SilentlyContinue" > /dev/null

# ---- --exit-on-end ----
launch exit-on-end --shell cmd.exe --startup exit --exit-on-end
if wait_for 'exit 0:' 20; then ok "--startup exit: exit 0"; else fail "--startup exit" "no exit 0 line"; fi
if wait_for 'closed:' 10; then ok "--exit-on-end: closed"; else fail "--exit-on-end" "no closed line"; fi
sleep 2
expect "--exit-on-end: app processes" "$(app_tree | tr ',' '\n' | grep -c . || true)" 0

echo "==> $failures failed"
[ "$failures" = 0 ]
