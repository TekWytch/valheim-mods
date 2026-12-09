# valheim-mods

Source for my Valheim mods — server-side BepInEx plugins. Each mod is self-contained;
behaviour, configuration, limits and build steps live in the README inside its directory.

| Mod | Version | Runs on | What it does |
|---|---|---|---|
| [Tame Fence](TameFence) | 0.1.2 | server-side | Keeps tamed creatures inside a base's pen by rewriting wander and chase destinations to points inside the build area, a ward radius, or a sign-marked pen. Fixes the vanilla bug where a tame's wander centre is its own position. |
| [Egg Incubator](EggIncubator) | 1.2.0 | server-side | Server-side hatchery: a sign containing 'incubator' pulls one egg at a time from a nearby chest and drops it as a real ChickenEgg, leaving hatching to vanilla EggGrow so times and heat/roof/cover rules are unchanged. |
| [Valheim Combat Log](ValheimCombatLog) | 0.9.1 | server-side | Structured combat log that labels multi-strike animations and multitarget swings by timing, so a Fuling Berserker's three-slam rage reads as one attack instead of three unrelated hits. |

## Installing

Prebuilt DLLs are attached to [Releases](https://github.com/TekWytch/valheim-mods/releases) —
one release per mod, source included. The tree itself stays source-only.

1. Install **BepInEx 5.4.x** (x64) into the game or server directory and run the game once, so
   BepInEx creates its folder structure.
2. Download the mod's DLL from Releases, or build it from source (below).
3. Copy the DLL into `BepInEx/plugins/`.

All three mods are server-side: on a dedicated server only the server needs them and clients
join unmodified; in a solo or host-and-play world the host's copy is the server.

## Building

Each project targets .NET Framework 4.7.2 and references the game's own assemblies at build time, which are **not** included here. Set `ValheimLibs` to a directory containing `Assembly-CSharp.dll`, `assembly_valheim.dll`, `assembly_utils.dll`, `BepInEx.dll`, `0Harmony.dll` and the `UnityEngine.*` modules (all present in any Valheim install), then:

```bash
dotnet build TameFence/TameFence.csproj -c Release
```

## AI assistance

I build these mods with an AI agent, Sophia (a Hermes agent), working under my direction: it
writes much of the code and documentation, and I decide what the mods do, test them in game
and review everything before release. If something here is wrong or unsafe, that is mine to
answer for, not the tool's — [open an issue](https://github.com/TekWytch/valheim-mods/issues).

## Repository policy

- **Source only.** No game assemblies, no decompiled code and no build output in the tree, and
  the tree is generated from an allowlist — it never shares history with my private working
  tree, so nothing can leak through an old commit. Compiled DLLs live in Releases, not here.
- **Documented.** Every mod ships a README with install steps, a config table, its known
  limits, and a licence.
- **No personal data.** Internal hostnames, paths and notes are stripped automatically; the
  export fails rather than publish them.
- **Disclosed.** AI assistance is stated in every README, every release and every commit that
  came out of it.

## Reporting a bug

Open an issue with the mod version, your BepInEx version, and the relevant lines from
`BepInEx/LogOutput.log`. For a behaviour problem, say whether it happens in singleplayer, as
a client, or on a dedicated server — the answer changes which code path is running.

## Licence and game files

Code is MIT — see [LICENSE](LICENSE). No Valheim game files, assemblies, or decompiled code are redistributed in this repository.
