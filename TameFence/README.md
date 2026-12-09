# Tame Fence

Keeps tamed creatures inside a base's pen.

Vanilla sets a tamed animal's wander centre to its *own* position every step, so each step
re-centres the next one and the animal random-walks to the horizon (`BaseAI.cs:548`). Wild animals
orbit a fixed `m_spawnPoint` and stay put; tames do not. Tame Fence replaces those destinations
with points inside the pen, so the animal walks back on its own legs — no teleport, no position
writes, nothing for the physics or the network to disagree about.

**Server-side only.** One DLL on the server; players join with vanilla clients.

## Install

1. Install **BepInEx 5.4.x** (x64) on the *server* if it is not already there. On a dedicated
   server, BepInEx goes in the server directory and the server is started with the supplied
   launcher.
2. Download `TameFence.dll` from [Releases](https://github.com/TekWytch/valheim-mods/releases) —
   or build it from source (see Building) — and drop it into `BepInEx/plugins/`.
3. Start the world. Log line `Loading [Tame Fence <version>]` confirms it loaded.

No client installation, no config required — the defaults are the intended behaviour.

## What counts as a pen

All three zone sources are unioned, so a walled base with a ward *and* a pen sign is one pen:

| Source | How | When to use |
|---|---|---|
| Build area | `EffectArea.IsPointInsideArea(p, PlayerBase)` | Free and live — walls create it, zero setup |
| Ward | XZ radius from the `PrivateArea` prefab | Gives wards a solo use; radius read from the prefab, so modded wards work |
| Sign | Sign text matches `SignKeyword` (`tamefence`, or `tamefence:25` for a custom radius) | A barn in an open field with no build-area coverage |

Zones of the **same** kind union too: every ward is added to the same circle list, so N
overlapping wards give N merged circles, not one. Keep ward centres closer together than twice the
radius or there is a gap the tames can walk through. Adding a ward can only ever *grow* the pen —
nothing shrinks it, so a ward elsewhere on the map is legal ground for any tame that can reach it
contiguously.

## Behaviour

- **Inside the pen** — nothing changes; it wanders normally.
- **Wants to step out** — the destination is replaced with its own position, so it stalls and picks
  a new point on the next tick instead of leaving.
- **Chased or fled outside** — the destination is replaced with the pen anchor it last stood in, so
  it walks back. The anchor is stored per creature in its own ZDO (`tamefence_anchor`),
  owner-written and throttled, so it survives reload and does not thrash.
- **`ChaseMargin` (default 8 m)** — lets a tame finish a fight just past the fence instead of being
  kited off the base.
- **Following** (`GetFollowTarget() != null`) — exempt. Escorting a wolf out of the base still
  works.
- **No anchor recorded yet** (first load, or an animal born outside) — fails open to vanilla
  behaviour.

### Ward-wide aggro

On by default. A guard standing inside a pen engages any hostile standing inside that same pen,
whether or not it can see or hear it. The mod does not write targets behind vanilla's back; it
feeds vanilla a sense answer it would otherwise refuse, so the AI still chooses and pursues
normally.

Guards, all deliberate:

- Both the guard and the target must be inside a pen. A hostile outside the fence is ignored, so a
  wolf does not burn into the treeline after a greydwarf that walked past.
- Followers are exempt — an escort must not be hijacked.
- Tames never aggro players, matching vanilla's own refusal.
- The fence clamp still caps the fight at `ChaseMargin`, so a guard cannot be kited off the base.

## Configuration

`BepInEx/config/com.sophia.tamefence.cfg` — generated on first run.

| Section | Key | Default | Meaning |
|---|---|---|---|
| General | `Enabled` | `true` | Master switch |
| Zones | `UsePlayerBase` | `true` | Treat the build area as a pen |
| Zones | `PlayerBaseMargin` | `0` m | Extra margin around the build area |
| Zones | `UseWards` | `true` | Treat ward circles as pens |
| Zones | `WardExtraMargin` | `0` m | Extra metres added to every ward radius |
| Zones | `UseSigns` | `true` | Treat matching signs as pens |
| Zones | `SignKeyword` | `tamefence` | Sign text that marks a pen; `tamefence:25` sets the radius |
| Zones | `SignRadius` | `15` m | Default radius for a matching sign |
| Behaviour | `ChaseMargin` | `8` m | How far past the fence a chase may go |
| Behaviour | `RefreshInterval` | `3` s | Rebuild interval for pen geometry |
| Behaviour | `VerboseLogging` | `false` | Per-event logging — leave off for play |
| Aggro | `WardAggro` | `true` | Ward-wide aggro |

## Compatibility

- Harmony prefix on `BaseAI.MoveTo` only — the single choke point every AI move funnels through
  (wander, chase, consume, flee). Mods that add their own creature AI are unaffected unless they
  bypass `MoveTo` entirely.
- Server-side, so mods that only exist on clients cannot conflict with it.
- Sign keywords are configurable, so `tamefence` will not collide with another mod's marker text.

## Build from source

Targets .NET Framework 4.7.2. Publicise the game assemblies or point `ValheimLibs` at a folder
containing `Assembly-CSharp.dll`, `assembly_valheim.dll`, `assembly_utils.dll`, `BepInEx.dll`,
`0Harmony.dll` and the `UnityEngine.*` modules (all present in any Valheim install):

```bash
dotnet build TameFence.csproj -c Release   # -> bin/Release/TameFence.dll
```

## AI assistance

I creative-direct these mods: the idea, the intended behaviour, testing it in game, and every
decision to ship are mine. The code and documentation are written by an AI agent, Sophia (a Hermes
agent), working to that direction. Anything wrong or unsafe here is mine to answer for, not the
tool's.

## Licence

MIT — see [LICENSE](../LICENSE). No Valheim game files or decompiled code are redistributed here.
