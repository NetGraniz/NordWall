"""Build the static NordWall catalog from the current wallpaper sources.

Local preview: python website/build.py && python -m http.server 8000 -d _site
Requires: pip install playwright && playwright install chromium
"""
from hashlib import sha256
from pathlib import Path
import json
import re
import shutil

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "Nordwall" / "wallpapers"
OUTPUT = ROOT / "_site"

def build():
    files = sorted(
        (p for p in SOURCE.iterdir()
         if p.is_file() and not p.is_symlink()
         and p.suffix.lower() in {".html", ".htm"}
         and p.stem.lower() != "index"),
        key=lambda p: [
            (0, int(s)) if s.isdigit() else (1, s.lower())
            for s in re.split(r"(\d+)", p.name)
        ],
    )
    if not files:
        raise RuntimeError("No HTML wallpapers found")
    if OUTPUT.exists():
        shutil.rmtree(OUTPUT)
    (OUTPUT / "wallpapers").mkdir(parents=True)
    (OUTPUT / "previews").mkdir()
    shutil.copyfile(ROOT / "website" / "index.html", OUTPUT / "index.html")
    (OUTPUT / ".nojekyll").touch()
    catalog = []

    with sync_playwright() as p:
        browser = p.chromium.launch()
        try:
            for source in files:
                data = source.read_bytes()
                revision = sha256(data).hexdigest()[:16]
                destination = OUTPUT / "wallpapers" / source.name
                destination.write_bytes(data)
                preview = source.name + ".jpg"
                context = browser.new_context(
                    viewport={"width": 960, "height": 540},
                    device_scale_factor=1,
                    service_workers="block",
                    accept_downloads=False,
                )
                # Wallpapers are designed for offline use. Do not fetch remote assets.
                context.route("**/*", lambda route: (
                    route.abort() if route.request.url.startswith(("http:", "https:"))
                    else route.continue_()
                ))
                try:
                    page = context.new_page()
                    page.set_default_timeout(10000)
                    page.goto(destination.as_uri(), wait_until="load")
                    page.wait_for_timeout(800)
                    name = re.sub(r"^ASCII\s*/\s*", "", page.title(), flags=re.I).strip()
                    page.screenshot(
                        path=str(OUTPUT / "previews" / preview),
                        type="jpeg", quality=78, timeout=10000,
                    )
                    catalog.append({
                        "name": name or source.stem,
                        "file": source.name,
                        "preview": preview,
                        "revision": revision,
                    })
                    print("Generated:", source.name, flush=True)
                finally:
                    context.close()
        finally:
            browser.close()

    (OUTPUT / "catalog.json").write_text(
        json.dumps(catalog, ensure_ascii=False, separators=(",", ":")),
        encoding="utf-8",
    )
    print(f"Generated {len(catalog)} wallpapers")

if __name__ == "__main__":
    build()
