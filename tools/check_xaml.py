#!/usr/bin/env python3
"""Checks the windows' XAML against the code, for machines that cannot run the XAML compiler (it is Windows only):
x:Bind paths, event handlers, resource keys, grid positions. Prints problems; exit code 1 when there are any."""
import glob, re, sys, xml.etree.ElementTree as E
from pathlib import Path
ROOT = Path(__file__).resolve().parent.parent
APP, VMS = ROOT / "src/SwiftGet.App", ROOT / "src/SwiftGet.Presentation"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
cs = {f: Path(f).read_text(encoding="utf-8-sig") for f in glob.glob(f"{VMS}/**/*.cs", recursive=True) + glob.glob(f"{APP}/**/*.cs", recursive=True)
      if "/obj/" not in f and "/bin/" not in f}
members, bases = {}, {}
for text in cs.values():
    heads = list(re.finditer(r"\b(?:class|record|struct)\s+(\w+)", text))
    for i, m in enumerate(heads):
        body = text[m.start(): heads[i + 1].start() if i + 1 < len(heads) else len(text)]
        d = members.setdefault(m[1], {})
        for t, n in re.findall(r"public\s+(?:static\s+|required\s+|override\s+|readonly\s+|partial\s+)*([\w.<>?,\[\] ()]+?)\s+(\w+)\s*(?:\{|=>|=|\(|\n\s*\{)", body): d.setdefault(n, t)
problems = []
keys = set()
for f in [APP / "App.xaml", APP / "Styles/Classic.xaml"]:
    keys |= {e.get(X + "Key") for e in E.parse(f).iter() if e.get(X + "Key")}
builtin = {"DefaultListViewItemStyle", "AccentButtonStyle"}
def check_path(path, vm, where):
    cur = vm
    for part in path.split("."):
        if cur is None or cur not in members: return
        if part not in members[cur]: problems.append(f"{where}: {cur} has no {part} (x:Bind {path})"); return
        t = members[cur][part].strip("?")
        g = re.match(r"(?:ObservableCollection|IReadOnlyList|List)<(\w+)>", t)
        cur = None if g else t.split(".")[-1]
for f in [APP / "MainWindow.xaml", *sorted((APP / "Dialogs").glob("*.xaml"))]:
    root = E.parse(f).getroot()
    code = Path(str(f) + ".cs").read_text(encoding="utf-8-sig")
    local = keys | builtin | {e.get(X + "Key") for e in root.iter() if e.get(X + "Key")}
    cls = f.stem
    def walk(e, scope, grid):
        tag = e.tag.split("}")[-1]
        name = e.get(X + "Name") or tag
        dt = e.get(X + "DataType")
        if dt: scope = dt.split(":")[-1]
        if grid and "." not in tag:
            for axis, count in zip(("Row", "Column"), grid):
                at = int(e.get(f"Grid.{axis}", 0)); span = int(e.get(f"Grid.{axis}Span", 1))
                if at + span > max(count, 1): problems.append(f"{f.name}: {name} is at Grid.{axis} {at} (span {span}) of {count}")
        for a, v in e.attrib.items():
            for m in re.finditer(r"\{x:Bind\s*([^,}]*)", v):
                p = m[1].strip()
                if not p: continue
                fn = re.match(r"controls:UiBrushes\.(\w+)\((.*)\)", p)
                if fn:
                    if fn[1] not in members["UiBrushes"]: problems.append(f"{f.name}: no UiBrushes.{fn[1]}")
                    p = fn[2]
                check_path(p, scope, f"{f.name} <{name} {a.split('}')[-1]}>")
            for m in re.finditer(r"\{(?:Static|Theme)Resource (\w+)\}", v):
                if m[1] not in local: problems.append(f"{f.name}: resource {m[1]} not found")
            if re.fullmatch(r"[A-Z]\w*_\w+", v) and not re.search(rf"\b{v}\(", code): problems.append(f"{f.name}: handler {v} missing")
        rows = cols = 1
        if tag == "Grid":
            for c in e:
                t = c.tag.split("}")[-1]
                if t == "Grid.RowDefinitions": rows = len(c)
                if t == "Grid.ColumnDefinitions": cols = len(c)
        for c in e: walk(c, scope, (rows, cols) if tag == "Grid" else None)
    walk(root, cls, None)
print("\n".join(problems) or "XAML and code agree")
sys.exit(bool(problems))
