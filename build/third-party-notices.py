#!/usr/bin/env python3
"""Writes THIRD-PARTY-NOTICES.txt: the licenses of the software shipped inside the LogLens archives.

    python3 build/third-party-notices.py

Run it after `dotnet restore` (or a build) whenever a package reference or the .NET version changes,
and commit the result. It reads the packages the shipped programs use (LogLens.Cli, LogLens.Gui,
tools/LogGen) from their obj/project.assets.json, and the license texts from the NuGet cache:
the notice files the packages carry, the .NET runtime's THIRD-PARTY-NOTICES.TXT, and the texts kept
in build/licenses/ for packages that do not carry one.
"""
import glob
import hashlib
import html
import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SHIPPED = ["src/LogLens.Cli", "src/LogLens.Gui", "tools/LogGen"]
NUGET = os.environ.get("NUGET_PACKAGES", os.path.expanduser("~/.nuget/packages"))
OUT = os.path.join(ROOT, "THIRD-PARTY-NOTICES.txt")
# Notice files a package carries, in the order they are looked for.
NOTICE_NAMES = ["THIRD-PARTY-NOTICES.txt", "THIRD-PARTY-NOTICES.TXT", "LICENSE", "LICENSE.txt"]

MIT_TEXT = """Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE."""


def packages():
    found = {}
    for project in SHIPPED:
        assets = os.path.join(ROOT, project, "obj", "project.assets.json")
        if not os.path.exists(assets):
            sys.exit(f"{assets} is missing: run `dotnet restore LogLens.slnx` first")
        with open(assets, encoding="utf-8") as f:
            for key, lib in json.load(f)["libraries"].items():
                if lib.get("type") == "package":
                    name, version = key.split("/")
                    found[name] = version
    return sorted(found.items(), key=lambda p: p[0].lower())


def nuspec_field(text, tag):
    m = re.search(rf"<{tag}[^>]*>([^<]*)<", text)
    return html.unescape(m.group(1).strip()) if m else ""


def runtime_notices():
    """The .NET runtime is shipped inside the self-contained programs."""
    candidates = glob.glob(os.path.join(NUGET, "microsoft.netcore.app.runtime.*", "*", "THIRD-PARTY-NOTICES.TXT"))
    if not candidates:
        sys.exit("the .NET runtime pack is not in the NuGet cache: run build/package.sh once first")
    def version_key(path):
        return [int(p) if p.isdigit() else p for p in re.split(r"[.\-]", path.split(os.sep)[-2])]
    return max(candidates, key=version_key)


def main():
    entries, texts, seen = [], [], set()
    for name, version in packages():
        folder = os.path.join(NUGET, name.lower(), version)
        spec = glob.glob(os.path.join(folder, "*.nuspec"))
        if not spec:
            sys.exit(f"{name} {version} is not in the NuGet cache: run `dotnet restore LogLens.slnx` first")
        with open(spec[0], encoding="utf-8", errors="replace") as f:
            s = f.read()
        license = nuspec_field(s, "license") or "see the notice below"
        copyright = nuspec_field(s, "copyright") or nuspec_field(s, "authors")
        url = nuspec_field(s, "projectUrl") or nuspec_field(s, "repository")
        entries.append((name, version, license, copyright, url))
        notice = next((os.path.join(folder, n) for n in NOTICE_NAMES if os.path.exists(os.path.join(folder, n))), None)
        kept = os.path.join(ROOT, "build", "licenses", name + ".txt")
        if license != "MIT" and notice is None and os.path.exists(kept):
            notice = kept
        if license != "MIT" and notice is None:
            sys.exit(f"{name} is not MIT and carries no license text: add build/licenses/{name}.txt")
        if notice and (license != "MIT" or "THIRD-PARTY" in notice.upper()):
            with open(notice, encoding="utf-8", errors="replace") as f:
                body = f.read().strip()
            digest = hashlib.sha256(body.encode()).hexdigest()
            if digest in seen:
                continue
            seen.add(digest)
            texts.append((name, body))

    out = ["LogLens third-party notices", "===========================", "",
           "LogLens is released under the MIT License (see LICENSE). The programs in this archive also",
           "contain the software listed below, each under its own license. The license texts follow.", "",
           "Packages", "--------", ""]
    for name, version, license, copyright, url in entries:
        out.append(f"{name} {version}")
        out.append(f"  License: {license}")
        if copyright:
            out.append(f"  {copyright}")
        if url:
            out.append(f"  {url}")
        out.append("")
    out += ["The MIT License", "---------------", "",
            "The packages above marked MIT are under this license, with the copyright notice shown for each:", "",
            MIT_TEXT, ""]
    for name, body in texts:
        out += ["", "=" * 78, f"Notices and license of {name}", "=" * 78, "", body, ""]
    with open(runtime_notices(), encoding="utf-8", errors="replace") as f:
        body = f.read().strip()
    out += ["", "=" * 78, ".NET runtime (contained in the self-contained programs)", "=" * 78, "", body, ""]
    with open(OUT, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(out))
    print(f"wrote {OUT}: {len(entries)} packages, {len(texts)} notice files")


if __name__ == "__main__":
    main()
