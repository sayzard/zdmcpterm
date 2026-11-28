# Contributing to zdmcpterm

Thank you for your interest in contributing to **zdmcpterm**!

---

## Prerequisites

- **macOS 14.0 (Sonoma)** or newer
- **Xcode 16.3+ / Swift 6.2+** (`swift --version`)

No separate `zig` installation is required — `GhosttyKit` is resolved automatically via Swift Package Manager (`Lakr233/libghostty-spm`).

---

## Local Development & Verification

```bash
# 1. Build the stdio helper (used by integration tests) and run the full test suite
swift build --product zdmcpterm-mcp
swift test

# 2. Build and sign a local release zdmcpterm.app bundle
./scripts/build-app.sh
open build/zdmcpterm.app
```

All pull requests must compile cleanly under **Swift 6 strict concurrency** (`swiftLanguageModes: [.v6]`) and pass `swift test` with zero failures.

---

## Architectural & Security Guidelines

1. **Keep Core Testable in `ZDMCPTermCore`**: Protocol routing, risk classification, SSH parsing, and session state logic belong in `Sources/ZDMCPTermCore` so they can be verified headlessly in `Tests/ZDMCPTermCoreTests`.
2. **Preserve Security Boundaries**:
   - Never weaken `Read-Only` terminal enforcement or `blockedPatterns` precedence.
   - Never couple `SpecialKeyApprovalManager` grants to general `MCPApprovalManager` grants, and never serialize `SpecialKeySlot.value` to disk, logs, or MCP responses.
3. **Internationalization (`en` + `ko`) Parity**:
   - All user-facing strings live in:
     - `Sources/ZDMCPTermCore/Resources/en.lproj/Localizable.strings` (default fallback)
     - `Sources/ZDMCPTermCore/Resources/ko.lproj/Localizable.strings`
   - Whenever you add, rename, or remove a localization key, update **both** files and keep printf format specifiers compatible (use positional specifiers such as `%1$@` and `%2$d` when word order differs). `LocalizationTests` verifies 100% key and format parity automatically during `swift test`.
4. **Documentation Language**:
   - Primary documentation (`README.md`, `docs/ARCHITECTURE_AND_DECISIONS.md`, code comments, commit messages, and PR descriptions) is written in **English**.
   - If a user-facing feature or MCP tool changes, please update `README.md` and `README.ko.md` together.

---

## Pull Request Checklist

- [ ] `swift build --product zdmcpterm-mcp && swift test` passes locally
- [ ] `./scripts/build-app.sh` succeeds cleanly
- [ ] Both `en.lproj/Localizable.strings` and `ko.lproj/Localizable.strings` are updated if UI/router text changed
- [ ] Tests added or updated in `Tests/ZDMCPTermCoreTests` for new behavior
- [ ] No personal file paths, internal hostnames, or credentials included in commits or test fixtures
