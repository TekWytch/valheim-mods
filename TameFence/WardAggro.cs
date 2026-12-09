using HarmonyLib;
using UnityEngine;

namespace TameFence
{
    /// <summary>
    /// Ward-wide aggro: a tamed guard standing inside a pen engages any hostile that gets inside
    /// that same pen, whether or not it can see or hear it.
    ///
    /// Vanilla only ever notices something it senses, so the approach is to feed vanilla a sense
    /// answer it would otherwise refuse, rather than to write targets behind its back:
    ///   * BaseAI.FindEnemy() (BaseAI.cs:1759) accepts only characters passing CanSenseTarget().
    ///   * MonsterAI's chase branch (MonsterAI.cs:596) walks at a target only while
    ///     canHearTarget || canSeeTarget holds, and drops an unsensed target after 30 s.
    /// Writing m_targetCreature directly therefore yields a target the AI refuses to approach.
    ///
    /// Three hooks, because the two sense methods are three-line wrappers that Mono may inline
    /// into their callers (a patch on an inlined callee never runs). FindEnemy is large and cannot
    /// be inlined, so it is the reliable one; the sense hooks make it behave like real perception.
    /// Each counter is reported separately so one test run names whichever hooks are live.
    ///
    /// Nothing here moves a creature. The fence clamp still governs where a fight may travel.
    /// </summary>
    internal static class WardAggro
    {
        private static readonly AccessTools.FieldRef<BaseAI, Character> CharRef =
            AccessTools.FieldRefAccess<BaseAI, Character>("m_character");

        /// <summary>Forced sense answers via CanSenseTarget (acquisition path).</summary>
        internal static int SenseHits;
        /// <summary>Forced sense answers via CanHearTarget (pursuit gate).</summary>
        internal static int HearHits;
        /// <summary>Targets handed straight to FindEnemy when vanilla found nothing.</summary>
        internal static int FindHits;

        private static float nextLogAt;

        internal static Character Self(BaseAI ai) => ai == null ? null : CharRef(ai);

        /// <summary>Tamed, non-following monster AI standing inside a pen.</summary>
        internal static bool IsPenGuard(BaseAI ai, out Character self)
        {
            self = Self(ai);
            if (!TameFencePlugin.WardAggro.Value) return false;
            if (self == null || !self.IsTamed()) return false;

            // Respect the world modifier. BaseAI.cs:902 makes even a TAMED creature unable to sense
            // anything but an alerted target while Passive Mobs is on; forcing sense would quietly
            // bypass that setting, so stand down and leave vanilla's own behaviour in charge.
            if (IsPassiveMobs()) return false;

            var monster = ai as MonsterAI;
            if (monster == null || monster.GetFollowTarget() != null) return false;
            return FenceZone.Contains(self.transform.position, 0f);
        }

        private static bool IsPassiveMobs()
        {
            ZoneSystem zone = ZoneSystem.instance;
            return zone != null && zone.GetGlobalKey(GlobalKeys.PassiveMobs);
        }

        /// <summary>Living hostile standing inside a pen. Tames never aggro the player, matching vanilla.</summary>
        internal static bool IsPenIntruder(BaseAI ai, Character target)
        {
            if (target == null || target.IsDead() || target.IsTamed() || target.IsPlayer()) return false;
            if (!ai.IsEnemy(target)) return false;
            return FenceZone.Contains(target.transform.position, 0f);
        }

        private static bool ShouldForce(BaseAI ai, Character target)
        {
            if (!IsPenGuard(ai, out _)) return false;
            return IsPenIntruder(ai, target);
        }

        /// <summary>Nearest pen intruder, or null. Used when vanilla's own scan found no target.</summary>
        internal static Character NearestIntruder(BaseAI ai)
        {
            if (!IsPenGuard(ai, out Character self)) return null;
            Vector3 from = self.transform.position;
            Character best = null;
            float bestDist = float.MaxValue;
            foreach (Character c in Character.GetAllCharacters())
            {
                if (!IsPenIntruder(ai, c)) continue;
                float d = Utils.DistanceXZ(from, c.transform.position);
                if (d >= bestDist) continue;
                bestDist = d;
                best = c;
            }
            return best;
        }

        /// <summary>Count a hit, and log at most one line every few seconds.</summary>
        internal static void Note(string hook, BaseAI ai, Character target)
        {
            switch (hook)
            {
                case "sense": SenseHits++; break;
                case "hear": HearHits++; break;
                default: FindHits++; break;
            }

            if (!TameFencePlugin.Verbose.Value) return;
            float now = Time.time;
            if (now < nextLogAt) return;
            nextLogAt = now + 5f;
            Character self = Self(ai);
            if (self == null || target == null) return;
            TameFencePlugin.Log.LogInfo(
                $"[aggro/{hook}] {self.name} senses {target.name} at " +
                $"{Utils.DistanceXZ(self.transform.position, target.transform.position):F1}m (in pen)");
        }
    }

    /// <summary>Acquisition: FindEnemy filters candidates through CanSenseTarget.</summary>
    [HarmonyPatch(typeof(BaseAI), "CanSenseTarget", new[] { typeof(Character) })]
    internal static class Patch_CanSenseTarget
    {
        [HarmonyPostfix]
        private static void Postfix(BaseAI __instance, Character target, ref bool __result)
        {
            if (__result) return;
            if (!WardAggro.IsPenGuard(__instance, out _)) return;
            if (!WardAggro.IsPenIntruder(__instance, target)) return;
            __result = true;
            WardAggro.Note("sense", __instance, target);
        }
    }

    /// <summary>Pursuit: MonsterAI.cs:596 requires canHearTarget || canSeeTarget before it closes.</summary>
    [HarmonyPatch(typeof(BaseAI), "CanHearTarget", new[] { typeof(Character) })]
    internal static class Patch_CanHearTarget
    {
        [HarmonyPostfix]
        private static void Postfix(BaseAI __instance, Character target, ref bool __result)
        {
            if (__result) return;
            if (!WardAggro.IsPenGuard(__instance, out _)) return;
            if (!WardAggro.IsPenIntruder(__instance, target)) return;
            __result = true;
            WardAggro.Note("hear", __instance, target);
        }
    }

    /// <summary>
    /// Backstop: FindEnemy is too large to be inlined, so this hook runs even if both sense
    /// wrappers were. Only fills a null result — vanilla's own choice is never overridden.
    /// </summary>
    [HarmonyPatch(typeof(BaseAI), "FindEnemy")]
    internal static class Patch_FindEnemy
    {
        [HarmonyPostfix]
        private static void Postfix(BaseAI __instance, ref Character __result)
        {
            if (__result != null) return;
            Character intruder = WardAggro.NearestIntruder(__instance);
            if (intruder == null) return;
            __result = intruder;
            WardAggro.Note("find", __instance, intruder);
        }
    }
}
