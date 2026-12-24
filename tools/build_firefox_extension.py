"""Make extension/firefox from extension/chromium (same scripts, Firefox manifest).

    python tools/build_firefox_extension.py
"""
import json
import shutil
from pathlib import Path

root = Path(__file__).resolve().parent.parent / "extension"
src, dst = root / "chromium", root / "firefox"
shutil.rmtree(dst, ignore_errors=True)
shutil.copytree(src, dst)
m = json.loads((src / "manifest.json").read_text(encoding="utf-8"))
m.pop("key", None)
m["background"] = {"scripts": ["background.js"]}
m["browser_specific_settings"] = {"gecko": {"id": "swiftget@swiftget.app", "strict_min_version": "115.0"}}
(dst / "manifest.json").write_text(json.dumps(m, indent=2), encoding="utf-8")
print(f"wrote {dst}")
