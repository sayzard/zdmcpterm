import AppKit
import SwiftUI
import ZDMCPTermCore

/// What happens with the remote paths once an upload finishes.
enum AfterUploadAction: String, CaseIterable, Identifiable {
    case pasteInTerminal
    case copyToClipboard
    case both
    case nothing

    var id: String { rawValue }

    var title: String {
        switch self {
        case .pasteInTerminal: L10n.tr("upload.after.paste")
        case .copyToClipboard: L10n.tr("upload.after.copy")
        case .both: L10n.tr("upload.after.both")
        case .nothing: L10n.tr("upload.after.nothing")
        }
    }

    var pastes: Bool { self == .pasteInTerminal || self == .both }
    var copies: Bool { self == .copyToClipboard || self == .both }
}

/// Remembers the upload choices: what to do with the paths, and the last folder used per terminal.
enum RemoteUploadPreferences {
    private static let afterActionKey = "remoteUpload.afterAction"

    static var afterAction: AfterUploadAction {
        get { UserDefaults.standard.string(forKey: afterActionKey).flatMap(AfterUploadAction.init(rawValue:)) ?? .pasteInTerminal }
        set { UserDefaults.standard.set(newValue.rawValue, forKey: afterActionKey) }
    }

    static func lastDirectory(forProfileId profileId: UUID) -> String? {
        UserDefaults.standard.string(forKey: "remoteUpload.directory.\(profileId.uuidString)")
    }

    static func setLastDirectory(_ directory: String, forProfileId profileId: UUID) {
        UserDefaults.standard.set(directory, forKey: "remoteUpload.directory.\(profileId.uuidString)")
    }
}

/// Uploads files dropped on an SSH terminal to its host with `scp`, then pastes or copies their remote paths.
struct RemoteUploadSheet: View {
    @Bindable var coordinator: AppCoordinator
    let request: AppCoordinator.RemoteUploadRequest

    @Environment(\.dismiss) private var dismiss

    @State private var remoteDirectory = ""
    @State private var afterAction = RemoteUploadPreferences.afterAction
    @State private var isUploading = false
    @State private var copiedCount = 0
    @State private var errorMessage: String?
    @State private var uploadTask: Task<Void, Never>?

    private var session: GhosttySessionController? {
        coordinator.sessionManager.controller(forSessionId: request.sessionId)
    }

    private var remoteWorkingDirectory: String? {
        session?.remoteWorkingDirectory
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack(alignment: .firstTextBaseline) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(L10n.tr("upload.title"))
                        .font(.headline)
                    if let session {
                        Text(sessionSubtitle(session))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }
                Spacer()
                SheetCloseButton { close() }
            }
            .padding(16)

            Divider()

            VStack(alignment: .leading, spacing: 16) {
                FormCardSection(title: L10n.tr("upload.section.files", request.files.count)) {
                    VStack(alignment: .leading, spacing: 6) {
                        ForEach(Array(request.files.enumerated()), id: \.offset) { index, file in
                            fileRow(file, index: index)
                        }
                    }
                }

                FormCardSection(title: L10n.tr("upload.section.destination")) {
                    LabeledTextBox(
                        title: L10n.tr("upload.directory"),
                        placeholder: RemoteFileUpload.defaultRemoteDirectory,
                        text: $remoteDirectory,
                        isMonospaced: true
                    )
                    .disabled(isUploading)

                    HStack(spacing: 8) {
                        if let remoteWorkingDirectory {
                            Button(L10n.tr("upload.directory.use_current")) {
                                self.remoteDirectory = remoteWorkingDirectory
                            }
                            .help(remoteWorkingDirectory)
                        }
                        Button(L10n.tr("upload.directory.use_default")) {
                            remoteDirectory = RemoteFileUpload.defaultRemoteDirectory
                        }
                        Spacer()
                    }
                    .controlSize(.small)
                    .disabled(isUploading)

                    Text(remoteWorkingDirectory == nil ? L10n.tr("upload.directory.no_osc7") : L10n.tr("upload.directory.collision_note"))
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                        .help(remoteWorkingDirectory == nil ? L10n.tr("upload.directory.osc7_help") : "")

                    HStack {
                        Text(L10n.tr("upload.after"))
                            .font(.callout)
                        Spacer()
                        Picker("", selection: $afterAction) {
                            ForEach(AfterUploadAction.allCases) { action in
                                Text(action.title).tag(action)
                            }
                        }
                        .labelsHidden()
                        .pickerStyle(.segmented)
                        .frame(width: 380)
                        .disabled(isUploading)
                    }
                }

                if let session, !session.status.isActive {
                    Label(L10n.tr("upload.warning.not_connected"), systemImage: "exclamationmark.triangle.fill")
                        .font(.caption)
                        .foregroundStyle(.orange)
                }

                if let errorMessage {
                    Text(errorMessage)
                        .font(.caption)
                        .foregroundStyle(.red)
                        .textSelection(.enabled)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(16)

            Divider()

            HStack {
                if isUploading {
                    ProgressView()
                        .controlSize(.small)
                    Text(L10n.tr("upload.progress", copiedCount, request.files.count))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button(L10n.tr("common.cancel")) { close() }
                Button(errorMessage == nil ? L10n.tr("upload.start") : L10n.tr("upload.retry")) {
                    startUpload()
                }
                .buttonStyle(.borderedProminent)
                .keyboardShortcut(.defaultAction)
                .disabled(isUploading || session == nil || remoteDirectory.trimmingCharacters(in: .whitespaces).isEmpty)
            }
            .padding(16)
        }
        .frame(width: 560)
        .onAppear(perform: chooseInitialDirectory)
        .onDisappear { uploadTask?.cancel() }
    }

    private func sessionSubtitle(_ session: GhosttySessionController) -> String {
        let endpoint = session.launchedSSHProfile?.ssh?.displayEndpoint
        return [session.displayTitle, endpoint].compactMap { $0 }.joined(separator: " · ")
    }

    private func fileRow(_ file: URL, index: Int) -> some View {
        let values = try? file.resourceValues(forKeys: [.isDirectoryKey, .fileSizeKey])
        let isDirectory = values?.isDirectory ?? false
        let detail = isDirectory
            ? L10n.tr("upload.folder")
            : ByteCountFormatter.string(fromByteCount: Int64(values?.fileSize ?? 0), countStyle: .file)
        return HStack(spacing: 8) {
            Image(systemName: index < copiedCount ? "checkmark.circle.fill" : (isDirectory ? "folder" : "doc"))
                .foregroundStyle(index < copiedCount ? Color.green : Color.secondary)
                .frame(width: 16)
            Text(file.lastPathComponent)
                .lineLimit(1)
                .truncationMode(.middle)
            Spacer()
            Text(detail)
                .font(.caption)
                .foregroundStyle(.secondary)
        }
        .help(file.path)
    }

    /// The remote shell's folder when it reports one, else the folder used last for this terminal, else the default.
    private func chooseInitialDirectory() {
        let profileId = session?.profileId
        remoteDirectory = remoteWorkingDirectory
            ?? profileId.flatMap(RemoteUploadPreferences.lastDirectory(forProfileId:))
            ?? RemoteFileUpload.defaultRemoteDirectory
    }

    private func startUpload() {
        guard let session, let connection = session.uploadConnection, !isUploading else { return }
        let directory = remoteDirectory.trimmingCharacters(in: .whitespaces)
        let files = request.files
        let action = afterAction
        RemoteUploadPreferences.afterAction = action
        RemoteUploadPreferences.setLastDirectory(directory, forProfileId: session.profileId)
        errorMessage = nil
        copiedCount = 0
        isUploading = true

        uploadTask = Task { @MainActor in
            do {
                let remotePaths = try await RemoteFileUploader().upload(files, to: directory, over: connection) { count in
                    await MainActor.run { copiedCount = count }
                }
                finish(remotePaths: remotePaths, action: action, session: session)
            } catch is CancellationError {
                isUploading = false
            } catch {
                isUploading = false
                errorMessage = error.localizedDescription
            }
        }
    }

    private func finish(remotePaths: [String], action: AfterUploadAction, session: GhosttySessionController) {
        isUploading = false
        let text = RemoteFileUpload.pasteText(forRemotePaths: remotePaths)
        if action.copies {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(text, forType: .string)
        }
        if action.pastes {
            // A trailing space lets the prompt go on after the paths, as after a dropped local file.
            _ = session.terminalView.pasteWithProtection(text: text + " ")
        }
        dismiss()
        DispatchQueue.main.async {
            session.focusInWindow()
        }
    }

    private func close() {
        uploadTask?.cancel()
        dismiss()
    }
}
