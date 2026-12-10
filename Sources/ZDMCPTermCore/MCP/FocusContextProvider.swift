import Foundation

/// A Focus Context protocol provider: it gives voice and AI tools the terminal the user is looking at, including
/// scrollback that is no longer on screen, the working directory, and the Git branch.
///
/// `zdmcpterm-mcp focus-context` runs it. A client such as PedalVoice finds that command through the
/// `FocusContextCommand` key in the app's Info.plist, writes a JSON request to standard input, and reads one
/// JSON object from standard output: `{"ok": true, "result": {...}}` or `{"ok": false, "error": {...}}`.
/// See docs/FOCUS_CONTEXT.md.
public enum FocusContextProvider {
    /// Characters of context returned when the request does not say.
    public static let defaultMaxCharacters = 6000

    /// Asks the running app for the focused terminal and returns the response to print.
    public static func run(
        input: Data?, endpoint: URL, token: String?, timeout: TimeInterval = 2
    ) async -> Data {
        let maxCharacters = requestedMaxCharacters(in: input)
        var request = URLRequest(url: endpoint)
        request.httpMethod = "POST"
        request.timeoutInterval = timeout
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        if let token, !token.isEmpty {
            request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        }
        let call: [String: Any] = [
            "jsonrpc": "2.0", "id": 1, "method": "tools/call",
            "params": ["name": "read_focused_terminal", "arguments": ["lines": 400]],
        ]
        request.httpBody = try? JSONSerialization.data(withJSONObject: call)

        let data: Data
        do {
            let (body, response) = try await URLSession(configuration: .ephemeral).data(for: request)
            guard (response as? HTTPURLResponse)?.statusCode == 200 else {
                return failure("not_running", "The zdmcpterm MCP server refused the request.")
            }
            data = body
        } catch {
            return failure("not_running", "zdmcpterm is not running, or its MCP server is off.")
        }
        guard let terminal = focusedTerminal(fromToolResponse: data) else {
            return failure("unsupported", "zdmcpterm did not return the focused terminal.")
        }
        return response(fromFocusedTerminal: terminal, maxCharacters: maxCharacters)
    }

    /// The `maxCharacters` of a request, within limits a model input can hold.
    static func requestedMaxCharacters(in input: Data?) -> Int {
        guard let input, !input.isEmpty,
              let object = try? JSONSerialization.jsonObject(with: input) as? [String: Any],
              let value = object["maxCharacters"] as? Int
        else { return defaultMaxCharacters }
        return min(max(value, 500), 50000)
    }

    /// The object inside a `tools/call` response of `read_focused_terminal`.
    static func focusedTerminal(fromToolResponse data: Data) -> [String: Any]? {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let result = object["result"] as? [String: Any],
              (result["isError"] as? Bool) != true,
              let content = result["content"] as? [[String: Any]],
              let text = content.first?["text"] as? String,
              let terminal = try? JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any]
        else { return nil }
        return terminal
    }

    /// Builds the protocol response from the focused terminal: a project section, then the newest screen lines.
    static func response(
        fromFocusedTerminal terminal: [String: Any], maxCharacters: Int,
        branch: (String) -> String? = gitBranch(at:)
    ) -> Data {
        guard terminal["focused"] as? Bool == true else {
            return failure("no_focus", "No terminal tab is open.")
        }
        let tabTitle = (terminal["custom_title"] as? String) ?? (terminal["title"] as? String)
            ?? (terminal["unique_name"] as? String) ?? "Terminal"
        let directory = terminal["working_directory"] as? String

        var details: [String] = []
        if let group = terminal["group"] as? String { details.append("group \(group)") }
        if terminal["kind"] as? String == "ssh", let host = terminal["ssh_host"] as? String {
            let user = (terminal["ssh_user"] as? String).map { "\($0)@" } ?? ""
            details.append("SSH \(user)\(host)")
        }
        var lines = ["Terminal: \(tabTitle)" + (details.isEmpty ? "" : " (\(details.joined(separator: ", ")))")]
        if let directory {
            lines.append("Working directory: \(directory)")
            if let branch = branch(directory) { lines.append("Git branch: \(branch)") }
        }
        let project = lines.joined(separator: "\n")

        var sections: [[String: Any]] = [["kind": "project", "title": "zdmcpterm", "text": project]]
        let room = maxCharacters - project.count
        if let screen = terminal["screen"] as? String, room > 0 {
            let recent = newestLines(of: screen, limit: room)
            if !recent.isEmpty {
                sections.append(["kind": "terminal", "title": tabTitle, "text": recent])
            }
        }

        var title = tabTitle
        if let directory, let folder = directory.split(separator: "/").last, !tabTitle.contains(folder) {
            title += " — \(folder)"
        }
        let response: [String: Any] = [
            "ok": true,
            "result": ["version": 1, "title": title, "sections": sections],
        ]
        return (try? JSONSerialization.data(withJSONObject: response, options: [.sortedKeys])) ?? Data()
    }

    /// The end of `text` within `limit` characters, starting at a line boundary, without trailing blank lines.
    static func newestLines(of text: String, limit: Int) -> String {
        let trimmed = text.replacingOccurrences(of: #"\s+\z"#, with: "", options: .regularExpression)
        guard trimmed.count > limit else { return trimmed }
        let tail = trimmed.suffix(limit)
        guard let newline = tail.firstIndex(of: "\n") else { return String(tail) }
        return String(tail[tail.index(after: newline)...])
    }

    /// The branch checked out in the repository that contains `directory`. It reads `.git/HEAD` instead of
    /// running `git`, which on a Mac without the developer tools asks to install them.
    public static func gitBranch(at directory: String) -> String? {
        let manager = FileManager.default
        var folder = URL(fileURLWithPath: directory).standardizedFileURL
        while true {
            let marker = folder.appendingPathComponent(".git")
            var isDirectory: ObjCBool = false
            if manager.fileExists(atPath: marker.path, isDirectory: &isDirectory) {
                var gitDirectory = marker
                if !isDirectory.boolValue {
                    // A linked worktree or a submodule: `.git` is a file that says `gitdir: <path>`.
                    guard let text = try? String(contentsOf: marker, encoding: .utf8),
                          let line = text.split(separator: "\n").first, line.hasPrefix("gitdir:")
                    else { return nil }
                    let path = line.dropFirst("gitdir:".count).trimmingCharacters(in: .whitespaces)
                    gitDirectory = path.hasPrefix("/")
                        ? URL(fileURLWithPath: path)
                        : folder.appendingPathComponent(path).standardizedFileURL
                }
                guard let head = try? String(contentsOf: gitDirectory.appendingPathComponent("HEAD"), encoding: .utf8)
                else { return nil }
                let value = head.trimmingCharacters(in: .whitespacesAndNewlines)
                if value.hasPrefix("ref: refs/heads/") { return String(value.dropFirst("ref: refs/heads/".count)) }
                return value.isEmpty ? nil : "detached at \(value.prefix(7))"
            }
            // Stops at the root. `URL.deletingLastPathComponent()` of `/` gives `/..` with some Foundation versions
            // (macOS 15), which never ends the walk; the path string's parent of `/` is `/`.
            let parent = (folder.path as NSString).deletingLastPathComponent
            guard !parent.isEmpty, parent != folder.path else { return nil }
            folder = URL(fileURLWithPath: parent, isDirectory: true)
        }
    }

    static func failure(_ code: String, _ message: String) -> Data {
        let response: [String: Any] = ["ok": false, "error": ["code": code, "message": message]]
        return (try? JSONSerialization.data(withJSONObject: response, options: [.sortedKeys])) ?? Data()
    }
}
