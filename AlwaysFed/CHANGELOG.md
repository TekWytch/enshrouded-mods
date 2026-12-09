# Changelog

All notable changes to AlwaysFed. Versions are the mod's own `kiln.mod.json` version.

## 1.0.0 — 2026-11-23

First release. The behaviour is frozen here and the design rules below are load-bearing, not
implementation detail.

### What it does

- Keeps every tame animal's feeder stocked by topping up the bowl's **visible slot only**, to
  `feeder_count` (default 200), with **whatever item is already in it**.
- **Never fills an empty feeder.** An empty bowl is the off switch: the mod reports it once and moves on.
- **Never chooses a food**, and cannot check one: species-specific food is real (five bowls, five
  different food ids, no cross-species eating), so the player's first stack is the instruction and a
  wrong stack is maintained just as faithfully.
- **Never removes anything.** Only the stack count in the visible slot is written. A feeder's container
  has more slots internally than the game displays; those are counted in the census and never touched.
- **Never touches animal behaviour.** No hunger-clock rewrite, no routing changes: the animal eats as
  vanilla, the bowl is simply never empty.
- `probe` mode is fully read-only; `apply` is the only mode that writes.

### Added

- Full feeder census in `alwaysfed.log` — every feeder-shaped container with its tail, contents and
  reason (`food` / `empty` / `far` / `full`), so "why isn't my bowl filling" is answerable from the log.
- `feeder_hold` global brake and `feeder_require_animal` proximity gate.
- Hungry-tame coverage report (`feeder_cover`) naming a tame with no stocked bowl in range.
- Config is re-read every sample: no restart, no reload to change behaviour.

### Proven in play (2026-11-23)

- Single-player save: 7 feeders, `feeder: troughs=7 writes=6 fails=0`; both refill paths confirmed —
  animal consumption (199 → 200, 198 → 200 with nobody touching the bowl) and player unload to a
  near-empty stack (50 → 200, then 1 → 200).
- Dedicated server: 91 feeders across every base in the world, 59 refilled `1 → 200`, `fails=0`, empty
  feeders untouched, out-of-range feeders skipped. A vanilla client connected and saw filled bowls
  respond — **no client-side install of any kind**.

### Known limits

- A bowl eaten to exactly zero stays empty until restocked by hand (deliberate: no hidden state).
- Feeder identity is inferred from what is in the bowl, so a bowl holding the wrong species' food is
  kept full of the wrong food.
- A refilled bowl can be drained by hand and refilled again, indefinitely, from one seeded item — the
  mod is a food source as well as a chore remover. Nothing limits it; that is what "keep the bowl full"
  means. Stated in the README so nobody discovers it as a surprise.
- `feeder_tails=08080001` covers every feeder measured; an untested species' feeder is ignored rather
  than mis-filled, and the census makes it visible.
- Feeder scans only see loaded entities; a bowl in an unloaded chunk reads as absent.

### Pre-1.0 iterations (recorded because they explain the shape of the release)

- v0.6-v0.9: full-container writes, then slot-0-only writes; position-keyed feeder identity (entity ids
  reshuffle every load, positions do not).
- v1.2: fixed the fill target to stop learning from a partially-consumed stack.
- v1.3: slot 0 made the sole source of truth — the version that produced the behaviour above.
