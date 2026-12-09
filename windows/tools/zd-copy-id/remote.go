package main

import (
	"encoding/base64"
	"fmt"
	"strings"
	"unicode/utf16"
)

// The remote side gets one command line and the install script on stdin, so one login (one password
// prompt) installs the key whatever the remote system is:
//
//	powershell -NoProfile -NonInteractive -EncodedCommand <ps> || sh
//
// On Windows (cmd.exe, the default shell of Windows OpenSSH, or PowerShell 7) powershell runs the
// encoded script, which reads the stdin script only to take the key from its KEY= line. On Unix there
// is no powershell, so the login shell (sh, bash, zsh, fish, csh) runs sh, which runs the stdin script.
// The command line has no quotes or redirections, so every one of those shells reads it the same way.
//
// Both scripts end with one marker line, "ZDCOPYID added|exists <file>", or "ZDCOPYID error <text>".

const marker = "ZDCOPYID"

// shQuote quotes s for a POSIX shell.
func shQuote(s string) string {
	return "'" + strings.ReplaceAll(s, "'", `'\''`) + "'"
}

// posixScript appends key to ~/.ssh/authorized_keys unless its key blob is already there, as
// ssh-copy-id does: ~/.ssh 700, authorized_keys 600, a newline first if the file lacks a last one, and
// the SELinux label restored where there is restorecon.
func posixScript(key, blob string) string {
	return "KEY=" + shQuote(key) + "\n" +
		"BLOB=" + shQuote(blob) + "\n" +
		`umask 077
d="$HOME/.ssh"; f="$d/authorized_keys"
mkdir -p "$d" || { echo "` + marker + ` error cannot create $d"; exit 1; }
if [ -f "$f" ] && grep -qF -- "$BLOB" "$f"; then echo "` + marker + ` exists $f"; exit 0; fi
if [ -s "$f" ] && [ -n "$(tail -c 1 "$f")" ]; then echo >> "$f"; fi
printf '%s\n' "$KEY" >> "$f" || { echo "` + marker + ` error cannot write $f"; exit 1; }
chmod 700 "$d"; chmod 600 "$f"
if command -v restorecon >/dev/null 2>&1; then restorecon -F "$d" "$f" >/dev/null 2>&1; fi
echo "` + marker + ` added $f"
`
}

// windowsScript is the PowerShell side (Windows PowerShell 5.1 and later). A member of Administrators
// gets the key in %ProgramData%\ssh\administrators_authorized_keys when sshd_config has the default
// "Match Group administrators" block, as Windows OpenSSH reads only that file for them; the file then
// gets the access list sshd requires (Administrators and SYSTEM only), by SID so that it works in every
// Windows language. Anyone else gets %USERPROFILE%\.ssh\authorized_keys.
//
// Run anywhere else (PowerShell installed as powershell on Unix), it hands the stdin script to sh.
const windowsScript = `$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$s = (New-Object IO.StreamReader([Console]::OpenStandardInput(), (New-Object Text.UTF8Encoding $false))).ReadToEnd()
if ($env:OS -ne 'Windows_NT') { $s | sh; exit $LASTEXITCODE }
try {
  $m = [regex]::Match($s, "(?m)^KEY='(.*)'\r?$")
  if (-not $m.Success) { throw 'no key in the input' }
  $k = $m.Groups[1].Value.Replace("'\''", "'")
  $blob = $k.Split(' ')[1]
  $admin = @([Security.Principal.WindowsIdentity]::GetCurrent().Groups | ForEach-Object { $_.Value }) -contains 'S-1-5-32-544'
  $cfg = Join-Path $env:ProgramData 'ssh\sshd_config'
  $useAdmin = $admin -and (Test-Path $cfg) -and (Select-String -Path $cfg -Pattern '^\s*Match\s+Group\s+administrators\b' -Quiet)
  if ($useAdmin) {
    $f = Join-Path $env:ProgramData 'ssh\administrators_authorized_keys'
  } else {
    $d = Join-Path $env:USERPROFILE '.ssh'
    if (-not (Test-Path $d)) { New-Item -ItemType Directory $d | Out-Null }
    $f = Join-Path $d 'authorized_keys'
  }
  $t = if (Test-Path $f) { [IO.File]::ReadAllText($f) } else { '' }
  $has = $false
  foreach ($l in ($t -split "\r?\n")) { if ((-split $l) -contains $blob) { $has = $true } }
  if (-not $has) {
    $nl = if ($t.Length -gt 0 -and -not $t.EndsWith("` + "`" + `n")) { "` + "`" + `r` + "`" + `n" } else { '' }
    [IO.File]::AppendAllText($f, $nl + $k + "` + "`" + `r` + "`" + `n", (New-Object Text.UTF8Encoding $false))
  }
  if ($useAdmin) {
    icacls $f /inheritance:r /grant '*S-1-5-32-544:F' /grant '*S-1-5-18:F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed on $f" }
  }
  "` + marker + ` $(if ($has) { 'exists' } else { 'added' }) $f"
} catch {
  "` + marker + ` error $($_.Exception.Message)"
  exit 1
}
`

// encodePowerShell encodes a script for powershell -EncodedCommand (UTF-16LE, base64).
func encodePowerShell(script string) string {
	units := utf16.Encode([]rune(script))
	b := make([]byte, 0, len(units)*2)
	for _, u := range units {
		b = append(b, byte(u), byte(u>>8))
	}
	return base64.StdEncoding.EncodeToString(b)
}

// windowsCommand runs the PowerShell side only: for a Windows server whose sshd DefaultShell is Windows
// PowerShell 5.1, which does not know "||".
func windowsCommand() string {
	return "powershell -NoProfile -NonInteractive -EncodedCommand " + encodePowerShell(windowsScript)
}

// remoteCommand is the command line for any remote system.
func remoteCommand() string {
	return windowsCommand() + " || sh"
}

// result is what the marker line of the remote output says.
type result struct {
	status string // "added", "exists" or "error"
	detail string // the file, or the error
}

func parseResult(output string) (result, bool) {
	for _, line := range strings.Split(output, "\n") {
		line = strings.TrimRight(line, "\r")
		rest, ok := strings.CutPrefix(line, marker+" ")
		if !ok {
			continue
		}
		status, detail, _ := strings.Cut(rest, " ")
		return result{status, detail}, true
	}
	return result{}, false
}

// parseKey checks a public key line ("type blob [comment]") and returns its blob.
func parseKey(line string) (string, error) {
	fields := strings.Fields(line)
	if len(fields) < 2 || !strings.HasPrefix(fields[0], "ssh-") && !strings.HasPrefix(fields[0], "ecdsa-") && !strings.HasPrefix(fields[0], "sk-") {
		return "", fmt.Errorf("not an OpenSSH public key")
	}
	if _, err := base64.StdEncoding.DecodeString(fields[1]); err != nil {
		return "", fmt.Errorf("not an OpenSSH public key: %v", err)
	}
	return fields[1], nil
}
