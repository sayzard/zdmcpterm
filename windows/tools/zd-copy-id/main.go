// zd-copy-id, ssh-copy-id for Windows (and anywhere Go runs): installs a public key in a server's
// authorized keys with one login, through the system's own ssh client, for Unix servers and for Windows OpenSSH servers
// (administrators_authorized_keys and its access list for members of Administrators). Windows has no
// ssh-copy-id, and the OpenSSH one runs sh commands on the server, which a Windows server does not have.
//
//	zd-copy-id [-i key[.pub]] [-p port] [-J jump] [-o option]... [-f] [-n] [user@]host
package main

import (
	"bytes"
	"errors"
	"flag"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
)

const version = "1.0.0"

type options struct {
	identity string
	port     string
	jump     string
	sshOpts  []string
	force    bool
	dryRun   bool
	target   string
}

type multiFlag []string

func (m *multiFlag) String() string     { return strings.Join(*m, ",") }
func (m *multiFlag) Set(v string) error { *m = append(*m, v); return nil }

func main() {
	os.Exit(run(os.Args[1:], os.Stdout, os.Stderr))
}

func run(args []string, stdout, stderr io.Writer) int {
	opts, err := parseArgs(args, stderr)
	if errors.Is(err, flag.ErrHelp) {
		return 0
	}
	if err != nil {
		fmt.Fprintln(stderr, "zd-copy-id:", err)
		return 2
	}

	pubPath, err := publicKeyPath(opts.identity)
	if err != nil {
		fmt.Fprintln(stderr, "zd-copy-id:", err)
		return 1
	}
	data, err := os.ReadFile(pubPath)
	if err != nil {
		fmt.Fprintln(stderr, "zd-copy-id:", err)
		return 1
	}
	key := strings.TrimSpace(strings.SplitN(strings.TrimSpace(string(data)), "\n", 2)[0])
	blob, err := parseKey(key)
	if err != nil {
		fmt.Fprintf(stderr, "zd-copy-id: %s: %v\n", pubPath, err)
		return 1
	}
	fmt.Fprintf(stderr, "zd-copy-id: key %s\n", pubPath)
	if opts.dryRun {
		fmt.Fprintf(stdout, "would install on %s:\n%s\n", opts.target, key)
		return 0
	}

	ssh, err := sshPath()
	if err != nil {
		fmt.Fprintln(stderr, "zd-copy-id:", err)
		return 1
	}
	privPath := strings.TrimSuffix(pubPath, ".pub")
	_, privErr := os.Stat(privPath)
	hasPrivate := privPath != pubPath && privErr == nil
	// The key alone can be tried only with the server's resolved settings and no config file: a config
	// IdentityFile (even under Host *) would otherwise log in with another key.
	var check []string
	if hasPrivate {
		check = checkArgs(ssh, opts, privPath)
	}

	if check != nil && !opts.force && keyLogin(ssh, check) {
		fmt.Fprintf(stderr, "zd-copy-id: %s already accepts this key (use -f to install it anyway)\n", opts.target)
		return 0
	}

	script := posixScript(key, blob)
	res, ok, errText, err := install(ssh, opts, remoteCommand(), script, stderr)
	if !ok && err == nil && strings.Contains(errText, "||") {
		// A server whose shell is Windows PowerShell 5.1 rejects "||": log in again with the PowerShell side alone.
		res, ok, _, err = install(ssh, opts, windowsCommand(), script, stderr)
	}
	if err != nil {
		fmt.Fprintln(stderr, "zd-copy-id:", err)
		return 1
	}
	if !ok {
		fmt.Fprintln(stderr, "zd-copy-id: the server did not report a result (could not log in, or no sh or PowerShell there)")
		return 1
	}
	switch res.status {
	case "added":
		fmt.Fprintf(stdout, "Added the key to %s on %s.\n", res.detail, opts.target)
	case "exists":
		fmt.Fprintf(stdout, "The key is already in %s on %s.\n", res.detail, opts.target)
	default:
		fmt.Fprintf(stderr, "zd-copy-id: the server could not install the key: %s\n", res.detail)
		return 1
	}

	if check != nil {
		if keyLogin(ssh, check) {
			fmt.Fprintf(stdout, "Checked: the key alone logs in to %s now.\n", opts.target)
		} else {
			fmt.Fprintf(stderr, "zd-copy-id: warning: a login with the key alone did not work yet (a passphrase "+
				"without ssh-agent, a ProxyCommand, or the server's sshd settings or file permissions)\n")
		}
	}
	return 0
}

func parseArgs(args []string, stderr io.Writer) (options, error) {
	var opts options
	var sshOpts multiFlag
	var showVersion bool
	fs := flag.NewFlagSet("zd-copy-id", flag.ContinueOnError)
	fs.SetOutput(stderr)
	fs.StringVar(&opts.identity, "i", "", "the public key (or its private key; .pub is added) `file`; default ~/.ssh/id_ed25519.pub, id_ecdsa.pub, id_rsa.pub")
	fs.StringVar(&opts.port, "p", "", "the server's `port`")
	fs.StringVar(&opts.jump, "J", "", "connect through a jump host (ssh -J `destination`)")
	fs.Var(&sshOpts, "o", "an ssh `option` (ssh -o), repeatable")
	fs.BoolVar(&opts.force, "f", false, "install even when the server already accepts the key")
	fs.BoolVar(&opts.dryRun, "n", false, "only show the key that would be installed")
	fs.BoolVar(&showVersion, "V", false, "show the version")
	fs.Usage = func() {
		fmt.Fprintf(stderr, "usage: zd-copy-id [-i key[.pub]] [-p port] [-J jump] [-o option]... [-f] [-n] [user@]host\n\n"+
			"Installs a public key in the server's authorized keys with one login (Unix servers, and Windows\n"+
			"OpenSSH servers, administrators included), through the system's ssh client.\n\n")
		fs.PrintDefaults()
	}
	// Flags may come after the host too, as with ssh-copy-id.
	var rest []string
	for {
		if err := fs.Parse(args); err != nil {
			return opts, err
		}
		if fs.NArg() == 0 {
			break
		}
		rest = append(rest, fs.Arg(0))
		args = fs.Args()[1:]
	}
	if showVersion {
		fmt.Fprintln(stderr, "zd-copy-id", version)
		return opts, flag.ErrHelp
	}
	if len(rest) != 1 {
		fs.Usage()
		return opts, errors.New("give one [user@]host")
	}
	opts.target = rest[0]
	opts.sshOpts = sshOpts
	return opts, nil
}

// publicKeyPath is the -i file (with .pub added when it names the private key), or the first default key.
func publicKeyPath(identity string) (string, error) {
	if identity != "" {
		if !strings.HasSuffix(identity, ".pub") {
			if _, err := os.Stat(identity + ".pub"); err == nil {
				return identity + ".pub", nil
			}
		}
		return identity, nil
	}
	home, err := os.UserHomeDir()
	if err != nil {
		return "", err
	}
	for _, name := range []string{"id_ed25519.pub", "id_ecdsa.pub", "id_rsa.pub"} {
		path := filepath.Join(home, ".ssh", name)
		if _, err := os.Stat(path); err == nil {
			return path, nil
		}
	}
	return "", fmt.Errorf("no public key in %s (make one with: ssh-keygen -t ed25519)", filepath.Join(home, ".ssh"))
}

// sshPath finds the ssh client: on PATH, or Windows's own OpenSSH.
func sshPath() (string, error) {
	if path, err := exec.LookPath("ssh"); err == nil {
		return path, nil
	}
	if runtime.GOOS == "windows" {
		path := filepath.Join(os.Getenv("SystemRoot"), "System32", "OpenSSH", "ssh.exe")
		if _, err := os.Stat(path); err == nil {
			return path, nil
		}
		return "", errors.New("no ssh client: add the Windows optional feature OpenSSH Client")
	}
	return "", errors.New("no ssh client on PATH")
}

func sshArgs(opts options, extra ...string) []string {
	var args []string
	if opts.port != "" {
		args = append(args, "-p", opts.port)
	}
	if opts.jump != "" {
		args = append(args, "-J", opts.jump)
	}
	for _, o := range opts.sshOpts {
		args = append(args, "-o", o)
	}
	return append(args, extra...)
}

// checkArgs are the ssh arguments of a login with privPath alone: the host, user, port, jump and known
// hosts that ssh -G resolves for the target (options and config included), with no config file read. Nil
// when ssh -G fails.
func checkArgs(ssh string, opts options, privPath string) []string {
	out, err := exec.Command(ssh, sshArgs(opts, "-G", opts.target)...).Output()
	if err != nil {
		return nil
	}
	return keyOnlyArgs(string(out), privPath)
}

func keyOnlyArgs(resolved, privPath string) []string {
	args := []string{"-F", "none", "-i", privPath, "-o", "IdentitiesOnly=yes", "-o", "BatchMode=yes",
		"-o", "PasswordAuthentication=no", "-o", "KbdInteractiveAuthentication=no", "-o", "ConnectTimeout=10",
		"-o", "LogLevel=ERROR"}
	var host string
	for _, line := range strings.Split(resolved, "\n") {
		name, value, _ := strings.Cut(strings.TrimRight(line, "\r"), " ")
		switch name {
		case "hostname":
			host = value
		case "user":
			args = append(args, "-l", value)
		case "port":
			args = append(args, "-p", value)
		case "proxyjump", "proxycommand", "hostkeyalias", "stricthostkeychecking":
			if value != "" && value != "none" {
				args = append(args, "-o", name+"="+value)
			}
		case "userknownhostsfile", "globalknownhostsfile":
			args = append(args, "-o", name+"="+value)
		}
	}
	if host == "" {
		return nil
	}
	return append(args, host, "exit")
}

// keyLogin reports whether the server takes the key without asking for anything.
func keyLogin(ssh string, args []string) bool {
	cmd := exec.Command(ssh, args...)
	return cmd.Run() == nil
}

// install logs in once (ssh asks for the password or passphrase on the terminal) and runs command with
// script on its stdin. ok is false when the output has no marker line; errText is what ssh and the server
// wrote to stderr (shown as it comes).
// withoutPowerShellMissing drops what is expected on stderr: the line a Unix shell prints for the missing
// powershell of the command line, and Windows PowerShell's progress records (CLIXML, as on the first run
// for a user, "preparing modules for first use").
func withoutPowerShellMissing(text string) string {
	var kept []string
	for _, line := range strings.SplitAfter(text, "\n") {
		trimmed := strings.TrimSpace(line)
		if trimmed == "#< CLIXML" || strings.HasPrefix(trimmed, "<Objs ") && !strings.Contains(trimmed, `S="Error"`) {
			continue
		}
		lower := strings.ToLower(line)
		if strings.Contains(lower, "powershell") && (strings.Contains(lower, "not found") || strings.Contains(lower, "unknown command")) {
			continue
		}
		kept = append(kept, line)
	}
	return strings.Join(kept, "")
}

func install(ssh string, opts options, command, script string, stderr io.Writer) (result, bool, string, error) {
	args := sshArgs(opts, "-o", "LogLevel=ERROR", opts.target, command)
	cmd := exec.Command(ssh, args...)
	cmd.Stdin = strings.NewReader(script)
	// ssh asks for passwords and host keys on the terminal, not stderr, so stderr can wait for the end.
	var out, errOut bytes.Buffer
	cmd.Stdout = &out
	cmd.Stderr = &errOut
	runErr := cmd.Run()
	io.WriteString(stderr, withoutPowerShellMissing(errOut.String()))
	if res, ok := parseResult(out.String()); ok {
		return res, true, errOut.String(), nil
	}
	var exitErr *exec.ExitError
	if runErr != nil && !errors.As(runErr, &exitErr) {
		return result{}, false, errOut.String(), runErr
	}
	if exitErr != nil && exitErr.ExitCode() == 255 {
		return result{}, false, errOut.String(), errors.New("ssh could not connect or log in")
	}
	return result{}, false, errOut.String(), nil
}
