using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Kiln;

namespace AlwaysFed;

/// <summary>
/// Keeps tame farm animals permanently fed by refreshing <c>AnimalSaved.lastFoodConsumptionTime</c>
/// so the hunger clock never runs out. Nothing is ever removed from a feeder.
///
/// The clock is no longer inferred. Two independent measurements from the live client (2026-11-22)
/// pin it down: the breeding roll is 1800 s wide and nextReproductionCheck - 1800 s lands on the
/// engine clock when that roll was set, and that engine clock tracks world uptime from TickInfo.Clock
/// to within a few seconds. So Time is measured in nanoseconds on an epoch a few seconds before the
/// world goes live, and the mod anchors itself on the first sample where animals exist. If the anchor
/// does not agree with world uptime the mod refuses to guess and says so.
///
/// Stage 1 (default, "mode=probe") is strictly read-only: it reports whether the component can be
/// written at all, and what "now" it would write. Stage 2 ("mode=apply" in alwaysfed.cfg) does the
/// writes. The switch is a text file, so no rebuild and no re-activation between stages.
/// </summary>
public sealed class AlwaysFedMod : Mod
{
    private const string LogName = "alwaysfed.log";
    private const string CfgName = "alwaysfed.cfg";
    private const int EverySteps = 300;               // 5 s at the game's 60 Hz clock
    private const double ReproRollSeconds = 1800.0;   // BreedingSettings roll interval
    private const long NsPerSecond = 1_000_000_000L;
    private const long TicksPerSecond = 60L;
    private const long AnchorToleranceNs = 90 * NsPerSecond;
    private const long RefreshAfterNs = 2 * NsPerSecond;  // guard refresh threshold
    private const int FeederSlots = 8;                    // Inventory is StaticArray8<ItemStack>; a feeder uses one slot
    private const int FeederSlot = 0;                     // the Hophare Feeder's only slot
    private const uint FeederCapacityDefault = 200u;      // what a feeder holds with one slot full

    private bool _anchored;
    private long _epochOffsetNs;                      // engine clock minus world uptime
    private long _nowNs;                              // what we would write
    private string _anchorNote = "not measured yet";
    private long _obsMax;
    private readonly Dictionary<uint, long> _prevTime = new();
    private readonly Dictionary<uint, long> _writeAcked = new();
    private readonly Dictionary<uint, long> _prevNextRepro = new();
    private readonly ConcurrentDictionary<uint, byte> _inFlight = new();
    private int _refills;
    private int _refillLogs;
    private int _guardFails;
    private readonly HashSet<uint> _tplLogged = new();

    private readonly object _fileLock = new();
    private readonly StringBuilder _sb = new();
    private string _logPath = string.Empty;
    private string _cfgPath = string.Empty;
    private ulong _nextStep = 1;
    private int _dumpIndex;

    private string _mode = "probe";
    private string _stopRouting = "0";
    private string _clearFoodNeed = "1";
    private bool _applyRefused;
    private bool _infoLogged;
    private int _writes;
    private int _writeFails;
    private int _writeLogs;

    // feeder refill state
    private string _feederMode = "probe";
    private string _feederCountCfg = "0";
    private uint _feederItem;                        // learned item id (0 = not learned yet)
    private uint _feederStack;                       // learned stack size
    private string _learnPath = "";
    private int _feederWrites;
    private int _feederFails;
    private readonly HashSet<uint> _feederLogged = new();
    private bool _invPolicyLogged;
    private bool _feederSelfTestCfg;
    private bool _selfTestDone;
    private readonly Dictionary<uint, uint> _feederSeen = new();
    private readonly HashSet<uint> _feederLastLog = new();
    private readonly Dictionary<uint, int> _feederExpect = new();   // expected OCCUPIED slots after our fill
    private readonly ConcurrentDictionary<uint, byte> _feederInFlight = new();

    // v1.3: every feeder, every tame. The feeder's own contents are the source of truth.
    // MEASURED 2026-11-23: cat, dog, bird, goat, yak and capybara feeders ALL carry the same
    // InventorySetup tail 08 08 00 01 as the Hophare Feeder, so the tail says "a feeder", never
    // "which animal". Design (Aelith, 2026-11-23): never fill an empty feeder, top up whatever food
    // is already in it. Empty is the natural "hands off, I'm changing this" signal - no registry,
    // no learned state, nothing to get out of step with the world.
    private readonly HashSet<string> _feederTails = new() { "08080001" };
    private bool _feederHold;                 // 1 = watch and report only, write nothing at all
    private bool _feederRequireAnimal;
    private double _feederRange = 25.0;
    private bool _feederCover = true;
    private readonly HashSet<uint> _waitLogged = new();
    private readonly HashSet<uint> _coverLogged = new();

    public override void OnLoad()
    {
        _logPath = Path.Combine(Context.DataDirectory ?? ".", LogName);
        _cfgPath = Path.Combine(Context.DataDirectory ?? ".", CfgName);
        _learnPath = Path.Combine(Context.DataDirectory ?? ".", "feeder-learned.txt");
        try
        {
            // create the folder before the first Say, or those first lines only reach kiln.log
            if (!string.IsNullOrEmpty(Context.DataDirectory)) Directory.CreateDirectory(Context.DataDirectory);
        }
        catch (Exception ex)
        {
            Log.Warn($"could not create {Context.DataDirectory}: {ex.Message}");
        }
        Say($"loaded {Context.Info.Name} {Context.Info.Version} | Kiln {Game.KilnVersion} | phase {Lifecycle.Phase}");
        Say($"data dir: {Context.DataDirectory}");
        try
        {
            if (!File.Exists(_cfgPath))
            {
                File.WriteAllText(_cfgPath,
                    "# AlwaysFed - keep every tame's food bowl stocked. Edit, save, and the mod\n" +
                    "#   picks the change up on its next sample. No restart, no reload.\n" +
                    "#\n" +
                    "# THE ONE RULE: a feeder that has never been stocked is never touched. Put one\n" +
                    "#   stack of that species' food in it by hand, once, and the mod keeps it full from\n" +
                    "#   then on. Take the food out to pause a bowl - empty is the off switch.\n" +
                    "\n" +
                    "# --- feeder refill (this is the part you want) ---\n" +
                    "# feeder_mode = apply  top up slot 0 of every stocked feeder to feeder_count,\n" +
                    "#                      always with whatever food is already in that slot.\n" +
                    "# feeder_mode = probe  read-only: report every bowl and what it would do. Default.\n" +
                    "feeder_mode=probe\n" +
                    "# feeder_count = how full to keep a bowl. 0 learns the fullest stack seen.\n" +
                    "feeder_count=200\n" +
                    "# feeder_tails = which InventorySetup layout tails count as feeders. Every animal\n" +
                    "#   feeder measured so far (hophare, cat, dog, bird, goat, yak, capybara) shares\n" +
                    "#   08080001 - the tail says \"a feeder\", never which animal. Add a tail here if a\n" +
                    "#   future feeder type reports a different one; the census lines in alwaysfed.log\n" +
                    "#   list the tail of every real container near your animals.\n" +
                    "feeder_tails=08080001\n" +
                    "# feeder_hold = 1 stops every write and keeps watching, a global brake. Per-bowl\n" +
                    "#   pause is simply an empty bowl, so you rarely need this.\n" +
                    "feeder_hold=0\n" +
                    "# feeder_require_animal = 1 only tops up a bowl with a tame animal within feeder_range.\n" +
                    "#   0 keeps every stocked bowl full wherever it stands. 0 is the default on purpose:\n" +
                    "#   a bowl that stops being maintained because its animal wandered off is a silent\n" +
                    "#   failure, and silent failures are how animals starve.\n" +
                    "feeder_require_animal=0\n" +
                    "feeder_range=25\n" +
                    "# feeder_cover = 1 reports a hungry tame that has no stocked bowl within feeder_range.\n" +
                    "feeder_cover=1\n" +
                    "\n" +
                    "# --- animal hunger clock (separate feature, parked) ---\n" +
                    "# mode = apply writes the hunger timestamp of every tame animal. Off by default;\n" +
                    "#   the feeder does not need it, and leaving it off leaves animal behaviour alone.\n" +
                    "mode=probe\n" +
                    "# stop_routing = 1 also clears AnimalSaved.willConsumeFood, so animals stop walking to\n" +
                    "#   a feeder at all. 0 leaves their behaviour untouched.\n" +
                    "stop_routing=0\n" +
                    "# clear_food_need = 1 clears the sticky Food bit in AnimalSaved.needs, so an animal\n" +
                    "#   already flagged hungry stops showing as hungry. 0 leaves it set.\n" +
                    "clear_food_need=1\n");
                Say($"wrote default config: {_cfgPath} (probe mode - nothing will be written)");
            }
        }
        catch (Exception ex)
        {
            Say($"could not prepare data dir ({ex.GetType().Name}: {ex.Message}) - output goes to kiln.log only");
        }
        ReadConfig();
        LoadLearned();
        Say($"mode={_mode} stop_routing={_stopRouting} clear_food_need={_clearFoodNeed} " +
            $"feeder_mode={_feederMode} feeder_count={_feederCountCfg} " +
            $"learned=0x{_feederItem:x8}x{_feederStack}");
        Context.Tick.Pre += OnPre;
    }

    public override void OnUnload() => Log.Info("always-fed unloading");

    [Subscribe]
    private void OnServerStarted(ServerStartedEvent e)
    {
        Say($"world live at step {e.Step}");
        _nextStep = 1;
        _anchored = false;
        _epochOffsetNs = 0;
        _nowNs = 0;
        _anchorNote = "not measured yet";
        _obsMax = 0;
        _prevTime.Clear();
        _writeAcked.Clear();
        _applyRefused = false;
        _feederLogged.Clear();
        _feederExpect.Clear();
    }

    [Subscribe]
    private void OnServerStopping(ServerStoppingEvent e) => Say($"server stopping ({e.Reason})");

    private void OnPre(in TickInfo tick)
    {
        // The guard runs on EVERY tick so a re-asserted Food bit lives for at most a frame. It only
        // writes when there is something to fix, so a settled herd costs a handful of reads per tick.
        try { Guard(); }
        catch (Exception ex)
        {
            if (_guardFails++ < 3) Say($"guard failed at step {tick.Step}: {ex.GetType().Name}: {ex.Message}");
        }

        if (tick.Step < _nextStep) return;
        _nextStep = tick.Step + EverySteps;
        try
        {
            Sample(tick);
        }
        catch (Exception ex)
        {
            Say($"sample #{_dumpIndex + 1} at step {tick.Step} FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void Sample(in TickInfo tick)
    {
        _dumpIndex++;
        _sb.Clear();
        ReadConfig();

        double clockSeconds = tick.Clock / 60.0;
        double unixSeconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        long uptimeNs = (long)tick.Clock * NsPerSecond / TicksPerSecond;

        // ---- write policy: the question that gates the whole thing -------------------------
        WorldWriteInfo? info = null;
        try { info = World.WriteInfo("AnimalSaved"); }
        catch (Exception ex) { Line($"writeinfo failed: {ex.GetType().Name}: {ex.Message}"); }

        // one-shot: is Inventory writable from a mod at all, before anything is attempted
        if (!_invPolicyLogged && _censusDone != 0)
        {
            _invPolicyLogged = true;
            try
            {
                var wi = World.WriteInfo("Inventory");
                Line($"FEEDERINFO Inventory size={wi.ComponentSize} state={wi.State} canWrite={wi.CanWrite} " +
                     $"gameWriters={wi.GameWriterCount}[{string.Join(",", wi.GameWriters)}] saveTracked={wi.SaveTracked?.ToString() ?? "?"}");
                if (!wi.CanWrite) Line($"FEEDERINFO reason: {wi.Reason}");
            }
            catch (Exception ex) { Line($"FEEDERINFO unavailable: {ex.GetType().Name}: {ex.Message}"); }
        }
        if (info is not null && info.FactsKnown && !_infoLogged)
        {
            _infoLogged = true;
            Line($"WRITEINFO AnimalSaved size={info.ComponentSize} state={info.State} canWrite={info.CanWrite} " +
                 $"gameWriters={info.GameWriterCount}[{string.Join(",", info.GameWriters)}] initWriters={info.InitWriterCount} " +
                 $"saveTracked={info.SaveTracked?.ToString() ?? "?"} replTracked={info.ReplicationTracked?.ToString() ?? "?"} " +
                 $"attribute={info.Attribute}");
            if (!info.CanWrite) Line($"WRITEINFO reason: {info.Reason}");
            if (info.ComponentSize != 0 && info.ComponentSize != 56)
                Line($"WRITEINFO WARNING: expected 56 bytes, game reports {info.ComponentSize}");
        }

        // ---- read every tame animal --------------------------------------------------------
        var animals = World.Find("IsTame");
        long newest = 0;
        uint newestId = 0;
        int hungry = 0, tame = 0, fed = 0;
        var rows = new List<string>();
        var reproDeltas = new List<long>();
        var nextRepros = new List<long>();

        foreach (var animal in animals)
        {
            var id = animal.Value;
            if (!World.TryRead<Ecs.AnimalSaved>(animal, "AnimalSaved", out var saved)) continue;
            tame++;

            long last = saved.lastFoodConsumptionTime.value;
            long lastRepro = saved.lastValidReproduction.value;
            long nextRepro = saved.nextReproductionCheck.value;
            string needs = saved.needs.ToString();
            if (needs != "0") hungry++;

            if (last > newest) { newest = last; newestId = id; }
            if (last > _obsMax) _obsMax = last;
            if (nextRepro > 0) nextRepros.Add(nextRepro);
            if (lastRepro > 0 && nextRepro > lastRepro) reproDeltas.Add(nextRepro - lastRepro);

            // an engine write that moves the stamp forward by a whole feeding cycle is an eat;
            // movement that matches our own last write is just our write being read back
            if (_prevTime.TryGetValue(id, out var before) && last > before)
            {
                bool ours = _writeAcked.TryGetValue(id, out var wroteIt) && last == wroteIt;
                if (!ours) Line($"  EAT 0x{id:x8} stamp moved {before} -> {last} (+{last - before}) by the engine");
            }
            _prevTime[id] = last;

            // read-back: did the engine keep the stamp we wrote?
            if (_writeAcked.TryGetValue(id, out var wrote) && last == wrote) fed++;

            // breeding: nextReproductionCheck is re-rolled after each successful roll, so movement
            // here is the only direct evidence that the herd is actually breeding.
            if (_prevNextRepro.TryGetValue(id, out var prevRepro) && nextRepro != prevRepro)
            {
                Line($"  REPRO 0x{id:x8} nextRepro {prevRepro} -> {nextRepro} " +
                     $"({(nextRepro - prevRepro) / (double)NsPerSecond:F0}s, lastRepro={(lastRepro > 0 ? "set" : "0")})");
            }
            _prevNextRepro[id] = nextRepro;

            rows.Add($"  animal 0x{id:x8} lastFood={last} nextRepro={nextRepro} lastRepro={lastRepro} " +
                     $"willEat={saved.willConsumeFood} needs={needs}");

            // Template truth beats guesswork. The reproduction and hunger setups live on the Animal
            // template component, so read it by name once per animal: whatever the real distance and
            // chance are, they end the argument about whether a failed roll is bad luck or a gate.
            if (_tplLogged.Add(id))
            {
                try
                {
                    if (World.TryRead<Ecs.Animal>(animal, "Animal", out var tpl))
                    {
                        var rs = tpl.reproductionSetup;
                        var hs = tpl.hungerSetup;
                        Line($"  TPL 0x{id:x8} reproDist={rs.maxReproductionDistance} chance={rs.baseReproductionChance} " +
                             $"reproRate={(double)rs.reproductionRate.value / NsPerSecond:F0}s " +
                             $"hungerMin={(double)hs.timeUntilHungerMinDuration.value / NsPerSecond:F0}s " +
                             $"hungerMax={(double)hs.timeUntilHungerMaxDuration.value / NsPerSecond:F0}s " +
                             $"foodRate={(double)hs.foodConsumptionRate.value / NsPerSecond:F0}s");
                    }
                    else
                    {
                        _tplLogged.Remove(id);
                    }
                }
                catch (Exception ex)
                {
                    Line($"  TPL 0x{id:x8} unavailable: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        // ---- engine clock: anchor once, then track world uptime ----------------------------
        EstimateNow(uptimeNs, nextRepros);

        Line($"===== sample #{_dumpIndex} step {tick.Step} clock {tick.Clock} ({clockSeconds:F0}s) dClock {tick.ClockDelta} =====");
        Line($"clock: uptime={uptimeNs / NsPerSecond}s offset={_epochOffsetNs / NsPerSecond}s " +
             $"anchored={_anchored} now={_nowNs} ({(double)_nowNs / NsPerSecond:F1}s) note={_anchorNote} " +
             $"obsMax={_obsMax} unixSec={unixSeconds:F0}");
        Line($"tame={tame} needsNonZero={hungry} fed={fed} refills={_refills} newestStamp 0x{newestId:x8}={newest} mode={_mode}");
        if (_nowNs > 0) Line($"{(_mode == "apply" ? "WRITING" : "WOULD WRITE")} lastFood <- {_nowNs} on {tame} animals ({(double)_nowNs / NsPerSecond:F1}s of engine time)");
        foreach (var r in rows) Line(r);

        foreach (var baseEntity in World.Find("ClientBaseIdComponent"))
        {
            if (!World.TryRead<Ecs.ClientBaseIdComponent>(baseEntity, "ClientBaseIdComponent", out var c)) continue;
            Line($"BASE 0x{baseEntity.Value:x8} farmingAnimal={c.farmingAnimalCount} " +
                 $"hungry={c.hungryFarmingAnimalCount} withoutBed={c.animalsWithoutBedCount}");
        }

        // ---- the actual work ----------------------------------------------------------------
        if (_mode == "apply")
        {
            if (info is not null && !info.CanWrite)
            {
                if (!_applyRefused)
                {
                    _applyRefused = true;
                    Say($"NOT APPLYING: kiln.world will not write AnimalSaved - {info.Reason}");
                }
            }
            else if (_nowNs <= 0)
            {
                if (_dumpIndex % 12 == 1) Say("waiting for the engine clock: no tame animal has reported a nextReproductionCheck yet");
            }
            else
            {
                Apply(animals, _nowNs);
            }
        }

        // ---- feeder refill: keep the trough full so the real eat->breed loop keeps running ----
        try { FeederSweep(); }
        catch (Exception ex) { Line($"feeder sweep failed: {ex.GetType().Name}: {ex.Message}"); }

        _sb.AppendLine();
        Flush();
        Log.Info($"always-fed #{_dumpIndex}: tame={tame} needs={hungry} now={_nowNs} mode={_mode} writes={_writes} fails={_writeFails}");
    }

    /// <summary>
    /// Work out what the engine calls "now", in the same units and epoch AnimalSaved's Time fields
    /// use, without asking the engine for a clock it does not expose.
    ///
    /// nextReproductionCheck is re-rolled at load as (engine now + 1800 s), so the largest value in
    /// the herd says where the engine clock stood a moment ago. World uptime from TickInfo.Clock says
    /// the same thing from the other side; the gap between them is the epoch offset (a few seconds of
    /// menu time before the world went live). If the two disagree by more than 90 s the assumption is
    /// wrong for this build, and the mod writes nothing rather than a number it cannot justify.
    /// </summary>
    private void EstimateNow(long uptimeNs, List<long> nextRepros)
    {
        if (!_anchored)
        {
            if (nextRepros.Count == 0)
            {
                _anchorNote = "no nextReproductionCheck yet";
                return;
            }
            long latest = long.MinValue;
            foreach (var v in nextRepros) if (v > latest) latest = v;

            long checkNs = latest - (long)(ReproRollSeconds * NsPerSecond);
            long offset = checkNs - uptimeNs;
            if (checkNs > 0 && Math.Abs(offset) <= AnchorToleranceNs)
            {
                _epochOffsetNs = offset;
                _anchored = true;
                _anchorNote = $"anchored on nextReproductionCheck: engine clock was {checkNs / NsPerSecond}s " +
                              $"at {uptimeNs / NsPerSecond}s of uptime";
                Say($"clock anchored: offset {offset / NsPerSecond}s ({_anchorNote})");
            }
            else
            {
                _anchorNote = $"nextReproductionCheck implies {checkNs / NsPerSecond}s at {uptimeNs / NsPerSecond}s " +
                              $"of uptime - outside 90s, not trusting it";
                if (_dumpIndex <= 2) Say($"clock anchor rejected: {_anchorNote}");
                return;
            }
        }
        _nowNs = uptimeNs + _epochOffsetNs;
    }

    private void Apply(IReadOnlyList<EntityId> animals, long now)
    {
        foreach (var animal in animals)
        {
            if (!World.TryRead<Ecs.AnimalSaved>(animal, "AnimalSaved", out _)) continue;
            if (_inFlight.ContainsKey(animal.Value)) continue;
            Write(animal, animal.Value, now);
        }
    }

    /// <summary>
    /// The fast path. Hunger is evaluated by the engine's own animal programs, which can re-assert the
    /// Food bit at any tick, so a 5 s sweep leaves the marker on screen for up to 5 s (visible as a
    /// flicker). This runs every tick and only touches an animal when there is something to fix:
    /// the Food bit is set again, or the stamp has aged past RefreshAfterNs. A settled herd does no
    /// writes at all, so the cost is a read per animal per tick rather than a write.
    /// </summary>
    private void Guard()
    {
        if (_mode != "apply" || _nowNs <= 0) return;
        long now = _nowNs;
        foreach (var animal in World.Find("IsTame"))
        {
            var id = animal.Value;
            if (_inFlight.ContainsKey(id)) continue;
            if (!World.TryRead<Ecs.AnimalSaved>(animal, "AnimalSaved", out var saved)) continue;

            long last = saved.lastFoodConsumptionTime.value;
            bool food = (((byte)saved.needs) & (byte)Ecs.Animal_NeedsMask.Food) != 0;
            if (!food && now - last < RefreshAfterNs) continue;

            if (food)
            {
                _refills++;
                if (_refillLogs < 20 || _refills % 200 == 0)
                {
                    _refillLogs++;
                    Say($"refill 0x{id:x8}: engine re-set Food {(now - last) / (double)NsPerSecond:F1}s " +
                        $"after our stamp (refills={_refills})");
                }
            }
            Write(animal, id, now);
        }
    }

    private void Write(EntityId animal, uint id, long value)
    {
        bool routing = _stopRouting == "1";
        bool clear = _clearFoodNeed == "1";

        // Tracked write through the engine's own path: the save and the clients see it, and
        // the layout is the game's rather than an offset we assumed.
        //
        // Two fields, one purpose. lastFoodConsumptionTime is the hunger clock: left alone it
        // crosses the template's timeUntilHungerMinDuration (60-120 s) and the engine flags the
        // animal. needs is that flag, and it is sticky - refreshing the clock does not clear a
        // flag that is already set, only a real eat does. So clear the bit here as well;
        // Shelter and Sleep in the same byte are left alone.
        _inFlight[id] = 1;
        World.Update<Ecs.AnimalSaved>(animal, (ref Ecs.AnimalSaved v) =>
        {
            v.lastFoodConsumptionTime = new Ecs.Time { value = value };
            if (clear) v.needs = (Ecs.Animal_NeedsMask)((byte)v.needs & ~(byte)Ecs.Animal_NeedsMask.Food);
            if (routing) v.willConsumeFood = false;
        }).ContinueWith(t =>
        {
            var res = t.IsCompletedSuccessfully ? t.Result : null;
            bool ok = res is not null && (res.Status == WorldWriteStatus.Written || res.Status == WorldWriteStatus.Unchanged);
            _inFlight.TryRemove(id, out _);
            lock (_fileLock)
            {
                if (ok) { _writes++; _writeAcked[id] = value; } else _writeFails++;
                if (!ok || _writeLogs < 3 || _writes % 400 == 0)
                {
                    _writeLogs++;
                    string line = ok
                        ? $"WRITE 0x{id:x8} lastFood <- {value} ({res!.Status}, saveTracked={res.SaveTracked?.ToString() ?? "?"})"
                        : $"WRITE 0x{id:x8} FAILED status={(res?.Status.ToString() ?? t.Exception?.GetType().Name ?? "task failed")} reason={res?.Reason}";
                    try { File.AppendAllText(_logPath, line + Environment.NewLine); } catch { }
                    if (!ok) Log.Warn(line);
                }
            }
        });
    }

    // ------------------------------------------------------------------ feeder refill (v0.6)
    //
    // A trough is an entity carrying AnimalTarget { setup{isBed,isFood,isInteresting}, types, targetOffset }
    // plus a plain 8-slot Inventory of ItemStack { HashKey32 id; ItemData { uint count; EntityId pide } }.
    // setup.isFood separates a trough from a bed; types is the species mask (Bunny = 8).
    // So "always full" = put an item back into the slots an animal emptied. Occupied slots are never
    // touched, and the item id is learned from whatever an animal leaves behind - no guessing.

    private int _censusDone;
    private int _censusTries;

    // One-shot ground-truth dump: which components actually exist in this world, how many entities
    // carry each animal/feeding-related one, and — for any Inventory-bearing entity standing next to
    // a tame animal — its complete component roster. Written because World.Find("AnimalTarget") kept
    // returning zero while a stocked trough was in front of the player. Waits for a loaded world
    // first: at boot the server world holds 0 entities, and an early dump answered nothing.
    // One-shot ground truth, round 2. Round 1 proved: no Trough/Feeder component exists, AnimalTarget
    // is on the ANIMAL (its current target), and World.Has(e,"IsTame") answers false even for entities
    // Find("IsTame") lists — so find by component, never by Has(). What is still unknown is which
    // container component the Hophare Feeder uses and which item hash "Hophare Food" is.
    // This pass prints every container-shaped entity with its distance to a tame animal, the decoded
    // 8 slots of its Inventory, and the raw InventorySetup bytes (the slot/permission layout).
    private void FeederCensus()
    {
        int ents = -1;
        try { ents = World.EntityCount; } catch { }
        _censusTries++;
        if (ents < 200 && _censusTries < 400) return;   // world not loaded yet -> retry next sweep
        _censusDone = 1;

        try
        {
            var animals = new List<double[]>();
            try
            {
                foreach (var a in World.Find("IsTame"))
                {
                    try { if (World.TryGetPosition(a, out var ap)) animals.Add(new[] { ap.X, ap.Y, ap.Z }); } catch { }
                }
            }
            catch (Exception ex) { Say($"CENSUS animals failed {ex.GetType().Name}: {ex.Message}"); }

            int invCount = -1, setupCount = -1;
            try { invCount = World.Find("Inventory").Count; } catch { }
            try { setupCount = World.Find("InventorySetup").Count; } catch { }
            Say($"CENSUS2 start entities={ents} tame={animals.Count} inventories={invCount} setups={setupCount}");

            var seen = new HashSet<uint>();
            int rows = 0;

            void DumpOne(Kiln.EntityId e, string via)
            {
                if (!seen.Add(e.Value)) return;
                if (!World.TryGetPosition(e, out var wp)) return;
                double best = animals.Count > 0 ? 1e9 : -1;
                foreach (var an in animals)
                {
                    double dx = wp.X - an[0], dy = wp.Y - an[1], dz = wp.Z - an[2];
                    double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (d < best) best = d;
                }
                if (animals.Count > 0 && best > 80.0) return;          // far from every animal -> not the feeder
                rows++;
                if (rows > 60) return;

                var comps = new StringBuilder();
                foreach (var cn in new[] { "Inventory", "InventorySetup", "DefaultInventory", "FoodBait" })
                {
                    try
                    {
                        if (!World.Has(e, cn)) continue;
                        var b = World.ReadBytes(e, cn);
                        if (b == null) { comps.Append($" {cn}=null"); continue; }
                        comps.Append(cn == "Inventory" ? $" inv[{SlotStr(b, 8)}]" : $" {cn}[{HexStr(b, 96)}]");
                    }
                    catch { }
                }
                Say($"CENSUS2 ROW 0x{e.Value:x8} via={via} d={(best < 0 ? -1 : best):F1} pos=({wp.X:F1},{wp.Y:F1},{wp.Z:F1}){comps}");
            }

            try { foreach (var e in World.Find("InventorySetup")) DumpOne(e, "setup"); }
            catch (Exception ex) { Say($"CENSUS2 setup pass failed {ex.GetType().Name}"); }
            try { foreach (var e in World.Find("Inventory")) DumpOne(e, "inv"); }
            catch (Exception ex) { Say($"CENSUS2 inv pass failed {ex.GetType().Name}"); }
            try { foreach (var e in World.Find("DefaultInventory")) DumpOne(e, "def"); }
            catch (Exception ex) { Say($"CENSUS2 def pass failed {ex.GetType().Name}"); }

            Say($"CENSUS2 done rows={rows} seen={seen.Count}");
        }
        catch (Exception ex)
        {
            try { Say($"CENSUS2 failed {ex.GetType().Name}: {ex.Message}"); } catch { }
        }
    }

    // "0x<hash>:<count>|0x..:.." — 12-byte slots (ItemStack = HashKey32 id + uint count + uint pide).
    private static string SlotStr(byte[] b, int slots)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < slots; i++)
        {
            int off = i * 12;
            if (off + 12 > b.Length) break;
            uint id = BitConverter.ToUInt32(b, off);
            uint cnt = BitConverter.ToUInt32(b, off + 4);
            if (i > 0) sb.Append('|');
            sb.Append(id == 0 && cnt == 0 ? "-" : $"0x{id:x8}:{cnt}");
        }
        return sb.ToString();
    }

    private static string HexStr(byte[] b, int max)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < b.Length && i < max; i++) sb.Append(b[i].ToString("x2"));
        return sb.ToString();
    }
    private void FeederSweep()
    {
        if (_censusDone == 0) FeederCensus();
        int troughs = 0, filledNow = 0, waiting = 0;
        var rows = new List<string>();
        var stats = new List<string>();

        // Per-tail food and capacity, with the global cfg values as the fallback for a tail that has
        // never been stocked. Nothing is written into a feeder until its tail's food is known.
        uint gCap = FeederCapacityDefault;
        if (_feederCountCfg != "0" && uint.TryParse(_feederCountCfg, out var pinCap) && pinCap > 0) gCap = pinCap;

        // Every tame animal, once: the range gate needs nearest-animal distance, the coverage pass needs
        // each animal's own Food need.
        var animals = new List<uint>();
        var aent = new List<EntityId>();
        var apos = new List<double[]>();
        try
        {
            foreach (var a in World.Find("IsTame"))
            {
                try { if (World.TryGetPosition(a, out var ap)) { animals.Add(a.Value); aent.Add(a); apos.Add(new[] { ap.X, ap.Y, ap.Z }); } } catch { }
            }
        }
        catch { }

        double NearestAnimal(double x, double y, double z)
        {
            double best = -1;
            foreach (var an in apos)
            {
                double dx = x - an[0], dy = y - an[1], dz = z - an[2];
                double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (best < 0 || d < best) best = d;
            }
            return best;
        }

        // Feeders that can actually serve someone right now (their tail's food is known). The coverage
        // pass uses this to answer "is a hungry animal standing next to nothing it can eat".
        var served = new List<(uint id, double[] pos)>();

        foreach (var target in World.Find("Inventory"))
        {
            var id = target.Value;
            try
            {
                if (!World.TryRead<Ecs.Inventory>(target, "Inventory", out var inv)) continue;

                // A feeder is a feeder by the prop's InventorySetup tail, never by what happens to be
                // inside it: a chest holding Hophare Food matched on content alone.
                if (!IsFeederSetup(target, out var tail)) continue;

                uint cap = gCap;
                uint item0 = inv.slots[0].id.value, count0 = inv.slots[0].data.count;
                bool havePos = World.TryGetPosition(target, out var wp);
                uint want = item0;                       // slot 0 decides the food; nothing is ever guessed
                bool stocked = item0 != 0 && count0 != 0;

                bool foodHere = false;
                var slots = new StringBuilder();
                for (int i = 0; i < FeederSlots; i++)
                {
                    uint it = inv.slots[i].id.value, n = inv.slots[i].data.count;
                    if (it != 0 && n != 0) { slots.Append($"[0x{it:x8}:{n}]"); if (it == want) foodHere = true; }
                    else slots.Append("[-]");
                }

                double dist = -1;
                if (havePos) dist = NearestAnimal(wp.X, wp.Y, wp.Z);
                bool inRange = dist >= 0 && dist <= _feederRange;

                troughs++;
                if (foodHere) Learn(item0, count0);
                if (stocked) served.Add((id, havePos ? new[] { wp.X, wp.Y, wp.Z } : null));
                stats.Add($"0x{id:x8}:{tail}:{count0}/{(count0 == 0 ? "-" : cap.ToString())}{(inRange ? "" : "!far")}");

                if (_feederLogged.Add(id))
                {
                    string where = havePos ? $"pos=({wp.X:F1},{wp.Y:F1},{wp.Z:F1})" : "pos=?";
                    rows.Add($"  FEEDER 0x{id:x8} tail={tail} why={(stocked ? "food" : "empty")} d={(dist < 0 ? -1 : dist):F1} {where} slots={slots}");
                }

                // report eating: a count that drops between sweeps is the animals feeding themselves
                if (_feederSeen.TryGetValue(id, out var prev) && prev != count0 && _feederLastLog.Add(id))
                    rows.Add($"  FEEDER 0x{id:x8} count {prev} -> {count0} ({(long)count0 - prev:+#;-#;0})");
                _feederSeen[id] = count0;
                _feederLastLog.Remove(id);

                if (_feederMode != "apply" || _feederHold) continue;   // hold: learn + report, never write

                // The feeder stays a real object doing the real job: with no tame animal in range it is
                // not this feeder's turn yet, and it is left exactly as it stands.
                if (_feederRequireAnimal && !inRange)
                {
                    waiting++;
                    if (_waitLogged.Add(id))
                        rows.Add($"  FEEDER 0x{id:x8} tail={tail} holding: no tame animal within {_feederRange:F0} m (nearest {(dist < 0 ? "none" : dist.ToString("F1") + " m")})");
                    continue;
                }
                _waitLogged.Remove(id);

                // Self-test: write slot 0 back with exactly what it already holds. Changes nothing in the
                // world, but proves World.Update on Inventory is accepted - otherwise a refill would only
                // be discovered as broken the first time an animal empties the feeder.
                if (_feederSelfTestCfg && !_selfTestDone && count0 > 0 && item0 == want)
                {
                    _selfTestDone = true;
                    rows.Add($"  FEEDER 0x{id:x8} self-test: rewriting slot0 {want:x8}x{count0} unchanged");
                    FeederFill(target, id, want, count0, count0, count0);
                }
                else if (!stocked)
                {
                    if (_feederLogged.Add(id ^ 0x40000000u))
                        rows.Add($"  FEEDER 0x{id:x8} tail={tail} is empty - not filling it. Drop a stack in by hand and I keep it topped up from there.");
                }
                else if (count0 >= cap) { }
                else if (item0 == 0 || item0 == want)
                {
                    if (FeederFill(target, id, want, cap, item0, count0)) filledNow++;
                }
                else if (_feederLogged.Add(id ^ 0x80000000u))
                    rows.Add($"  FEEDER 0x{id:x8} slot0 holds 0x{item0:x8}:{count0} - not our food, leaving it untouched");
            }
            catch (Exception ex)
            {
                rows.Add($"  FEEDER 0x{id:x8} error: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Coverage: a hungry animal with no stocked feeder in range is the one failure the fill loop
        // cannot fix - the player has to put a feeder there. Say it once per animal, not twice.
        if (_feederCover)
        {
            for (int ai = 0; ai < animals.Count; ai++)
            {
                uint a = animals[ai];
                bool needsFood = false;
                try
                {
                    if (World.TryRead<Ecs.AnimalSaved>(aent[ai], "AnimalSaved", out var sv))
                        needsFood = (((byte)sv.needs) & (byte)Ecs.Animal_NeedsMask.Food) != 0;
                }
                catch { }
                if (!needsFood) { _coverLogged.Remove(a); continue; }

                double bestD = -1; uint bestId = 0;
                foreach (var f in served)
                {
                    if (f.pos == null) continue;
                    double dx = apos[ai][0] - f.pos[0], dy = apos[ai][1] - f.pos[1], dz = apos[ai][2] - f.pos[2];
                    double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (bestD < 0 || d < bestD) { bestD = d; bestId = f.id; }
                }
                if (bestD >= 0 && bestD <= _feederRange) { _coverLogged.Remove(a); continue; }
                if (_coverLogged.Add(a))
                    rows.Add($"  COVER animal=0x{a:x8} wants food, nearest stocked feeder {(bestD < 0 ? "none" : $"0x{bestId:x8} at {bestD:F1} m")} - needs a feeder within {_feederRange:F0} m");
            }
        }

        rows.Insert(0, $"  feeder: troughs={troughs} mode={_feederMode} tails={string.Join(",", _feederTails)} " +
                       $"filled={filledNow} waiting={waiting} writes={_feederWrites} fails={_feederFails} [{(stats.Count == 0 ? "none" : string.Join(" ", stats))}]");
        foreach (var r in rows) Line(r);
    }

    // A feeder prop's own InventorySetup ends with a 4-byte layout tail. Hophare Feeder ends 08 08 00 01;
    // chests and animal beds end ... 18 18 01. The tail - not the contents - is what tells a feeder apart
    // from a chest standing in the same pen. Tails are an allowlist (feeder_tails) so every Animal
    // Furniture feeder the player builds can be covered by a config line instead of a rebuild.
    private static bool IsHex8(string s)
    {
        if (s == null || s.Length != 8) return false;
        foreach (var c in s)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        return true;
    }

    private string FeederTail(EntityId e)
    {
        var b = World.ReadBytes(e, "InventorySetup");
        if (b == null || b.Length < 6) return null;
        int o = b.Length - 4;
        return $"{b[o]:x2}{b[o + 1]:x2}{b[o + 2]:x2}{b[o + 3]:x2}";
    }

    private bool IsFeederSetup(EntityId e, out string tail)
    {
        tail = null;
        try { tail = FeederTail(e); } catch { return false; }
        return tail != null && _feederTails.Contains(tail);
    }

    private bool IsFeederSetup(EntityId e) => IsFeederSetup(e, out _);

    private void Learn(uint item, uint n)
    {
        bool dirty = false;
        if (_feederItem != item) { _feederItem = item; dirty = true; }
        if (n > _feederStack) { _feederStack = n; dirty = true; }
        if (!dirty) return;
        try
        {
            if (_learnPath.Length > 0)
                File.WriteAllText(_learnPath, $"item={_feederItem}\ncount={_feederStack}\n");
        }
        catch { /* learning is best-effort; the log still carries it */ }
    }

    private void LoadLearned()
    {
        try
        {
            if (_learnPath.Length == 0 || !File.Exists(_learnPath)) return;
            foreach (var raw in File.ReadAllLines(_learnPath))
            {
                int eq = raw.IndexOf('=');
                if (eq <= 0) continue;
                var k = raw[..eq].Trim().ToLowerInvariant();
                var v = raw[(eq + 1)..].Trim();
                if (k == "item") uint.TryParse(v, out _feederItem);
                else if (k == "count") uint.TryParse(v, out _feederStack);
            }
        }
        catch { }
    }

    // Top the feeder up to its one-slot capacity. Only slot 0 is ever written, and only when that slot
    // is empty or already holds the food we stock - anything else in it belongs to the player.
    private bool FeederFill(EntityId target, uint id, uint item, uint cap, uint haveItem, uint haveCount)
    {
        if (!_feederInFlight.TryAdd(id, 1)) return false;
        try
        {
            World.Update<Ecs.Inventory>(target, (ref Ecs.Inventory v) =>
            {
                v.slots[FeederSlot] = new Ecs.ItemStack { id = new() { value = item }, data = new() { count = cap } };
            }).ContinueWith(t =>
            {
                _feederInFlight.TryRemove(id, out _);
                if (t.IsFaulted)
                {
                    _feederFails++;
                    Say($"feeder 0x{id:x8}: top-up failed - {t.Exception?.GetBaseException().GetType().Name}: " +
                        $"{t.Exception?.GetBaseException().Message}");
                    return;
                }
                _feederWrites++;
                Say($"feeder 0x{id:x8}: topped up 0x{item:x8} {haveCount}->{cap} status={t.Result}");
            });
            return true;
        }
        catch (Exception ex)
        {
            _feederInFlight.TryRemove(id, out _);
            _feederFails++;
            Say($"feeder 0x{id:x8}: fill threw {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryParseHex(string s, out uint value)
    {
        value = 0;
        var t = s.Trim();
        if (t.StartsWith("0x")) return uint.TryParse(t[2..], System.Globalization.NumberStyles.HexNumber, null, out value);
        return uint.TryParse(t, out value);
    }

    private void ReadConfig()
    {
        try
        {
            if (!File.Exists(_cfgPath)) return;
            foreach (var raw in File.ReadAllLines(_cfgPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line[..eq].Trim().ToLowerInvariant();
                string v = line[(eq + 1)..].Trim().ToLowerInvariant();
                if (k == "mode" && (v == "probe" || v == "apply")) _mode = v;
                else if (k == "stop_routing") _stopRouting = v == "1" ? "1" : "0";
                else if (k == "clear_food_need") _clearFoodNeed = v == "0" ? "0" : "1";
                else if (k == "feeder_mode") _feederMode = v == "apply" ? "apply" : "probe";
                else if (k == "feeder_count") _feederCountCfg = v.Length == 0 ? "0" : v;
                else if (k == "feeder_selftest") _feederSelfTestCfg = v == "1";
                else if (k == "feeder_tails")
                {
                    _feederTails.Clear();
                    foreach (var t in v.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var tt = t.Trim().ToLowerInvariant().Replace("0x", "");
                        if (IsHex8(tt)) _feederTails.Add(tt);
                    }
                    if (_feederTails.Count == 0) _feederTails.Add("08080001");
                }
                else if (k == "feeder_hold") _feederHold = v == "1";
                else if (k == "feeder_require_animal") _feederRequireAnimal = v == "1";
                else if (k == "feeder_range") { if (double.TryParse(v, out var fr) && fr > 0) _feederRange = fr; }
                else if (k == "feeder_cover") _feederCover = v != "0";
            }
        }
        catch (Exception ex)
        {
            Say($"could not read {_cfgPath}: {ex.Message} - staying in probe mode");
            _mode = "probe";
        }
    }

    private void Line(string text) => _sb.AppendLine(text);

    private void Flush()
    {
        lock (_fileLock)
        {
            try { File.AppendAllText(_logPath, _sb.ToString()); }
            catch (Exception ex)
            {
                Log.Warn($"could not append to {_logPath}: {ex.Message}");
                var lines = _sb.ToString().Split('\n');
                for (int i = 0; i < lines.Length && i < 30; i++)
                    if (lines[i].Trim().Length > 0) Log.Info("  | " + lines[i].TrimEnd());
            }
        }
    }

    private void Say(string text)
    {
        Log.Info(text);
        lock (_fileLock)
        {
            try { File.AppendAllText(_logPath, DateTime.UtcNow.ToString("s") + "Z " + text + Environment.NewLine); }
            catch { /* kiln.log still has it */ }
        }
    }
}
