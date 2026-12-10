#!/usr/bin/env python3
"""Release notes for one tag: its CHANGELOG.md section, plus what the release contains.

    python .github/scripts/generate_release_notes.py --tag v1.2.3 --output release_notes.md
            [--require-changelog]

--require-changelog fails when CHANGELOG.md has no section for the tag, so a release is never
published without saying what changed: the in-app updater reads the same sections.
"""
from __future__ import annotations

import argparse
import pathlib
import re
import sys

REPO = "ok-oldking/LiveAI"


def changelog_section(changelog: str, version: str) -> str:
    """The `## vX.Y.Z` section of `version`, without its heading."""
    lines = changelog.replace("\r\n", "\n").split("\n")
    wanted = version.lstrip("vV")
    start = None
    for index, line in enumerate(lines):
        if not line.startswith("## "):
            continue
        heading = line[3:].strip().split(" ", 1)[0].strip("[]").lstrip("vV")
        if heading == wanted:
            start = index + 1
        elif start is not None:
            return "\n".join(lines[start:index]).strip()
    return "\n".join(lines[start:]).strip() if start is not None else ""


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--tag", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--require-changelog", action="store_true")
    args = parser.parse_args()

    tag = args.tag.strip()
    if not re.fullmatch(r"v\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?", tag):
        print(f"::error::Tag '{tag}' is not vX.Y.Z or vX.Y.Z-suffix.", file=sys.stderr)
        return 1

    repo_root = pathlib.Path(__file__).resolve().parents[2]
    changelog_path = repo_root / "CHANGELOG.md"
    notes = changelog_section(changelog_path.read_text(encoding="utf-8"), tag) if changelog_path.exists() else ""

    if not notes and args.require_changelog:
        print(f"::error::CHANGELOG.md has no '## {tag}' section. Add one before tagging.", file=sys.stderr)
        return 1

    body = [f"## What changed\n\n{notes or '_No changelog entry._'}\n", "## Downloads\n"]
    body.append(
        f"| File | For |\n| --- | --- |\n"
        f"| `LiveAI-{tag}-setup.exe` | A new install or an upgrade over an existing one |\n"
        f"| `LiveAI-{tag}-update.7z` | What the in-app updater downloads: only the files that changed |\n"
        f"| `LiveAI-{tag}-full.7z` | The whole app, as a portable copy and the updater's fallback |\n"
        f"| `SHA256SUMS.txt` | Hashes of the files above |\n"
    )
    body.append(
        f"\nLiveAI updates itself: open **Settings → About → Updates**. "
        f"See the [changelog](https://github.com/{REPO}/blob/{tag}/CHANGELOG.md) for earlier versions.\n"
    )

    pathlib.Path(args.output).write_text("\n".join(body), encoding="utf-8")
    print(f"Wrote {args.output} for {tag}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
