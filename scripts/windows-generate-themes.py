#!/usr/bin/env python3
"""Writes the Windows app's theme catalog from the macOS app's GhosttyTheme sources.

The macOS app takes its themes from libghostty-spm's GhosttyTheme (Swift, generated from iTerm2-Color-Schemes).
This reads those Swift files, in the order of ThemeCatalog_Generated.swift (macOS falls back to the first theme),
and writes them as JSON with the licence notice beside it, so both apps offer the same themes.

    scripts/windows-generate-themes.py [path to libghostty-spm]

The default path is the SwiftPM checkout, .build/checkouts/libghostty-spm. Run `swift package resolve` first.
"""
import json
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
SOURCE = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / ".build/checkouts/libghostty-spm"
THEMES = SOURCE / "Sources/GhosttyTheme/Themes"
OUT = ROOT / "windows/src/ZDMCPTerm.Core/Resources"

DEFINITION = re.compile(r"static let (\w+) = GhosttyThemeDefinition\((.*?)\n    \)", re.S)
FIELD = re.compile(r'^\s*(\w+): "((?:[^"\\]|\\.)*)",?$', re.M)
PALETTE = re.compile(r"palette: \[(.*?)\]", re.S)
ENTRY = re.compile(r'(\d+): "([0-9A-Fa-f#]+)"')


def revision() -> str:
    resolved = json.loads((ROOT / "Package.resolved").read_text())
    for pin in resolved["pins"]:
        if pin["identity"] == "libghostty-spm":
            return pin["state"]["revision"]
    raise SystemExit("libghostty-spm is not in Package.resolved")


def main() -> None:
    definitions = {}
    for path in sorted(THEMES.glob("Themes_*.swift")):
        for ident, body in DEFINITION.findall(path.read_text()):
            fields = {key: json.loads(f'"{value}"') for key, value in FIELD.findall(body)}
            palette = PALETTE.search(body)
            fields["palette"] = {int(i): c for i, c in ENTRY.findall(palette.group(1))} if palette else {}
            definitions[ident] = fields
    order = re.findall(r"^\s*\.(\w+),$", (THEMES / "ThemeCatalog_Generated.swift").read_text(), re.M)
    missing = [ident for ident in order if ident not in definitions]
    if missing or len(order) != len(definitions):
        raise SystemExit(f"catalog and definitions differ: {len(order)} listed, {len(definitions)} defined, missing {missing[:5]}")

    themes = []
    for ident in order:
        d = definitions[ident]
        theme = {"name": d["name"], "background": d["background"], "foreground": d["foreground"]}
        for key in ("cursorColor", "cursorText", "selectionBackground", "selectionForeground"):
            if key in d:
                theme[key] = d[key]
        theme["palette"] = {str(i): d["palette"][i] for i in sorted(d["palette"])}
        themes.append(theme)

    OUT.mkdir(parents=True, exist_ok=True)
    catalog = {"source": "libghostty-spm GhosttyTheme", "revision": revision(), "themes": themes}
    (OUT / "ghostty-themes.json").write_text(json.dumps(catalog, ensure_ascii=False, indent=1) + "\n")
    notice = (SOURCE / "Sources/GhosttyTheme/LICENSE").read_text()
    (OUT / "ghostty-themes-LICENSE.txt").write_text(notice)
    print(f"{len(themes)} themes from {revision()[:12]}")


if __name__ == "__main__":
    main()
