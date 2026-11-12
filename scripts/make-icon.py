"""One-off: rasterize ui/public/favicon.svg with headless Chrome (canvas) and pack the PNGs into icon.ico.

usage: make_ico.py <favicon.svg> <chrome.exe> <out icon.ico> <work dir>
"""
import base64
import pathlib
import re
import struct
import subprocess
import sys

svg_path, chrome, out_ico, work = sys.argv[1:5]
work = pathlib.Path(work)
work.mkdir(parents=True, exist_ok=True)
sizes = [16, 20, 24, 32, 40, 48, 64, 256]

svg_b64 = base64.b64encode(pathlib.Path(svg_path).read_bytes()).decode()
page = work / "render.html"
page.write_text(
    """<!doctype html><meta charset="utf-8"><body><script>
const sizes = %s;
const img = new Image();
img.onload = () => {
  for (const s of sizes) {
    const c = document.createElement('canvas');
    c.width = c.height = s;
    const g = c.getContext('2d');
    g.imageSmoothingQuality = 'high';
    g.drawImage(img, 0, 0, s, s);
    const p = document.createElement('pre');
    p.id = 'png' + s;
    p.textContent = c.toDataURL('image/png');
    document.body.appendChild(p);
  }
  document.title = 'done';
};
img.src = 'data:image/svg+xml;base64,%s';
</script>"""
    % (sizes, svg_b64),
    encoding="utf-8",
)

dom = subprocess.run(
    [chrome, "--headless=new", "--disable-gpu", "--virtual-time-budget=8000", "--dump-dom", page.as_uri()],
    capture_output=True,
    text=True,
    encoding="utf-8",
    timeout=120,
).stdout

pngs = []
for s in sizes:
    m = re.search(r'<pre id="png%d">data:image/png;base64,([^<]+)</pre>' % s, dom)
    if not m:
        raise SystemExit(f"no PNG for size {s}; DOM was {len(dom)} chars")
    data = base64.b64decode(m.group(1))
    w, h = struct.unpack(">II", data[16:24])
    assert (w, h) == (s, s), (s, w, h)
    (work / f"{s}.png").write_bytes(data)
    pngs.append((s, data))

# ICO: header, one 16-byte directory entry per image, then the PNG files as they are (Vista and later).
header = struct.pack("<HHH", 0, 1, len(pngs))
offset = 6 + 16 * len(pngs)
entries = b""
for s, data in pngs:
    entries += struct.pack("<BBBBHHII", s % 256, s % 256, 0, 0, 1, 32, len(data), offset)
    offset += len(data)
pathlib.Path(out_ico).write_bytes(header + entries + b"".join(d for _, d in pngs))
print("wrote", out_ico, [(s, len(d)) for s, d in pngs])
