# Egg Incubator — server-side vanilla-rhythm hatchery

**Status: v1.2.0 built, deployed to Testhalla, self-test PASSES on the real server (2026-10-24).**
Live gameplay verification (sign + chest in world) still pending.

## The requirement

Vanilla rhythm and guardrails — hatch times, suppression — but with an incubator so eggs do not
end up strewn across the base. **Server-side only, like StoreAndCraft**: one DLL on the server,
nothing installed on any client.

This matters because a client-side mod would have to be installed by every player who joins
(Aelith on Mac, Nhimue, AJ), and any of them joining without it would break behaviour. A
server-side plugin has no such coupling.

## What it does

A vanilla **sign** whose text contains `incubator` becomes an incubator. It links to the nearest
**container** within `SourceChestRadius` and treats that container as its egg source.

1. Chickens eat from a trough (StoreAndCraft) and lay eggs.
2. Eggs are collected into the linked chest — by hand, or by StoreAndCraft's own chest sweeper.
3. The incubator takes **one egg** from the chest at a time and drops it as a **real
   `ChickenEgg` item** at the sign.
4. **Vanilla `EggGrow` hatches it.** 1800 s, requires heat, roof and 70% cover. The plugin does
   not reimplement hatching — there is no second hatch clock to drift or disagree.

Because the emitted object is the genuine prefab, the result is indistinguishable from a hen
laying an egg there: same timer, same conditions, same tame hatchling, same cancellation if the
fire goes out.

### Anti-pile guards

The whole point is no scattered eggs, so three guards keep the ground clean:

| Guard | Behaviour |
|---|---|
| `RequireVanillaConditions` | Mirrors `EggGrow.CanGrow()` at the emit point (heat + roof + 70% cover). An egg is never dropped somewhere it cannot hatch. |
| `ProbationSeconds` (20 s) | After emitting, watch the egg. If vanilla's grow timer has not started, the spot is wrong → the egg goes **back into the chest**, not on the ground. |
| `CollectLooseEggs` | Sweeps loose eggs near incubators back into the chest, but **never** touches an egg whose grow timer is running. |

## Vanilla fidelity — measured, not assumed

Read at runtime from the server's own prefabs by the startup self-test:

| Property | Vanilla value | Source |
|---|---|---|
| Egg prefab | `ChickenEgg` | `ZNetScene` |
| Item token | `$item_chicken_egg` | `ItemDrop.ItemData.m_shared.m_name` |
| Hatch time | **1800 s** | `EggGrow.m_growTime` |
| Requires fire | **True** | `EggGrow.m_requireNearbyFire` |
| Requires roof | **True** | `EggGrow.m_requireUnderRoof` |
| Required cover | **70%** | `EggGrow.m_requireCoverPercentige` |
| Hatchling tame | **True** | `EggGrow.m_tamed` |
| Suppression cap | **10** | `Procreation.m_maxCreatures` on `Hen` |
| Suppression radius | **10 m** | `Procreation.m_totalCheckRange` on `Hen` |
| Chick → hen | 3000 s | `Growup` |

**What the hen actually counts.** A hen's offspring prefab is the egg itself, so vanilla
suppression is **Hens + unhatched eggs** inside 10 m — chicks are *not* in that budget (3000 s of
growup is their brake). This plugin uses the identical rule. `CountChickens` (default `false`)
adds chicks as an optional stricter ceiling; leave it off for vanilla behaviour.

`ResumeBelow` (8) is the one deliberate deviation: vanilla has love-point friction (3 points, 33%
skip, 60 s pregnancy) that stops it chattering at the boundary. An incubator has no such friction,
so a hysteresis gap replaces it.

⚠️ `SpawnSystem.GetNrOfInstances` cannot count eggs: its non-character branch matches objects
tagged `spawned`, and item drops are not. Counting eggs is done by scanning loaded `ItemDrop`s.

## Config (live values on Testhalla)

| Section | Key | Value | Meaning |
|---|---|---|---|
| General | `Enabled` | true | master switch |
| Structure | `Keyword` | `incubator` | sign text that marks an incubator |
| Structure | `SourceChestRadius` | 4 m | how far the sign looks for its chest |
| Suppression | `PopulationRadius` | 10 m | crowding count radius (= vanilla) |
| Suppression | `MaxInRadius` | 10 | cap (= vanilla) |
| Suppression | `CountChickens` | false | chicks out of the budget (= vanilla) |
| Suppression | `ResumeBelow` | 8 | hysteresis floor |
| Rhythm | `MinSecondsBetweenHatches` | 60 s | emit pacing (hatching stays 1800 s) |
| Rhythm | `ProbationSeconds` | 20 s | return-to-chest if the spot cannot grow |
| Rhythm | `RequirePlayerWithin` | 30 m | keeps the pen loaded so the count is honest |
| Rhythm | `RequireVanillaConditions` | true | mirror `CanGrow()` before emitting |
| Collection | `CollectLooseEggs` | true | sweep loose eggs back to the chest |
| Collection | `GatherRadius` | 20 m | sweep radius |
| Collection | `ProtectRadius` | 3 m | never touch growing eggs |
| Performance | `ScanSeconds` | 30 s | how often signs are re-scanned |
| Performance | `TickSeconds` | 5 s | per-incubator tick |
| Diagnostics | `SelfTestOnStartup` | true | deployment check; turn off after verifying |

## Three fatal bugs in 1.1.0 (fixed in 1.2.0)

Worth recording because all three failed **silently** and the old self-test reported PASS anyway.

1. **Wrong prefab name.** `"Egg"` does not exist; vanilla is `ChickenEgg`. Every lookup returned
   null, so the emit path logged an error and never ran.
2. **Inventory API misuse.** `Inventory.CountItems/GetItem/RemoveItem(string)` match only
   `m_shared.m_name` — the localisation token — not the prefab name. The chest always looked
   empty, and a fallback then cloned prefab data into the world *without* removing from the
   chest: a silent **egg duplicator**. Both paths are gone; `TakeOneEgg` selects by prefab
   identity and removes the exact stack it found. No eggs in chest → nothing emitted.
3. **Wrong ZDO key.** The grow timer is `ZDOVars.s_growStart` = hash of **"GrowStart"** (capital
   G). `"growStart"` hashes differently and always read 0, so probation reclaimed *every* emitted
   egg after 20 s and the sweeper would have grabbed actively-growing eggs, destroying live
   timers.

The old self-test also ran before prefabs loaded, which is why it printed
`Egg prefab = False` … then `PASS`. It now waits for the prefab (180 s hard fail) and proves the
count/remove path against an in-memory `Inventory` — no world objects written.

## Build

    cd ~/workspace/valheim/mods/EggIncubator
    dotnet build -c Release        # -> bin/Release/EggIncubator.dll

## Deploy + verify (Testhalla)

Testhalla runs the same loader as Froghalla (BepInEx 5.4.2350, doorstop 4), so a plugin that
loads here loads there. See `deploy-testhalla.sh`.

    sudo systemctl start testhalla
    sudo tail -f /home/testhalla/testhalla-data/testhalla.log | grep "Egg Incubator"

A healthy startup looks like:

    Loading [Egg Incubator 1.2.0]
    [selftest] prefab 'ChickenEgg': ItemDrop = True, EggGrow = True, ZNetView = True
    [selftest] egg item token = $item_chicken_egg
    [selftest] vanilla hatch: growTime = 1800s, requiresFire = True, requiresRoof = True, requiredCover = 70 %, hatchesTamed = True
    [selftest] vanilla suppression: maxCreatures = 10, totalCheckRange = 10m
    [selftest] inventory round-trip: added 2 eggs -> counted 2, TakeOneEgg = ok, remaining 1
    [selftest] PASS — prefab, components, vanilla constants and egg count/remove all verified.

Set `SelfTestOnStartup = false` once the build is trusted; it is a deployment check, not gameplay.

## Not yet done

- **No in-world test**: nobody has built a sign + chest and watched an egg go from chest →
  ground → vanilla hatch on Testhalla. That is the next step and the only thing between this and
  "proven".
- Not deployed to Froghalla or Nerdhalla.
- A client-side companion (HUD showing suppressed/ready state) does not exist and is not needed
  for the mechanic to work.

## Active Context

*2026-10-24* — v1.2.0 deployed to Testhalla, self-test PASSES against live prefabs: prefab,
components, vanilla constants (1800 s / fire / roof / 70% / tamed; 10 within 10 m) and the
egg count/remove round-trip all verified. No runtime errors, server healthy at ~2.0 GiB. Next:
in-world sign + chest test.
