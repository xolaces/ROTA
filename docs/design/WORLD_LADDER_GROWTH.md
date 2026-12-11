# World raid ladder: now, and how it grows

Owner, 2026-12-10: pay Attack, Defense and Discernment on world raids, "similar tiering to how dawn did
it", and plan for later-year scaling without switching it on.

**Live: era 1 only.** Eras 2 to 4 below are a plan. Nothing in the game reads them.

## What Dawn's sheets teach

From four of its sheets, early years to late:

1. **One table, shared by every raid.** The bosses change, the numbers do not.
2. **Old rungs never change.** The table grows at the top: first to 1T, later 10T, later 400T. The
   bottom rows stay close to the same numbers for years.
3. **Attack, Defense and Discernment are always equal**, and start about a third of the way up.
4. **They settle at about a quarter of the skill points, then fall away at the extreme end:**
   22% at 1T, 16 to 31% at 10T, 8% at 400T. Skill points carry the top of the ladder.

## Era 1, live: 500 to 1B, 27 rungs

Rungs pay as you pass them, and they add up. Per rung, on Normal:

| Rungs | Skill points | Attack, Defense, Discernment (each) |
|---|---|---|
| 500 to 80K (8) | 1 | 0 |
| 140K, 250K (2) | 2 | 0 |
| 425K to 1.85M (4) | 2 | 1 |
| 3M to 17.5M (5) | 4 | 1 |
| 26M to 100M (4) | 8 | 2 |
| 250M to 1B (4) | 15 | 4 |

The rule is one line: from 425K up, a quarter of the rung's skill points, never less than 1.
It lives in `combat_points` in `tools/seed-world-ladder.py`; the shipped numbers are in `loot_tables.json`.

Every rung up to 1B added up, before your place multiplies it:

| | Normal | Hard | Legendary | Nightmare |
|---|---|---|---|---|
| Skill points | 132 | 184 | 252 | 344 |
| Attack, Defense, Discernment (each) | 33 | 41 | 58 | 79 |

**Every hit** can also drop set parts, on top of the ladder: one roll per point spent, at `onHitDrops` in
`loot_tables.json`.

**The boss hits back:** 2% of your max Health plus a flat cost by difficulty (5, 10, 20, 40), for each base
hit, at most 25,000 a press, then Defense takes its share (0.1% a point, at most 80%). The numbers are
`WorldRaidHealthPercent` and `WorldRaidHealthMax` in `CombatConfig`. When an era lifts player Health well
past 60,000, an x20 hit reaches the 25,000 cap, so raise the cap with it.

## Later eras, planned

Each era only adds rungs above the last one.

| Era | New rungs | Skill points a rung | Each stat a rung | Max tier, Normal |
|---|---|---|---|---|
| 2 | 1.5B, 2.5B, 5B, 7.5B, 10B | 25 | 6 | 257 and 63 each |
| 3 | 25B, 50B, 75B, 100B | 60 | 12 | 497 and 111 each |
| 4 | 250B, 500B, 750B, 1T | 150 | 24 | 1,097 and 207 each |

The stats' share of a new rung falls on purpose, as Dawn's did: 24% in era 2, 20% in era 3, 16% in era 4.

**Open an era by what players do, not by the calendar.** Open the next one when at least 5% of the
players who hit a world raid clear the current last rung, two raids in a row. Opening early leaves rungs
nobody can see the point of; opening late leaves the top players nothing to hit for.

**Each new era should bring a new prize at its top**, not only bigger numbers. The last thing new on the
ladder today is Impending Doom, at 500M.

## Opening an era: the checklist

1. Add the rungs to `RUNGS` and extend `stat_points`/`combat_points` in `tools/seed-world-ladder.py`, so
   the numbers have one source.
2. Copy the new rungs into both world tables in `loot_tables.json`. **Do not run the seeder with
   `--force`**: it rewrites the tables and drops the reforge parts and zone materials added since.
3. `WorldLadderContentTests` checks the shape. Widen its 20 to 30% share only if the plan above says so.
4. `python tools/art/build_loot_sheets.py` makes the new sheets. They grow by themselves.
5. No server or game update is needed. The ladder is data, damage and points are stored as 64-bit
   numbers, and the raid page counts however many rungs it is sent.
