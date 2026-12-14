#!/usr/bin/env python3
"""What a release brings to Heavy apps, for its release notes.

    scripts/heavy-apps-notes.py 1.6

Reads shared/heavy-apps/heavy-apps.json and lists, for each platform, the apps,
tips and one-click fixes whose `since` is that release. Support grows by
release, so this is the "now supports" part of each update's notes.
"""
import json
import pathlib
import sys

PLATFORMS = {"mac": "Mac", "windows": "Windows", "web": "Chrome"}


def shown(app, key):
    """Whether the app has a row there: it, or one of its fixes, is confirmed (as in the apps)."""
    return key in app.get("checked", {}) or any(key in s.get("checked", {}) for s in app.get("storage", []))


def notes(sheet, release):
    lines = []
    new_apps = [a["name"] for a in sheet["apps"] if a.get("since") == release]
    if new_apps:
        lines.append(f"New apps: {', '.join(new_apps)}.")
    for key, label in PLATFORMS.items():
        found = []
        for app in sheet["apps"]:
            if not shown(app, key):
                continue  # a tip or fix with no row to show it on waits with the row
            if app.get("checked", {}).get(key, {}).get("since") == release:
                found.append(f"{app['name']} recognised")
            tips = [t for t in app.get("tips", []) if t.get("checked", {}).get(key, {}).get("since") == release]
            if tips:
                found.append(f"{app['name']}: {len(tips)} {'tip' if len(tips) == 1 else 'tips'}")
            fixes = [s["title"] for s in app.get("storage", []) if s.get("checked", {}).get(key, {}).get("since") == release]
            if fixes:
                found.append(f"{app['name']}: clear {', '.join(f.lower() for f in fixes)} in one click")
        if found:
            lines.append(f"{label}: " + "; ".join(found) + ".")
    return lines


def main():
    if len(sys.argv) != 2:
        sys.exit("usage: heavy-apps-notes.py <release, such as 1.6>")
    path = pathlib.Path(__file__).resolve().parent.parent / "shared" / "heavy-apps" / "heavy-apps.json"
    lines = notes(json.loads(path.read_text()), sys.argv[1])
    print("\n".join(lines) if lines else f"Nothing in Heavy apps is marked since {sys.argv[1]}.")


if __name__ == "__main__":
    main()
