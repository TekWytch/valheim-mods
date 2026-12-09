using HarmonyLib;
using UnityEngine;

namespace TameFence
{
    /// <summary>
    /// The whole mod is this one prefix.
    ///
    /// BaseAI.MoveTo(dt, point, dist, run) is the single choke point every AI movement funnels
    /// through — wander (BaseAI.cs:625), chase and last-known-position pursuit
    /// (MonsterAI.cs:590/616/655), consume (MonsterAI.cs:735), and flee. Clamping its destination
    /// therefore covers idle drift, combat pursuit and panic flight at once, with no transpilers
    /// and nothing to re-implement.
    ///
    /// The destination is only ever rewritten. The creature walks to it with its normal gait, so
    /// there is no teleport, no position snap, and nothing to desync.
    /// </summary>
    [HarmonyPatch(typeof(BaseAI), "MoveTo")]
    internal static class Patch_BaseAI_MoveTo
    {
        // m_character is protected on BaseAI. One cached field ref beats a GetComponent per call,
        // and MoveTo runs every frame for every active creature.
        private static readonly AccessTools.FieldRef<BaseAI, Character> CharRef =
            AccessTools.FieldRefAccess<BaseAI, Character>("m_character");

        // Counters exist so a mod that is silently doing nothing is distinguishable from one that
        // is working quietly. Reported once a minute by the plugin's Update.
        internal static int Calls;        // every MoveTo we saw at all
        internal static int Tamed;        // calls that were for a tamed creature
        internal static int FollowSkips;  // tamed, but exempt because it is following the player
        internal static int PassThrough;  // destination was already legal
        internal static int Held;         // wanted out, was home: held at the boundary
        internal static int Recalled;     // was outside: walked back to its pen
        internal static int Untracked;    // tamed and outside, but no pen ever recorded

        internal static string Summary()
        {
            return $"moveTo={Calls} tamed={Tamed} follow={FollowSkips} legal={PassThrough} " +
                   $"held={Held} recalled={Recalled} untracked={Untracked} " +
                   $"aggro={WardAggro.SenseHits}/{WardAggro.HearHits}/{WardAggro.FindHits}";
        }

        [HarmonyPrefix]
        private static void Prefix(BaseAI __instance, ref Vector3 point)
        {
            Calls++;
            if (!TameFencePlugin.Enabled.Value) return;

            Character ch = CharRef(__instance);
            if (ch == null || !ch.IsTamed()) return;   // wild animals are untouched
            Tamed++;

            // An animal told to follow must be allowed to leave the pen, or escorting breaks.
            if (__instance is MonsterAI monster && monster.GetFollowTarget() != null)
            {
                FollowSkips++;
                return;
            }

            Vector3 pos = ch.transform.position;

            // Legal already (inside the pen, or within the chase margin beyond it).
            if (FenceZone.Contains(point, TameFencePlugin.ChaseMargin.Value))
            {
                PassThrough++;
                if (FenceZone.Contains(pos, 0f)) FenceZone.NoteInside(ch);
                return;
            }

            bool selfInside = FenceZone.Contains(pos, 0f);
            if (selfInside) FenceZone.NoteInside(ch);

            // No pen has ever been recorded for this animal: fail open and let vanilla drive.
            if (!FenceZone.TryGetAnchor(ch, out Vector3 anchor))
            {
                Untracked++;
                return;
            }

            if (selfInside)
            {
                // It wants to step out but is already home: hold position instead of leaving.
                // Vanilla sees "arrived", stops the walk, and picks a new point next tick.
                point = new Vector3(pos.x, point.y, pos.z);
                Held++;
            }
            else
            {
                // Escaped (or chased something out): walk back to the recorded pen.
                point = new Vector3(anchor.x, point.y, anchor.z);
                Recalled++;
            }

            if (TameFencePlugin.Verbose.Value)
            {
                TameFencePlugin.Log.LogInfo(
                    $"[clamp] {ch.name} {(selfInside ? "held at boundary" : "recalled to pen")} " +
                    $"dist={Utils.DistanceXZ(pos, anchor):F1}m");
            }
        }
    }
}
