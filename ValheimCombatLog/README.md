# Valheim Combat Log

Writes one JSONL record per combat event, with enough structure to tell apart things the game
renders identically: a Fuling Berserker's three-slam rage from three separate swings, and one
multitarget swing from N attacks in the same frame.

**Status: 0.9.1 — schema v3, server-side, logs the world it runs on.**

## Install

1. Install **BepInEx 5.4.x** (x64) on the machine that runs the world (for a dedicated server, the
   server directory).
2. Download `ValheimCombatLog.dll` from [Releases](https://github.com/TekWytch/valheim-mods/releases)
   — or build it from source — and drop it into `BepInEx/plugins/`.
3. Start the world. Logs appear in `<Valheim>/CombatLog/` as they are written.

No client installation. The plugin records the world it runs on; events that only exist on a
remote client are not visible to it.

## Why timing, not damage

The obvious discriminator does not work. The wiki lists the Berserker's rage and its regular
swing with the *same* damage composition (130 Blunt / 100 Chop / 40 Pickaxe), and against a
character target the game strips the Tier 2 Chop and Pickaxe anyway — every Berserker blow in a
captured archive is blunt-only with `kind_count=1`, e.g. `233.458 = 130 × 2 stars × 0.898`.
Damage kinds cannot separate rage from swing.

Timing can, and it separates the two multi-strike cases from each other:

| Case | Spacing |
|---|---|
| rage — 3 slams in one animation | ~0.3 s apart, sequential |
| multitarget — one swing, N victims | ~0 s apart, same frame |
| ordinary cadence | 2 s (Berserker) or 5 s (wolf) |

A Harmony prefix can only know the past, so the burst *length* is deliberately not guessed. Each
record carries `burst_index` plus `gap_since_same_attacker`; a reader reconstructs the burst
afterwards without the record claiming to know more than it measured. The grouping window
(0.75 s) sits below the fastest measured real cadence (1.158 s, wolf), so a wrong window costs a
label, never a number.

## Output

```
<Valheim>/CombatLog/<world>-<timestamp>.jsonl
```

One JSON object per line, `schema` on every record, capped at `MaxFileMb` (128 MB default) before
rotating. Record types: `hit`, `taken`, `healing`, `block`, `sethealth`, `environment`, plus
periodic `pet` snapshots.

Fields that exist because a single number hides the cause:

| Field | Why |
|---|---|
| `damage[11]` | The game splits one blow across damage kinds; summed damage loses the split |
| `resisted` / `weak` per kind | A resisted blow and a weak one look identical once summed |
| `kind_count`, `hit_set_size` | Distinguishes one blow from a multitarget swing |
| `chain_queued`, `chain_levels`, `chain_damage_multiplier` | The pipeline flattens every multiplier into one number before a mod can see it, so a ×2 is otherwise unlabellable |
| `attack_name`, `anim_chain` | The animation, not the weapon, is what actually repeats |

## Configuration

`BepInEx/config/com.aelith.valheimcombatlog.cfg`

| Section | Key | Default | Meaning |
|---|---|---|---|
| General | `Enabled` | `true` | Master switch |
| General | `RecordDamageTaken` | `true` | `taken` records |
| General | `RecordHealing` | `true` | `healing` records |
| General | `RecordSetHealth` | `true` | `sethealth` records (scripted health changes) |
| General | `RecordBlocks` | `true` | `block` records |
| General | `RecordEnvironment` | `false` | `environment` records (rain, smoke, fall) |
| General | `IncludeToolDamage` | `false` | Log tool wear as damage |
| General | `MaxFileMb` | `128` | Rotate above this size |
| General | `Mark` / `MarkFile` | `""` / `mark.txt` | Write a marker into the log with the file's contents |
| General | `SummarySkill` | `Swords` | Skill used for the periodic summary |
| Pets | `RecordPetSnapshots` | `true` | Snapshot nearby tames |
| Pets | `PetSnapshotSeconds` | `30` | Snapshot interval |

## Notes and limits

- Server-side: it records the world the plugin runs on. Client-side events for remote players are
  not visible to it.
- `burst_index` is a label derived from measured gaps. The underlying numbers are measurements.
- The rage window is provisional: the ~0.3 s intra-rage spacing is quoted from the wiki, not yet
  measured from a captured multi-slam. The wolf cadence (1.158 s) *was* measured.
- The plugin records; it does not analyse. Analysis lives outside the game, against the JSONL.

## Build

Targets .NET Framework 4.7.2. Put the game's assemblies in `../game-libs/` (or set `ValheimLibs`
to a folder containing `Assembly-CSharp.dll`, `assembly_valheim.dll`, `assembly_utils.dll`,
`BepInEx.dll`, `0Harmony.dll` and the `UnityEngine.*` modules), then:

```bash
dotnet build ValheimCombatLog.csproj -c Release   # -> bin/Release/ValheimCombatLog.dll
```

## AI assistance

I creative-direct these mods: the idea, the intended behaviour, testing it in game, and every
decision to ship are mine. The code and documentation are written by an AI agent, Sophia (a Hermes
agent), working to that direction. Anything wrong or unsafe here is mine to answer for, not the
tool's.

## Licence

MIT — see [LICENSE](../LICENSE). No Valheim game files or decompiled code are redistributed here.
