# ROTA art style

Read this before making any picture for the game. Hold the result up against the board before it ships.

![Shipped, approved art](art/style_board.jpg)

## The look, in one line

Flat colour, hard edges, a crisp dark contour, few shapes, one clear silhouette.

| Always | Never |
|---|---|
| A slightly defined, darker contour around every shape | Gradients, airbrush, painterly strokes |
| One darker flat shade per form (two at most in a splash) | Glow, bloom, rim light, gloss |
| Its own colour identity, told apart at a glance | A whole set in the same dark grey |
| Iron grey and bone white as the shared neutrals | Frames, borders, cards, rarity colour |
| Readable at 64 pixels | Text, labels, logos |
| An original design | Anything that looks like another game, real flags, crosses, emblems |

The game draws the rarity frame itself. Art that bakes in a rarity colour has to be redrawn when the item
changes tier.

## The prompts

They live in one file: [`tools/art/art_prompts.json`](../tools/art/art_prompts.json). Nothing else holds
its own copy. After editing it, run:

```
python tools/art/gen_art_brief.py
```

That writes two paste-ready briefs:

- [`assets/icons/ART_BRIEF.md`](../assets/icons/ART_BRIEF.md): one prompt per sheet of icons.
- [`assets/icons/SPLASH_BRIEF.md`](../assets/icons/SPLASH_BRIEF.md): one prompt per boss picture.

**Paste the whole prompt, every time.** Drift starts when someone types a shorter one from memory.

## Colour means something

| Thing | Colour by |
|---|---|
| Materials | Where it comes from: its faction or set |
| Stat bags | Violet accent, grander as the amount grows |
| Sigils | The boss's place: ice blue, ember, marsh green |
| Flasks | The liquid is the stat: Health crimson, Energy gold, Stamina orange, Honor blue |
| Magics | The effect: poison green, wealth gold, fire orange, frost blue, fate violet, damage crimson, blessing white-gold, watch teal |
| Units | Race first, then a role accent |
| Banners | Each one its own pair of colours |
| Recipes | The finished item, with a small anvil and spark at the lower corner |
| Raid tiles | Not drawn: a square crop of the boss's splash |

Race colours: Human steel blue-grey, Dwarf bronze, Oroc slate and rust (never tusks, never green), Elf
silver and sage, Undead bone and pale teal, Demon plum and deep red, Construct brass and iron, Beast amber
and ash. Role accents: Tank iron blue, Healer pale gold, Melee crimson, Ranged forest green, Special violet.

## Boss splashes

- A full scene, 1536 x 1024: the boss in the place you fight it.
- The boss owns a palette no other boss has. Its strongest colours sit on its key features.
- A strange silhouette, a few intricate details, and large calm shapes everywhere else.
- The bottom fifth stays dark and quiet, because the hit buttons sit there.
- The brief comes from the lore in `docs/Lore`, never from "a dragon" or "a knight".

A new boss gets a brief in `art_prompts.json` in the same three parts as the others: **The boss**,
**Scene**, **Palette**.

## Screens, sheets and posters

- **Font:** Barlow, and only Barlow. Big titles use its narrow cut, Barlow Condensed Bold: upright, one
  flat colour, no outline, shadow or effects (owner, 2026-12-10).
- **Ground:** graphite, `rgb(14, 14, 16)` and `rgb(24, 24, 27)`. No blue tint, no brown.
- **Gold** `rgb(214, 168, 78)` is for highlights only.
- **Rarity:** Grey `140,140,140` · White `240,240,240` · Green `75,172,88` · Blue `58,142,208` ·
  Purple `178,102,228` · Orange `228,150,48`.
- **Stats:** Attack `227,106,106` · Defense `143,164,189` · Discernment `180,139,224`.
- **No drawn-by-code art.** Layout can be code; every picture in it is real art from `assets/icons`.
- World raid loot sheets come from `python tools/art/build_loot_sheets.py`, which reads the live reward
  numbers. Never type a number onto a sheet by hand.
- **One sheet template for every raid.** The art fades to black and everything under it is neutral. No
  colour per boss (owner, 2026-12-10). Few words: a player can read a picture and a number. "Every
  hit" heads only what really rolls on every hit; the damage steps are tiers.

## Checking a new piece

1. Put it beside the board. It should be hard to pick out as the new one.
2. Shrink it to 64 pixels. Still clear?
3. Make it grey. Is the silhouette still its own?
4. Look for glow, gradients, text and anything that reminds you of another game.
5. **The owner approves it before it goes into the game.**

If one icon in a sheet is wrong, redraw the sheet. A set drawn in one sitting matches itself.

## Open points

- Muted gouache was set aside in November 2026 for world raids and special events. The Iron Colossus and
  Lord Malachar shipped in the flat style above, so nothing uses gouache today. Until the owner says
  otherwise, use the flat style everywhere.
- **The recipe mark has drifted.** Nine of the 23 carry an orange-spark anvil, seven a white one, and
  seven have none. The orange spark is the one to keep. Redraw the other fourteen when recipes are next
  drawn, and paste the mark on afterwards from one file so it cannot vary again.
