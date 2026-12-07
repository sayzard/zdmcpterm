#!/usr/bin/env bash
# Checks the Windows app's window in the VM: keys typed by tools/KeyDriver, judged by the window's --trace-ui log
# (docs/WINDOWS_PORT.ko.md, UI slices). Each run gets its own folder under C:/dev/zdmcpterm-ui with its own
# workspace file, so the real workspace is never touched. Prints one line per check; exits 1 if any failed.
#
#   scripts/windows-ui-check.sh [--no-build] [--shots <dir>]
#
# Screenshots that need a look (the disconnected banner, the screen after a clear and a resize, an approval card)
# go to --shots (default: a new temporary folder). Buttons that take no focus (the approval cards, the MCP bar,
# the MCP settings) are pressed with UI Automation (KeyDriver invoke:); MCP requests come from PowerShell in the VM.
# What only a mouse does stays a manual check.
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

# ---- MCP: the server, cards that wait for an answer, the log, closing with a client waiting ----
mcp_port=24611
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

echo "==> $failures failed"
[ "$failures" = 0 ]
