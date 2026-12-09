# Tame Fence

Keeps tamed creatures inside a base's pen. Fixes the vanilla wander bug where a tamed animal's
wander centre is its *own* position, so every step re-centres the next step and the animal
random-walks to the horizon (`BaseAI.cs:548`). Wild animals orbit `m_spawnPoint` and stay put;
tames do not.

Single Harmony prefix on `BaseAI.MoveTo` — the one choke point every AI move funnels through
(wander `BaseAI.cs:625`, chase/pursuit `MonsterAI.cs:590/616/655`, consume `MonsterAI.cs:735`,
flee). Destinations are rewritten, never positions: the animal walks home on its own legs, no
teleport, no desync.

## What counts as a pen

All three are unioned, so a walled base with a ward *and* a pen sign is one pen:

| Source | How | Notes |
|---|---|---|
| **Build area** | `EffectArea.IsPointInsideArea(p, PlayerBase)` | Free, live, needs zero setup — walls create it |
| **Ward** | XZ radius from the `PrivateArea` prefab (`m_radius`) | Gives wards a solo use; radius comes from the prefab so modded wards work |
| **Sign** | Sign text matches `SignKeyword` (`tamefence`, or `tamefence:25` for a custom radius) | For a barn in an open field with no build-area coverage |

Zones of the **same** kind union too: every faction-0 ward in the world is added to the circle list,
so N overlapping wards give N merged circles, not one. Keep ward centres under 64 m apart (2× the
32 m radius) or there is a gap between them the tames can walk through. Adding a ward only ever
grows the pen — with this design nothing can shrink it, so a stray ward elsewhere on the map is
legal ground for any tame that can reach it contiguously.

## Behaviour

- Inside the pen: nothing changes; it wanders normally within.
- Wants to step out: destination is replaced with its own position, so it stalls and picks a new
  point next tick instead of leaving.
- Chased/fled outside: destination is replaced with the pen anchor it last stood in, so it walks
  back. Anchor is stored per-creature in its own ZDO (`tamefence_anchor`), owner-written and
  throttled, so it survives reload and does not thrash.
- `ChaseMargin` (default 8 m) lets it finish a fight just past the fence instead of being kited.
- Following (`GetFollowTarget() != null`): exempt — escorting a wolf must still work.
- No anchor recorded yet (first load, or animal born outside): fails open, vanilla behaviour.

### Ward-wide aggro (`WardAggro`, on by default)

A guard that is standing inside a pen engages **any hostile standing inside that same pen**, whether
or not it can see or hear it. Vanilla only reacts to what it senses, so the mod feeds vanilla a sense
answer it would otherwise refuse instead of writing targets behind its back:

- `BaseAI.FindEnemy()` accepts only characters passing `CanSenseTarget()`.
- `MonsterAI.cs:596` walks at a target only while `canHearTarget || canSeeTarget` holds, and drops an
  unsensed target after 30 s — so injecting `m_targetCreature` alone yields a target the AI refuses
  to approach.

Three hooks, because the two sense methods are three-line wrappers Mono may inline (a patch on an
inlined callee never runs): `CanSenseTarget` (acquisition), `CanHearTarget` (pursuit gate), and a
`FindEnemy` postfix that only fills a **null** result, so vanilla's own target choice is never
overridden. The `FindEnemy` hook is the reliable one — it is far too large to inline.

Guards, all deliberate:

- Both the guard and the target must be inside a pen (margin 0). A hostile outside the fence is
  ignored, so a wolf does not burn into the treeline chasing a greydwarf that walked past.
- Followers are exempt (`GetFollowTarget() != null`) — an escort must not be hijacked.
- Tames never aggro players, matching `MonsterAI.SetTarget`'s own refusal; players are skipped even
  though the field write could technically bypass it.
- The fence clamp still caps the fight at `ChaseMargin`, so a guard cannot be kited off the base.

Counter report is `aggro=<sense>/<hear>/<find>` — the three hooks counted separately, so one test run
says which ones are actually live in this build. `find > 0` with `sense = hear = 0` means the wrappers
were inlined and only the backstop is doing the work; that is still correct behaviour.

## Dev workflow

```bash
./deploy-nerdbook.sh            # build + push into every listed profile + game dir, verbose on
./deploy-nerdbook.sh --quiet    # same, verbose off
```

Deploys to **both** r2modmac profiles Aelith actually launches — `ad95598b` (her live 20-mod
profile) and `955bfc72` ("ModDev", zero-mod isolation profile) — plus the game dir, and
hash-verifies each copy. This matters: r2modmac keeps a full BepInEx tree **per profile** and points
doorstop at whichever profile is launched, so a DLL deployed to one profile simply does not exist
when the other is started (no log, no patches, looks identical to a broken mod). Log:
`<profile>/BepInEx/LogOutput.log`, grep `Tame Fence`.
Set `VerboseLogging = false` before any real play — the clamp path is per-frame.

## Test checklist

1. ✅ **Passed 2026-12-02** — tame a boar inside a walled base, walk away — boar stays home.
2. Stand outside the wall with a mob; confirm the tame fights through the gate but returns.
3. Place a sign `tamefence` in an unwalled paddock, lead a boar in, walk off — stays.
4. ✅ **Passed 2026-12-02** — ward-only pen: ruler measured 32 m from the ward; all tames stayed
   inside that ring, `held` accumulated at the boundary. Note union = most permissive: the ward's
   32 m circle overrides a smaller stone ring, so tames legitimately walk out of a small pen that
   sits inside a ward.
5. Tame a wolf, `/follow`, walk out — it must follow you out (exemption working).
6. Disable the mod in config (`Enabled = false`), reload — the old drift must come back.
7. ✅ **Passed 2026-12-02** — recall: `/follow` a wolf out past the line, tell it to *stay*, walk off.
   `[clamp] Wolf(Clone) recalled to pen dist=42.4m`, then the logged distance fell 42.4 → 0.5 m over
   successive ticks as it walked itself home. Nothing is left unexercised.
8. **Ward aggro** — spawn a hostile inside the fence where the wolf cannot see it (behind the stone
   ring / on the far side of a wall), stand still, and confirm the wolf leaves its idle loop and
   attacks. Then read `[stats] … aggro=sense/hear/find`: any non-zero figure proves the feature is
   live; `find` alone is fine. A hostile spawned *outside* the fence must be ignored.

Counter semantics when reading the log: `recalled` and `untracked` increment **per `MoveTo` call**,
so a single escape produces hundreds of lines (`0.5, 0.6, … 42.4` is one walk, not 400 escapes).
`untracked` grows from tames that live outside every zone and have no recorded anchor — fail-open by
design, not an error.

## Build

Targets net472 against the live server assemblies; `AssemblyPublicizer` publicises
`assembly_valheim` so `m_character`, `m_nview`, `m_radius` and `m_ownerFaction` are readable
without reflection. Verified with `tools/PatchVerify`: `Patch_BaseAI_MoveTo -> BaseAI.MoveTo(dt,
point, dist, run)`.
