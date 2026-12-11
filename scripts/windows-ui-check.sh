#!/usr/bin/env bash
# Checks the Windows app's window in the VM: keys typed by tools/KeyDriver, judged by the window's --trace-ui log
# (docs/WINDOWS_PORT.ko.md, UI slices). Each run gets its own folder under C:/dev/zdmcpterm-ui with its own
# workspace file, so the real workspace is never touched. Prints one line per check; exits 1 if any failed.
#
#   scripts/windows-ui-check.sh [--no-build] [--shots <dir>] [--only <sections>]
#
# --only runs some of the sections, comma-separated: main, sidebar, broadcast, nosuch, exit-on-end, mcp,
# special-keys, appearance, upload, mouse.
# The upload section needs a host the VM logs in to with its key and a POSIX sh: ZD_UPLOAD_HOST=user@host, and
# ZD_UPLOAD_PORT when it is not 22 (without them the section is skipped). It writes under /tmp there and removes it.
# Screenshots that need a look (the disconnected banner, the screen after a clear and a resize, an approval card)
# go to --shots (default: a new temporary folder). Buttons that take no focus (the approval cards, the MCP bar,
# the MCP settings) are pressed and dialogs filled in with UI Automation (KeyDriver invoke:, set:, select:); menus
# are opened and tabs dragged with mouse input that KeyDriver sends only over the app's own windows (rclick:,
# drag:). MCP requests come from PowerShell in the VM.
set -uo pipefail

cd "$(dirname "$0")/.."
vm=scripts/windows-vm.sh
build=1
shots=
only=
sections=main,sidebar,broadcast,nosuch,exit-on-end,mcp,special-keys,appearance,upload,mouse
while [ $# -gt 0 ]; do
    case "$1" in
        --no-build) build=0 ;;
        --shots) shots=${2:?a folder}; shift ;;
        --only) only=${2:?sections, comma-separated}; shift ;;
        *) sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//'; exit 2 ;;
    esac
    shift
done
for name in ${only//,/ }; do
    if [[ ",$sections," != *",$name,"* ]]; then echo "no section $name (sections: $sections)" >&2; exit 2; fi
done
# Whether the section runs.
want() { [ -z "$only" ] || [[ ",$only," == *",$1,"* ]]; }
if [ -f windows/vm.local.env ]; then
    # shellcheck disable=SC1091
    . windows/vm.local.env
fi
DIR=${ZD_WIN_DIR:-C:/dev/zdmcpterm}
RID=win-${ZD_WIN_ARCH:-arm64}
EXE="$DIR/windows/src/ZDMCPTerm.App/bin/Debug/net10.0-windows/$RID/zdmcpterm.exe"
# Keys and clicks go only to this build, never to an installed zdmcpterm that is also running.
export ZD_DRIVE_EXE=$EXE
RUNS=C:/dev/zdmcpterm-ui/check-$(date +%Y%m%d-%H%M%S)
shots=${shots:-$(mktemp -d)}
mkdir -p "$shots"
log=$(mktemp)
failures=0
checks=0
mark=0
run=
mcp_port=24611
reply=

ok() {
    echo "ok    $1"
    checks=$((checks + 1))
}
fail() {
    echo "FAIL  $1${2:+: $2}"
    failures=$((failures + 1))
    checks=$((checks + 1))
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

# On exit, also after a failed step that left a dialog or a menu up, ends what is left of the app.
cleanup() {
    rm -f "$log"
    local left
    left=$(app_tree)
    if [ -n "$left" ]; then vm_ps "Stop-Process -Id $left -Force -ErrorAction SilentlyContinue" > /dev/null; fi
}
trap cleanup EXIT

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
    ui_log=ui.log
    "$vm" launch "$EXE" --store "$run/workspace.json" --log "$run/$ui_log" --trace-ui "$@" < /dev/null > /dev/null
}

# The window log of the last launch (a restart in the same run folder writes another file).
fetch() { "$vm" ssh "type \"${run//\//\\}\\$ui_log\"" < /dev/null 2>/dev/null | tr -d '\r' > "$log" || true; }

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
# The trace's lines of a kind, without their prefix: the sidebar's ("query" Local* 1/2 [local-main spike*] | SSH 0/0 [],
# the marks of Sidebar.cs), the broadcast bar's ("Local" 2/3 [spike web -db] live=off, or hidden; BroadcastBar.cs) or
# the toolbar's special keys ([1 "mark" set enter granted] [2 empty] [3 set] waiting 0; SpecialKeysBar.cs).
traced() {
    case $1 in
        sidebar) grep -aE '\[ui\] sidebar "' | sed -E 's/.*\[ui\] sidebar //' ;;
        broadcast) grep -aE '\[ui\] broadcast ("|hidden)' | sed -E 's/.*\[ui\] broadcast //' ;;
        keys) grep -aE '\[ui\] special keys \[' | sed -E 's/.*\[ui\] special keys //' ;;
    esac
}
sidebar() { traced sidebar < "$log" | tail -n 1; }
broadcast() { traced broadcast < "$log" | tail -n 1; }
keys() { traced keys < "$log" | tail -n 1; }
# Runs the steps and checks the line of the kind they lead to (waiting up to 10 s for exactly that line).
traced_after() {
    local kind=$1 what=$2 expected=$3
    shift 3
    step
    drive "$@" || true
    local deadline=$((SECONDS + 10))
    while :; do
        fetch
        if new_lines | traced "$kind" | grep -qxF -- "$expected"; then break; fi
        if [ $SECONDS -ge $deadline ]; then break; fi
        sleep 1
    done
    expect "$what" "$(traced "$kind" < "$log" | tail -n 1)" "$expected"
}
sidebar_after() { traced_after sidebar "$@"; }
broadcast_after() { traced_after broadcast "$@"; }
keys_after() { traced_after keys "$@"; }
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

# A tools/call from PowerShell in the VM, as an MCP client makes it, with the run's token; prints isError=True|False
# and the text. Arguments are a PowerShell hashtable. Waits as long as the request does.
mcp_call() {
    vm_ps "
        [System.Net.ServicePointManager]::Expect100Continue = \$false
        \$auth = Get-Content -Raw '$run/mcp-auth.json' | ConvertFrom-Json
        \$body = @{ jsonrpc = '2.0'; id = 1; method = 'tools/call'; params = @{ name = '$1'; arguments = $2 } } | ConvertTo-Json -Depth 6 -Compress
        # Windows PowerShell reads a body without a charset as ISO-8859-1 and writes in the console's code page:
        # the body is read as UTF-8 here, and written as UTF-8.
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        try {
            \$w = Invoke-WebRequest -UseBasicParsing -Uri 'http://127.0.0.1:$mcp_port/mcp' -Method Post -ContentType 'application/json' -Headers @{ Authorization = 'Bearer ' + \$auth.token } -Body \$body -TimeoutSec 150
            \$r = [System.Text.Encoding]::UTF8.GetString(\$w.RawContentStream.ToArray()) | ConvertFrom-Json
            'isError=' + [bool]\$r.result.isError
            \$r.result.content[0].text
        } catch { 'failed: ' + \$_.Exception.Message }
    "
}

# Waits for the card of the next request and prints its id (the trace's 8 hex digits).
card_id() {
    if ! wait_for "\[ui\] approval $1" 20; then return 1; fi
    new_lines | grep -m1 -E "\[ui\] approval $1" | sed -E 's/.*\[ui\] approval (mcp|key) ([0-9a-f]{8}) .*/\2/'
}

shot() {
    "$vm" guest-screenshot "$shots/$1.png" < /dev/null > /dev/null 2>&1 && echo "shot  $shots/$1.png ($2)"
}

# ---- Which sessions a command reached, by the titles it set (sections broadcast, special-keys) ----
# The ids in a list replaced by the names a section gave them (S1, W1, … K2), sorted.
named() {
    local text=" $1 " name id
    for name in S1 W1 W2 D1 O1 K1 K2; do
        id=${!name:-}
        if [ -n "$id" ]; then text=${text// $id / $name }; fi
    done
    tr ' ' '\n' <<< "$text" | grep . | sort | tr '\n' ' ' | sed 's/ $//'
}
# Checks that the sessions that took the title since the step began are exactly the given ones (names). Waits for
# them, then 2 s more for any that should not have it.
titled() {
    local what=$1 title=$2 expected got
    expected=$(tr ' ' '\n' <<< "$3" | sort | tr '\n' ' ' | sed 's/ $//')
    local deadline=$((SECONDS + 15))
    while :; do
        fetch
        got=$(named "$(new_lines | sed -nE "s/.*\[ui\] title ([^:]+): $title\$/\1/p" | tr '\n' ' ')")
        if [ "$got" = "$expected" ] || [ $SECONDS -ge $deadline ]; then break; fi
        sleep 1
    done
    sleep 2
    fetch
    got=$(named "$(new_lines | sed -nE "s/.*\[ui\] title ([^:]+): $title\$/\1/p" | tr '\n' ' ')")
    expect "$what: $title reached" "$got" "$expected"
}
# Clicks a terminal's row and sets $typing to the session that then has the keys (its [ui] focus line).
row_focus() {
    typing=
    step
    drive "click:row-$1" wait:500 || return 1
    if ! wait_for '\[ui\] focus ' 10; then fail "row $1" "no session took the keys"; return 1; fi
    typing=$(new_lines | grep -aE '\[ui\] focus ' | tail -n 1 | sed -E 's/.*\[ui\] focus ([^ ]+).*/\1/')
}
# Types a command into the focused terminal and checks where its title went.
type_title() {
    local what=$1 title=$2 expected=$3
    step
    drive "text:title $title" key:Enter || return 1
    titled "$what" "$title" "$expected"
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

# ---- Tabs, splits and where keys go (section main) ----
if want main; then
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
drive "text:echo BEFORE-CLEAR" key:Enter wait:500 chord:Ctrl+Shift+K wait:800 "text:echo AFTER-CLEAR" key:Enter wait:500 size:1600x1000 wait:1500 || true
shot clear-pwsh "PowerShell after Ctrl+Shift+K, a command and a resize: BEFORE-CLEAR should be gone"
shortcut Ctrl+Alt+1
step
drive key:Escape "text:echo BEFORE-CLEAR" key:Enter wait:500 chord:Ctrl+Shift+K wait:800 "text:echo AFTER-CLEAR" key:Enter wait:500 size:1500x950 wait:1500 || true
shot clear-cmd "cmd after Ctrl+Shift+K, a command and a resize: cmd has no clear key, ^L shows in the line (47)"

# ---- The tab's menu and dragging a tab (mouse input over the app's own window) ----
# Wide enough again for the three tabs beside the sidebar: the driver presses only where an element is shown.
step
drive size:1650x1000 wait:800 || true
step
drive rclick:tab-2 invoke:tab-menu-rename set:rename-text=renamed-B invoke:rename-ok || true
if wait_for '\[ui\] tabbar .*2"renamed-B"' 10; then ok "tab menu: rename tab 2"; else fail "tab menu: rename" "$(new_lines | grep -a '\[ui\] tabbar' | tail -1)"; fi
step
drive 'drag:tab-3>tab-1' wait:1000 || true
# The press selects tab 3 first; the drop moves it and the tree is logged again.
wait_for '\[ui\] group=.* tabs=\[1\*' 10 || true
expect "drag tab 3 before tab 1" "$(shape)" "1*(E*) 2((v C/D*)) 3(B*)"
marker ps MKE3

# ---- The narrowest window: tabs that do not fit ----
# 1440x930 is the window's smallest size here (960x620 at 150 %). A new tab is brought into view; another tab picked
# brings that one into view; the wheel over the tabs scrolls them, and a title that changes does not scroll them back.
step
drive size:1440x930 wait:800 || true
shortcut Ctrl+Shift+T 4000
shortcut Ctrl+Shift+T 4000
shortcut Ctrl+Shift+T 4000
expect "narrow window: tabs" "$(tab_count)" 6
if drive click:tab-6; then ok "narrow window: the new tab 6 is in view"; fi
shortcut Ctrl+Alt+1
expect "narrow window: tab 1 (Ctrl+Alt+1)" "$(selected_tab)" 1
out=$("$vm" drive click:tab-6 < /dev/null 2>&1 | tr -d '\r')
if grep -qE 'tab-6 is (clipped or covered|not on screen)' <<< "$out"; then
    ok "narrow window: tab 6 out of view with tab 1 picked"
else
    fail "narrow window: tab 6 out of view with tab 1 picked" "$(grep -E 'STOPPED|error| done$' <<< "$out" | head -1)"
fi
step
drive wheel:tabbar-tabs=-20 wait:500 || true
marker ps MKN1
if drive click:tab-6; then ok "narrow window: the wheel and then a new title leave tab 6 in view"; fi
wait_for '\[ui\] group=.* tabs=\[.* 6\*' 10 || true
expect "narrow window: tab 6 clicked" "$(selected_tab)" 6

# ---- Closing the window ----
processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
if wait_for 'closed:' 10; then ok "Alt+F4: the window logged closed"; else fail "Alt+F4" "no closed line"; fi
sleep 2
left=$(alive "$processes")
expect "Alt+F4: processes left of $(tr ',' '\n' <<< "$processes" | wc -l | tr -d ' ')" "$left" 0
fi # main

# ---- The sidebar: the editors, the menus, dragging, the search (section sidebar) ----
# Its own workspace: Local (local-main, and spike with cmd), SSH. Mouse input only where an element is shown.
if want sidebar; then
launch sidebar --shell cmd.exe
wait_for '\[ui\] focus ' 20 || true
step
drive size:1650x1000 wait:800 || true
expect "sidebar: at start" "$(sidebar)" '"" Local* 1/2 [local-main spike*] | SSH 0/0 []'

# A new group from its shortcut; the presets are picked with UI Automation's toggle.
step
drive chord:Ctrl+Alt+Shift+G || true
if wait_for '\[ui\] group editor open' 10; then ok "new group (Ctrl+Alt+Shift+G): the editor opened"; else fail "Ctrl+Alt+Shift+G" "no editor"; fi
drive set:group-name=Servers toggle:group-icon-4=on toggle:group-color-3=on wait:300 || true
shot editor-group "the group editor: Servers, the fourth icon and the third color picked"
sidebar_after "new group: saved" '"" Local* 1/2 [local-main spike*] | SSH 0/0 [] | Servers 0/0 []' invoke:group-save
picked=$(vm_ps "(Get-Content -Raw '$run/workspace.json' | ConvertFrom-Json).groups | Where-Object name -eq 'Servers' | ForEach-Object { \$_.iconName + ' ' + \$_.accentColor }")
expect "new group: icon and color" "$picked" "terminal.fill #F59E0B"

# A click on the header selects the group and shows its buttons; + opens the terminal editor for it.
step
drive click:group-Servers wait:400 invoke:group-Servers-add || true
if wait_for '\[ui\] profile editor open' 10; then ok "group + button: the terminal editor opened"; else fail "group + button" "no editor"; fi
drive set:profile-name=web set:profile-shell=cmd.exe wait:300 || true
shot editor-profile "the terminal editor: web in Servers, cmd.exe"
sidebar_after "new terminal: saved and opened" '"" Local 1/2 [local-main spike] | SSH 0/0 [] | Servers* 1/1 [web*]' invoke:profile-save
marker cmd MKW1

# The row's menu: edit (the keys come back to the terminal after the editor), MCP access, move to a group.
step
drive rclick:row-web invoke:row-menu-edit || true
if wait_for '\[ui\] profile editor open' 10; then ok "row menu: edit"; else fail "row menu: edit" "no editor"; fi
sidebar_after "edit: renamed" '"" Local 1/2 [local-main spike] | SSH 0/0 [] | Servers* 1/1 [web-2*]' set:profile-name=web-2 invoke:profile-save
marker cmd MKW2
sidebar_after "row menu: MCP read-only" '"" Local 1/2 [local-main spike] | SSH 0/0 [] | Servers* 1/1 [web-2*!ro]' \
    rclick:row-web-2 expand:row-menu-mcp-access invoke:row-menu-mcp-readonly
sidebar_after "group menu: MCP always ask" '"" Local 1/2 [local-main spike] | SSH!ask 0/0 [] | Servers* 1/1 [web-2*!ro]' \
    rclick:group-SSH expand:group-menu-mcp-access invoke:group-menu-mcp-ask
# A terminal moved to another group takes its tab along; the selected group stays (as on macOS), now without tabs.
sidebar_after "row menu: move to Local" '"" Local 2/3 [local-main spike web-2!ro] | SSH!ask 0/0 [] | Servers* 0/0 []' \
    rclick:row-web-2 expand:row-menu-move-to invoke:row-menu-move-to-Local

# Dragging: a row onto the top half of another, a row onto a header, a header onto another.
sidebar_after "drag a row above another" '"" Local 2/3 [web-2!ro local-main spike] | SSH!ask 0/0 [] | Servers* 0/0 []' \
    'drag:row-web-2>row-local-main@0.25' wait:800
sidebar_after "drag a row onto a group" '"" Local 1/2 [web-2!ro local-main] | SSH!ask 0/0 [] | Servers* 1/1 [spike*]' \
    'drag:row-spike>group-Servers' wait:800
sidebar_after "drag a group above another" '"" Servers* 1/1 [spike*] | Local 1/2 [web-2!ro local-main] | SSH!ask 0/0 []' \
    'drag:group-Servers>group-Local' wait:800
shot sidebar "the sidebar: Servers, Local with web-2 read-only, SSH always ask"

# The chevron selects the group and folds it.
sidebar_after "collapse Local" '"" Servers 1/1 [spike] | Local*- 1/2 | SSH!ask 0/0 []' invoke:group-Local-toggle
sidebar_after "expand Local" '"" Servers 1/1 [spike] | Local* 1/2 [web-2*!ro local-main] | SSH!ask 0/0 []' invoke:group-Local-toggle

# The search box: typed text and a Hangul syllable filter the list and reach no terminal; the sidebar's shortcut
# works from the box and gives the keys back to the terminal.
sidebar_after "search: web" '"web" Local* 1/1 [web-2*!ro]' focus:sidebar-search text:web
sidebar_after "search: cleared" '"" Servers 1/1 [spike] | Local* 1/2 [web-2*!ro local-main] | SSH!ask 0/0 []' invoke:sidebar-search-clear
sidebar_after "search: Hangul" '"글" ' focus:sidebar-search hangul:on keys:rmf wait:300 hangul:off wait:300
step
drive chord:Ctrl+Alt+Shift+S wait:500 || true
if wait_for '\[ui\] sidebar hidden' 10; then ok "Ctrl+Alt+Shift+S from the search box: hidden"; else fail "Ctrl+Alt+Shift+S" "not hidden"; fi
step
drive chord:Ctrl+Alt+Shift+S wait:500 || true
if wait_for '\[ui\] sidebar shown' 10; then ok "Ctrl+Alt+Shift+S: shown again"; else fail "Ctrl+Alt+Shift+S" "not shown"; fi
sidebar_after "search: cleared again" '"" Servers 1/1 [spike] | Local* 1/2 [web-2*!ro local-main] | SSH!ask 0/0 []' invoke:sidebar-search-clear
marker cmd MKW3

# Deleting a group; closing a group's terminals, then the empty view's Open all.
sidebar_after "group menu: delete SSH" '"" Servers 1/1 [spike] | Local* 1/2 [web-2*!ro local-main]' rclick:group-SSH invoke:group-menu-delete
sidebar_after "group menu: close all" '"" Servers 1/1 [spike] | Local* 0/2 [web-2!ro local-main]' rclick:group-Local invoke:group-menu-close-all
step
drive invoke:empty-open-all || true
wait_for '\[ui\] sidebar ".* Local\* 2/2' 15 || true
if [[ $(sidebar) == *"Local* 2/2"* ]]; then ok "empty view: Open all"; else fail "empty view: Open all" "$(sidebar)"; fi
sidebar_after "row click: web-2 focused" '"" Servers 1/1 [spike] | Local* 2/2 [web-2*!ro local-main]' click:row-web-2 wait:500

# The new-terminal shortcut, cancelled; the group order shortcuts.
step
drive chord:Ctrl+Shift+N || true
if wait_for '\[ui\] profile editor open' 10; then ok "new terminal (Ctrl+Shift+N): the editor opened"; else fail "Ctrl+Shift+N" "no editor"; fi
drive invoke:profile-cancel || true
if wait_for '\[ui\] profile editor cancelled' 10; then ok "new terminal: cancelled"; else fail "new terminal: cancel" "no cancelled line"; fi
marker cmd MKW4
sidebar_after "move group up (Ctrl+Alt+Shift+Up)" '"" Local* 2/2 [web-2*!ro local-main] | Servers 1/1 [spike]' chord:Ctrl+Alt+Shift+Up wait:500
sidebar_after "move group down (Ctrl+Alt+Shift+Down)" '"" Servers 1/1 [spike] | Local* 2/2 [web-2*!ro local-main]' chord:Ctrl+Alt+Shift+Down wait:500
sidebar_after "drag a row below another" '"" Servers 1/1 [spike] | Local* 2/2 [local-main web-2*!ro]' \
    'drag:row-web-2>row-local-main@0.75' wait:800

# The tab bar's + opens the terminal editor for the shown group: an SSH terminal, left closed after saving.
step
drive invoke:tabbar-new-terminal || true
if wait_for '\[ui\] profile editor open' 10; then ok "tab bar +: the terminal editor opened"; else fail "tab bar +" "no editor"; fi
sidebar_after "new SSH terminal: saved, not opened" '"" Servers 1/1 [spike] | Local* 2/3 [local-main web-2*!ro db]' \
    select:profile-kind-ssh set:profile-name=db set:profile-ssh-host=db.example.test set:profile-ssh-user=ops \
    set:profile-ssh-port=2222 toggle:profile-open-after=off invoke:profile-save
saved=$(vm_ps "(Get-Content -Raw '$run/workspace.json' | ConvertFrom-Json).profiles | Where-Object uniqueName -eq 'db' | ForEach-Object { \$_.kind + ' ' + \$_.ssh.host + ' ' + \$_.ssh.port + ' ' + \$_.ssh.username }")
expect "new SSH terminal: kind, host, port, user" "$saved" "ssh db.example.test 2222 ops"

# A name in use is refused: the editor stays open until it is cancelled.
step
drive chord:Ctrl+Alt+Shift+G || true
wait_for '\[ui\] group editor open' 10 || fail "Ctrl+Alt+Shift+G" "no editor"
drive set:group-name=Local invoke:group-save wait:1500 || true
fetch
if new_lines | grep -q '\[ui\] group editor saved'; then fail "group name in use" "the editor saved"; else ok "group name in use: refused, the editor stays open"; fi
drive invoke:group-cancel || true
if wait_for '\[ui\] group editor cancelled' 10; then ok "group name in use: cancelled"; else fail "group name in use" "no cancelled line"; fi

# The group menu's Edit renames it; the row menu's Delete removes a terminal with an open tab.
sidebar_after "group menu: rename Servers" '"" Hosts 1/1 [spike] | Local* 2/3 [local-main web-2*!ro db]' \
    rclick:group-Servers invoke:group-menu-edit set:group-name=Hosts invoke:group-save
sidebar_after "row menu: delete spike" '"" Hosts 0/0 [] | Local* 2/3 [local-main web-2*!ro db]' rclick:row-spike invoke:row-menu-delete
marker cmd MKW5

processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
if wait_for 'closed:' 10; then ok "sidebar run: closed"; else fail "sidebar run: Alt+F4" "no closed line"; fi
sleep 2
expect "sidebar run: processes left" "$(alive "$processes")" 0
fi # sidebar

# ---- The group broadcast: the bar, a command, live keys (section broadcast) ----
# Its own workspace. Local: spike (S1), web in two panes (W1, W2), db (D1); SSH: other (O1); all cmd. Which
# sessions a command or live keys reached is judged by the sessions' titles (cmd: title X): exactly the ones
# expected take it. Keys that came twice would break the command, and that session would not take it. That a
# command sent with the button runs only once is the Core tests' to check (GroupBroadcastTests).
if want broadcast; then
launch broadcast --shell cmd.exe
wait_for '\[ui\] focus ' 20 || true
S1=$(focus)
step
drive size:1650x1000 wait:800 || true
broadcast_after "Ctrl+Alt+Shift+B: shown for the first group" '"Local" 1/1 [spike] live=off' chord:Ctrl+Alt+Shift+B
broadcast_after "toolbar button: hidden" 'hidden' invoke:toolbar-broadcast

# The terminals: web and db in Local, web split in two; other in SSH.
step
drive click:group-Local wait:400 invoke:group-Local-add || true
wait_for '\[ui\] profile editor open' 10 || true
sidebar_after "web: saved and opened" '"" Local* 2/3 [local-main spike web*] | SSH 0/0 []' \
    set:profile-name=web set:profile-shell=cmd.exe invoke:profile-save
wait_for '\[ui\] focus ' 10 || true
W1=$(focus)
shortcut Ctrl+Shift+D
W2=$(focus)
if [ -n "$W2" ] && [ "$W2" != "$W1" ]; then ok "web: a second session in a split"; else fail "web: split" "focus $W2"; fi
step
drive invoke:group-Local-add || true
wait_for '\[ui\] profile editor open' 10 || true
sidebar_after "db: saved and opened" '"" Local* 3/4 [local-main spike web db*] | SSH 0/0 []' \
    set:profile-name=db set:profile-shell=cmd.exe invoke:profile-save
wait_for '\[ui\] focus ' 10 || true
D1=$(focus)
step
drive click:group-SSH wait:400 invoke:group-SSH-add || true
wait_for '\[ui\] profile editor open' 10 || true
# A new terminal in a group named SSH starts as an SSH one (ProfileDraft); this one is local.
sidebar_after "other: saved and opened in SSH" '"" Local 3/4 [local-main spike web db] | SSH* 1/1 [other*]' \
    select:profile-kind-local set:profile-name=other set:profile-shell=cmd.exe invoke:profile-save
wait_for '\[ui\] focus ' 10 || true
O1=$(focus)
expect "sessions: five" "$(named "$S1 $W1 $W2 $D1 $O1")" "D1 O1 S1 W1 W2"

# The bar for Local from its menu; db left out with its chip.
broadcast_after "group menu: Broadcast… for Local" '"Local" 3/3 [spike web db] live=off' rclick:group-Local invoke:group-menu-broadcast
broadcast_after "chip: db left out" '"Local" 2/3 [spike web -db] live=off' invoke:broadcast-chip-db
shot broadcast-bar "the broadcast bar for Local: spike and web chosen, db left out"

# A command, with the button and with Enter: every session of the chosen terminals.
step
drive "set:broadcast-command=title MKBC1" invoke:broadcast-send || true
if wait_for '\[ui\] broadcast sent "title MKBC1" to 2' 10; then ok "send: to 2 terminals"; else fail "send" "no sent line"; fi
titled "send button" MKBC1 "S1 W1 W2"
step
drive focus:broadcast-command "text:title MKBC2" key:Enter || true
titled "Enter in the command box" MKBC2 "S1 W1 W2"

# Live keys: from a chosen terminal to the other chosen sessions, its own other pane too.
broadcast_after "live keys: on" '"Local" 2/3 [spike web -db] live=on' toggle:broadcast-live=on
row_focus web
if [ -n "$typing" ] && { [ "$typing" = "$W1" ] || [ "$typing" = "$W2" ]; }; then ok "live keys: typing in web ($(named "$typing"))"; else fail "row web" "focus ${typing:-none}"; fi
shot broadcast-live "live keys on: the banner above the terminals"
type_title "live keys from web" MKBL1 "S1 W1 W2"
# Text the IME made (Hangul, committed by the Hangul key) is mirrored as typed keys are.
step
drive "text:title MKBH" hangul:on keys:gks hangul:off key:Enter || true
titled "live Hangul from web" "MKBH한" "S1 W1 W2"
# From a terminal left out, or of another group: they stay there.
row_focus db
expect "live keys: typing in db" "$(named "$typing")" D1
type_title "live keys from db (left out)" MKBL2 "D1"
row_focus other
expect "live keys: typing in other" "$(named "$typing")" O1
type_title "live keys from other (SSH group)" MKBL3 "O1"

# The banner's stop ends live keys and leaves the bar; its close button hides it.
broadcast_after "banner: Stop" '"Local" 2/3 [spike web -db] live=off' invoke:broadcast-stop
row_focus spike
expect "after Stop: typing in spike" "$(named "$typing")" S1
type_title "after Stop" MKBL4 "S1"
broadcast_after "close button: hidden" 'hidden' invoke:broadcast-close

processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
if wait_for 'closed:' 10; then ok "broadcast run: closed"; else fail "broadcast run: Alt+F4" "no closed line"; fi
sleep 2
expect "broadcast run: processes left" "$(alive "$processes")" 0
fi # broadcast

# ---- A first terminal that cannot start (section nosuch) ----
if want nosuch; then
launch nosuch --shell nosuch.exe
if wait_for '\[ui\] alert: ' 20; then ok "nosuch.exe: $(new_lines | grep -m1 '\[ui\] alert: ' | sed 's/.*\[ui\] alert: //' | cut -c1-80)"; else fail "nosuch.exe" "no alert"; fi
processes=$(app_tree)
if [ -n "$processes" ]; then ok "nosuch.exe: the window is still up"; else fail "nosuch.exe" "the app is gone"; fi
[ -n "$processes" ] && vm_ps "Stop-Process -Id $processes -Force -ErrorAction SilentlyContinue" > /dev/null
fi # nosuch

# ---- --exit-on-end (section exit-on-end) ----
if want exit-on-end; then
launch exit-on-end --shell cmd.exe --startup exit --exit-on-end
if wait_for 'exit 0:' 20; then ok "--startup exit: exit 0"; else fail "--startup exit" "no exit 0 line"; fi
if wait_for 'closed:' 10; then ok "--exit-on-end: closed"; else fail "--exit-on-end" "no closed line"; fi
sleep 2
expect "--exit-on-end: app processes" "$(app_tree | tr ',' '\n' | grep -c . || true)" 0
fi # exit-on-end

# ---- MCP: the server, cards that wait for an answer, the log, closing with a client waiting (section mcp) ----
if want mcp; then
launch mcp --shell cmd.exe --mcp-port $mcp_port
if wait_for "\[ui\] mcp running $mcp_port" 20; then ok "mcp: running on $mcp_port (--mcp-port)"; else fail "mcp" "no running line"; fi
wait_for '\[ui\] focus ' 20 || true
M=$(focus)
reply=$(mktemp)

step
drive invoke:mcp-settings || true
if wait_for '\[ui\] mcp settings open' 10; then ok "mcp settings: open (MCP bar)"; else fail "mcp settings" "did not open"; fi
step
drive invoke:mcp-settings-stop || true
if wait_for '\[ui\] mcp stopped' 10; then ok "mcp settings: Stop"; else fail "mcp settings: Stop" "no stopped line"; fi
step
drive invoke:mcp-settings-start || true
if wait_for "\[ui\] mcp running $mcp_port" 10; then ok "mcp settings: Start"; else fail "mcp settings: Start" "no running line"; fi
step
drive invoke:mcp-settings-done || true
if wait_for '\[ui\] mcp settings closed' 10; then ok "mcp settings: Done"; else fail "mcp settings: Done" "still open"; fi

# A command Smart mode asks about, denied: the client gets the denial and nothing runs.
risky='rd /s /q C:\zdmcpterm-nonexistent-check & echo MCP-RAN-ONCE'
step
mcp_call run_command "@{ unique_name = 'spike'; command = '$risky'; timeout_seconds = 10 }" > "$reply" &
client=$!
if id=$(card_id "mcp [0-9a-f]{8} run_command spike"); then
    ok "run_command: card $id"
    if wait_for "\[ui\] status $M: awaitingapproval" 5; then ok "run_command: $M awaits approval"; else fail "run_command" "no awaitingapproval status"; fi
    drive "invoke:approval-$id-reject" || true
    wait_for "\[ui\] approval gone $id" 10 || fail "deny" "the card stayed"
else
    fail "run_command" "no card"
fi
wait $client
expect "deny: the client's answer" "$(head -1 "$reply")" "isError=True"
if grep -q 'USER_REJECTED' "$reply"; then ok "deny: $(sed -n 2p "$reply")"; else fail "deny" "$(tr '\n' ' ' < "$reply" | cut -c1-120)"; fi

# The same command, allowed once.
step
mcp_call run_command "@{ unique_name = 'spike'; command = '$risky'; timeout_seconds = 10 }" > "$reply" &
client=$!
if id=$(card_id "mcp [0-9a-f]{8} run_command spike"); then
    drive "invoke:approval-$id-once" || true
else
    fail "allow once" "no card"
fi
wait $client
expect "allow once: the client's answer" "$(head -1 "$reply")" "isError=False"
if grep -q 'MCP-RAN-ONCE' "$reply"; then ok "allow once: the command ran"; else fail "allow once" "$(tr '\n' ' ' < "$reply" | cut -c1-120)"; fi
if wait_for "\[ui\] status $M: running" 10; then ok "allow once: $M running again"; else fail "allow once" "no running status"; fi

# A pre-approval for 60 minutes; keys go to the terminal while the card is up.
step
mcp_call request_terminal_approval "@{ unique_name = 'spike'; reason = 'UI check' }" > "$reply" &
client=$!
if id=$(card_id "mcp [0-9a-f]{8} request_terminal_approval spike pre"); then
    sleep 1
    shot approval "the pre-approval card over the terminal"
    marker cmd MKM1
    expect "pre-approval card: focus" "$(focus)" "$M"
    drive "invoke:approval-$id-minutes-60" "invoke:approval-$id-duration" || true
else
    fail "pre-approval" "no card"
fi
wait $client
expect "allow for 60 minutes: the client's answer" "$(head -1 "$reply")" "isError=False"
if grep -qE '"granted_minutes" ?: ?60' "$reply"; then ok "allow for 60 minutes: granted 60"; else fail "allow for 60 minutes" "$(tr '\n' ' ' < "$reply" | cut -c1-160)"; fi

# The activity log, from the bar and with its shortcut.
step
drive invoke:mcp-activity || true
if wait_for '\[ui\] activity open' 10; then ok "activity log: open (MCP bar)"; else fail "activity log" "did not open"; fi
sleep 1
shot activity "the MCP activity log: a denial, two approvals"
drive invoke:mcp-activity-close || true
if wait_for '\[ui\] activity closed' 10; then ok "activity log: closed"; else fail "activity log" "did not close"; fi
shortcut Ctrl+Alt+Shift+M
if wait_for '\[ui\] activity open' 5; then ok "activity log: Ctrl+Alt+Shift+M"; else fail "Ctrl+Alt+Shift+M" "did not open"; fi
shortcut Ctrl+Alt+Shift+M
marker cmd MKM2

# The grant revoked in the settings, a request waits again, and the window closes: the client gets an answer.
step
shortcut 'Ctrl+Alt+Shift+Comma'
if wait_for '\[ui\] mcp settings open' 10; then ok "mcp settings: Ctrl+Alt+Shift+,"; else fail "Ctrl+Alt+Shift+," "did not open"; fi
drive invoke:mcp-settings-revoke invoke:mcp-settings-done || true
wait_for '\[ui\] mcp settings closed' 10 || fail "mcp settings" "still open"
step
mcp_call request_terminal_approval "@{ unique_name = 'spike' }" > "$reply" &
client=$!
if id=$(card_id "mcp [0-9a-f]{8} request_terminal_approval spike pre"); then ok "after revoke: a card again ($id)"; else fail "after revoke" "no card"; fi
processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
if wait_for 'closed:' 10; then ok "close with a request waiting: closed"; else fail "close with a request waiting" "no closed line"; fi
if answered=$(grep -aoE '\[ui\] mcp clients (answered in [0-9]+ ms|cut after 2 s)' <(new_lines) | tail -1) && [[ $answered == *answered* ]]; then
  ok "close with a request waiting: ${answered#\[ui\] }"
else
  fail "close with a request waiting" "the answers were not let out first (${answered:-no line})"
fi
wait $client
expect "close with a request waiting: the client's answer" "$(head -1 "$reply")" "isError=True"
expect "close with a request waiting: the reason" "$(sed -n 2p "$reply")" "USER_REJECTED: zdmcpterm이 종료되어 승인 요청이 취소되었습니다."
sleep 2
expect "close with a request waiting: processes left" "$(alive "$processes")" 0

# A call still running when the window closes (a reconnect that waits 20 s first): the window waits 2 s for it,
# then closes, and the client's connection is cut.
launch mcp-cut --shell cmd.exe --mcp-port $mcp_port
if wait_for "\[ui\] mcp running $mcp_port" 20; then ok "close with a call running: mcp running"; else fail "close with a call running" "no running line"; fi
wait_for '\[ui\] focus ' 20 || true
processes=$(app_tree)
mcp_call reconnect_terminal "@{ unique_name = 'spike'; force = \$true; initial_delay_seconds = 20 }" > "$reply" &
client=$!
sleep 3
step
drive chord:Alt+F4 wait:4000 || true
if wait_for 'closed:' 10; then ok "close with a call running: closed"; else fail "close with a call running" "no closed line"; fi
if cut=$(grep -aoE '\[ui\] mcp clients (answered in [0-9]+ ms|cut after 2 s)' <(new_lines) | tail -1) && [[ $cut == *cut* ]]; then
  ok "close with a call running: ${cut#\[ui\] }"
else
  fail "close with a call running" "expected a cut after 2 s (${cut:-no line})"
fi
wait $client
expect "close with a call running: the client's answer" "$(head -1 "$reply" | cut -d: -f1)" "failed"
sleep 2
expect "close with a call running: processes left" "$(alive "$processes")" 0
rm -f "$reply"
fi # mcp

# ---- The special keys: the toolbar, their window, the shortcuts and MCP (section special-keys) ----
# Its own workspace, with the MCP server. Local: spike, split in two (K1, K2), cmd. A key is judged by the title its
# value sets (title MKSK…) in exactly the sessions expected. The leak token is a value that never becomes a title: it is
# typed without Enter, read back through MCP (redacted there), and looked for in KeyDriver's log and every file of the
# run, beside a value that is there (MKSK1, in the window's log), so that finding nothing means something.
if want special-keys; then
launch special-keys --shell cmd.exe --mcp-port $mcp_port
if wait_for "\[ui\] mcp running $mcp_port" 20; then ok "special keys: mcp running"; else fail "special keys" "no running line"; fi
wait_for '\[ui\] focus ' 20 || true
K1=$(focus)
step
drive size:1650x1000 wait:800 || true
reply=$(mktemp)
leak=ZDLEAK7Q
expect "special keys: at start" "$(keys)" '[1 empty] [2 empty] [3 empty] waiting 0'

# An empty slot's shortcut opens the window on that slot; set there and saved.
step
drive chord:Ctrl+Alt+Shift+1 || true
if wait_for '\[ui\] special keys window open slot=1' 10; then ok "Ctrl+Alt+Shift+1, empty: the window on slot 1"; else fail "Ctrl+Alt+Shift+1" "no window"; fi
sleep 1
shot special-keys-window "the special keys window, slot 1 brought forward"
keys_after "window: slot 1 saved" '[1 "mark" set enter] [2 empty] [3 empty] waiting 0' \
    set:special-key-1-alias=mark "set:special-key-1-secret=title MKSK1" toggle:special-key-1-enter=on invoke:special-keys-save
if new_lines | grep -q '\[ui\] special keys window closed saved'; then ok "window: closed by Save"; else fail "window: Save" "no closed line"; fi

# The toolbar's button types into the focused session only; live broadcast keys do not take it to the other one.
shortcut Ctrl+Shift+D
K2=$(focus)
if [ -n "$K2" ] && [ "$K2" != "$K1" ]; then ok "split: a second session of spike"; else fail "split" "focus $K2"; fi
broadcast_after "live keys on for both sessions" '"Local" 1/1 [spike] live=on' chord:Ctrl+Alt+Shift+B toggle:broadcast-live=on
step
drive invoke:special-key-1 || true
if wait_for '\[ui\] special key 1 sent' 10; then ok "toolbar: key 1 sent"; else fail "toolbar: key 1" "no sent line"; fi
titled "toolbar key 1 with live keys on" MKSK1 "K2"
broadcast_after "broadcast bar closed" 'hidden' invoke:broadcast-close

# The window from its toolbar button; slot 2's shortcut types it; the keys go back to the terminal.
step
drive invoke:special-keys-settings || true
if wait_for '\[ui\] special keys window open slot=none' 10; then ok "settings button: the window"; else fail "settings button" "no window"; fi
keys_after "window: slot 2 saved" '[1 "mark" set enter] [2 set enter] [3 empty] waiting 0' \
    "set:special-key-2-secret=title MKSK2" toggle:special-key-2-enter=on invoke:special-keys-save
step
drive chord:Ctrl+Alt+Shift+2 || true
if wait_for '\[ui\] special key 2 sent' 10; then ok "Ctrl+Alt+Shift+2: sent"; else fail "Ctrl+Alt+Shift+2" "no sent line"; fi
titled "Ctrl+Alt+Shift+2" MKSK2 "K2"
marker cmd MKSK3

# MCP with no grant: a card; allowed once, typed into the session MCP named.
step
mcp_call send_special_key "@{ session_id = '$K2'; slot = 1 }" > "$reply" &
client=$!
if id=$(card_id "key [0-9a-f]{8} slot 1 "); then
    ok "send_special_key: card $id"
    expect "toolbar: one key request waiting" "$(keys)" '[1 "mark" set enter] [2 set enter] [3 empty] waiting 1'
    drive "invoke:approval-$id-once" || true
else
    fail "send_special_key" "no card"
fi
wait $client
expect "send_special_key once: the client's answer" "$(head -1 "$reply")" "isError=False"
titled "send_special_key once" MKSK1 "K2"

# A grant from the window: MCP types without asking.
step
drive invoke:special-keys-settings || true
wait_for '\[ui\] special keys window open slot=none' 10 || fail "window" "did not open"
keys_after "window: slot 1 granted for 10 minutes" '[1 "mark" set enter granted] [2 set enter] [3 empty] waiting 0' invoke:special-key-1-grant-10
step
drive invoke:special-keys-cancel || true
if wait_for '\[ui\] special keys window closed cancelled' 10; then ok "window: Cancel keeps the grant: $(keys)"; else fail "window: Cancel" "no closed line"; fi
marker cmd MKSK4
step
mcp_call send_special_key "@{ session_id = '$K2'; slot = 1 }" > "$reply" &
client=$!
if wait_for '\[ui\] approval key ' 4; then
    fail "granted" "a card came"
    drive "invoke:approval-$(new_lines | grep -m1 -aE '\[ui\] approval key' | sed -E 's/.*approval key ([0-9a-f]{8}).*/\1/')-reject" || true
else
    ok "granted: no card"
fi
wait $client
expect "granted: the client's answer" "$(head -1 "$reply")" "isError=False"
titled "send_special_key granted" MKSK1 "K2"

# Revoked from the slot's menu: MCP asks again, and is denied.
keys_after "menu: grant revoked" '[1 "mark" set enter] [2 set enter] [3 empty] waiting 0' rclick:special-key-1 invoke:special-key-menu-revoke
step
mcp_call send_special_key "@{ session_id = '$K2'; slot = 1 }" > "$reply" &
client=$!
if id=$(card_id "key [0-9a-f]{8} slot 1 "); then
    ok "after revoke: a card again ($id)"
    drive "invoke:approval-$id-reject" || true
else
    fail "after revoke" "no card"
fi
wait $client
expect "after revoke: the client's answer" "$(head -1 "$reply")" "isError=True"
if grep -q 'USER_REJECTED' "$reply"; then ok "after revoke: denied"; else fail "after revoke" "$(tr '\n' ' ' < "$reply" | cut -c1-120)"; fi

# A grant from a card: the toolbar shows it with the window closed.
step
mcp_call request_special_key_approval "@{ unique_name = 'spike'; slot = 2; reason = 'UI check' }" > "$reply" &
client=$!
if id=$(card_id "key [0-9a-f]{8} slot 2"); then
    drive "invoke:approval-$id-minutes-30" "invoke:approval-$id-duration" || true
else
    fail "request_special_key_approval" "no card"
fi
wait $client
expect "card: 30 minutes, the client's answer" "$(head -1 "$reply")" "isError=False"
keys_after "card: the toolbar shows the grant" '[1 "mark" set enter] [2 set enter granted] [3 empty] waiting 0' wait:100
shot special-keys-toolbar "the toolbar: K1 mark and K2 set, K2 granted"

# Opened and saved untouched, slot 1 shown: the keys and the grant stay, and slot 1 still types its value.
step
drive chord:Ctrl+Alt+Shift+K || true
if wait_for '\[ui\] special keys window open slot=none' 10; then ok "Ctrl+Alt+Shift+K: the window"; else fail "Ctrl+Alt+Shift+K" "no window"; fi
drive invoke:special-key-1-reveal || true
sleep 1
shot special-keys-shown "slot 1 shown (its test value) in the window"
step
drive invoke:special-keys-save || true
wait_for '\[ui\] special keys window closed saved' 10 || fail "window: Save" "no closed line"
expect "saved untouched" "$(keys)" '[1 "mark" set enter] [2 set enter granted] [3 empty] waiting 0'
marker cmd MKSK5
step
drive chord:Ctrl+Alt+Shift+1 || true
titled "Ctrl+Alt+Shift+1 after saving shown" MKSK1 "K2"

# The leak token, typed without Enter by the window's Send now.
step
drive invoke:special-keys-settings || true
wait_for '\[ui\] special keys window open slot=none' 10 || fail "window" "did not open"
step
driven=$("$vm" drive "set:special-key-3-secret=$leak" invoke:special-key-3-send < /dev/null 2>&1 | tr -d '\r')
if grep -q 'step set:special-key-3-secret=' <<< "$driven" && ! grep -q "$leak" <<< "$driven"; then
    ok "KeyDriver's log: the set step, not its value"
else
    fail "KeyDriver's log" "$(grep -c "$leak" <<< "$driven") lines with the value"
fi
if wait_for '\[ui\] special key 3 sent' 10; then ok "Send now: key 3 sent"; else fail "Send now" "no sent line"; fi
drive invoke:special-keys-cancel || true
wait_for '\[ui\] special keys window closed cancelled' 10 || fail "window: Cancel" "no closed line"
expect "Send now saved slot 3" "$(keys)" '[1 "mark" set enter] [2 set enter granted] [3 set] waiting 0'
mcp_call read_terminal_screen "@{ session_id = '$K2'; lines = 5 }" > "$reply"
if grep -qF '[REDACTED_SPECIAL_KEY_#3]' "$reply" && ! grep -q "$leak" "$reply"; then
    ok "read_terminal_screen: the key on the screen, redacted"
else
    fail "read_terminal_screen" "$(tr '\n' ' ' < "$reply" | cut -c1-160)"
fi
step
drive key:Escape || true
marker cmd MKSK6

keys_after "menu: slot 2 cleared" '[1 "mark" set enter] [2 empty] [3 set] waiting 0' rclick:special-key-2 invoke:special-key-menu-clear

# Send now with the focused session ended: the alert comes over the window.
step
drive "text:exit" key:Enter || true
if wait_for "\[ui\] status $K2: disconnected" 10; then ok "exit: $K2 disconnected"; else fail "exit" "no disconnected status"; fi
step
drive invoke:special-keys-settings || true
wait_for '\[ui\] special keys window open slot=none' 10 || fail "window" "did not open"
drive invoke:special-key-1-send || true
if wait_for '\[ui\] alert: ' 10; then ok "Send now, session ended: $(new_lines | grep -m1 -aE '\[ui\] alert: ' | sed -E 's/.*\[ui\] //')"; else fail "Send now, session ended" "no alert"; fi
sleep 1
shot special-keys-alert "the alert over the special keys window"
drive invoke:2 || true
if wait_for '\[ui\] alert closed' 10; then ok "alert: closed"; else fail "alert" "still up"; fi

# The toolbar at its fullest in the narrowest window with the sidebar at its widest: three aliases of 8 wide
# letters, a grant and a key request waiting. The row is then short of room, so the buttons show K1…K3 in place of
# the aliases (51), and slot 3's button and the settings button are still pressed where shown.
keys_after "window: three long aliases, slot 1 granted" '[1 "MMMMMMMM" set enter granted] [2 "WWWWWWWW" set] [3 "MWMWMWMW" set] waiting 0' \
    set:special-key-1-alias=MMMMMMMM set:special-key-2-alias=WWWWWWWW "set:special-key-2-secret=title MKSK7" \
    set:special-key-3-alias=MWMWMWMW invoke:special-key-1-grant-10 invoke:special-keys-save
step
mcp_call request_special_key_approval "@{ unique_name = 'spike'; slot = 3; reason = 'UI check' }" > "$reply" &
client=$!
if id=$(card_id "key [0-9a-f]{8} slot 3"); then
    expect "narrow toolbar: a key request waiting" "$(keys)" '[1 "MMMMMMMM" set enter granted] [2 "WWWWWWWW" set] [3 "MWMWMWMW" set] waiting 1'
    expect "toolbar at 1650x1000: the aliases shown (compact lines)" "$(grep -ac '\[ui\] special keys compact on' "$log")" 0
    step
    drive size:1440x930 wait:800 'drag:sidebar-splitter>toolbar-broadcast' wait:800 || true
    if wait_for '\[ui\] special keys compact on' 10; then ok "narrow toolbar: K1…K3 in place of the aliases"; else fail "narrow toolbar" "no compact line"; fi
    sleep 1
    shot special-keys-narrow "the toolbar in the narrowest window, the sidebar at its widest: three long aliases, a grant, one request waiting"
    step
    if drive rclick:special-key-3 invoke:special-key-menu-edit; then
        if wait_for '\[ui\] special keys window open slot=3' 10; then ok "narrow toolbar: slot 3's menu, Edit…"; else fail "narrow toolbar: slot 3's Edit…" "no window"; fi
        drive invoke:special-keys-cancel || true
        wait_for '\[ui\] special keys window closed cancelled' 10 || fail "window: Cancel" "no closed line"
    fi
    step
    if drive click:special-keys-settings; then
        if wait_for '\[ui\] special keys window open slot=none' 10; then ok "narrow toolbar: the settings button"; else fail "narrow toolbar: the settings button" "no window"; fi
        drive invoke:special-keys-cancel || true
        wait_for '\[ui\] special keys window closed cancelled' 10 || fail "window: Cancel" "no closed line"
    fi
    drive "invoke:approval-$id-reject" || true
else
    fail "request_special_key_approval, slot 3" "no card"
fi
wait $client
expect "narrow toolbar: the request denied" "$(head -1 "$reply")" "isError=True"

# Clear all, and Save.
step
drive invoke:special-keys-settings || true
wait_for '\[ui\] special keys window open slot=none' 10 || fail "window" "did not open"
keys_after "window: Clear all" '[1 empty] [2 empty] [3 empty] waiting 0' invoke:special-keys-clear-all
step
drive invoke:special-keys-save || true
wait_for '\[ui\] special keys window closed saved' 10 || fail "window: Save" "no closed line"

processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
if wait_for 'closed:' 10; then ok "special keys run: closed"; else fail "special keys run: Alt+F4" "no closed line"; fi
sleep 2
expect "special keys run: processes left" "$(alive "$processes")" 0
# No file of the run has the leak token; the same search finds a value that is there.
found=$(vm_ps "@(Get-ChildItem '$run' -Recurse -File | Select-String -SimpleMatch '$leak' -List).Count")
present=$(vm_ps "@(Get-ChildItem '$run' -Recurse -File | Select-String -SimpleMatch 'MKSK1' -List).Count")
if [ "$found" = 0 ] && [ "${present:-0}" -ge 1 ]; then
    ok "files of the run: no value typed without Enter ($present with MKSK1)"
else
    fail "files of the run" "$found with the leak token, $present with MKSK1"
fi
rm -f "$reply"
fi # special-keys

# ---- The look: the appearance window, the font size shortcuts, a theme kept over a restart (section appearance) ----
# Its own workspace. A theme is judged by what the shown view drew (appearance drawn <session>:<hex>), the font by the
# size the window traced (the stored family of a new workspace is macOS's "SF Mono", which FontSet replaces), and the
# store by its file.
if want appearance; then
appearance_line() { grep -aE '\[ui\] appearance theme ' "$log" | tail -n 1 | sed -E 's/.*\[ui\] appearance theme //'; }
drawn() { grep -aE '\[ui\] appearance drawn ' "$log" | tail -n 1 | sed -E 's/.*\[ui\] appearance drawn //; s/[0-9a-f]+://g'; }
launch appearance --shell cmd.exe
if wait_for '\[ui\] appearance drawn ' 25; then ok "appearance: drawn at start"; else fail "appearance" "no drawn line at start"; fi
expect "appearance: at start" "$(appearance_line)" '"Catppuccin Mocha" background 1e1e2e font SF Mono 13'
expect "appearance: drawn at start" "$(drawn)" 1e1e2e

step
drive chord:Ctrl+Alt+Shift+T || true
if wait_for '\[ui\] appearance window open' 10; then ok "Ctrl+Alt+Shift+T: the appearance window"; else fail "Ctrl+Alt+Shift+T" "no window"; fi
sleep 1
step
drive "set:appearance-search=dracula" wait:500 invoke:appearance-theme-0 wait:600 || true
if wait_for '\[ui\] appearance drawn ' 10; then
    expect "appearance: Dracula picked" "$(appearance_line)" '"Dracula" background 282a36 font SF Mono 13'
    expect "appearance: Dracula drawn" "$(drawn)" 282a36
else
    fail "appearance: Dracula" "no drawn line"
fi
shot appearance-window "the appearance window, Dracula picked"
step
drive invoke:appearance-done || true
wait_for '\[ui\] appearance window closed' 10 || fail "appearance window: Done" "no closed line"
stored=$(vm_ps "(Get-Content -Raw '$run/workspace.json' | ConvertFrom-Json).appearance.themeName")
expect "appearance: the store" "$stored" Dracula

# The font size shortcuts: one bigger, one smaller twice, back to 13.
for chord in "Ctrl+Shift+plus:14" "Ctrl+Shift+minus:13" "Ctrl+Shift+minus:12" "Ctrl+Alt+Shift+0:13"; do
    step
    drive "chord:${chord%:*}" || true
    if wait_for "\[ui\] appearance theme .* font SF Mono ${chord##*:}\$" 10; then ok "${chord%:*}: font ${chord##*:}"; else fail "${chord%:*}" "$(appearance_line), expected font ${chord##*:}"; fi
done
marker cmd MKAP1

processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
if wait_for 'closed:' 10; then ok "appearance run: closed"; else fail "appearance run: Alt+F4" "no closed line"; fi
sleep 2
expect "appearance run: processes left" "$(alive "$processes")" 0

# The same store again: the theme is there at start.
rm -f "$log"; log=$(mktemp)
ui_log=ui2.log
"$vm" launch "$EXE" --store "$run/workspace.json" --log "$run/$ui_log" --trace-ui --shell cmd.exe < /dev/null > /dev/null
mark=0
if wait_for '\[ui\] appearance drawn ' 25; then expect "appearance: after a restart" "$(drawn)" 282a36; else fail "appearance: restart" "no drawn line"; fi
processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
wait_for 'closed:' 10 || fail "appearance restart: Alt+F4" "no closed line"
sleep 2
expect "appearance restart: processes left" "$(alive "$processes")" 0
fi # appearance

# ---- Files dropped on terminals, uploaded to an SSH terminal's host (section upload) ----
if want upload && [ -z "${ZD_UPLOAD_HOST:-}" ]; then
    echo "skip  upload: set ZD_UPLOAD_HOST=user@host (and ZD_UPLOAD_PORT) to run it"
elif want upload; then
up_user=${ZD_UPLOAD_HOST%@*}
up_host=${ZD_UPLOAD_HOST#*@}
up_port=${ZD_UPLOAD_PORT:-22}
launch upload --shell cmd.exe --mcp-port $mcp_port
wait_for '\[ui\] focus ' 20 || true
L=$(focus)
reply=$(mktemp)
win_run=${run//\//\\}
file1="$win_run\\files\\a b 한글.txt"
folder="$win_run\\files\\dir x"
vm_ps "
    New-Item -ItemType Directory -Force '$folder' | Out-Null
    [System.IO.File]::WriteAllText('$file1', 'hello')
    [System.IO.File]::WriteAllText('$folder\\in.txt', '1')
" > /dev/null
# The last lines of a session's screen in one line (a long path wraps onto the next row).
screen() {
    mcp_call read_terminal_screen "@{ session_id = '$1'; lines = ${2:-6} }" > "$reply"
    # The reply's text is JSON: the screen's quotes and backslashes are escaped there. Its lines are joined, as a
    # long path wraps.
    tail -n +2 "$reply" | python3 -c 'import json, sys; print(json.load(sys.stdin).get("screen", "").replace("\n", ""))' 2> /dev/null
}

# A local terminal (cmd): the paths are typed, quoted for cmd.
step
drive "dropfiles:terminal-$L=$file1|$folder" || true
if wait_for "\[ui\] files dropped on $L kind=local count=2" 10; then ok "local drop: taken by $L"; else fail "local drop" "no dropped line"; fi
sleep 1
text=$(screen "$L" 3)
if grep -qF "\"$file1\" \"$folder\"" <<< "$text"; then ok "local drop: both paths typed, quoted for cmd"; else fail "local drop: typed text" "$(cut -c1-300 <<< "$text")"; fi
drive key:Escape || true

# An SSH terminal to the host; its shell reports a folder (OSC 7), which the dialog starts in.
step
drive invoke:tabbar-new-terminal || true
wait_for '\[ui\] profile editor open' 10 || fail "upload: new terminal" "no editor"
step
drive select:profile-kind-ssh set:profile-name=up set:profile-ssh-host=$up_host set:profile-ssh-user=$up_user \
    set:profile-ssh-port=$up_port invoke:profile-save || true
S=$L
for _ in $(seq 20); do
    fetch
    S=$(focus)
    if [ -n "$S" ] && [ "$S" != "$L" ]; then break; fi
    sleep 1
done
if wait_for "\[ui\] status $S: running" 25; then ok "upload: SSH terminal $S connected"; else fail "upload: SSH terminal" "$S not running"; fi
remote_dir=/tmp/zdmcpterm-ui-$(date +%s)
sleep 2
drive "text:printf '\\033]7;file://remote$remote_dir\\007'" key:Enter wait:800 || true

step
drive "dropfiles:terminal-$S=$file1|$folder" || true
if wait_for '\[ui\] drop menu open' 10; then ok "SSH drop: the menu opened"; else fail "SSH drop" "no menu"; fi
step
drive invoke:drop-menu-upload || true
if wait_for "\[ui\] upload window open files=2 directory=$remote_dir current=$remote_dir" 10; then
    ok "upload window: starts in the shell's folder $remote_dir"
else
    fail "upload window" "$(new_lines | grep -m1 'upload window open' || echo 'did not open')"
fi
step
drive select:upload-after-pasteInTerminal invoke:upload-start || true
expected_paths="$remote_dir/a\\ b\\ 한글.txt $remote_dir/dir\\ x"
if wait_for '\[ui\] upload (done|failed)' 40 && new_lines | grep -qF "upload done after=pasteInTerminal paths=$expected_paths"; then
    ok "upload: done, remote paths $expected_paths"
else
    fail "upload" "$(new_lines | grep -m1 -E 'upload (done|failed)' || echo 'no result')"
fi
if wait_for '\[ui\] upload window closed uploaded' 10; then ok "upload window: closed after the upload"; else fail "upload window" "still open"; fi
# The typed line is run as printf's arguments: the host's shell splits it into the two paths. (Its line editor
# may show non-ASCII as escapes when the session has no UTF-8 locale; printf's output does not depend on that.)
sleep 1
drive chord:Ctrl+A "text:printf '[%s]\\n' " key:Enter wait:800 || true
text=$(screen "$S" 4)
if grep -qF "[$remote_dir/a b 한글.txt][$remote_dir/dir x]" <<< "$text"; then
    ok "upload: the remote paths typed in $S, two arguments for its shell"
else
    fail "upload: typed paths" "$(cut -c1-300 <<< "$text")"
fi
remote=$(vm_ps "ssh -o BatchMode=yes -p $up_port $ZD_UPLOAD_HOST \"cat '$remote_dir/a b 한글.txt' '$remote_dir/dir x/in.txt'\"")
expect "upload: the files on the host" "$remote" "hello1"

# Again: a name in use is not overwritten; the folder stays the last one used, and Cancel closes.
step
drive "dropfiles:terminal-$S=$file1" || true
wait_for '\[ui\] drop menu open' 10 || fail "second drop" "no menu"
step
drive invoke:drop-menu-upload || true
wait_for '\[ui\] upload window open files=1' 10 || fail "second upload window" "did not open"
step
drive select:upload-after-copyToClipboard invoke:upload-start || true
if wait_for '\[ui\] upload (done|failed)' 40 && new_lines | grep -qF "upload done after=copyToClipboard paths=$remote_dir/a\\ b\\ 한글-1.txt"; then
    ok "upload again: a new name, a b 한글-1.txt"
else
    fail "upload again" "$(new_lines | grep -m1 -E 'upload (done|failed)' || echo 'no result')"
fi
step
drive "dropfiles:terminal-$S=$file1" || true
wait_for '\[ui\] drop menu open' 10 || fail "third drop" "no menu"
step
drive invoke:drop-menu-upload || true
wait_for '\[ui\] upload window open' 10 || fail "third upload window" "did not open"
step
drive invoke:upload-cancel || true
if wait_for '\[ui\] upload window closed cancelled' 10; then ok "upload window: Cancel"; else fail "upload window: Cancel" "no cancelled line"; fi

# The local path, typed for the host's shell.
step
drive "dropfiles:terminal-$S=$file1" || true
wait_for '\[ui\] drop menu open' 10 || fail "fourth drop" "no menu"
step
drive invoke:drop-menu-paste-local || true
if wait_for '\[ui\] drop menu: paste local paths' 10; then ok "SSH drop: paste the local path"; else fail "SSH drop: paste the local path" "no line"; fi
sleep 1
drive chord:Ctrl+A "text:printf '[%s]\\n' " key:Enter wait:800 || true
text=$(screen "$S" 4)
if grep -qF "[$file1]" <<< "$text"; then ok "SSH drop: the local path typed, quoted for sh"; else fail "SSH drop: local path" "$(cut -c1-300 <<< "$text")"; fi
vm_ps "ssh -o BatchMode=yes -p $up_port $ZD_UPLOAD_HOST \"rm -rf '$remote_dir'\"" > /dev/null

processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
if wait_for 'closed:' 10; then ok "upload run: closed"; else fail "upload run: Alt+F4" "no closed line"; fi
sleep 2
expect "upload run: processes left" "$(alive "$processes")" 0
fi # upload

# ---- Mouse reports to a program that tracks the mouse, through ConPTY (section mouse) ----
if want mouse; then
launch mouse --shell cmd.exe --trace
wait_for '\[ui\] focus ' 20 || true
L=$(focus)
win_run=${run//\//\\}
# A console program that asks for SGR mouse reports (as Claude Code's fullscreen renderer does) and reads its
# input as VT sequences, writing what it gets to a file until it reads a q.
vm_ps "
    New-Item -ItemType Directory -Force '$win_run' | Out-Null
    Set-Content -Encoding ASCII '$win_run\\mouse.ps1' @'
param([string]\$Out)
Add-Type -Namespace Zd -Name Con -MemberDefinition @\"
[DllImport(\"kernel32.dll\")] public static extern IntPtr GetStdHandle(int n);
[DllImport(\"kernel32.dll\")] public static extern bool GetConsoleMode(IntPtr h, out uint m);
[DllImport(\"kernel32.dll\")] public static extern bool SetConsoleMode(IntPtr h, uint m);
[DllImport(\"kernel32.dll\")] public static extern bool ReadFile(IntPtr h, byte[] b, uint n, out uint r, IntPtr o);
\"@
\$in = [Zd.Con]::GetStdHandle(-10)
\$mode = 0; [void][Zd.Con]::GetConsoleMode(\$in, [ref]\$mode)
[void][Zd.Con]::SetConsoleMode(\$in, 0x200)
\$e = [char]27
[Console]::Out.Write(\"\$e[?1000h\$e[?1006hMOUSE READY\")
\$got = New-Object System.Collections.Generic.List[byte]
\$buf = New-Object byte[] 256
while (-not \$got.Contains([byte]113)) {
    \$n = 0
    if (-not [Zd.Con]::ReadFile(\$in, \$buf, 256, [ref]\$n, [IntPtr]::Zero)) { break }
    for (\$i = 0; \$i -lt \$n; \$i++) { \$got.Add(\$buf[\$i]) }
}
[Console]::Out.Write(\"\$e[?1006l\$e[?1000l\")
[void][Zd.Con]::SetConsoleMode(\$in, \$mode)
[System.IO.File]::WriteAllText(\$Out, ([System.Text.Encoding]::ASCII.GetString(\$got.ToArray()) -replace [char]27, '\\e'))
'@
" > /dev/null
step
drive "text:powershell -NoProfile -ExecutionPolicy Bypass -File $win_run\\mouse.ps1 $win_run\\mouse.txt" key:Enter || true
wait_for '\[ui\] title ' 15 || true
sleep 4
step
drive "click:terminal-$L" wait:300 "wheel:terminal-$L=-1" wait:300 text:q || true
sleep 2
got=$(vm_ps "Get-Content -Raw '$win_run\\mouse.txt' -ErrorAction SilentlyContinue")
fetch
if grep -qE '\\e\[<0;[0-9]+;[0-9]+M\\e\[<0;[0-9]+;[0-9]+m' <<< "$got"; then
    ok "mouse: a click reached the program as SGR press and release ($(grep -oE '\\e\[<0;[0-9]+;[0-9]+M' <<< "$got" | head -1))"
else
    fail "mouse: click" "program got '$(cut -c1-200 <<< "$got")'; view: $(grep -m2 -E 'mouse (Press|Release)' "$log" | sed 's/.*mouse/mouse/' | tr '\n' ' ')"
fi
if grep -qE '\\e\[<65;[0-9]+;[0-9]+M' <<< "$got"; then ok "mouse: the wheel towards the user reached it as button 65"; else fail "mouse: wheel" "program got '$(cut -c1-200 <<< "$got")'"; fi

processes=$(app_tree)
step
drive chord:Alt+F4 wait:2500 || true
if wait_for 'closed:' 10; then ok "mouse run: closed"; else fail "mouse run: Alt+F4" "no closed line"; fi
sleep 2
expect "mouse run: processes left" "$(alive "$processes")" 0
fi # mouse

if [ "$checks" = 0 ]; then fail "the run" "no check ran"; fi
echo "==> $failures failed"
[ "$failures" = 0 ]
