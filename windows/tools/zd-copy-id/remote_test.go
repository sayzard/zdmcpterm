package main

import (
	"encoding/base64"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"unicode/utf16"
)

const testKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIBmGg0KkPj2rK0n2sQ5mYwW5h0v2xg3Qp0R6pWl9Zt0a o'neil@pc"

func TestTheCommandLineIsTheSameToEveryShell(t *testing.T) {
	cmd := remoteCommand()
	if !strings.HasSuffix(cmd, " || sh") {
		t.Fatalf("command %q", cmd)
	}
	// No quotes, redirections, variables or separators other than the one "||".
	if strings.ContainsAny(strings.TrimSuffix(cmd, " || sh"), "'\"<>&|;$`%^()!") {
		t.Fatalf("command has shell characters: %q", cmd)
	}
	// cmd.exe takes 8191 characters.
	if len(cmd) > 8000 {
		t.Fatalf("command is %d characters", len(cmd))
	}
	// The encoded script decodes back to the PowerShell side.
	enc := strings.Fields(cmd)[4]
	raw, err := base64.StdEncoding.DecodeString(enc)
	if err != nil {
		t.Fatal(err)
	}
	units := make([]uint16, len(raw)/2)
	for i := range units {
		units[i] = uint16(raw[2*i]) | uint16(raw[2*i+1])<<8
	}
	if string(utf16.Decode(units)) != windowsScript {
		t.Fatal("encoded script differs")
	}
}

func TestParseResult(t *testing.T) {
	res, ok := parseResult("banner\r\nZDCOPYID added C:\\ProgramData\\ssh\\administrators_authorized_keys\r\n")
	if !ok || res.status != "added" || res.detail != `C:\ProgramData\ssh\administrators_authorized_keys` {
		t.Fatalf("%+v %v", res, ok)
	}
	if _, ok := parseResult("no marker\n"); ok {
		t.Fatal("found a marker")
	}
}

func TestParseKey(t *testing.T) {
	if blob, err := parseKey(testKey); err != nil || !strings.HasPrefix(blob, "AAAAC3") {
		t.Fatal(blob, err)
	}
	for _, bad := range []string{"", "-----BEGIN OPENSSH PRIVATE KEY-----", "ssh-ed25519 not*base64"} {
		if _, err := parseKey(bad); err == nil {
			t.Fatalf("accepted %q", bad)
		}
	}
}

func TestArgsMayFollowTheHost(t *testing.T) {
	opts, err := parseArgs([]string{"-p", "2222", "me@host", "-i", "k", "-o", "A=1", "-o", "B=2"}, os.Stderr)
	if err != nil {
		t.Fatal(err)
	}
	got := strings.Join(sshArgs(opts, "x"), " ")
	if opts.target != "me@host" || opts.identity != "k" || got != "-p 2222 -o A=1 -o B=2 x" {
		t.Fatalf("%+v %q", opts, got)
	}
	if _, err := parseArgs([]string{"a", "b"}, &strings.Builder{}); err == nil {
		t.Fatal("took two hosts")
	}
}

// The POSIX script, run by sh in a temporary home as the server would: it adds the key once, keeps what
// is there, adds the missing last newline first, and sets the modes.
func TestThePosixScriptInstallsOnce(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("needs sh")
	}
	home := t.TempDir()
	blob, _ := parseKey(testKey)
	run := func() string {
		cmd := exec.Command("sh")
		cmd.Env = append(os.Environ(), "HOME="+home)
		cmd.Stdin = strings.NewReader(posixScript(testKey, blob))
		out, err := cmd.CombinedOutput()
		if err != nil {
			t.Fatalf("%v: %s", err, out)
		}
		return string(out)
	}
	ssh := filepath.Join(home, ".ssh")
	os.Mkdir(ssh, 0o755)
	os.WriteFile(filepath.Join(ssh, "authorized_keys"), []byte("ssh-rsa AAAAB3NzaC1yc2E= other"), 0o644)

	if res, _ := parseResult(run()); res.status != "added" {
		t.Fatalf("%+v", res)
	}
	if res, _ := parseResult(run()); res.status != "exists" {
		t.Fatalf("%+v", res)
	}
	data, _ := os.ReadFile(filepath.Join(ssh, "authorized_keys"))
	if want := "ssh-rsa AAAAB3NzaC1yc2E= other\n" + testKey + "\n"; string(data) != want {
		t.Fatalf("authorized_keys:\n%q\nwant\n%q", data, want)
	}
	for path, mode := range map[string]os.FileMode{ssh: 0o700, filepath.Join(ssh, "authorized_keys"): 0o600} {
		if info, _ := os.Stat(path); info.Mode().Perm() != mode {
			t.Fatalf("%s mode %v", path, info.Mode().Perm())
		}
	}
}

// The command line as sshd runs it: the user's login shell with -c, the script on stdin.
func TestEveryUnixShellRunsTheScript(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("needs Unix shells")
	}
	blob, _ := parseKey(testKey)
	ran := 0
	for _, shell := range []string{"sh", "bash", "zsh", "tcsh", "fish"} {
		path, err := exec.LookPath(shell)
		if err != nil {
			continue
		}
		ran++
		home := t.TempDir()
		cmd := exec.Command(path, "-c", remoteCommand())
		cmd.Env = append(os.Environ(), "HOME="+home)
		cmd.Stdin = strings.NewReader(posixScript(testKey, blob))
		var out, errOut strings.Builder
		cmd.Stdout, cmd.Stderr = &out, &errOut
		if err := cmd.Run(); err != nil {
			t.Fatalf("%s: %v: %s %s", shell, err, out.String(), errOut.String())
		}
		if res, ok := parseResult(out.String()); !ok || res.status != "added" {
			t.Fatalf("%s: %q", shell, out.String())
		}
		if rest := withoutPowerShellMissing(errOut.String()); rest != "" {
			t.Fatalf("%s: stderr %q", shell, rest)
		}
		if data, _ := os.ReadFile(filepath.Join(home, ".ssh", "authorized_keys")); string(data) != testKey+"\n" {
			t.Fatalf("%s: %q", shell, data)
		}
	}
	if ran < 3 {
		t.Fatalf("only %d shells", ran)
	}
}

func TestTheKeyCheckReadsNoConfig(t *testing.T) {
	resolved := "user me\nhostname 10.0.0.5\nport 2222\nidentityfile ~/.ssh/other\nproxyjump none\n" +
		"userknownhostsfile ~/.ssh/known_hosts ~/.ssh/known_hosts2\nstricthostkeychecking ask\n"
	got := strings.Join(keyOnlyArgs(resolved, "k"), " ")
	want := "-F none -i k -o IdentitiesOnly=yes -o BatchMode=yes -o PasswordAuthentication=no " +
		"-o KbdInteractiveAuthentication=no -o ConnectTimeout=10 -o LogLevel=ERROR -l me -p 2222 " +
		"-o userknownhostsfile=~/.ssh/known_hosts ~/.ssh/known_hosts2 -o stricthostkeychecking=ask 10.0.0.5 exit"
	if got != want {
		t.Fatalf("\n%s\n%s", got, want)
	}
}

func TestPowerShellProgressIsDropped(t *testing.T) {
	in := "#< CLIXML\r\n<Objs Version=\"1.1.0.1\"><Obj S=\"progress\" RefId=\"0\"></Obj></Objs>warning: real\n" +
		"<Objs Version=\"1.1.0.1\"><S S=\"Error\">boom</S></Objs>\n"
	got := withoutPowerShellMissing(in)
	if strings.Contains(got, "progress") || !strings.Contains(got, "boom") {
		t.Fatalf("%q", got)
	}
}
