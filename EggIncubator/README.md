# Egg Incubator

Turns a sign into an incubator, so a chicken farm produces eggs in one place instead of scattering
them across the base — and hatching stays entirely vanilla.

**Server-side only.** One DLL on the server; players join with vanilla clients. Built this way
deliberately: a client-side mod would need every player to install it, and anyone joining without
it would change behaviour for everyone.

Status: 1.2.0. A startup self-test proves the vanilla constants and the egg count/remove path
against the running game; end-to-end in-world hatch verification is still open.

## Install

1. Install **BepInEx 5.4.x** (x64) on the machine that runs the world (for a dedicated server, the
   server directory).
2. Download `EggIncubator.dll` from [Releases](https://github.com/TekWytch/valheim-mods/releases)
   — or build it from source — and drop it into `BepInEx/plugins/`.
3. Start the world. Log line `Loading [Egg Incubator <version>]` confirms it loaded.
4. Build a sign reading `incubator` next to a chest and it starts working — no other setup.

Nothing is needed on clients. The linked chest is an ordinary chest, so storage and automation
mods are optional rather than required.

## How it works

A vanilla **sign** whose text contains `incubator` becomes an incubator. It links to the nearest
**container** within `SourceChestRadius` and treats that container as its egg source.

1. Chickens eat from a trough and lay eggs.
2. Eggs are collected into the linked chest — by hand, or by a chest-sweeping mod if you run one.
3. The incubator takes **one egg** from the chest at a time and drops it as a real `ChickenEgg` at
   the sign.
4. **Vanilla `EggGrow` hatches it** — 1800 s, requiring heat, roof and 70% cover. The plugin does
   not reimplement hatching, so there is no second hatch clock to drift or disagree.

Because the emitted object is the genuine prefab, the result is indistinguishable from a hen
laying an egg there: same timer, same conditions, same tame hatchling, same cancellation if the
fire goes out.

### Anti-pile guards

The point is no scattered eggs, so three guards keep the ground clean:

| Guard | Behaviour |
|---|---|
| `RequireVanillaConditions` | Mirrors `EggGrow.CanGrow()` at the emit point (heat + roof + 70% cover). An egg is never dropped somewhere it cannot hatch. |
| `ProbationSeconds` (20 s) | After emitting, watch the egg. If vanilla's grow timer has not started, the spot is wrong → the egg goes **back into the chest**, not on the ground. |
| `CollectLooseEggs` | Sweeps loose eggs near incubators back into the chest, but **never** touches an egg whose grow timer is running. |

## Vanilla fidelity — measured, not assumed

Read at runtime from the game's own prefabs by the startup self-test, so a Valheim update that
changes a value is visible in the log instead of silently breaking the farm:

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
suppression is **hens + unhatched eggs** inside 10 m — chicks are *not* in that budget (3000 s of
grow-up is their brake). This plugin uses the identical rule. `CountChickens` (default `false`)
adds chicks as an optional stricter ceiling; leave it off for vanilla behaviour.

`ResumeBelow` (8) is the one deliberate deviation: vanilla has love-point friction (3 points, 33%
skip, 60 s pregnancy) that stops it chattering at the boundary. An incubator has no such friction,
so a hysteresis gap replaces it.

> Note: `SpawnSystem.GetNrOfInstances` cannot count eggs — its non-character branch matches objects
> tagged `spawned`, and item drops are not. Counting eggs is done by scanning loaded `ItemDrop`s.

## Configuration

`BepInEx/config/com.sophia.eggincubator.cfg` — generated on first run.

| Section | Key | Default | Meaning |
|---|---|---|---|
| General | `Enabled` | `true` | Master switch |
| Structure | `Keyword` | `incubator` | Sign text that marks an incubator |
| Structure | `SourceChestRadius` | 4 m | How far the sign looks for its chest |
| Suppression | `PopulationRadius` | 10 m | Crowding count radius (= vanilla) |
| Suppression | `MaxInRadius` | 10 | Population cap (= vanilla) |
| Suppression | `CountChickens` | `false` | Count chicks too (stricter than vanilla) |
| Suppression | `ResumeBelow` | 8 | Hysteresis floor before emitting again |
| Rhythm | `MinSecondsBetweenHatches` | 60 s | Emit pacing (hatching stays 1800 s) |
| Rhythm | `ProbationSeconds` | 20 s | Return-to-chest if the spot cannot grow |
| Rhythm | `RequirePlayerWithin` | 30 m | Keeps the pen loaded so the count is honest |
| Rhythm | `RequireVanillaConditions` | `true` | Mirror `CanGrow()` before emitting |
| Collection | `CollectLooseEggs` | `true` | Sweep loose eggs back to the chest |
| Collection | `GatherRadius` | 20 m | Sweep radius |
| Collection | `ProtectRadius` | 3 m | Never touch growing eggs |
| Performance | `ScanSeconds` | 30 s | How often signs are re-scanned |
| Performance | `TickSeconds` | 5 s | Per-incubator tick |

## Compatibility

- Server-side only, so it cannot conflict with client-side mods.
- Works with or without a storage/automation mod; the linked chest is an ordinary chest.
- Vanilla-only servers are fine — no other mod is required for the mechanic.

## Build from source

Targets .NET Framework 4.7.2. Point `ValheimLibs` at a folder containing the game assemblies
(`Assembly-CSharp.dll`, `assembly_valheim.dll`, `assembly_utils.dll`, `BepInEx.dll`,
`0Harmony.dll` and the `UnityEngine.*` modules — all present in any Valheim install):

```bash
dotnet build EggIncubator.csproj -c Release   # -> bin/Release/EggIncubator.dll
```

## AI assistance

I creative-direct these mods: the idea, the intended behaviour, testing it in game, and every
decision to ship are mine. The code and documentation are written by an AI agent, Sophia (a Hermes
agent), working to that direction. Anything wrong or unsafe here is mine to answer for, not the
tool's.

## Licence

MIT — see [LICENSE](../LICENSE). No Valheim game files or decompiled code are redistributed here.
