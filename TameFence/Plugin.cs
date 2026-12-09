using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace TameFence
{
    /// <summary>
    /// Keeps tamed creatures inside a base's build area.
    ///
    /// Vanilla bug this fixes (BaseAI.cs:548): a tamed creature's wander centre is its OWN
    /// position, so every step re-centres the next circle on itself and the animal random-walks
    /// forever. Wild animals orbit m_spawnPoint and stay put.
    ///
    /// Nothing here moves or teleports an animal. The single patch rewrites the DESTINATION that
    /// vanilla's own MoveTo was already asked to walk to, so the creature walks home using its
    /// normal gait and normal pathing. If no fence is known, the patch does nothing at all.
    ///
    /// Fence sources (union):
    ///   * EffectArea.Type.PlayerBase  — the game's own build-area coverage, free and live
    ///   * PrivateArea (guard stone)   — XZ radius, so wards finally do something in solo
    ///   * Sign with a keyword         — a pen marker anywhere, e.g. a barn in an open field
    /// </summary>
    [BepInPlugin(Guid, "Tame Fence", Version)]
    public class TameFencePlugin : BaseUnityPlugin
    {
        public const string Guid = "com.sophia.tamefence";
        public const string Version = "0.1.2";

        internal static ManualLogSource Log;

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> UsePlayerBase;
        internal static ConfigEntry<float> PlayerBaseMargin;
        internal static ConfigEntry<bool> UseWards;
        internal static ConfigEntry<float> WardExtraMargin;
        internal static ConfigEntry<bool> UseSigns;
        internal static ConfigEntry<string> SignKeyword;
        internal static ConfigEntry<float> SignRadius;
        internal static ConfigEntry<float> ChaseMargin;
        internal static ConfigEntry<bool> WardAggro;
        internal static ConfigEntry<float> RefreshInterval;
        internal static ConfigEntry<bool> Verbose;

        private float nextStats;

        private void Awake()
        {
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true,
                "Master switch. Off = the mod patches nothing and tames behave exactly like vanilla.");

            UsePlayerBase = Config.Bind("Zones", "UsePlayerBase", true,
                "Treat the game's own build-area coverage (EffectArea PlayerBase) as fence. " +
                "This is what makes a walled base work with zero setup.");

            PlayerBaseMargin = Config.Bind("Zones", "PlayerBaseMargin", 0f,
                new ConfigDescription(
                    "Extra metres added to the build-area test. Raise it if tames loiter just outside " +
                    "the walls because coverage stops short of the fence line.",
                    new AcceptableValueRange<float>(0f, 20f)));

            UseWards = Config.Bind("Zones", "UseWards", true,
                "Treat a guard stone (ward) as a pen: anything inside its radius counts as fenced. " +
                "Radius is read from the ward prefab itself, so modded wards work unchanged.");

            WardExtraMargin = Config.Bind("Zones", "WardExtraMargin", 0f,
                new ConfigDescription("Extra metres added to every ward radius.",
                    new AcceptableValueRange<float>(0f, 32f)));

            UseSigns = Config.Bind("Zones", "UseSigns", true,
                "Treat a sign whose text matches SignKeyword as a pen marker. Use this for a barn " +
                "or paddock that has no build-area coverage.");

            SignKeyword = Config.Bind("Zones", "SignKeyword", "tamefence",
                "Sign text that marks a pen. Add ':<metres>' to override that sign's radius, " +
                "e.g. 'tamefence:25'.");

            SignRadius = Config.Bind("Zones", "SignRadius", 15f,
                new ConfigDescription("Default pen radius around a matching sign, in metres.",
                    new AcceptableValueRange<float>(2f, 64f)));

            ChaseMargin = Config.Bind("Behaviour", "ChaseMargin", 8f,
                new ConfigDescription(
                    "How far past the fence a tame may run to finish a fight or chase, in metres. " +
                    "Beyond this it holds the boundary instead of being kited away. 0 = never leave.",
                    new AcceptableValueRange<float>(0f, 32f)));

            WardAggro = Config.Bind("Aggro", "WardAggro", true,
                "Pen guards engage intruders without needing line of sight or hearing: a tamed " +
                "creature standing inside a pen treats any hostile inside that same pen as sensed. " +
                "Followers are exempt, tames never aggro players, and the fence still limits how far " +
                "the fight may travel. Off = vanilla sight/hearing only.");

            RefreshInterval = Config.Bind("Behaviour", "RefreshInterval", 3f,
                new ConfigDescription(
                    "Seconds between rescans of wards and signs. Costs nothing per-frame; lower it " +
                    "only if you place pens faster than every 3 s.",
                    new AcceptableValueRange<float>(0.5f, 30f)));

            Verbose = Config.Bind("Behaviour", "VerboseLogging", false,
                "Log every fence refresh and every clamped destination. Debug only; very chatty.");

            new Harmony(Guid).PatchAll(typeof(TameFencePlugin).Assembly);

            // Proof of binding: on macOS arm64 a failed detour platform means patches silently
            // become no-ops, so say out loud whether Harmony actually holds each method.
            Log.LogInfo($"Tame Fence {Version} loaded — " +
                        $"MoveTo: {PatchStatus(typeof(BaseAI), "MoveTo")}, " +
                        $"CanSenseTarget: {PatchStatus(typeof(BaseAI), "CanSenseTarget", typeof(Character))}, " +
                        $"CanHearTarget: {PatchStatus(typeof(BaseAI), "CanHearTarget", typeof(Character))}, " +
                        $"FindEnemy: {PatchStatus(typeof(BaseAI), "FindEnemy")}; " +
                        $"PlayerBase={UsePlayerBase.Value}, Wards={UseWards.Value}, " +
                        $"Signs={UseSigns.Value}, WardAggro={WardAggro.Value}, Verbose={Verbose.Value}");
        }

        /// <summary>"1 prefix(es)" / "0 prefixes (NOT PATCHED)" / "NOT FOUND" for one target method.</summary>
        private static string PatchStatus(Type type, string method, params Type[] args)
        {
            MethodInfo mi = args.Length > 0
                ? AccessTools.Method(type, method, args)
                : AccessTools.Method(type, method);
            if (mi == null) return "NOT FOUND";
            var info = Harmony.GetPatchInfo(mi);
            int count = info == null ? 0 : info.Prefixes.Count + info.Postfixes.Count;
            return count == 0 ? "0 patches (NOT PATCHED)" : $"{count} patch(es)";
        }

        /// <summary>
        /// One low-rate heartbeat so a silent mod and a working-quiet mod are distinguishable
        /// without turning on per-frame logging.
        /// </summary>
        private void Update()
        {
            if (Time.time < nextStats) return;
            nextStats = Time.time + 60f;
            Log.LogInfo($"[stats] {Patch_BaseAI_MoveTo.Summary()}");
        }
    }
}
