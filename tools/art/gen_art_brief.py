#!/usr/bin/env python3
"""Builds assets/icons/ART_BRIEF.md — the style lock plus one prompt per content entry.

Split out from gen_placeholder_icons.py so there is exactly one source for prompts. The icon
generator makes placeholder PNGs; this makes the brief for the real art.

THE ONE RULE THAT MATTERS. The engine draws the rarity frame and tints the tile background itself,
using the client's own rarity colours. So the ART must carry NO frame, NO border and NO rarity
colour — otherwise every asset is locked to one rarity forever and a re-tier means a redraw. That
also settles the owner's open question about colour: it does not belong in the prompt at all.
"""
import collections
import io
import re
import json
import pathlib

import pnglib

ROOT = pathlib.Path(__file__).resolve().parents[2]
CONTENT = ROOT / "src" / "ROTA.Api" / "content"
ICONS = ROOT / "assets" / "icons"
OUT = ICONS / "ART_BRIEF.md"

# The approved prompts live in art_prompts.json, so the guide (docs/ART_STYLE.md), this brief and the
# next sheet all read one wording. This file once had its own, "no black keyline" and all, months after
# the owner asked for defined contour lines.
PROMPTS = json.loads((pathlib.Path(__file__).parent / "art_prompts.json").read_text(encoding="utf-8"))
SPLASH_OUT = ICONS / "SPLASH_BRIEF.md"

STYLE = PROMPTS["icon"]["style"] + "\n\n" + """\
{budget} It will be viewed at 64 pixels, so anything smaller than a fingernail is left out entirely:
no stitching, no rivets, no scratches, no wood grain, no hairline engraving.

One object, centred, filling the frame. Straight-on or clean profile view. Flat even light with no
implied direction. Square, with no halo or glow around the cutout.

Save with a genuinely transparent background — real alpha in the PNG. Do not DRAW a checkerboard;
the grey-and-white chequer is how an editor displays transparency, not something to paint.

""" + PROMPTS["icon"]["tail"]

# A single flat budget made every tier look the same, which is the wrong lesson from "keep it
# simple": simplicity should be what a COMMON item looks like, not what every item looks like. The
# ceiling stays low even at Orange — nine shapes is still legible at 64px, and the cap is what keeps
# a chase item from turning into the filigree the style forbids everywhere else.
BUDGET = {
    "Grey":   "Severely simplified: two materials, three or four shapes, no decoration at all. "
              "This is issued kit — plain, unadorned, slightly shabby.",
    "White":  "Severely simplified: two materials, four shapes. One small functional detail at most.",
    "Green":  "Simple: three materials, about five shapes, and ONE functional detail such as a "
              "strap, a buckle or a stamped mark.",
    "Blue":   "Three materials, about six shapes. One decorative element beyond pure function.",
    "Purple": "Four materials, about seven shapes. A simple repeating motif, and one inlay or set "
              "stone. Still flat and readable, never filigree.",
    "Orange": "Four or five materials, about nine shapes — the most detailed tier, and still no "
              "filigree. One distinctive silhouette flourish, and one precious or glowing inlay.",
}

NEGATIVE = ("sticker cutout, white halo, gradient shading, "
            "airbrush, gloss highlight, specular, glossy, bevel, emboss, drop shadow, "
            "three-quarter perspective, pixel art, photorealistic, hyperdetailed, intricate, "
            "ornate, filigree, painterly, stitching, rivets, scratches, text, watermark, border, "
            "frame, card layout, background scene, multiple objects, collage, checkerboard, transparency "
            "grid, grey and white squares")


# Three sets share each rarity tier, and without a signature they all resolve to the model's default
# for that tier — which for Green is brown leather and grey steel, three times over. Each line below
# is the one thing that must be visible in every piece of that set, chosen so no two sets in a tier
# can collide. Warrens and Relay both legitimately carry lamps, so they are given DIFFERENT lamps.
SET_MOTIF = {
    "set_conscript":      "Undyed brown leather and bare grey steel. No insignia, no colour, no "
                          "decoration whatsoever — this is the kit a recruit is handed.",
    "set_weir":           "Riveted iron bands over olive-green canvas, and a stamped square tower "
                          "mark. Frontier issue: functional, squared-off, no curves. No lamps.",
    "set_warrens":        "Soot-blackened leather with brass fittings, and tusk or tooth accents. "
                          "Where a lamp appears it is a CAGED PIT LAMP — squat, barred, underground.",
    "set_marchwatch":     "Long oiled wool in slate grey and waxed storm-cloth. Draped, caped, "
                          "weatherproof silhouettes. Almost no metal beyond a single pin. No lamps.",
    "set_relay":          "Cream canvas with blue piping and brass fittings. Where a lamp appears it "
                          "is a CLEAR SIGNAL LAMP — tall, glass-sided, amber lens. Never caged.",
    "set_gravewarden":    "Heavy dark canvas over barrow-iron plate, black pitch seals, and one "
                          "chalk-white line of gravesalt. Sombre, buried, weighted.",
    "set_drowned":        "Sealed collars, thick glass plate, cork-and-iron soles and green "
                          "verdigris copper. Everything looks watertight.",
    "set_sable_vein":     "Matte black with a single gold lozenge and sable-thread edging. Severe, "
                          "narrow, aristocratic.",
    "set_wroughtbreaker": "Blunt lead-grey slabs with an orange cracked-core glow in the seams. "
                          "Industrial, heavy, siege equipment rather than armour.",
    "set_choir":          "Resonant brass and pale bone-white, in bell and tuning-fork shapes. "
                          "Deliberately open at the ears and throat.",
    "set_pano":           "White enamel, deep blue and gold, carrying a four-pointed star.",
    "set_sovereign":      "Deep crimson dragon scale and antique gold, with scale-plate edges.",
    "set_stoned_devil":   "Deep maroon and cream with aged brass. Soft, draped, unhurried shapes — "
                          "nothing sharp anywhere in the set.",
}

# Flavour text is written to be read, not to be drawn from, and now and then the two want different
# things. "Worn behind one ear like a circlet" is the line that sells the joke in an inventory
# tooltip; handed to an image model it is simply the word "circlet", and a circlet is what comes
# back. A note here overrides the description for drawing purposes only — the shipped string is
# never touched, because the string is not the thing that is wrong.
ART_NOTE = {
    "gear_stoned_horns":
        "Draw a single hand-rolled cigarette — a slim tapered paper roll, cream coloured, with a "
        "glowing ember at one lit end and a thin curl of smoke. It is the whole object; there is no "
        "circlet, no crown and no headband. Lay it horizontally across the cell.",

    # Two slags, two descriptions that both amount to "cooling molten run-off", and so two
    # identical black rocks with orange cracks. Gear had a set signature to pull neighbours apart;
    # a material has nothing but its own description, so where two of those describe the same
    # object the separation has to be written here. Brimstone stays hot; Emberfall went out.
    "mat_emberfall_slag":
        "A cold clinker, crusted over in pale ash-grey and chalky white, its surface matte and "
        "porous like pumice. It is NOT black rock and it has NO bright orange cracks. Only a "
        "single deep fracture shows any heat at all, and there the colour is a dull banked red, "
        "the darkest red on the icon — a fire remembered, not a fire burning.",
}

LAYOUT = """\
Arrange them on ONE landscape image, 1536 x 1024, as a strict {cols} x {rows} grid.

Every object sits centred in its own cell and stays entirely inside it, with equal margins all
round. Nothing touches or overlaps a neighbour, and nothing — no smoke, no trailing strap, no tail —
may cross a cell boundary. Leave clear empty space between cells.

Reading order is left to right, top to bottom, matching the list below.{spare}\
"""

# A batch that does not fill its grid is the layout that actually breaks. Given 7 items in 8 cells
# the model spreads them to fill the canvas, objects sprawl across the cell lines, and the splitter
# then cuts one wide crown into two halves. Naming the empty cells keeps the grid honest.
SPARE = ("\n\nThere are {n} objects and {slots} cells, so leave the last {spare} cell{s} of the "
         "bottom row completely empty. Do not spread the objects out to fill the canvas — keep every "
         "cell the same size and leave the spare one blank.")


def grid_for(n):
    """Cell layout for a batch of n on a 1536x1024 canvas. Never more than four across, so a cell
    stays wide enough to hold a 512px icon without the model cramping it."""
    cols = 4 if n > 6 else (3 if n > 4 else (2 if n > 2 else max(1, n)))
    return cols, -(-n // cols)


def load(name):
    p = CONTENT / name
    return json.load(io.open(p, encoding="utf-8")) if p.exists() else []


SLOT_NOUN = {
    "Head": "helmet or headgear", "Neck": "amulet or pendant", "Torso": "chest armour",
    "Gloves": "gauntlet or glove", "Boots": "boots", "Ring1": "ring", "Ring2": "ring",
    "Mount": "mount, shown as the animal alone in profile",
}
TYPE_NOUN = {
    "Material": "crafting material", "Sigil": "summoning sigil or seal",
    "Consumable": "flask, vial or potion", "StatBag": "pouch or cache", "Equipment": "equipment",
}


def borrows_art(entry):
    """Shares another id's file (reforged gear, reforge recipes): nothing to draw."""
    stem = pathlib.PurePosixPath(entry.get("iconPath") or "").stem
    return bool(stem) and stem != entry["id"]


def rows():
    out = []
    for g in load("gear.json"):
        if borrows_art(g):
            continue
        out.append(("gear", g.get("setId") or "gear (no set)", g["id"], g["name"],
                    SLOT_NOUN.get(g.get("slot"), "piece of equipment"), g.get("description", ""),
                    g.get("rarity", "Green")))
    # Sigils are raid x difficulty — 26 raids, four tiers each. The four share one seal and differ
    # only by tier, which the engine's rarity frame already conveys, so they need ONE artwork between
    # them. Collapsing them cuts 78 icons off the job for no visible loss.
    seen_sigils = set()
    for i in load("items.json"):
        if i.get("type") == "Sigil":
            base = re.sub(r"_(normal|hard|legendary|nightmare)$", "", i["id"])
            if base in seen_sigils:
                continue
            seen_sigils.add(base)
            out.append(("item", "items — Sigil (one per raid, shared by all four tiers)",
                        base, re.sub(r"\s*\((Normal|Hard|Legendary|Nightmare)\)\s*$", "", i["name"]),
                        TYPE_NOUN["Sigil"], i.get("description", ""), i.get("rarity", "Green")))
            continue
        out.append(("item", "items — " + str(i.get("type", "")), i["id"], i["name"],
                    TYPE_NOUN.get(i.get("type"), "item"), i.get("description", ""),
                    i.get("rarity", "Green")))
    for m in load("magics.json"):
        out.append(("magic", "magics", m["id"], m["name"],
                    "arcane rune, sigil or talisman representing a spell effect",
                    m.get("description", ""), m.get("rarity", "Green")))
    for u in load("units.json"):
        out.append(("unit", "units", u["id"], u["name"],
                    "character portrait bust of a %s %s" % (u.get("race", ""), u.get("role", "")),
                    u.get("description", ""), u.get("rarity", "Green")))
    for l in load("legions.json"):
        out.append(("legion", "legions", l["id"], l["name"],
                    "military banner or standard", l.get("description", ""),
                    l.get("rarity", "Green")))
    for r in load("recipes.json"):
        if borrows_art(r):
            continue
        out.append(("recipe", "crafting recipes", r["id"], r["name"],
                    "crafting or forging emblem for the item it produces", r.get("description", ""),
                    "Blue"))
    for fn in ("raids.json", "guild_raids.json", "gauntlet_raids.json"):
        for r in load(fn):
            out.append(("raid", "raid bosses", r["id"], r["name"],
                        "monster or boss portrait", r.get("description", ""), "Purple"))
    return out


def clean(text, limit=190):
    t = " ".join((text or "").split())
    if len(t) <= limit:
        return t
    cut = t[:limit]
    return cut[:cut.rfind(" ")] + "…"


BODY_FRAME = """\
Portrait format, 2:3 (1024 x 1536). One standing human figure, front-facing, weight even on both
feet, feet a little apart, arms held slightly away from the body with the palms turned in. The
figure fills the height with a small margin above the head and below the feet. No face — a smooth
featureless head. No weapon, no ground, no shadow under the feet, transparent background.\
"""

SET_SLOTS = ["Head", "Neck", "Torso", "Gloves", "Boots", "Ring1", "Ring2", "Mount"]


def family_rule(fam, first_id):
    """The colour rule for this batch's kind of thing. Items hold four kinds, told apart by id."""
    rules = PROMPTS["icon"]["families"]
    if fam == "item":
        return rules.get({"mat": "materials", "statbag": "statbags", "sigil": "sigils"}
                         .get(first_id.split("_")[0], "consumables"))
    return rules.get({"magic": "magics", "unit": "units", "legion": "legions", "recipe": "recipes",
                      "raid": "raids"}.get(fam))


def write_splash_brief():
    """One paste-ready prompt per boss picture."""
    splash = PROMPTS["splash"]
    with io.open(SPLASH_OUT, "w", encoding="utf-8", newline="\n") as f:
        f.write("# ROTA splash brief\n\nGenerated by `tools/art/gen_art_brief.py` from "
                "`tools/art/art_prompts.json`. Edit that, not this. The rules are in "
                "`docs/ART_STYLE.md`.\n\nOne prompt per picture, ready to paste.\n")
        for boss, brief in splash["bosses"].items():
            f.write("\n## %s\n\n```\n%s\n\n%s\n\n%s\n```\n" % (boss, splash["style"], brief, splash["tail"]))


def figure_style(budget):
    """The icon style block, re-aimed at a figure: the size line and the square frame are the
    only two sentences that are about a 64px tile rather than about the style."""
    return (STYLE.format(budget=budget)
            .replace("It will be viewed at 64 pixels, so anything smaller than a fingernail is left "
                     "out entirely:", "It will be viewed at about 350 pixels tall, so keep detail at "
                     "the scale of a buckle, never a stitch:")
            .replace("One object, centred, filling the frame. Straight-on or clean profile view.",
                     "One figure, centred. Straight-on.")
            .replace("Square, with no halo", "No halo"))


def write_body_section(w, data):
    """The paper doll's figures. Phase 1 (live) docks icons on a generated mannequin; the real
    body replaces that file. Phase 2 wants one figure per set in the SAME pose, because the client
    shows each worn piece through a window over its set's figure — the pose is what lets a head
    from one set sit on a torso from another."""
    w("## The body — the paper doll's figure\n\n")
    w("The Profile shows a figure wearing the gear. Today it is a generated mannequin "
      "(`assets/icons/body/mannequin.png`) with each worn piece's icon docked on the part of the "
      "body it belongs to; the dock points live in `mannequin.json` beside it. The real figure "
      "replaces that file at the same 2:3 framing — **keep the pose**, the docks are placed on it.\n\n")
    # Owner 2026-09-11, on the first generation (a full tunic-and-sash outfit): "more just no
    # clothing, can have some pair of shorts that will be covered by gear, but full outfit seems
    # intrusive." The body is bare; the one garment is what the armour hides.
    w("### The mannequin — 1 image\n\n```\n%s\n\n%s\n\nThe figure is BARE: bare chest, bare "
      "arms, bare legs, bare hands and feet, no hair, no ornament, no jewellery. The ONLY garment "
      "is a pair of plain close-fitting shorts to mid-thigh in undyed linen — the armour will cover "
      "them. No shirt, no tunic, no sleeves, no sash, no belt, no trousers. Neutral skin tone and "
      "cream, nothing that reads as a rarity colour. It exists to be dressed.\n\n"
      "Negative prompt: %s, tunic, shirt, sleeves, sash, belt, robe, trousers, boots, gloves, "
      "hat, hair, jewellery, clothing\n```\n\n"
      "Save as `assets/icons/body/mannequin.png`.\n\n"
      % (figure_style(BUDGET["White"]), BODY_FRAME, NEGATIVE))

    w("### Phase 2 — one figure per set, same pose · 13 images\n\n")
    w("Not wired yet; generate when convenient. Each is the mannequin above wearing the complete "
      "set, and the pose and framing must match the mannequin exactly. Save as "
      "`assets/icons/body/<setId>.png`.\n\n")
    gear = load("gear.json")
    for set_id, motif in SET_MOTIF.items():
        pieces = [g for g in gear if g.get("setId") == set_id]
        if not pieces:
            continue
        pieces.sort(key=lambda g: SET_SLOTS.index(g["slot"]) if g["slot"] in SET_SLOTS else 99)
        rarity = pieces[0]["rarity"]
        worn = "; ".join("%s (%s)" % (g["name"], g["slot"]) for g in pieces if g["slot"] != "Mount")
        mount = next((g["name"] for g in pieces if g["slot"] == "Mount"), None)
        w("**%s** — `assets/icons/body/%s.png`\n\n```\n%s\n\n%s\n\nThe same figure, same pose, "
          "same framing, now wearing the complete set: %s. %s\n\nThis set's signature, visible "
          "in every piece: %s\n```\n\n"
          % (set_id.replace("set_", "").replace("_", " ").title(), set_id,
             figure_style(BUDGET.get(rarity, BUDGET["Green"])), BODY_FRAME, worn,
             ("The mount, %s, is NOT in this image — it is drawn separately." % mount) if mount else "",
             motif))
    w("---\n\n")


def done_on_disk(fam, gid):
    """Whether real art has landed for this id. Read from the folder rather than from a checklist,
    so the brief tells the truth after every batch lands and never needs editing by hand."""
    return pnglib.is_real_art(ICONS / fam / (gid + ".png"))


def main():
    data = rows()
    groups = collections.OrderedDict()
    for fam, group, gid, name, noun, desc, rarity in data:
        groups.setdefault((fam, group), []).append((gid, name, noun, desc, rarity))

    # Chunk before writing anything: the title counts batches and the progress table lists them.
    batches = []   # (number, fam, group, label, chunk, still-placeholder ids)
    for (fam, group), entries in groups.items():
        chunks = [sorted(entries)[i:i + 8] for i in range(0, len(entries), 8)]
        for ci, chunk in enumerate(chunks):
            label = group if len(chunks) == 1 else "%s (%d of %d)" % (group, ci + 1, len(chunks))
            missing = [gid for gid, *_ in chunk if not done_on_disk(fam, gid)]
            batches.append((len(batches) + 1, fam, group, label, chunk, missing))
    n_done = sum(len(chunk) - len(missing) for *_, chunk, missing in batches)
    todo = [b for b in batches if b[5]]

    with io.open(OUT, "w", encoding="utf-8", newline="\n") as fh:
        w = fh.write
        w("# ROTA — art brief\n\n")
        w("**%d icons, in %d batches.** Generated from the shipped content, so it cannot drift "
          "from what the game actually contains.\n\n" % (len(data), len(batches)))

        # The owner's question after the first sixteen sheets landed was "what is left?" — and a
        # brief that cannot answer it from its own first page is a brief that gets a checklist
        # kept beside it, which drifts. So the answer is computed from the folder every run.
        w("## Progress\n\n")
        w("**%d of %d icons have real art. %d of %d batches are done; %d remain (%d icons).**\n\n"
          % (n_done, len(data), len(batches) - len(todo), len(batches), len(todo),
             len(data) - n_done))
        w("A batch is done when every file it names in `assets/icons/<family>/` is delivered art "
          "(512px). Everything not yet drawn ships the generated placeholder — a 64px glyph tile "
          "with the rarity colour and a slot mark — so nothing is blank in the game; the "
          "placeholders are exactly what the remaining batches replace. This section is read "
          "from disk, not maintained by hand: land a sheet with `split_sheet.py`, re-run "
          "`python tools/art/gen_art_brief.py`, and the batch moves itself to done.\n\n")
        if todo:
            w("**Next up: Batch %d — %s.** Remaining, in order: %s.\n\n"
              % (todo[0][0], todo[0][3], ", ".join(str(b[0]) for b in todo)))
        else:
            w("**Every batch has landed.** Nothing left to draw.\n\n")
        w("| Batch | Group | Icons | Status |\n|---|---|---|---|\n")
        for num, fam, group, label, chunk, missing in batches:
            if not missing:
                status = "done — real art"
            elif len(missing) == len(chunk):
                status = "**to do** — placeholders in game"
            else:
                status = "**partial** — still placeholders: %s" % ", ".join("`%s`" % m for m in missing)
            w("| %d | %s | %d | %s |\n" % (num, label, len(chunk), status))
        w("\n---\n\n")

        w("## How to use this\n\n")
        w("Work one batch at a time. Paste the **style block** first, then the batch's items. "
          "Generating a whole set in one sitting is what makes the set look like a set.\n\n")

        w("## The style block — paste this before every batch\n\n")
        w("```\n%s\n```\n\n" % STYLE.format(budget=BUDGET["Green"]))
        w("**Negative prompt:**\n\n```\n%s\n```\n\n" % NEGATIVE)

        w("## Output specification\n\n")
        w("| | |\n|---|---|\n")
        w("| Format | PNG with real alpha transparency |\n")
        w("| Size | 512 x 512 square, downscaled in-engine |\n")
        w("| Background | fully transparent — not white, not a colour |\n")
        w("| Filename | the `id` exactly, e.g. `gear_conscript_helm.png` |\n")
        w("| Goes in | `assets/icons/<family>/` replacing the placeholder of the same name |\n\n")

        w("## Three rules that are not stylistic\n\n")
        w("1. **No rarity colour in the art.** Colour the thing by what it is. The engine draws the "
          "rarity frame and tints the tile behind the icon using the client's own palette. Art that "
          "bakes in a rarity colour is locked to that tier forever, and re-tiering an item would "
          "mean redrawing it.\n")
        w("2. **No frame, border or card.** Same reason — the frame is drawn in-engine.\n")
        w("3. **Transparent background, every time.** A white background becomes a white box on the "
          "dark inventory tile.\n\n")
        w("**Sigils are collapsed.** The 104 sigil items are 26 raids x 4 difficulty tiers; the "
          "four tiers share one seal and are told apart by the frame the engine draws, so this "
          "brief asks for one artwork per raid. Name the file for the base id "
          "(`sigil_ironcolossus.png`) and all four tiers resolve to it.\n\n")
        w("Consistency beats quality here. A set of forty merely-good icons that share a style "
          "reads as a game; forty beautiful icons that do not share one reads as a folder.\n\n")
        w("---\n\n")

        for num, fam, group, label, chunk, missing in batches:
            cols, rws = grid_for(len(chunk))
            state = "TO DO" if len(missing) == len(chunk) else ("PARTIAL" if missing else "DONE")
            w("## Batch %d — %s · %d icons · %s\n\n" % (num, label, len(chunk), state))
            # A landed batch keeps its prompt: re-rolls happen (Stoned Devil went twice), and a
            # re-roll wants the exact text the first sheet came from.
            if state == "DONE":
                w("Real art is on disk for all %d. The prompt stays for re-rolls.\n\n" % len(chunk))
            elif state == "PARTIAL":
                w("Still placeholders: %s. Re-run the whole sheet — a set drawn in one sitting "
                  "matches itself.\n\n" % ", ".join("`%s`" % m for m in missing))
            # Style + layout + items in ONE block, so a batch is a single paste rather than
            # three pieces the reader has to assemble in the right order every time.
            slots = cols * rws
            spare = slots - len(chunk)
            spare_txt = "" if not spare else SPARE.format(
                n=len(chunk), slots=slots, spare=spare, s="" if spare == 1 else "s")
            # Detail budget comes from the batch's dominant rarity, so a Grey set stays plain
            # and an Orange one earns its extra shapes.
            rarity = collections.Counter(r for *_, r in chunk).most_common(1)[0][0]
            motif = SET_MOTIF.get(group)
            motif_txt = "" if not motif else "\n\nThis set's signature, visible in every piece: " + motif
            family = family_rule(fam, chunk[0][0])
            if family:
                motif_txt += "\n\n" + family

            w("```\n%s%s\n\n%s\n\nDraw these %d, in this order:\n\n"
              % (STYLE.format(budget=BUDGET.get(rarity, BUDGET["Green"])),
                 motif_txt, LAYOUT.format(cols=cols, rows=rws, spare=spare_txt), len(chunk)))
            for gid, name, noun, desc, _r in chunk:
                w("%s — %s. %s\n" % (name, noun, ART_NOTE.get(gid) or clean(desc)))
            w("```\n\n")
            w("Then cut it up:\n\n```bash\npython tools/art/split_sheet.py SHEET.png "
              "--grid %dx%d --out assets/icons/%s --size 512 --names %s\n```\n\n"
              % (cols, rws, fam, ",".join(g for g, _, _, _, _ in chunk)))
            w("---\n\n")

        write_body_section(w, data)

    write_splash_brief()
    print("wrote %s" % OUT.relative_to(ROOT))
    print("  %d icons across %d batches; %d icons drawn, %d batches still to do"
          % (len(data), len(batches), n_done, len(todo)))
    for (fam, group), e in groups.items():
        drawn = sum(1 for gid, *_ in e if done_on_disk(fam, gid))
        print("    %-28s %3d  (%d drawn)" % (group, len(e), drawn))


if __name__ == "__main__":
    main()
