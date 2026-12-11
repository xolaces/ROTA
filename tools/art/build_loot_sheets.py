#!/usr/bin/env python3
"""Loot sheets for world raids: one tall picture per raid and difficulty.

Everything on a sheet is read from the shipped content, so a sheet cannot promise something the
game does not pay. Nothing is drawn here: the boss is its splash, the loot is its icon, the type is
the game's own Barlow. This file only lays them out, and Chrome takes the picture.

One template for every raid: the art fades to black and the rest is neutral (owner, 2026-12-10). Only
the art, the icons, the stat numbers and the difficulty badge bring colour.

    python tools/art/build_loot_sheets.py                     every world raid, every difficulty
    python tools/art/build_loot_sheets.py raid_malachar       one raid
    python tools/art/build_loot_sheets.py --out DIR           somewhere else

Run it again after changing loot_tables.json. Sheets are staged, not shipped: the owner looks first.
More rungs make a taller sheet, so later years need no change here (docs/design/WORLD_LADDER_GROWTH.md).
"""
import argparse
import html
import json
import pathlib
import re
import subprocess
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
CONTENT = ROOT / "src" / "ROTA.Api" / "content"
ICONS = ROOT / "assets" / "icons"
FONTS = pathlib.Path(r"C:\Dev\ROTA.Client6\Assets\ROTA.Client\Resources\Fonts")
DEFAULT_OUT = pathlib.Path(r"C:\Dev\ROTA-art-incoming\sheets")
BROWSERS = [
    pathlib.Path(r"C:\Program Files\Google\Chrome\Application\chrome.exe"),
    pathlib.Path(r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"),
]
WIDTH = 1200

# The symbols at the top of the points columns are existing magic art, picked because it already wears
# the colour the Profile page gives that stat.
POINTS_ART = "magic_pinnacle_5000"
STATS = [("attackPoints", "Attack", "magic_one_true_swing", "#e36a6a"),
         ("defensePoints", "Defense", "magic_the_long_watch", "#8fa4bd"),
         ("discernmentPoints", "Discernment", "magic_veiled_eye", "#b48be0")]

# The poster lettering: the narrow cut of the game's own Barlow, bold and upright, one flat colour
# (owner, 2026-12-10). Open licence (OFL), fetched from Google Fonts when the sheet is drawn.
LETTERING = "Barlow Condensed"

# The client's difficulty colours. A Normal sheet wears no badge.
DIFFICULTY = {"Normal": "#4bac58", "Hard": "#d2a241", "Legendary": "#e8785a", "Nightmare": "#c896f0"}

# The client's rarity colours (Theme.uss, .rarity-swatch--*).
RARITY = {"Grey": "#a6a6ac", "White": "#f0f0f0", "Green": "#4bac58",
          "Blue": "#3a8ed0", "Purple": "#b266e4", "Orange": "#e49630"}

# RaidService.TierMultipliers.
PLACES = [("1st", "×1.5"), ("2nd", "×1.25"), ("3rd", "×1.15"), ("Top 10", "×1.1"), ("Everyone", "×1")]

# Drops that get a number column, because they are on most rungs.
COLUMNS = ["mat_iron_shard", "statbag_minor", "statbag_major"]


def load(name):
    return json.loads((CONTENT / name).read_text(encoding="utf8"))


def icon(stem):
    hits = [p for p in ICONS.rglob(stem + ".png") if "placeholder" not in p.parts]
    if not hits:
        raise SystemExit("no art for " + stem)
    return hits[0].as_uri()


def pct(chance):
    p = chance * 100
    if p >= 10:
        return "%d%%" % round(p)
    return ("%.*f" % (2 if p < 1 else 1, p)).rstrip("0").rstrip(".") + "%"


def short(n):
    for size, letter in ((10 ** 12, "T"), (10 ** 9, "B"), (10 ** 6, "M"), (10 ** 3, "K")):
        if n >= size:
            return ("%.2f" % (n / size)).rstrip("0").rstrip(".") + letter
    return str(n)


def drops(rung):
    """(id, quantity, chance) for every rolled drop on a rung, whatever kind it is."""
    out = []
    for key, idkey in (("itemDrops", "itemId"), ("magicDrops", "magicId"), ("unitDrops", "unitId"),
                       ("legionDrops", "legionId"), ("gearDrops", "gearDefinitionId")):
        for d in rung.get(key) or []:
            # Gear is guaranteed at its rung; the rest roll.
            out.append((d[idkey], d.get("quantity", 1), 1.0 if key == "gearDrops" else d["chance"]))
    return out


def names():
    n = {}
    for f in ("items.json", "magics.json", "units.json", "legions.json", "gear.json"):
        for x in load(f):
            n[x["id"]] = (x["name"], x.get("rarity", "Grey"), x.get("artKey") or x["id"], x.get("statPointsOnUse") or 0)
    return n


def steps(rungs, news):
    """The ladder cut into steps, one per size of skill point pay. A step that brings no new prize joins
    the one below it, so every step on the sheet has something to show for it."""
    out = []
    for n, r in enumerate(rungs):
        if not out or r["unassignedStatPoints"] != rungs[n - 1]["unassignedStatPoints"]:
            out.append([])
        out[-1].append(n)
    merged = out[:1]
    for s in out[1:]:
        if any(news[n] for n in s):
            merged.append(s)
        else:
            merged[-1] = merged[-1] + s
    return merged


def title(name):
    """The boss's name on one line, as large as the sheet allows."""
    return '<h1 style="font-size:%dpx">%s</h1>' % (min(176, int(1090 / (.46 * len(name)))), html.escape(name))


def build(raid, table, difficulty, defs):
    rungs = sorted(table["difficulties"][difficulty]["thresholdRewards"], key=lambda r: r["damageThreshold"])
    by_rung = [drops(r) for r in rungs]
    on_hit = table["difficulties"][difficulty].get("onHitDrops") or []
    columns = [c for c in COLUMNS if any(c == d[0] for b in by_rung for d in b)]

    def art(i):
        return icon(defs[i][2])

    def prize(i, lines, size):
        name, rarity, _, _ = defs[i]
        return ('<div class="prize %s" style="--r:%s"><img src="%s"><b>%s</b><span>%s</span></div>'
                % (size, RARITY[rarity], art(i), html.escape(name), "".join("<s>%s</s>" % x for x in lines)))

    # Every rung each prize sits on, and the rung where it is new.
    where = {}
    for n, b in enumerate(by_rung):
        for i, q, ch in b:
            where.setdefault(i, []).append((n, q, ch))
    news = [[] for _ in rungs]
    for i, spots in where.items():
        if spots[0][0] > 0:
            news[spots[0][0]].append(i)

    sections, sp_total = [], 0
    blocks = steps(rungs, news)
    for k, block in enumerate(blocks):
        last = k == len(blocks) - 1
        rows = []
        for n in block:
            r, found = rungs[n], {i: (q, c) for i, q, c in by_rung[n]}
            sp_total += r["unassignedStatPoints"]
            cells = ['<i class="dmg">%s</i>' % format(r["damageThreshold"], ","),
                     '<i class="sp">+%d</i><i class="total">%d</i>' % (r["unassignedStatPoints"], sp_total)]
            for key, _, _, colour in STATS:
                cells.append('<i class="stat" style="color:%s">%s</i>' % (colour, "+%d" % r[key] if r[key] else ""))
            for c in columns:
                q, ch = found.get(c, (0, 0))
                many = any(d[1] > 1 for x in by_rung for d in x if d[0] == c)
                cells.append('<i class="%s">%s%s</i>' % ("qty" if many else "ch", "<b>%d</b>" % q if many and q else "",
                                                         pct(ch) if ch else ""))
            rows.append('<div class="row">%s</div>' % "".join(cells))

        fresh = [i for n in block for i in news[n]]
        tiles, head = [], ""
        if k == 0:
            head = "<h3>Every hit</h3>" if on_hit else ""
            tiles = [(d["itemId"], [pct(d["chance"])]) for d in on_hit]
        for i in fresh:
            if i in columns:
                tiles.append((i, ['<img src="%s">%d' % (icon(POINTS_ART), defs[i][3])] if defs[i][3] else []))
            else:
                tiles.append((i, ["<u>%s</u>%s" % (short(rungs[n]["damageThreshold"]), pct(ch)) for n, _, ch in where[i]]))
        size = "huge" if len(tiles) == 1 else "big" if len(tiles) == 2 else "small"
        sections.append('<section class="%s"><div class="rows">%s</div><div class="prizes">%s<div class="shelf">%s</div></div></section>'
                        % ("summit" if last else "", "".join(rows), head,
                           "".join(prize(i, lines, size) for i, lines in tiles)))

    heads = '<i class="dmg">Damage</i><i class="pts"><img src="%s">Skill points<br>and total</i>' % icon(POINTS_ART)
    heads += "".join('<i class="stat"><img src="%s">%s</i>' % (icon(a), n) for _, n, a, _ in STATS)
    for c in columns:
        many = any(q > 1 for _, q, _ in where[c])
        heads += '<i class="%s"><img src="%s">%s</i>' % ("qty" if many else "ch", art(c), html.escape(defs[c][0]))

    def total(art_uri, value):
        return '<div class="sum"><img src="%s"><em>%s</em></div>' % (art_uri, value)

    # Pictures and numbers only: every one of these is named higher up the sheet.
    totals = total(icon(POINTS_ART), sp_total)
    totals += "".join(total(icon(a), sum(r[k] for r in rungs)) for k, _, a, _ in STATS if any(r[k] for r in rungs))
    for c in columns:
        totals += total(art(c), "~%d" % round(sum(q * ch for _, q, ch in where[c])))
    # A prize that sits on several rungs gets its chance over the whole climb.
    for i, spots in where.items():
        if i not in columns and len(spots) > 1:
            miss = 1.0
            for _, _, ch in spots:
                miss *= 1 - ch
            totals += total(art(i), pct(1 - miss))
    places = "".join('<div class="p%d"><span>%s</span><b>%s</b></div>' % (n, a, b) for n, (a, b) in enumerate(PLACES))

    return PAGE % dict(f=FONTS.as_uri(), w=WIDTH, splash=(ICONS / "splash" / (raid["artKey"] + ".jpg")).as_uri(),
                       lettering=LETTERING, link=LETTERING.replace(" ", "+"), title=title(raid["name"]),
                       stamp="" if difficulty == "Normal" else '<div class="stamp">%s</div>' % difficulty,
                       stampcol=DIFFICULTY[difficulty], days=raid["timerHours"] // 24, heads=heads,
                       sections="".join(sections), totals=totals, places=places)


PAGE = """<!doctype html><meta charset="utf8">
<link rel="stylesheet" href="https://fonts.googleapis.com/css2?family=%(link)s:wght@700&display=block"><style>
@font-face{font-family:B;src:url('%(f)s/Barlow-Medium.ttf');font-weight:500}
@font-face{font-family:B;src:url('%(f)s/Barlow-SemiBold.ttf');font-weight:600}
@font-face{font-family:B;src:url('%(f)s/Barlow-Bold.ttf');font-weight:700}
*{box-sizing:border-box;margin:0}i,em,s{font-style:normal;text-decoration:none}
html{background:#000}
body{--panel:#121212;--bone:#ede6d8;--ochre:#dca94a;--ink:#0b0b0b;
     position:relative;z-index:0;width:%(w)dpx;background:#000;color:var(--bone);
     font:500 19px/1.25 B;font-variant-numeric:tabular-nums;overflow:hidden}
.hero{position:absolute;z-index:-1;left:0;right:0;top:0;height:900px;background:linear-gradient(transparent 50%%,rgba(0,0,0,.55) 74%%,#000 92%%),url('%(splash)s') center top/1350px auto no-repeat}
.name{position:relative;height:836px;display:flex;flex-direction:column;justify-content:flex-end;align-items:center}
h1{font-family:'%(lettering)s';font-weight:700;line-height:.8;letter-spacing:.01em;text-align:center;text-transform:uppercase;color:var(--bone);white-space:nowrap}
.kind{margin:26px 0 22px;font-weight:600;font-size:23px}
.stamp{position:absolute;right:0;top:44px;padding:11px 30px 14px 26px;font:700 42px/1 '%(lettering)s';text-transform:uppercase;letter-spacing:.02em;
       color:var(--ink);background:%(stampcol)s}
.row,.heads{display:flex;align-items:center}
.row>i,.heads>i{text-align:center;flex:none}
.row>i.dmg,.heads>i.dmg{width:190px;text-align:right;padding-right:24px}
.row>i.sp{width:66px}.row>i.total{width:66px}.heads>i.pts{width:132px}
.row>i.stat,.heads>i.stat{width:84px}
.row>i.qty,.heads>i.qty{width:110px}.row>i.ch,.heads>i.ch{width:72px}
.heads{align-items:flex-end;margin:0 24px;padding:0 0 13px;font-weight:600;font-size:14.5px;line-height:1.15}
.heads>i.dmg{font-size:21px}.heads img{display:block;width:60px;height:60px;margin:0 auto 6px}
section{display:flex;margin:0 20px 12px;padding:7px 4px;background:var(--panel)}
.rows{flex:none;display:flex;flex-direction:column}
.row{flex:1;min-height:37px}.row+.row{border-top:1px solid rgba(255,255,255,.07)}
.row .dmg{font-weight:600;font-size:21px}.row .sp{color:var(--ochre);font-weight:700;font-size:21px}.row .total{color:#9a958c}
.row .stat{font-weight:700;font-size:20px}.row .qty,.row .ch{color:#cbc5b9}
.row .qty b{display:inline-block;width:30px;margin-right:9px;text-align:right;color:var(--bone);font-weight:700}
.prizes{flex:1;display:flex;flex-direction:column;justify-content:center;padding:10px 4px 10px 12px}
h2,h3{font-family:'%(lettering)s';font-weight:700;line-height:1;text-align:center}
h3{font-size:29px;margin-bottom:8px}h2{font-size:44px}
.shelf{display:flex;flex-wrap:wrap;justify-content:center;align-items:flex-start;row-gap:10px}
.prize{width:50%%;display:flex;flex-direction:column;align-items:center;text-align:center;padding:0 4px}
.prize>img{width:98px;height:98px;margin:-6px 0 -4px}
.prize b{color:var(--r);font-weight:700;font-size:17px;line-height:1.12;margin-top:4px}
.prize span{font-weight:600;font-size:18px;margin-top:2px}.prize s{display:inline-block;padding:0 5px}
.prize u{text-decoration:none;color:#9a958c;margin-right:6px}
.prize span img{width:30px;height:30px;vertical-align:-7px;margin-right:5px}
.prize.big>img{width:142px;height:142px}.prize.big b{font-size:19px}
.prize.huge{width:100%%}.prize.huge>img{width:226px;height:226px;margin:-4px 0 -6px}
.prize.huge b{font:700 38px/1 '%(lettering)s';margin-top:10px}.prize.huge span{font-size:24px;line-height:1.25;margin-top:6px}
.prize.huge u{display:block;margin:0;font-size:18px}.prize.huge s{padding:0 14px}.prize.huge span img{width:40px;height:40px;vertical-align:-10px}
section.summit{margin:12px 20px 0;background:#1f1f1f;padding:12px 4px}
.summit .row{min-height:68px}
.summit .row .dmg,.summit .row .sp{font-size:26px}.summit .row .dmg{font-weight:700;font-size:25px;padding-right:18px}
.summit .row .stat{font-size:25px}
.summit .row .total,.summit .row .qty,.summit .row .ch{font-size:20px}
.climb{padding:34px 24px 0}.sums{display:flex;margin-top:14px}.sum{flex:1;text-align:center}
.sum img{display:block;width:104px;height:104px;margin:0 auto}.sum em{display:block;font-weight:700;font-size:35px;line-height:1.1;margin-top:4px}
.places{display:flex;align-items:flex-end;gap:12px;padding:30px 28px 0}
.places div{flex:1;text-align:center;padding:12px 0 13px;font-weight:700;background:var(--panel)}
.places span{display:block;font-size:20px;line-height:1.1}.places b{font-size:31px;line-height:1.1}
.places .p0{padding:26px 0 28px}.places .p0 b{font-size:46px;color:#e2b04a}
.places .p1{padding:19px 0 20px}.places .p1 b{font-size:39px;color:#c9ccd0}
.places .p2{padding:15px 0 16px}.places .p2 b{font-size:35px;color:#c98350}
footer{font:700 27px/1 '%(lettering)s';text-align:center;padding:34px 0 32px}
</style>
<body><div class="hero"></div>%(stamp)s
<div class="name">%(title)s<div class="kind">World raid · %(days)d days</div></div>
<div class="heads">%(heads)s</div>
%(sections)s
<div class="climb"><h2>Max tier</h2><div class="sums">%(totals)s</div></div>
<div class="places">%(places)s</div>
<footer>Rise of the Ancients</footer>
</body>"""


# The lettering comes over the network: a sheet is never saved in a fallback font.
PROBE = """<script>onload=()=>document.fonts.ready.then(()=>{
  const ok=[...document.fonts].some(f=>f.family.replaceAll('"','')===%s&&f.status==='loaded');
  document.title=(ok?'H':'NOFONT')+Math.ceil(document.body.getBoundingClientRect().height)})</script>"""


def shoot(browser, page, png, scale):
    """Two passes: one to ask the page how tall it is, one to take the picture at that height."""
    with tempfile.TemporaryDirectory(prefix="rota-sheet-") as profile:
        base = [str(browser), "--headless=new", "--disable-gpu", "--hide-scrollbars", "--no-first-run",
                "--allow-file-access-from-files", "--user-data-dir=" + profile, "--virtual-time-budget=4000"]
        probe = page.with_suffix(".probe.html")
        probe.write_text(page.read_text(encoding="utf8")
                         + PROBE % json.dumps(LETTERING),
                         encoding="utf8")
        dom = subprocess.run(base + ["--window-size=%d,2000" % WIDTH, "--dump-dom", probe.as_uri()],
                             capture_output=True, timeout=90).stdout.decode("utf8", "replace")
        found = re.search(r"<title>H(\d+)</title>", dom)
        if not found:
            raise SystemExit("could not measure %s, or %s did not load: is this machine online?" % (page.name, LETTERING))
        height = int(found.group(1))
        subprocess.run(base + ["--window-size=%d,%d" % (WIDTH, height), "--force-device-scale-factor=%g" % scale,
                               "--screenshot=" + str(png), page.as_uri()],
                       capture_output=True, timeout=120, check=True)
    return height


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("raids", nargs="*")
    ap.add_argument("--difficulty", action="append")
    ap.add_argument("--out", type=pathlib.Path, default=DEFAULT_OUT)
    ap.add_argument("--scale", type=float, default=1.35)
    a = ap.parse_args()

    browser = next((b for b in BROWSERS if b.exists()), None)
    if browser is None:
        raise SystemExit("needs Chrome or Edge")
    from PIL import Image

    defs = names()
    tables = {t["id"]: t for t in load("loot_tables.json")}
    raids = [r for r in load("raids.json") if r["tier"] == "World" and (not a.raids or r["id"] in a.raids)]
    if not raids:
        raise SystemExit("no such world raid")
    work = a.out / "pages"
    work.mkdir(parents=True, exist_ok=True)

    for raid in raids:
        table = tables[raid["lootTableId"]]
        for difficulty in a.difficulty or list(table["difficulties"]):
            stem = "%s_%s" % (raid["id"], difficulty.lower())
            page = work / (stem + ".html")
            page.write_text(build(raid, table, difficulty, defs), encoding="utf8")
            png = work / (stem + ".png")
            shoot(browser, page, png, a.scale)
            jpg = a.out / (stem + ".jpg")
            im = Image.open(png).convert("RGB")
            im.save(jpg, quality=90, optimize=True)
            print("%s  %dx%d  %d KB" % (jpg, im.width, im.height, jpg.stat().st_size // 1024))


if __name__ == "__main__":
    main()
