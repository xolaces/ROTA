#!/usr/bin/env python3
"""Lays out shipped art on one picture, docs/art/style_board.jpg, to hold new art up against.

Only approved, shipped files go on it. Change it when the owner approves a new look, not before.

  python tools/art/build_style_board.py
"""
import pathlib

from PIL import Image, ImageDraw, ImageFont

ROOT = pathlib.Path(__file__).resolve().parents[2]
ICONS = ROOT / "assets" / "icons"
FONT = ROOT.parent / "ROTA.Client6" / "Assets" / "ROTA.Client" / "Resources" / "Fonts" / "Barlow-Bold.ttf"
OUT = ROOT / "docs" / "art" / "style_board.jpg"

SPLASHES = ["raid_malachar", "raid_c4z0b"]
ROWS = [
    ("Gear", "gear", "gear_conscript_chest gear_pano_greaves gear_sable_circlet gear_drowned_boots "
                     "gear_warrens_lamp_hood gear_colossus_core gear_marchwatch_coat gear_choir_crown"),
    ("Materials", "item", "mat_wrathslag mat_hollow_reed mat_weir_scrap mat_iron_shard mat_mire_ichor "
                          "statbag_minor statbag_major statbag_greater"),
    ("Sigils, flasks", "item", "sigil_c4z3b sigil_c3z2b sigil_ironcolossus sigil_malachar "
                               "potion_health_greater potion_energy_greater potion_stamina_greater potion_energy_grand"),
    ("Magics", "magic", "magic_impending_doom magic_kindling magic_keen_eye magic_one_true_swing "
                        "magic_the_long_watch magic_pinnacle_5000 magic_lesser_poison magic_blessing_of_the_ancients"),
    ("Units", "unit", "gen_sylvaire gen_durn gen_vaskarr gen_ironward_ii gen_ashen_stag "
                      "troop_choir_attendants troop_wrought_automata troop_dwarf_hammers"),
    ("Banners", "legion", "legion_vanguard legion_ironlegion legion_deepwatch legion_anvilkeep "
                          "legion_warrenguard legion_houndsmen legion_bargained legion_warband"),
]
WIDTH, TOP, ROW, LEFT, GAP = 1600, 410, 190, 190, 12


def main():
    board = Image.new("RGB", (WIDTH, TOP + 20 + ROW * len(ROWS)), (14, 14, 16))
    draw, font = ImageDraw.Draw(board), ImageFont.truetype(str(FONT), 24)
    half = (WIDTH - GAP) // 2
    for i, name in enumerate(SPLASHES):
        art = Image.open(ICONS / "splash" / (name + ".jpg")).convert("RGB")
        art = art.resize((half, art.height * half // art.width), Image.LANCZOS)
        top = (art.height - TOP) // 4
        board.paste(art.crop((0, top, half, top + TOP)), (i * (half + GAP), 0))
    for r, (label, family, names) in enumerate(ROWS):
        y = TOP + 20 + r * ROW
        draw.text((20, y + 72), label, font=font, fill=(237, 237, 240))
        for c, name in enumerate(names.split()):
            art = Image.open(ICONS / family / (name + ".png")).convert("RGBA").resize((164, 164), Image.LANCZOS)
            board.paste(art, (LEFT + c * 175, y + 8), art)
    OUT.parent.mkdir(parents=True, exist_ok=True)
    board.save(OUT, quality=88)
    print("wrote %s" % OUT.relative_to(ROOT))


if __name__ == "__main__":
    main()
