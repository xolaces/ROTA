# ROTA — where the project actually is

*Single source for "what is the state of things". Updated 2026-12-11.*

> This file replaces three overlapping documents (`CURRENT_TASK.md`, `PROJECT_STATE.md`,
> `SESSION_HANDOFF.md`) that had drifted into a chain of stale pointers aimed at each other, all
> dated June, with the docs index recommending them as the first thing to read. **Build history lives
> in `/CLAUDE.md`; the work queue lives in `docs/AGENT_BACKLOG.md`; this file is only the snapshot.**

---

## Repo layout

| What | Where | State |
|---|---|---|
| Backend + content | `C:\Dev\ROTA` | branch `main`, level with `origin/main` (0.5.2.1 pushed and deployed 2026-12-11) |
| Unity client (Unity 6000.7.0f1) | `C:\Dev\ROTA.Client6` | live builds come from `feat/gauntlet-clarity`, which sits on `feat/ui-glass-shell` (neither merged to `master`) |
| Web client | `C:\Dev\rota-web` | branch `master`, static Stitch screens (still Obsidian Gilt) |
| Ops dashboard | `C:\Dev\rota-ops-dashboard` | separate repo, private |
| DotD reference | `C:\Dev\dotd-re` | decompiled DotD client (AS3) and `GAP_MAP.md`; reference only |

**Unmerged local branch with finished work:** `docs/system-28-daily-assignments`, the specs for
Systems 28–32 (daily assignments, daily chest and check-in, comeback and account age, gifting, gear
loadouts) in `docs/specs/backlog/`. Not pushed.

The `C:\Dev\ROTA-Qwen` worktree was merged into `main` and removed on 2026-09-07. Nothing lives in
OneDrive — earlier docs referenced a OneDrive path and that is no longer true.

## Build

- **0 errors.** `dotnet build ROTA.slnx` (one known warning: CS8604 in `StarterKitRegistrationTests`)
- **1,450 unit tests green.** `dotnet test tests/ROTA.UnitTests`
- **246 integration tests green.** `dotnet test tests/ROTA.IntegrationTests` (needs Docker)
- 58 migrations, all applied locally and in production. 142 endpoints across 32 controllers.
- Content: 7 chapters / 26 zones / 139 quest nodes · 176 items · 111 gear in 13 sets · 41 magics ·
  37 units · 10 legions · 37 raids · 23 recipes · 435 placeholder icons.

## Live server vs local

**Production runs `main`.** Patch 0.5.0, deployed 2026-11-13:

- **API:** the `main` commit that carries this line (0.5.0). It adds maintenance mode and the message
  of the day, all-or-nothing stat allocation, the 0.8 s pause between raid hits, the one-winner guild
  join and friend request fixes. No migration in this patch.
- **Database:** has every migration through `AddEmailChangeAllowed`. The snapshot taken just before
  that one is `/opt/rota/backups/rota-20261110-pre-895f1b8.dump` on the droplet.
- **WebGL client:** 0.5.0, built from `ROTA.Client6` `14a0c26` (`feat/ui-glass-shell`). Themed login,
  window fills the browser, skill-point screen with real costs, raid Difficulty and Size filters,
  update banner, `/patch-notes/`, maintenance overlay. `/opt/rota/web.prev` holds the previous build
  (`e0d5ec7`).
- **Maintenance mode:** `docker exec rota-api dotnet ROTA.Api.dll maintenance on "line"` / `off` /
  `status`; `motd set <text>` / `motd clear`. Held in Redis, so it survives an API restart. Admin
  accounts pass the gate. Switch it on before a deploy and off after checking the new build.
- **Email:** switched off on the droplet, so "Forgot password?" answers 503 until it is configured.
  `issue-reset-code` below is the way round it.

**Patch 0.5.2.1: deployed 2026-12-11** (owner's go: "deploy all for 0.5.2.1"). API `f86e1b4` (`main`), client
`ee15994` (`feat/gauntlet-clarity`); `web.prev` holds 0.5.2.0. No migration. Maintenance switched OFF
after the check; `/api/status` confirmed `maintenance: false`.

- **Gauntlet:** every ladder stage resolves its raid definition. The entry card shows the run at a glance.
- **World raids:** the ladder pays Attack, Defense and Discernment; every hit rolls for drops, one per point
  spent; the raid hits back; places 1 to 10 multiply the total.
- **Accounts that never stop:** the `nonstop [hours]` CLI command lists who hit or quested in at least that many
  of the last 24 hours (default 20), with their last 72. It only lists; nothing acts on it.
- **Load:** hits on a raid with no shared health run side by side. Hits on a raid with health take turns, and wait
  without holding a database connection. Measure with `tools/loadtest.cs`, against a local server only.
- **Compose on the droplet:** `docker-compose.prod.yml` there drops the `ports:` block, so only Caddy is
  reachable from outside. Keep that edit: if a pull refuses over it, stash, pull, pop, and check the
  published ports with `docker compose config` before starting anything.
- **Suites:** 1,472 unit, 258 integration.

**Patch 0.5.2.0: deployed 2026-12-10** (owner's go: "Yes, deploy it"). API `314f9b4` (`main`), client
`af9aa59` (`feat/ui-glass-shell`); `web.prev` holds 0.5.1.0. No migration. Maintenance switched OFF
after the check; `/api/status` confirmed `maintenance: false`.

- **Client engine:** Unity 6000.7.0f1 LTS. 6000.5 drew garbled UI Toolkit panels on WebGL
  (`GfxDevice::CopyBufferRanges`, UUM-151098); do not build the web client with a 6000.5 editor.
- **Screens:** Gauntlet, Guild and Profile are one page each. Guild chat is a channel in the chat panel.
  x5 in the Gauntlet sends five single strikes. Gauntlet tickets are called Strikes.
- **Error reports:** the page's `error-report.js` posts to `POST /api/client-errors` (anonymous, capped,
  cleaned). Read them with the `client-errors [n]` CLI command or `GET /api/admin/client-errors`.
- **Suites:** 1,450 unit, 246 integration.

**Patch 0.5.1.0: deployed 2026-11-27** (owner's go: "get it live"). API `8819154` (`main`), client
`d266c9e` (`feat/ui-glass-shell`); `web.prev` holds 0.5.0.1. No migration. Maintenance switched OFF
after the check; `/api/status` confirmed `maintenance: false`.

- **Art:** 37 boss splashes at `/icons/splash/<raid id>.jpg` (31 raids, 6 Gauntlet stages) fill the
  fight stage; gear sets and early materials redrawn; Last Lamp sigils share one icon.
  `atlas.png` is no longer in git: the Dockerfile's `atlas` stage packs it (`.dockerignore` lets
  `tools/art/build_atlas.py` in). Live atlas: 383 frames.
- **Maintenance switch in game:** `GET/POST /api/maintenance`, policy `DevOrAdmin` (Admin or
  Developer role). Developer accounts now pass the maintenance gate too. Client: Options >
  Maintenance (dev accounts only) and a MAINTENANCE chip in the header while closed.
- **S10:** `/api/status` carries `minClientVersion` from `Client:MinimumVersion` (unset). Clients from
  0.5.1.0 on cover the game with a Reload card when they are older.
- **S5:** guild rosters send `Presence` (today / week / earlier) to everyone and `LastActiveAt` only
  to members.
- **Market:** a buy the buyer cannot pay for no longer takes the listing off the board (the market is
  still off).
- **Client:** AI disclosure (login card, Options, patch notes), keyboard shortcuts (1/2/3, Q, Esc),
  boss shake and kill fanfare, login card no longer shifts while typing.
- **Suites:** 1,441 unit, 244 integration.

**Patch 0.5.0.1: deployed 2026-11-16** (owner's go). API on `4a8a1ed` through `tools/deploy-server.ps1 -Go` (its first real run; no migration), client `3c35b97` through `deploy-webgl.ps1`; `web.prev` holds 0.5.0. Maintenance was left ON for the owner to check and switch off.

- **API** (`main`, after `8691fef`): `0b435f2` maintenance-mode integration tests; `c665717` stops
  writing the unused `IsUsed` inventory flag (the column stays; it is dropped in the patch after);
  `59d8701` `tools/deploy-server.ps1` (dry run by default, never run for real yet); `82fb66e` two
  players asking each other to be friends at the same moment now end as friends (the losing insert
  accepts the other request); `29b1d5c` raid HP scales with size on top of difficulty
  (`RaidConfig.HpMultiplierBySize`: Personal 1, Small 1, Medium 2.5, Large 5, Titanic 20; guild,
  Gauntlet and World raids unchanged) and a World-raid hit paid with Energy earns 1.5 XP per point
  (`CombatConfig.EnergyHitXpPerPoint*`); `7573218` every campaign raid's base HP (BaseHp and
  PersonalBaseHp) is multiplied per raid through `RaidConfig.BaseHpMultiplierByRaid` (one value per chapter, 125 to
  400; World, guild and Gauntlet raids unlisted, so unchanged), applied before difficulty and size.
  No migration. Every sigil in `items.json` summons Small, so the size multipliers reach players
  only through admin summons (Large) or future bigger sigils.
- **Client** (`feat/ui-glass-shell`, after `14a0c26`): `a10f60e` `deploy-webgl.ps1` refuses test
  builds, uncommitted trees and an unbumped version; `8878188` version 0.5.0.1 and patch notes;
  `579e507` the screen under "Down for an update" reloads when the game reopens, and chat reconnects;
  `9bf735c` raid-list tags wrap instead of overlapping the Health column; `5c826a3` patch notes for
  the raid changes, and the mock follows the Energy XP rule; `3c35b97` patch note for the base HP
  rebase (`dist` refreshed with `apply-webgl-bg.ps1`; the WebGL build itself is unchanged).
- **Clicked through on the local API (2026-11-16):** login shows v0.5.0.1; message of the day shows
  and clears with no empty box; maintenance overlay appears with the owner's line, Try again reopens
  the game, an Admin plays normally while it is on; raid Difficulty/Size filters move the rows and
  every tab count together and show the "No raids match" line; the Admin Gauntlet "Open run" creates
  a run that the Gauntlet screen shows; the Leaderboards admin note shows; the Patch notes link
  opens `/patch-notes/` with 0.5.0.1. Not checked: chat across a maintenance window.
- **Production WebGL build** is in `ROTA.Client6\dist\ROTA-WebGL`, built from `5c826a3` on a clean
  tree (no test lines, no NOT-FOR-DEPLOY marker). Booted locally: v0.5.0.1, talks to the live API.
- **Deploy:** the runbook in the build plan (maintenance on, pull, build, up, then
  `tools/deploy-webgl.ps1`). Push both repos first.

**Production does not migrate on startup.** A deploy with a migration goes in this order:

1. Snapshot the database.
2. Build the new image.
3. Run any admin CLI command from the new image (`docker compose ... run --rm --no-deps api <command>`).
   Every CLI command applies pending migrations first.
4. Start the new API.

## Owner commands for accounts

Run on the droplet as `docker exec rota-api dotnet ROTA.Api.dll <command>`.

| Command | What it does |
|---|---|
| `issue-reset-code {email\|user} [minutes]` | Prints a one-time password reset code without sending email. Default 60 minutes, at most 43200 (30 days). The player redeems it on the login screen: **Forgot password?**, then **Have a code?**, with their email and a new password. A new code replaces the old one. |
| `allow-email-change {user\|guid}` | Allows that player one email change. The game asks them for a new email and their password at their next login; saving it spends the allowance. Players cannot change their email any other way. |

Neither command lets the owner see or set a player's password.

A deploy that adds a migration is a schema change, not just a code push. Note that **every admin CLI
command calls `Database.Migrate()` before it runs**, including `beta-reset` and `gen-beta-key`, so the
first CLI command run against production applies any pending migration whether or not that was the
intent. Snapshot the database first.

**Build WebGL from the main `ROTA.Client6` checkout only.** A build from a second checkout (a git
worktree with a copied `Library`) packed `Main.unity` without its `AppBootstrap`, and the game showed a
black screen. When rolling back with `cp -a web.prev/. web/`, `touch` the restored files: `cp -a` keeps
their older timestamps, so browsers that cached the newer `.data` keep it, and the old wasm then
crashes with "memory access out of bounds".

## Before a public beta

1. **`content/legal/terms.md` is placeholder text** and registration requires accepting it. This is
   the one blocker that is not a command to run.
2. **Email is off on the droplet.** Until it sends, "Forgot password?" answers 503 and every reset
   needs an owner-issued code. DigitalOcean blocks SMTP on 587, so use a relay's alternate port
   through `EMAIL_HOST` / `EMAIL_PORT`.

## Open owner decisions

Full list in `docs/AGENT_BACKLOG.md` under "Owner decisions". The two that gate the most:

- **0k — the sigil rerun rate** (`QuestConfig.SigilRerunDropChance`, currently 15%). Raids are gated
  on sigils and a chapter-6 sigil costs 34–70 days of banked energy. There are 37 raids. This one
  number decides whether a tester sees the game or its first two chapters.
- **0f — player market on or off for the beta.** Built, pen-tested 33/33, `MarketConfig.Enabled`
  ships `false`.

## UI direction (approved 2026-11-09)

The approved layout is a design canvas:
[ROTA UI Rework](https://claude.ai/artifact/79Uzm9i9mi1S7afZDvapku) (private to the owner). It has 10
screens: Home, Quest, Raids, Raid combat, Leaderboards, Profile, Legion, Gauntlet, Guild, Bazaar.

**In the Unity client** (`feat/ui-glass-shell`, live 2026-11-09 at `f0db5ae`):

- **Laid out like their canvas boards:** the shared shell (top bar, collapsible rail, framed stage,
  chat dock), raid combat, Home and the raid list.
- **Home** is "Today": the Gauntlet row, Daily Chest, your raids, the current quest node, and a
  "More" panel for Masteries, Leaderboards and Achievements. The board's Assignments panel is left
  out until daily assignments have a backend.
- **Every other screen has the canvas colours and controls, in its old layout.** That means:
  - glass panels and cards;
  - gold-tint buttons, with solid gold for a screen's one main action;
  - underlined tabs and sentence-case headings.
- **Where it lives:**
  - The shell and raid combat are in `Resources/UI/Glass.uss`, loaded after `Theme.uss`.
  - The other screens get the look from `Theme.uss` itself, which was recoloured in place.
- **The logged-out login card keeps its Obsidian Gilt look.** A restore block in `Glass.uss`, scoped
  to `.app-root--bare`, puts back the classes it shares with the game. A class added to the login
  later needs an entry there too.
- **Two compromises for the 960px WebGL canvas:**
  - Glass is translucency without blur, because UI Toolkit has no backdrop filter.
  - Magic sits under the raid's top bar, not in its bottom bar.

**Shell, the same on every screen:**

- **Top bar:** name, class, level, the Energy / Stamina / Health / Honor meters with their regen
  timers, gold and gems.
- **Left nav rail:** collapses to a monogram strip, and the choice carries across screens.
- **Stage:** fills the middle.
- **Chat:** on the right, with World / Guild / Raid tabs.

**The stage:**

- It is one full-bleed art slot.
- Every panel floats over it as glass. All panels share one transparency (about 65%), a 10px blur and
  a ~10px radius, and sit 12px in from the stage edge.
- Panels flow and wrap; they are never absolutely positioned columns sharing a fixed width (that
  overlapped on Profile).
- **Raid combat:** the name and health bar run across the top. Stamina, the hit buttons, magic and
  "you" run along the bottom. Damage, Loot and Log float over the art.

**Type and colour:**

- Type is Barlow everywhere: one crisp, slightly bold sans.
- The palette is "Iron & Crimson": graphite neutrals with no blue or brown tint, crimson for health,
  and muted gold for highlights only.

**Buttons take the colour of what they spend:**

| Spends | Colour | Where |
|---|---|---|
| Stamina | orange | normal raids |
| Energy | gold | quests and world raids |
| Honor | blue | guild raids; the backend enum is `GuildStamina` |
| Strikes | rose | Gauntlet |
| Gems | coral | gem purchases |

World raids get a small Energy / Stamina / Honor selector beside the hit buttons, and the buttons
recolour to match. An unaffordable action reads "N short" instead of going grey.

**Rejected on the way, so don't bring these back:**

- Obsidian Gilt's blue-grey and gold
- Cinzel and Inter
- letter-spaced caps labels over big numbers
- dashboard stat tiles and pill chips
- the parchment / umber palette
- decorative fonts

## Locked decisions — do not re-litigate

- **Gauntlet battalion power** is `(pATK + ΣbATK) × 4 + (pDEF + ΣbDEF) × 1` on effective stats.
  Discernment crit is passive and never shown in power. Slots are 6 generals + 20 troops. Gauntlet
  combat is a **full replace** of the normal damage path, not an addition to it.
- **Owner UI standards.** Pop-outs, not expansions. Rewards in one fixed replace-only slot. Action
  buttons never move. No grey buttons. Locked options are unselectable. **The skin is the glass
  over stage layout above (Barlow, Iron & Crimson, buttons coloured by what they spend), and it
  replaces Obsidian Gilt. The shared shell (top bar, nav rail, stage, chat) is the app-wide
  template**, not the Gauntlet page.
- **Mock fidelity.** The owner playtests in mock, so mocks stay stateful and the live path is
  verified separately.
- **Tag affinity is highest-only, never summed** — the same rule as Gauntlet trophies. Summing would
  let a legion with three small bonuses beat a true specialist at its own specialty.
- **Orange is the permanent rarity ceiling.** Nothing is ever added above it.

## Known gaps a tester will notice

- **Icons exist but nothing draws them.** 435 placeholder tiles are generated and every content entry
  has a path, but the only sprite load in the client is the class emblem.
- **No achievement browse screen.** Points show on the profile and the endpoint is live.
- **Most screens keep their old layouts.** Raid combat, Home and the raid list match their canvas
  boards. The rest have the canvas colours and controls but are still stacked cards. They do not yet use the canvas boards' stage art with
  panels floating over it. `rota-web` is still Obsidian Gilt throughout.

## Read order for a new session

1. **This file.**
2. `/CLAUDE.md` — architecture and security non-negotiables, plus the per-system build history.
3. `docs/AGENT_BACKLOG.md` — the work queue and the open owner decisions.
4. `docs/OWNER_MANUAL.md` — how to change balance, content and config without touching C#.
5. `docs/ROTA_Function_Reference.md` — signatures, entity fields, endpoint map.

## Run commands

```bash
docker-compose up -d                      # postgres + redis
dotnet build ROTA.slnx                    # 0 errors, 0 warnings expected
dotnet test tests/ROTA.UnitTests          # 1,242 green
dotnet run --project src/ROTA.Api         # server on :5035
```

> **Stop the API before building.** A running instance holds `ROTA.Application.dll` and
> `ROTA.Infrastructure.dll`, so `dotnet build` fails with MSB3027 — and `dotnet test --no-build` then
> passes against the *stale* binaries, which reads as a clean run.
