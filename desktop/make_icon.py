"""Draws the program's icon and its comparison board.

    python desktop/make_icon.py                   the chosen design (DESIGN below): the two master drawings in
                                                  desktop/icon/ and the icon file desktop/ModelDepot.ico
    python desktop/make_icon.py --board out.png [--designs A,C] [--neighbours icons.json]
                                                  the designs side by side: large on light and dark grounds, at
                                                  64, 32 and 16 px drawn at twice their size, and on a Windows 11
                                                  desktop and taskbar at 150 % and 175 % beside the icons that the
                                                  JSON file lists (see neighbours below)

Each design is a full-bleed square on a 512 grid. Windows program icons use the rounded master: corner radius 22.5 % of
the side, circular arcs, the corners transparent. Every size in the icon file is drawn at its own size by a browser
(Chrome or Edge, headless) from the rounded master, so small sizes are not shrunk from a large picture. The browser is
found in its usual places, or named by the environment variable MODEL_DEPOT_BROWSER.
"""
import base64
import io
import json
import os
import subprocess
import sys
import tempfile

from PIL import Image, ImageChops

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ICO = os.path.join(ROOT, "desktop", "ModelDepot.ico")
MASTERS = os.path.join(ROOT, "desktop", "icon")
FONTS = (("Chivo", os.path.join(ROOT, "web", "fonts", "Chivo-latin.woff2"), "100 900"),
         ("Anaheim", os.path.join(ROOT, "web", "fonts", "Anaheim-latin.woff2"), "400 800"))

GRID = 512
CORNER = 0.225       # corner radius as a share of the side, the rounding rule for Windows program icons
# 100 % to 200 % display scale: small 16-32, taskbar 24-48, desktop 48-96
ICO_SIZES = (256, 128, 96, 84, 80, 72, 64, 60, 56, 48, 42, 40, 36, 32, 30, 28, 24, 20, 16)

C = {"ink": "#161718", "paper": "#f3f3f2", "red": "#e60000", "yellow": "#ffd21a", "concrete": "#e7e8e7",
     "lit": "#34383d", "shade": "#b9bcbe"}

# key: (name, one line for the board, drawing on the 512 grid)
DESIGNS = {
    "A": ("立绘卡", "黄底，墨黑卡框、白色卡面与红色缺角",
          '<rect width="512" height="512" fill="{yellow}"/>'
          '<rect x="128" y="80" width="256" height="352" fill="{ink}"/>'
          '<rect x="160" y="112" width="192" height="216" fill="{paper}"/>'
          '<path d="M288 80H384V176Z" fill="{red}"/>'),
    "B": ("货架", "墨黑底，黄色货架、白色货箱与一只红色货箱",
          '<rect width="512" height="512" fill="{ink}"/>'
          '<rect x="136" y="124" width="120" height="112" fill="{paper}"/>'
          '<rect x="272" y="156" width="104" height="80" fill="{paper}"/>'
          '<rect x="136" y="316" width="96" height="96" fill="{red}"/>'
          '<rect x="248" y="292" width="128" height="120" fill="{paper}"/>'
          '<rect x="88" y="72" width="32" height="376" fill="{yellow}"/>'
          '<rect x="392" y="72" width="32" height="376" fill="{yellow}"/>'
          '<rect x="120" y="236" width="272" height="28" fill="{yellow}"/>'
          '<rect x="120" y="412" width="272" height="28" fill="{yellow}"/>'),
    "C": ("档案柜", "红底，墨黑柜体与两只白色抽屉",
          '<rect width="512" height="512" fill="{red}"/>'
          '<rect x="96" y="64" width="320" height="384" fill="{ink}"/>'
          '<rect x="124" y="92" width="264" height="152" fill="{paper}"/>'
          '<rect x="124" y="268" width="264" height="152" fill="{paper}"/>'
          '<rect x="212" y="124" width="88" height="36" fill="{ink}"/>'
          '<rect x="220" y="192" width="72" height="20" fill="{ink}"/>'
          '<rect x="212" y="300" width="88" height="36" fill="{ink}"/>'
          '<rect x="220" y="368" width="72" height="20" fill="{ink}"/>'),
    "D": ("仓门", "黄底，墨黑门框与半开的卷帘门",
          '<rect width="512" height="512" fill="{yellow}"/>'
          '<path d="M80 448V80H432V448H376V144H136V448Z" fill="{ink}"/>'
          '<rect x="136" y="144" width="240" height="192" fill="{paper}"/>'
          '<rect x="136" y="176" width="240" height="16" fill="{ink}"/>'
          '<rect x="136" y="224" width="240" height="16" fill="{ink}"/>'
          '<rect x="136" y="272" width="240" height="16" fill="{ink}"/>'
          '<rect x="136" y="320" width="240" height="16" fill="{ink}"/>'),
    "E": ("字母 D", "黄底，墨黑几何字母 D，取 DEPOT 的首字母",
          '<rect width="512" height="512" fill="{yellow}"/>'
          '<path d="M120 88H248A168 168 0 0 1 248 424H120ZM192 160V352H248A96 96 0 0 0 248 160Z" '
          'fill="{ink}" fill-rule="evenodd"/>'),
    "F": ("货箱", "墨黑底，等轴测货箱：黄色顶面、白色与浅灰侧面",
          '<rect width="512" height="512" fill="{ink}"/>'
          '<path d="M256 72L416 164L256 256L96 164Z" fill="{yellow}"/>'
          '<path d="M96 164L256 256V440L96 348Z" fill="{paper}"/>'
          '<path d="M416 164L256 256V440L416 348Z" fill="{shade}"/>'),
}
DESIGN = "A"         # the design in use, chosen by the user; the others stay for the comparison board


def body(name):
    return DESIGNS[name][2].format(**C)


def master_svg(name, rounded):
    """The master drawing: a full-bleed square, or the same clipped to the rounded corners."""
    art = body(name)
    if rounded:
        r = GRID * CORNER
        art = ('<defs><clipPath id="md-rounded"><rect width="%d" height="%d" rx="%g"/></clipPath></defs>'
               '<g clip-path="url(#md-rounded)">%s</g>' % (GRID, GRID, r, art))
    return '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 %d %d">%s</svg>' % (GRID, GRID, art)


def data_uri(svg_text):
    return "data:image/svg+xml;base64," + base64.b64encode(svg_text.encode("utf-8")).decode("ascii")


def html_text(text):
    return text.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")


def png_uri(img):
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    return "data:image/png;base64," + base64.b64encode(buf.getvalue()).decode("ascii")


def font_face():
    rules = []
    for family, path, weights in FONTS:
        with open(path, "rb") as f:
            data = base64.b64encode(f.read()).decode("ascii")
        rules.append('@font-face{font-family:"%s";src:url(data:font/woff2;base64,%s) format("woff2");font-weight:%s}'
                     % (family, data, weights))
    return "".join(rules)


def find_browser():
    named = os.environ.get("MODEL_DEPOT_BROWSER")
    if named and os.path.isfile(named):
        return named
    for base in (os.environ.get("ProgramFiles"), os.environ.get("ProgramFiles(x86)"), os.environ.get("LOCALAPPDATA")):
        for rel in (r"Google\Chrome\Application\chrome.exe", r"Microsoft\Edge\Application\msedge.exe"):
            if base and os.path.isfile(os.path.join(base, rel)):
                return os.path.join(base, rel)
    sys.exit("No Chrome or Edge found; name one in MODEL_DEPOT_BROWSER.")


def shoot(html, width, height, out, scale=1.0):
    """A screenshot of the page, width and height in CSS pixels, drawn at the given display scale, on a transparent
    ground."""
    with tempfile.TemporaryDirectory() as tmp:
        page = os.path.join(tmp, "page.html")
        with open(page, "w", encoding="utf-8") as f:
            f.write(html)
        subprocess.run([find_browser(), "--headless=new", "--disable-gpu", "--hide-scrollbars", "--no-first-run",
                        "--no-default-browser-check", "--force-device-scale-factor=%g" % scale,
                        "--default-background-color=00000000", "--allow-file-access-from-files",
                        "--virtual-time-budget=5000", "--user-data-dir=" + os.path.join(tmp, "profile"),
                        "--window-size=%d,%d" % (width, height), "--screenshot=" + out,
                        "file:///" + page.replace("\\", "/")],
                       check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=180)


# ---- the icon file -----------------------------------------------------------------------------------------------

def write_masters(name):
    os.makedirs(MASTERS, exist_ok=True)
    for rounded, file in ((False, "ModelDepot.svg"), (True, "ModelDepot-rounded.svg")):
        with open(os.path.join(MASTERS, file), "w", encoding="utf-8", newline="\n") as f:
            f.write(master_svg(name, rounded) + "\n")
    print("masters written:", MASTERS)


def make_icon(name, out):
    # every size on one page, side by side, cut apart afterwards
    uri = data_uri(master_svg(name, True))
    x, places, parts = 0, [], []
    for size in ICO_SIZES:
        places.append((size, x))
        parts.append('<img src="%s" style="position:absolute;left:%dpx;top:0;width:%dpx;height:%dpx">' % (uri, x, size, size))
        x += size + 8
    html = ("<!doctype html><html><head><style>html,body{margin:0;background:transparent}</style></head>"
            "<body>%s</body></html>" % "".join(parts))
    with tempfile.TemporaryDirectory() as tmp:
        png = os.path.join(tmp, "all.png")
        shoot(html, x, ICO_SIZES[0], png)
        sheet = Image.open(png).convert("RGBA")
        frames = [sheet.crop((left, 0, left + size, size)) for size, left in places]
    frames[0].save(out, format="ICO", sizes=[(s, s) for s in ICO_SIZES], append_images=frames[1:])
    print("icon written:", out)


# ---- the comparison board ----------------------------------------------------------------------------------------

BOARD_WIDTH = 2720               # physical pixels
SHEET_SCALE = 2                  # the candidates are drawn at twice their size
DESKTOP_SCALES = (1.5, 1.75)
GROUND_LIGHT, GROUND_DARK = "#f3f3f2", "#202020"


def read_json(path):
    try:
        with open(os.path.expanduser(path), encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def rounded_png(img, size=256):
    """A full-bleed square picture with the same rounded corners, drawn four times larger and reduced."""
    from PIL import ImageDraw
    big = size * 4
    mask = Image.new("L", (big, big), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, big - 1, big - 1), radius=big * CORNER, fill=255)
    out = img.convert("RGBA").resize((size, size), Image.Resampling.LANCZOS)
    out.putalpha(mask.resize((size, size), Image.Resampling.LANCZOS))
    return out


def neighbours(path):
    """The icons shown beside the candidates, from a JSON file:
        icons     [{key, label, path, repo?, round?}]: path is relative to the repository that the registry file names
                  by repo, or a path of its own; an .ico or a picture with round: true gets the rounded corners
        registry  a JSON file of repository folders by name
        desktop   rows of keys as the icons stand on the desktop; null is the candidate
        taskbar   keys in taskbar order; null is the candidate
        running   keys marked as running on the taskbar
        note      a line beside the desktop heading
    Without the file the candidate stands alone. Returns the settings with found: key -> (label, image uri)."""
    conf = read_json(path) if path else {}
    registry = read_json(conf["registry"]) if conf.get("registry") else {}
    found = {}
    for item in conf.get("icons", []):
        base = registry.get(item["repo"]) if item.get("repo") else None
        file = os.path.join(base, *item["path"].split("/")) if base else os.path.expanduser(item["path"])
        if not os.path.isfile(file):
            continue
        if file.lower().endswith(".svg"):
            with open(file, encoding="utf-8") as f:
                uri = data_uri(f.read())
        else:
            img = Image.open(file)
            if file.lower().endswith(".ico"):
                img.size = max(img.info.get("sizes") or [img.size])
            uri = png_uri(rounded_png(img) if item.get("round") else img.convert("RGBA"))
        found[item["key"]] = (item.get("label", item["key"]), uri)
    return {"found": found, "wanted": [i.get("label", i["key"]) for i in conf.get("icons", [])],
            "desktop": conf.get("desktop") or [[None]], "taskbar": conf.get("taskbar") or [None],
            "running": conf.get("running") or [None], "note": conf.get("note", "")}


def wallpaper_uri():
    try:
        import winreg
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Control Panel\Desktop") as key:
            path = winreg.QueryValueEx(key, "WallPaper")[0]
        if path and os.path.isfile(path):
            return "file:///" + path.replace("\\", "/")
    except OSError:
        pass
    return None


BOARD_CSS = ("html,body{margin:0}body{background:%s;color:#161718;font-family:'Microsoft YaHei UI','Segoe UI',sans-serif}"
             % GROUND_LIGHT)


def sheet_html(names, width):
    cells = []
    for name in names:
        title, line = DESIGNS[name][0], DESIGNS[name][1]
        uri = data_uri(master_svg(name, True))
        smalls = "".join('<figure><img src="%s" style="width:%dpx;height:%dpx"><figcaption>%d</figcaption></figure>'
                         % (uri, s, s, s) for s in (64, 32, 16))
        cells.append('<section><h2><b>%s</b>%s</h2><p>%s</p>'
                     '<div class="pair"><div class="g l"><img class="big" src="%s"></div><div class="g d"><img class="big" src="%s"></div></div>'
                     '<div class="pair"><div class="s l">%s</div><div class="s d">%s</div></div></section>'
                     % (name, title, line, uri, uri, smalls, smalls))
    css = (BOARD_CSS +
           "body{width:%dpx;padding:40px;box-sizing:border-box}"
           "header h1{margin:0;font-size:30px;font-weight:700}header p{margin:6px 0 0;font-size:16px;color:#585b5e}"
           ".grid{display:grid;grid-template-columns:repeat(2,620px);justify-content:space-between;gap:44px 0;margin-top:36px}"
           "h2{margin:0;font-size:22px;font-weight:700;display:flex;gap:12px;align-items:baseline}"
           "h2 b{font:800 26px Anaheim,'Segoe UI',sans-serif;background:#161718;color:#f4f4f3;padding:0 10px}"
           "section p{margin:6px 0 14px;font-size:15px;color:#393b3d}"
           ".pair{display:grid;grid-template-columns:304px 304px;gap:12px;margin-top:12px}"
           ".g{height:304px;display:flex;align-items:center;justify-content:center}.big{width:256px;height:256px}"
           ".l{background:#e7e8e7}.d{background:%s}"
           ".s{height:132px;display:flex;align-items:flex-end;justify-content:center;gap:28px;padding-bottom:12px;box-sizing:border-box}"
           "figure{margin:0;display:flex;flex-direction:column;align-items:center;gap:8px}"
           "figcaption{font:600 13px Anaheim,'Segoe UI',sans-serif;letter-spacing:.08em;color:#66696c}.d figcaption{color:#a3a6a9}"
           % (width, GROUND_DARK))
    height = 200 + -(-len(names) // 2) * 620      # generous; the board trims the empty bottom
    html = ("<!doctype html><html><head><style>%s%s</style></head><body><header><h1>Model Depot 程序图标候选</h1>"
            "<p>满幅 512 网格，圆角半径为边长的 22.5%%。大图为 512 像素；小尺寸按 2 倍像素绘制。</p></header>"
            "<div class=\"grid\">%s</div></body></html>" % (font_face(), css, "".join(cells)))
    return html, height


def desktop_html(names, scale, width, near, wall):
    """A Windows 11 desktop and dark taskbar at the given scale; sizes are in logical pixels."""
    found = near["found"]

    def icon(slug, name, size):
        if slug is None:
            return '<img src="%s" style="width:%dpx;height:%dpx">' % (data_uri(master_svg(name, True)), size, size)
        if slug in found:
            return '<img src="%s" style="width:%dpx;height:%dpx">' % (found[slug][1], size, size)
        return '<i style="width:%dpx;height:%dpx"></i>' % (size, size)

    def label(slug):
        return "Model Depot" if slug is None else found.get(slug, (slug,))[0]

    blocks = []
    for name in names:
        rows = "".join('<div class="row">%s</div>' % "".join(
            '<div class="cell">%s<span>%s</span></div>' % (icon(slug, name, 48), label(slug)) for slug in row)
            for row in near["desktop"])
        blocks.append('<div class="block"><h3>%s</h3>%s</div>' % (name, rows))
    bars = []
    for name in names:
        buttons = "".join('<div class="btn%s">%s</div>' % (" run" if slug in near["running"] else "", icon(slug, name, 24))
                          for slug in near["taskbar"])
        bars.append('<div class="barrow"><h3>%s</h3><div class="bar"><div class="btn start"><b></b><b></b><b></b><b></b></div>%s</div></div>'
                    % (name, buttons))
    ground = ("background:#3a1f5c url('%s') center/cover" % wall) if wall else "background:linear-gradient(135deg,#2b1a4f,#7a1f6b)"
    css = (BOARD_CSS +
           "body{width:%dpx;padding:28px 24px 36px;box-sizing:border-box}"
           "h1{margin:0 0 16px;font-size:20px;font-weight:700}h1 small{margin-left:16px;font-size:14px;font-weight:400;color:#585b5e}"
           ".wall{%s;padding:20px 16px 24px;display:flex;flex-direction:column;gap:22px}"
           ".blocks{display:flex;justify-content:space-between;gap:8px}"
           "h3{margin:0 0 4px;font:800 16px Anaheim,'Segoe UI',sans-serif;color:#fff;text-shadow:0 1px 2px rgba(0,0,0,.7)}"
           ".row{display:flex}.cell{width:75px;height:99px;display:flex;flex-direction:column;align-items:center;padding-top:4px;box-sizing:border-box}"
           ".cell span{margin-top:4px;width:66px;text-align:center;font:400 12px/16px 'Segoe UI',sans-serif;color:#fff;"
           "text-shadow:0 0 2px rgba(0,0,0,.9),0 1px 2px rgba(0,0,0,.8);overflow-wrap:break-word}"
           ".cell i,.btn i{display:block;background:rgba(255,255,255,.2)}"
           ".barrow{display:flex;align-items:center;gap:12px}.barrow h3{width:20px;margin:0}"
           ".bar{flex:1;height:48px;background:rgba(28,28,28,.86);backdrop-filter:blur(30px);display:flex;align-items:center;"
           "justify-content:center;gap:4px;border-top:1px solid rgba(255,255,255,.08)}"
           ".btn{position:relative;width:40px;height:40px;display:flex;align-items:center;justify-content:center;border-radius:4px}"
           ".btn.run::after{content:'';position:absolute;bottom:2px;left:17px;width:6px;height:3px;border-radius:2px;background:#9d9d9d}"
           ".start{display:grid;grid-template-columns:10px 10px;gap:1px;align-content:center;justify-content:center}"
           ".start b{width:10px;height:10px;background:#4cc2ff;display:block}"
           % (width, ground))
    html = ("<!doctype html><html><head><style>%s%s</style></head><body><h1>Windows 11 桌面与任务栏 · 显示缩放 %d%%"
            "<small>%s</small></h1><div class=\"wall\"><div class=\"blocks\">%s</div>%s</div></body></html>"
            % (font_face(), css, round(scale * 100), html_text(near["note"]), "".join(blocks), "".join(bars)))
    height = 400 + len(names) * 70                # generous; the board trims the empty bottom
    return html, height


def trim(img, pad):
    """The picture without the empty ground below its content, keeping pad pixels."""
    ground = Image.new("RGBA", img.size, GROUND_LIGHT)
    box = ImageChops.difference(img, ground).convert("L").point(lambda v: 255 if v > 8 else 0).getbbox()
    return img.crop((0, 0, img.width, min(img.height, box[3] + pad))) if box else img


def make_board(out, names=None, neighbours_file=None):
    names = names or list(DESIGNS)
    near, wall = neighbours(neighbours_file), wallpaper_uri()
    parts = []
    with tempfile.TemporaryDirectory() as tmp:
        html, height = sheet_html(names, BOARD_WIDTH // SHEET_SCALE)
        png = os.path.join(tmp, "sheet.png")
        shoot(html, BOARD_WIDTH // SHEET_SCALE, height, png, SHEET_SCALE)
        parts.append(trim(Image.open(png).convert("RGBA"), 40 * SHEET_SCALE))
        for scale in DESKTOP_SCALES:
            width = int(BOARD_WIDTH / scale)
            html, height = desktop_html(names, scale, width, near, wall)
            png = os.path.join(tmp, "desktop-%g.png" % scale)
            shoot(html, width, height, png, scale)
            parts.append(trim(Image.open(png).convert("RGBA"), round(36 * scale)))
    board = Image.new("RGBA", (BOARD_WIDTH, sum(p.height for p in parts)), GROUND_LIGHT)
    y = 0
    for part in parts:
        board.alpha_composite(part, (0, y))
        y += part.height
    board.convert("RGB").save(out, optimize=True)
    found = {label for label, _uri in near["found"].values()}
    missing = [label for label in near["wanted"] if label not in found]
    print("board written:", out, board.size, ("(not found: %s)" % ", ".join(missing)) if missing else "")


if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description="Draw the program's icon, or the comparison board of the designs.")
    parser.add_argument("--board", metavar="OUT.png", help="draw the comparison board instead of the icon")
    parser.add_argument("--designs", metavar="A,C", help="only these designs on the board")
    parser.add_argument("--neighbours", metavar="FILE.json", help="the icons shown beside the candidates (see neighbours)")
    args = parser.parse_args()
    if args.board:
        make_board(os.path.abspath(args.board), args.designs.split(",") if args.designs else None, args.neighbours)
    else:
        write_masters(DESIGN)
        make_icon(DESIGN, ICO)
