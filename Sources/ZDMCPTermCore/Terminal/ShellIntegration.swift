import Foundation

/// Makes a local shell mark its prompts and commands with OSC 133, so `run_command` knows when a command ended and
/// with which exit code. Ghostty reads the marks too and draws nothing for them.
///
/// Nothing in the user's startup files changes:
/// - zsh: `ZDOTDIR` points to a folder whose `.zshenv` puts the user's `ZDOTDIR` back, runs the user's `.zshenv`,
///   and adds one `precmd` and one `preexec` hook. The other startup files load from their usual place.
/// - bash and sh: `PROMPT_COMMAND` and `PS0` in the environment. A startup file that sets `PROMPT_COMMAND` itself
///   turns the marks off. `PS0` needs bash 4.4; before it, only a command's end is marked.
///
/// Programs started from the shell do not inherit any of it. fish 4 sends the marks on its own.
///
/// `redraw=0` tells Ghostty not to erase the prompt on a resize, as it does for a shell that says it redraws it.
public enum ShellIntegration {
    static let zshEnvironmentFile = #"""
        # Written by zdmcpterm for the shells it starts; see ShellIntegration.swift.
        if [[ -n "${ZDMCPTERM_ZDOTDIR+x}" ]]; then
            export ZDOTDIR="$ZDMCPTERM_ZDOTDIR"
            unset ZDMCPTERM_ZDOTDIR
        else
            unset ZDOTDIR
        fi
        if [[ -o interactive ]]; then
            _zdmcpterm_precmd() { builtin printf '\033]133;D;%s\007\033]133;A;redraw=0\007' "$?" }
            _zdmcpterm_preexec() { builtin printf '\033]133;C\007' }
            typeset -ga precmd_functions preexec_functions
            precmd_functions=(_zdmcpterm_precmd $precmd_functions)
            preexec_functions+=(_zdmcpterm_preexec)
        fi
        [[ ! -r "${ZDOTDIR:-$HOME}/.zshenv" ]] || builtin source "${ZDOTDIR:-$HOME}/.zshenv"

        """#

    /// Ends with the status it started with, for the commands a startup file appends to `PROMPT_COMMAND`.
    static let bashPromptCommand =
        #"__zdmcpterm_status=$?; export -n PROMPT_COMMAND PS0; "#
        + #"printf '\033]133;D;%s\007\033]133;A;redraw=0\007' "$__zdmcpterm_status"; "#
        + #"[ "$__zdmcpterm_status" = 0 ] || (exit "$__zdmcpterm_status")"#

    public static var defaultDirectory: URL {
        FileManager.default.temporaryDirectory.appendingPathComponent("zdmcpterm-shell", isDirectory: true)
    }

    /// `spec` with the marks turned on, or nil for a program this has no integration for.
    public static func applied(to spec: ProcessLaunchSpec, directory: URL = defaultDirectory) -> ProcessLaunchSpec? {
        var environment = spec.environment
        switch URL(fileURLWithPath: spec.executable).lastPathComponent {
        case "zsh":
            let file = directory.appendingPathComponent(".zshenv")
            let contents = Data(zshEnvironmentFile.utf8)
            if (try? Data(contentsOf: file)) != contents {
                guard (try? SecureFileWriter.writeAtomic(contents, to: file)) != nil else { return nil }
            }
            environment["ZDMCPTERM_ZDOTDIR"] = environment["ZDOTDIR"]
            environment["ZDOTDIR"] = directory.path
        case "bash", "sh":
            let inherited = SSHCommandBuilder.nonEmpty(environment["PROMPT_COMMAND"]).map { "; \($0)" } ?? ""
            environment["PROMPT_COMMAND"] = bashPromptCommand + inherited
            environment["PS0"] = #"\e]133;C\a"# + (environment["PS0"] ?? "")
        default:
            return nil
        }
        return ProcessLaunchSpec(
            executable: spec.executable,
            arguments: spec.arguments,
            environment: environment,
            workingDirectory: spec.workingDirectory
        )
    }
}
