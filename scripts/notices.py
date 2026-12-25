#!/usr/bin/env python3
import collections
import json
import pathlib
import re

root = pathlib.Path(__file__).resolve().parent.parent
assets = json.loads((root / "src/Peekbus/obj/project.assets.json").read_text())
store = pathlib.Path(next(iter(assets["packageFolders"])))
build_only = re.compile(r"WebAssembly|BuildServices|ILLink", re.I)
rule = "=" * 78


def read(path):
    text = path.read_bytes().decode("utf-8-sig", "replace").replace("\r\n", "\n").replace("\r", "\n")
    return "\n".join(line.rstrip() for line in text.split("\n")).strip()


def tag(spec, name):
    found = re.search(rf"<{name}[^>]*>(.*?)</{name}>", spec, re.S)
    return " ".join(found[1].split()) if found else ""


packages = collections.defaultdict(list)
notices = {}
angle = ""
for key, library in sorted(assets["libraries"].items(), key=lambda pair: pair[0].lower()):
    if library["type"] != "package" or build_only.search(key):
        continue
    folder = store / library["path"]
    name = key.replace("/", " ")
    spec = read(next(folder.glob("*.nuspec")))
    licence = tag(spec, "license")
    if licence == "LICENSE" and "Angle" in key:
        licence, angle = "BSD-3-Clause", read(folder / "LICENSE")
    if "corefx/blob/master/LICENSE" in tag(spec, "licenseUrl"):
        licence = "MIT"
    if licence.startswith("Apache-2.0"):
        licence = "Apache-2.0"
    if licence not in ("MIT", "Apache-2.0", "BSD-3-Clause"):
        raise SystemExit(f"{name} has a license this script does not know: {licence or 'none'}")
    if not name.startswith("runtime."):
        packages[licence].append(f"{name}\n    {tag(spec, 'copyright') or tag(spec, 'authors')}")
    for file in sorted(folder.iterdir()):
        if re.search(r"third-?party-?notices", file.name, re.I):
            notices.setdefault(read(file), name)

skia = next(text for text, name in notices.items() if "Skia" in name or "HarfBuzz" in name)
apache = re.search(r"^ *Apache License\n +Version 2\.0, January 2004.*?END OF TERMS AND CONDITIONS", skia, re.S | re.M)[0]
mit = """Permission is hereby granted, free of charge, to any person obtaining a copy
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

art = root / "src/Peekbus/Assets"
sections = [
    ("Packages under the MIT License", "\n".join(packages["MIT"]) + "\n\n" + mit),
    ("Packages under the Apache License 2.0", "\n".join(packages["Apache-2.0"]) + "\n\n" + apache),
    ("ANGLE, in the Windows download", "\n".join(packages["BSD-3-Clause"]) + "\n\n" + angle),
    ("Instrument Sans font", read(art / "Fonts/OFL-InstrumentSans.txt")),
    ("Spline Sans Mono font", read(art / "Fonts/OFL-SplineSansMono.txt")),
    ("Lucide icons", read(art / "LICENSE-lucide.txt")),
]
sections += [(f"Notices that come with {name}", text) for text, name in notices.items()]

intro = "Peekbus is under the MIT License, in the file LICENSE. It includes the work of\nothers, listed here with their licenses."
body = "\n\n".join(f"{rule}\n{title}\n{rule}\n\n{text}" for title, text in sections)
(root / "THIRD-PARTY-NOTICES.txt").write_text(f"{intro}\n\n{body}\n", encoding="utf-8")
print("\n".join(title for title, _ in sections))
