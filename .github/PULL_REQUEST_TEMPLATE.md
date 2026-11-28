## Summary

<!-- Briefly describe what this PR changes and why. -->

## Verification

- [ ] `swift build --product zdmcpterm-mcp && swift test` passes
- [ ] `./scripts/build-app.sh` succeeds cleanly
- [ ] `en.lproj` and `ko.lproj` string tables updated in parity (if UI/router strings changed)
- [ ] Security invariants preserved (`Read-Only` lock, `blockedPatterns`, RAM-only Special Keys isolation)
