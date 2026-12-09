# AlwaysFed 1.0.0

Keeps every tame animal's food bowl stocked. It patches no game files, touches no animal behaviour, and
never decides what a bowl should hold — it keeps topping up whatever you put there. It writes exactly one
number: the stack count in a bowl's visible slot.

## AI disclosure

**This mod was drafted by an AI agent, not typed by a person.** The agent is Hermes Agent: a tool-using
agent with real access to the compiler, to the game's files, to a live dedicated server and to that
server's logs. This is AI-generated content, and this is the one place where that is stated plainly.

The distinction that matters is not "an AI helped" — it is that the agent could **run experiments rather
than recall**: every Enshrouded mechanic this mod depends on was measured against build 26430625 by
reading results out of the game's own structures, not asserted from a model's memory of the game. That is
also why it can be wrong in public and get fixed: the food-economy claims in an earlier draft were
rewritten after in-game testing showed them false, and the correction is in the changelog.

The human role was **creative direction, not code review** — worth stating that precisely, because
"reviewed by a human" would be false here. Aelith Creative set the premise, decided what the mod is not
allowed to do (never fill an empty bowl, never choose a food, never remove anything), planned the
measurements, tested it in single-player and on a live dedicated server — 91 feeders refilled, 7 troughs
in SP, zero failures — ran the honesty pass that deleted claims the mod could not support, and made every
call about what it should refuse to do. **No line of the C# was typed by a person, and no line was
reviewed by eye.**

So the thing you actually want to know is answered plainly: nobody has audited this source. If that is
your bar, the code is five files and it is right here — read it. If you would rather test the claims than
the source, every number below is reproducible from the log lines shown, and every limitation is written
as a limitation. Which model drafted which line is not reconstructible, so it is not claimed either.

## What it does

Every animal you tame gets a bed and a bowl. You place the bed and the bowl, and you put the first stack
of food in. What this mod deletes is only the refilling: once a bowl has been stocked by hand, AlwaysFed
keeps it full from then on.

| Bowl state | What happens |
|---|---|
| Empty | **Nothing. Ever.** An empty bowl means "hands off" — the mod will not fill it. |
| Has food, below the fill target | Topped back up to the target, same item, same slot. |
| Has food, at or above the target | Nothing. It never shrinks a stack you made bigger. |
| Holds something the species does not eat | Treated as that bowl's food and topped up. The mod cannot tell what is correct. |

A feeder is a container with several slots internally but only one on screen. The game displays the
first, and that is the only one anyone sees or touches; the log calls it slot 0.

**The one rule, and why it matters:** species-specific food is real. Measured in play — five bowls, five
different food item ids — and animals will not eat another species' food. The mod has no way to know which
food belongs in a bowl; it only knows what is already in it. So the first stack is an instruction you can
get wrong: seed a bowl with the wrong food and it keeps the wrong food stocked, faithfully, for as long as
that bowl exists. The census in the log tells you what every bowl holds. Knowing what belongs there is
still your job.

**To pause a bowl, empty it.** That is the only off switch you need, and it is physical: you can see it
in the world instead of remembering a config line.

## The honest consequence

A bowl that refills is also a bowl you can take food out of. Seed one bowl with a single item and you can
cycle it — take some out, let it top up, take more — for as long as you like. Nothing in the mod limits
that, and no setting turns it off. It is not a bug being quietly shipped: "keep the bowl full" is the whole
feature, and this is what that means once a player notices. If a free food supply would change the game you
agreed to play, do not leave stocked bowls in that world.

## Requirements

- **Kiln** — `0.2.0-dev.30.1` or newer. This mod declares `apiVersion 0.2.12`; an older runtime will
  refuse it.
- **Enshrouded** on Steam. Verified on build **26430625 (1.4.329)**.
- This is a **managed (.NET) Kiln mod** — `AlwaysFed.dll` is a managed assembly Kiln loads. It is not a
  native `dinput8.dll` mod and not a ShroudForge/EML Lua mod. No game files are patched.
- **Nothing to install on the other players' machines.** The mod is `side: server`, so it acts while a
  world is running on the machine that hosts it.

## Install

### The Kiln launcher (Windows)

Drop the release `.zip` onto the Kiln launcher's window, switch the mod on in a profile, play.

### Command line (Linux/Proton — the path this mod was verified on)

```bash
kilnctl library import AlwaysFed-v1.0.0.zip
kilnctl profile create alwaysfed
kilnctl profile add alwaysfed kiln:always-fed
kilnctl client activate alwaysfed --dir "<path-to>/Enshrouded" --real
```

`--real` is required on `client activate`; without it the command only reports what it would do.
Config appears at `kiln/data/always-fed/alwaysfed.cfg` after the first world load.

**Windows clients have not been tested** — Kiln's launcher route is the documented one and the archive
is the same file, but the verification below was done on Linux/Proton.

### Dedicated server — nothing for players to install

The mod runs **inside the server process**, so it is invisible to clients: same game build, same port,
same protocol. Players join exactly as before.

```bash
kilnctl bundle install --dir <depot> kiln-runtime.zip         # once, if the runtime isn't there
unzip AlwaysFed-v1.0.0.zip -d always-fed                      # folder name is free — the id comes from kiln.mod.json
cp -r always-fed/ <depot>/kiln/mods/always-fed/
printf 'feeder_mode=apply\n' > <depot>/kiln/data/always-fed/alwaysfed.cfg
```

Only three of the archive's files are needed by the loader — `AlwaysFed.dll`, `kiln.mod.json` and
`kiln.gametypes.json`. The rest is documentation; copy the whole folder or don't, it makes no
difference to the runtime.

The server also runs the mod in `probe` mode until you write that cfg line, which is why the step is
there: on a live world you want to read the census once before anything is written.

**The one environment requirement that bites:** a Windows Steamworks game under Wine needs `HOME`
pointing at the depot, because Wine's builtin `lsteamclient.dll` loads its native shim from
`$HOME/.steam/sdk64/steamclient.so`. With the wrong `HOME` the server dies during `Init_Steamworks`
with `No SteamClient023` — **and exits 0, so it looks like a clean start**. Working set:

```
HOME=<depot>
STEAM_COMPAT_CLIENT_INSTALL_PATH=<depot>/.steam/steam
LD_LIBRARY_PATH=<depot>/linux64
WINEDLLOVERRIDES=mshtml=;dinput8=n,b;dbghelp=n,b     # keep dinput8=n,b or Kiln's proxy won't load
```

Keep the server up with a systemd unit whose `ExecStart` is `kilnctl run <instance>` and whose
`ExecStop` is `SIGINT` — `kilnctl` then writes the world before exiting (allow a 180 s stop timeout).

**Never park a backup copy of the mod folder inside `<depot>/kiln/mods/`.** Kiln registers every
subdirectory there as a mod; a duplicate `always-fed.bak-<date>/` beside `always-fed/` registers the
same id twice and breaks the write-declaration registry — every write then fails with
`status=NotDeclared … no loaded mod lists AnimalSaved under "writes"` while the manifest is perfectly
fine. Keep backups outside `mods/`.

## Config

`kiln/data/always-fed/alwaysfed.cfg`, re-read on every sample — no restart, no reload.

| Key | Default | Meaning |
|---|---|---|
| `feeder_mode` | `probe` | `apply` = actually top bowls up. `probe` = report only, writes nothing. |
| `feeder_count` | `200` | Fill target. `0` learns the fullest stack seen. |
| `feeder_tails` | `08080001` | Which `InventorySetup` layout tails count as feeders. |
| `feeder_hold` | `0` | `1` = global brake: watch, write nothing. |
| `feeder_require_animal` | `0` | `1` = only top up a bowl with a tame within `feeder_range`. |
| `feeder_range` | `25` | Metres, used by `feeder_require_animal` and `feeder_cover`. |
| `feeder_cover` | `1` | Report a hungry tame with no stocked bowl in range. |
| `mode` | `probe` | Separate, parked feature: rewrite the animal hunger clock itself. Leave off. |
| `stop_routing` | `0` | `1` = animals stop walking to feeders at all. Not used by the feeder feature. |
| `clear_food_need` | `1` | `1` = clear the sticky "hungry" flag when the clock is refreshed. |

**The default is `probe`.** Nothing is written until you set `feeder_mode=apply`. That is deliberate:
the first run should show you the census of your own world before anything changes in it.

## Known limits

- **A bowl eaten down to exactly zero stays empty** until you restock it. At 200 capacity and one or
  two per meal that is effectively never, but it is the price of having no hidden state, and it is
  deliberate. The coverage line in the log names any hungry animal with no stocked bowl in range, so it
  will not happen silently.
- **Feeder identity is inferred from what is in the bowl.** A bowl holding another species' food will be
  kept full of the wrong food — the mod cannot tell. Stock it right once.
- **The bowl shows one slot and only that slot is written.** A feeder's container has more slots
  internally than the game ever displays; players only see the first. The mod writes that one. Whatever
  sits in the slots you cannot see is counted in the census and left alone.
- **`feeder_tails=08080001` covers every feeder measured so far** (hophare, cat, dog, bird, goat, yak,
  capybara). Fae Deer and Dune Armadillo feeders have not been tested. If a future feeder uses another
  tail it will be ignored, not mis-filled — the census lines in `alwaysfed.log` dump the tail of every
  container near your animals, so it is visible.
- **Feeder scans only see loaded entities.** A bowl in an unloaded chunk reads as absent.
- `feeder_require_animal=1` exists for the "bowl must be in the pen" fantasy; it is not exercised.

## Log

`kiln/data/always-fed/alwaysfed.log`

```
feeder: troughs=7 filled=1 waiting=0 writes=6 fails=0
  FEEDER 0x0000040a why=food d=3.2 slots=[0x33e71cad x50][-][-][-][-][-][-][-]
  0x0000040a:08080001:50/200
  FEEDER 0x00000407 tail=08080001 is empty - not filling it. Drop a stack in by hand and I keep it topped up from there.
  FEEDER 0x0000040a count 50 -> 200 (+150)
  topped up 0x0000040a slot 0 with 0x33e71cad 50 -> 200 status=Written
```

`writes` is the number that matters. `filled` counts this sweep only.

## Reporting a problem

Set `feeder_mode=probe`, reload the world so the census runs, then send `alwaysfed.log` plus:

- which species' feeder it is, and what was in slot 0 at the time
- whether the bowl is in a loaded chunk (walk to it before reporting)
- your Kiln version and game build number

## Compatibility

- **Server-side only.** It acts while the machine hosting the world runs it; clients install nothing and
  cannot desync because of it.
- Writes exactly one thing: the stack count in the bowl's visible slot, in its `Inventory`. No
  save-file surgery, no gameplay values, no hunger-clock rewrite unless you switch the parked `mode`
  feature on.
- No game assets are redistributed. The archive is a compiled managed assembly plus its Kiln metadata.
- Coexists with other Kiln mods; write declarations are enforced by the runtime, so a real conflict
  fails loudly instead of silently corrupting a container.
- **After a game update**, a mod built for an older build may stop loading: Kiln's component layouts are
  tied to the game build the mod was compiled against. If it refuses to load on a new build, that is the
  expected failure, and it fails rather than misbehaving.

## Measured facts this design rests on

- The `InventorySetup` tail identifies *a feeder*, never *which animal*. All seven placed feeders —
  including six different species' — reported `08080001`.
- Entity ids reshuffle on every load; positions do not. Nothing in the mod caches an entity id.
- Two refill paths, both proven separately: animal consumption (199 → 200, 198 → 200 with nobody
  touching the bowl) and player unload to a near-empty stack (50 → 200, then 1 → 200).

## Building from source

Requires the **Kiln mod SDK** (`Kiln.Sdk 0.2.0-dev.30.1`, the same version the release was built
against) and a local Enshrouded install to compile against:

```bash
dotnet build AlwaysFed/AlwaysFed.csproj -c Release -p:KilnServer="/path/to/Enshrouded"
```

`KilnServer` is deliberately not hard-coded — the build reads the game's own assemblies, and only
your machine knows where they are.

## Licence

**Code: MIT.** Take it apart, learn from it, reuse pieces in your own work with attribution. Full text in
`LICENSE`.

**The uploaded file is not a mirror source.** Separate from the code licence, the mod page asks: no
reuploading to other sites, no use in paid or monetised builds, no AI training on this mod, credit
required. Those are distribution permissions rather than licence terms — a fork you build yourself is
governed by MIT, and this page is what this release asks of you.

## Verifying the build

`AlwaysFed.dll` in this archive is
`sha256 ee58d16957708e3087f08f3e5d5d5d206a58ac69a149eaa62594f0d54fd01149`, 41,472 bytes, built from the
1.0.0 source with Kiln.Sdk `0.2.0-dev.30.1` (reproducible: a clean rebuild produces the same hash).
