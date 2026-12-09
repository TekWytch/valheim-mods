# valheim-mods

Source for my Valheim mods. Each mod is a self-contained BepInEx plugin; see the README inside each directory for behaviour, configuration and caveats.

| Mod | Version | Install | What it does |
|---|---|---|---|
| [Tame Fence](TameFence) | 0.1.2 | server-side | Keeps tamed creatures inside a base's pen by rewriting wander and chase destinations to points inside the build area, a ward radius, or a sign-marked pen. Fixes the vanilla bug where a tame's wander centre is its own position. |
| [Egg Incubator](EggIncubator) | 1.2.0 | server-side | Server-side hatchery: a sign containing 'incubator' pulls one egg at a time from a nearby chest and drops it as a real ChickenEgg, leaving hatching to vanilla EggGrow so times and heat/roof/cover rules are unchanged. |
| [Valheim Combat Log](ValheimCombatLog) | 0.9.1 | server-side | Structured combat log that labels multi-strike animations and multitarget swings by timing, so a Fuling Berserker's three-slam rage reads as one attack instead of three unrelated hits. |

## Building

Each project targets .NET Framework 4.7.2 and references the game's own assemblies at build time, which are **not** included here. Set `ValheimLibs` to a directory containing `Assembly-CSharp.dll`, `assembly_valheim.dll`, `assembly_utils.dll`, `BepInEx.dll`, `0Harmony.dll` and the `UnityEngine.*` modules (all present in any Valheim install), then:

```bash
dotnet build TameFence/TameFence.csproj -c Release
```

## Licence and game files

Code is MIT — see [LICENSE](LICENSE). No Valheim game files, assemblies, or decompiled code are redistributed in this repository.
