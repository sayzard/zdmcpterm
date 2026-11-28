import Foundation
import Testing
@testable import ZDMCPTermCore

struct SSHConfigParserTests {
    @Test func parsesConcreteHostsAndSkipsWildcards() {
        let sample = """
        # Global defaults
        Host *
            ServerAliveInterval 60
            User defaultuser

        Host prod-web prod-api
            HostName 10.10.0.20
            User deploy
            Port 2222
            IdentityFile ~/.ssh/id_ed25519_prod
            ProxyJump bastion

        Host *.internal !secret-box
            User internal

        Host db-main # inline comment
            HostName=db.example.com
            User="pgadmin"
        """

        let entries = SSHConfigParser.parse(content: sample)
        #expect(entries.map(\.alias) == ["prod-web", "prod-api", "db-main"])

        let web = entries[0]
        #expect(web.hostName == "10.10.0.20")
        #expect(web.user == "deploy")
        #expect(web.port == 2222)
        #expect(web.identityFile == "~/.ssh/id_ed25519_prod")
        #expect(web.proxyJump == "bastion")

        let db = entries[2]
        #expect(db.hostName == "db.example.com")
        #expect(db.user == "pgadmin")
        #expect(db.port == nil)
    }

    @Test func parsesIncludeDirectives() throws {
        let tempDir = FileManager.default.temporaryDirectory.appendingPathComponent("ssh-include-\(UUID().uuidString)")
        let confD = tempDir.appendingPathComponent("config.d")
        try FileManager.default.createDirectory(at: confD, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let subConfig = """
        Host staging-k8s
            HostName 192.168.50.10
            User k8s
        """
        try subConfig.write(to: confD.appendingPathComponent("staging.conf"), atomically: true, encoding: .utf8)

        let mainConfig = """
        Include config.d/*.conf

        Host prod-edge
            HostName 10.0.0.99
        """
        let mainURL = tempDir.appendingPathComponent("config")
        try mainConfig.write(to: mainURL, atomically: true, encoding: .utf8)

        let entries = SSHConfigParser.parseFile(at: mainURL)
        #expect(entries.map(\.alias) == ["staging-k8s", "prod-edge"])
        #expect(entries[0].user == "k8s")
    }

    @Test func buildsOpenSSHArgumentsCorrectly() {
        let groupId = UUID()
        let aliasProfile = TerminalProfile(
            uniqueName: "prod-1",
            groupId: groupId,
            kind: .ssh,
            ssh: SSHConfig(host: "prod-web", port: 2222, username: "ubuntu", useSSHConfigAlias: true)
        )
        let aliasSpec = SSHCommandBuilder.buildLaunchSpec(for: aliasProfile)
        #expect(aliasSpec.executable == "/usr/bin/ssh")
        #expect(aliasSpec.arguments.last == "prod-web")
        #expect(!aliasSpec.arguments.contains("-p"))

        let customProfile = TerminalProfile(
            uniqueName: "custom-1",
            groupId: groupId,
            kind: .ssh,
            ssh: SSHConfig(
                host: "10.0.0.5",
                port: 2200,
                username: "admin",
                identityFile: "~/.ssh/id_custom",
                proxyJump: "jumpbox",
                extraArgs: ["-A"],
                useSSHConfigAlias: false
            )
        )
        let customSpec = SSHCommandBuilder.buildLaunchSpec(for: customProfile)
        #expect(customSpec.executable == "/usr/bin/ssh")
        #expect(customSpec.arguments.contains("ConnectTimeout=10"))
        #expect(customSpec.arguments.contains("ServerAliveInterval=15"))
        #expect(customSpec.arguments.contains("-p"))
        #expect(customSpec.arguments.contains("2200"))
        #expect(customSpec.arguments.contains("-J"))
        #expect(customSpec.arguments.contains("jumpbox"))
        #expect(customSpec.arguments.contains("-A"))
        #expect(customSpec.arguments.last == "admin@10.0.0.5")
    }

    @Test func detectsSSHConnectingVsEstablishedSession() {
        #expect(SSHConnectionStateDetector.hasEstablishedSession(inStrippedText: "") == false)
        #expect(SSHConnectionStateDetector.hasEstablishedSession(
            inStrippedText: "The authenticity of host '192.0.2.30' can't be established.\nAre you sure you want to continue connecting (yes/no/[fingerprint])?"
        ) == false)
        #expect(SSHConnectionStateDetector.hasEstablishedSession(
            inStrippedText: "deploy@192.0.2.30's password: "
        ) == false)
        #expect(SSHConnectionStateDetector.hasEstablishedSession(
            inStrippedText: "Permission denied, please try again.\ndeploy@192.0.2.30's password: "
        ) == false)
        #expect(SSHConnectionStateDetector.hasEstablishedSession(
            inStrippedText: "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\nWARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!\nHost key verification failed."
        ) == false)
        #expect(SSHConnectionStateDetector.hasEstablishedSession(
            inStrippedText: "Connection to 192.0.2.31 closed.\n[zdmcpterm: Connection closed (exit code 255)]"
        ) == false)
        #expect(SSHConnectionStateDetector.hasEstablishedSession(
            inStrippedText: "Welcome to Ubuntu 24.04.1 LTS (GNU/Linux 6.8.0)\ndeploy@db-primary:~$ "
        ) == true)
        #expect(SSHConnectionStateDetector.hasEstablishedSession(
            inStrippedText: "Last login: Thu Nov 26 16:40:00 2026 from 198.51.100.10"
        ) == true)
    }

    @Test func detectsInteractivePromptsAndFatalSSHErrors() {
        #expect(SSHConnectionStateDetector.detectInteractivePrompt(
            inStrippedText: "root@192.0.2.31's password: "
        ) == .password)
        #expect(SSHConnectionStateDetector.detectInteractivePrompt(
            inStrippedText: "Are you sure you want to continue connecting (yes/no/[fingerprint])?"
        ) == .hostKeyVerification)
        #expect(SSHConnectionStateDetector.detectInteractivePrompt(
            inStrippedText: "Enter passphrase for key '/Users/test/.ssh/id_ed25519':"
        ) == .passphrase)
        #expect(SSHConnectionStateDetector.detectInteractivePrompt(
            inStrippedText: "Verification code:"
        ) == .otp)
        #expect(SSHConnectionStateDetector.detectInteractivePrompt(
            inStrippedText: "root@ubuntu:~# "
        ) == nil)

        #expect(SSHConnectionStateDetector.detectFatalError(
            inStrippedText: "WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!\nHost key verification failed."
        ) == .hostKeyChanged)
        #expect(SSHConnectionStateDetector.detectFatalError(
            inStrippedText: "Permission denied (publickey,keyboard-interactive)."
        ) == .permissionDenied)
        #expect(SSHConnectionStateDetector.detectFatalError(
            inStrippedText: "ssh: Could not resolve hostname bad.local: nodename nor servname provided"
        ) == .couldNotResolveHostname)
        #expect(SSHConnectionStateDetector.detectFatalError(
            inStrippedText: "ssh: connect to host 192.0.2.31 port 22: Connection refused"
        ) == nil)
    }
}
