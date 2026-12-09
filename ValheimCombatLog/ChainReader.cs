using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ValheimCombatLog
{
    /// <summary>
    /// The attacker-side state that the damage pipeline destroys before a HitData ever reaches
    /// the log: which attack was swinging, whether a chain step was queued, how many things that
    /// attack has already hit, and whether this specific target is one of them.
    ///
    /// WHY THIS EXISTS
    ///
    /// A HitData hook sits at the END of the pipeline. By the time a blow reaches ApplyDamage the
    /// game has already resolved the skill factor, the physics sweep, the multitarget penalty and
    /// the RNG roll, and flattened them into one number. A damage multiplier of 2 therefore looks
    /// identical whether it came from a chain step, a backstab, or a weak spot - the evidence was
    /// gone before the hook ran. Every attempt to attribute a x2 from HitData alone has ended in
    /// inference rather than observation.
    ///
    /// The fields read here are the live state that survives that flattening, but only while the
    /// attack is in flight:
    ///
    ///   - Attack.m_attackChainLevels / m_lastChainDamageMultiplier are the ATTACK ASSET's config,
    ///     not per-blow state. They say how many chain steps this swing is allowed and what the
    ///     curve pays at the step the game last evaluated - necessary context, but they do NOT by
    ///     themselves say "this blow was step 2". The live per-blow signal is the queued flag.
    ///   - Humanoid.HaveQueuedChain() is that flag: true when the game is about to advance a chain
    ///     step. This is the closest thing to a per-blow chain label that exists.
    ///   - CharacterAnimEvent.m_chain mirrors it at the animation layer, and is what actually
    ///     decides whether the next swing chains.
    ///   - Attack.s_hitSet is the attack's hit set: every GameObject this swing has already
    ///     damaged. Testing membership of the current target answers the multitarget question
    ///     DIRECTLY - a target already in the set is being hit a second time by the same swing.
    ///     Its size is the cleave count. This supersedes renormalising damage ratios to guess it.
    ///   - Attack.m_resetChainIfHit is a DestructibleType mask naming the things whose contact
    ///     resets the chain. It is the field that would explain why a chain step lands at an
    ///     unexpected position.
    ///
    /// All members here are nonpublic in the shipped assembly, so they are read by cached
    /// reflection rather than as typed fields. Every accessor returns a sentinel (-1 / false /
    /// empty) on failure: this runs on the game's damage path, and a logging plugin must never be
    /// able to break a fight.
    ///
    /// Verified against assembly_valheim.dll (md5 eeffc64846e437520645bb0f86aead43) with
    /// tools/ApiDump. CanChain/Chain/ResetChain live on CharacterAnimEvent, NOT on Character -
    /// an earlier hand-rolled API dump misattributed them, so never trust that file again.
    /// </summary>
    internal static class ChainReader
    {
        private static readonly FieldInfo AttackChainLevels = FindField(typeof(Attack), "m_attackChainLevels");
        private static readonly FieldInfo AttackChainDamageMultiplier = FindField(typeof(Attack), "m_lastChainDamageMultiplier");
        private static readonly FieldInfo AttackResetChainIfHit = FindField(typeof(Attack), "m_resetChainIfHit");
        private static readonly FieldInfo AttackAnimation = FindField(typeof(Attack), "m_attackAnimation");
        private static readonly FieldInfo AttackHitSet = FindField(typeof(Attack), "s_hitSet");

        // The multitarget penalty's own config. Without these three, a `hit_set_size` of 0 is
        // ambiguous in the way that matters most: it reads the same whether the attack cannot
        // multitarget at all, or can but simply hit one thing. `m_multiHit` is the gate that
        // decides whether the physics sweep ever populates the hit set, so it is the difference
        // between "the penalty was absent" and "the penalty was available and not taken".
        //
        // m_lowerDamagePerHit is the half of the rule that damages the SECOND victim rather than
        // the first: it is what makes a cleave show up as `damage_dealt` below the attack's own
        // figure. m_attackRange / m_attackAngle are the sweep's geometry, and are the only way to
        // tell a genuine single-target swing from a wide arc that found nothing else to clip.
        //
        // Verified present on Attack in assembly_valheim.dll via tools/HitSetProbe: m_multiHit
        // (Boolean), m_lowerDamagePerHit (Boolean), m_attackRange (Single), m_attackAngle (Single).
        private static readonly FieldInfo AttackMultiHit = FindField(typeof(Attack), "m_multiHit");
        private static readonly FieldInfo AttackLowerDamagePerHit = FindField(typeof(Attack), "m_lowerDamagePerHit");
        private static readonly FieldInfo AttackRange = FindField(typeof(Attack), "m_attackRange");
        private static readonly FieldInfo AttackAngle = FindField(typeof(Attack), "m_attackAngle");

        // The per-blow chain step. `m_attackChainLevels` is the attack's CONFIG (how many steps it
        // is allowed) and `m_lastChainDamageMultiplier` is the curve at whatever step the game last
        // evaluated - neither is this blow's step. `m_currentAttackCainLevel` is the live counter
        // and `m_nextAttackChainLevel` is where the game is about to move it, so the pair brackets
        // this blow and turns "was this the x2?" from an inference into a read.
        //
        // The misspelling "Cain" is the game's own and is copied verbatim - never correct it here.
        private static readonly FieldInfo AttackCurrentChainLevel = FindField(typeof(Attack), "m_currentAttackCainLevel");
        private static readonly FieldInfo AttackNextChainLevel = FindField(typeof(Attack), "m_nextAttackChainLevel");

        private static readonly FieldInfo HumanoidCurrentAttack = FindField(typeof(Humanoid), "m_currentAttack");
        private static readonly FieldInfo HumanoidPreviousAttack = FindField(typeof(Humanoid), "m_previousAttack");
        private static readonly MethodInfo HumanoidHaveQueuedChain = FindMethod(typeof(Humanoid), "HaveQueuedChain");

        private static readonly FieldInfo AnimEventChain = FindField(typeof(CharacterAnimEvent), "m_chain");

        private static bool _reported;

        /// <summary>True when every member this class depends on resolved.</summary>
        public static bool Available
        {
            get
            {
                return AttackChainLevels != null
                    && AttackChainDamageMultiplier != null
                    && AttackResetChainIfHit != null
                    && HumanoidCurrentAttack != null
                    && HumanoidHaveQueuedChain != null
                    && AnimEventChain != null;
            }
        }

        private static FieldInfo FindField(Type type, string name)
        {
            try
            {
                return type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic
                    | BindingFlags.Instance | BindingFlags.Static);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static MethodInfo FindMethod(Type type, string name)
        {
            try
            {
                return type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic
                    | BindingFlags.Instance | BindingFlags.Static, null, Type.EmptyTypes, null);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Reads one boolean off the attack, recording only whether it could be read. A missing
        /// field and a false field must not collapse into the same answer here: for m_multiHit the
        /// difference is "this attack cannot cleave" versus "this build predates the field".
        /// </summary>
        private static void ReadBoolean(FieldInfo field, Attack attack, ref bool value, ref bool known)
        {
            try
            {
                if (field == null)
                {
                    return;
                }

                object raw = field.GetValue(attack);
                if (raw is bool)
                {
                    value = (bool)raw;
                    known = true;
                }
            }
            catch (Exception)
            {
                // Leave `known` false: unreadable, not false.
            }
        }

        private static void ReadSingle(FieldInfo field, Attack attack, ref float value, ref bool known)
        {
            try
            {
                if (field == null)
                {
                    return;
                }

                object raw = field.GetValue(attack);
                if (raw is float)
                {
                    value = (float)raw;
                    known = true;
                }
            }
            catch (Exception)
            {
                // Leave `known` false: unreadable, not zero.
            }
        }

        /// <summary>
        /// Every attacker-side field, filled in one call so the log writer stays readable.
        /// Returns false when nothing could be read, which is the normal case for a blow whose
        /// attacker is not a Humanoid (a projectile, a trap, the environment).
        /// </summary>
        public static bool TryRead(Character attacker, Character target, out ChainState state)
        {
            state = new ChainState();

            if (attacker == null || !Available)
            {
                return false;
            }

            try
            {
                Humanoid humanoid = attacker as Humanoid;
                if (humanoid == null)
                {
                    return false;
                }

                // The live per-blow chain signal. Read as a method call because the game never
                // exposes the flag as a field.
                if (HumanoidHaveQueuedChain != null)
                {
                    object queued = HumanoidHaveQueuedChain.Invoke(humanoid, null);
                    if (queued is bool)
                    {
                        state.Queued = (bool)queued;
                        state.HasQueued = true;
                    }
                }

                // The animation layer's own view of the chain, which is what drives the next swing.
                try
                {
                    CharacterAnimEvent anim = attacker.GetComponent<CharacterAnimEvent>();
                    if (anim != null && AnimEventChain != null)
                    {
                        object value = AnimEventChain.GetValue(anim);
                        state.AnimChain = value is bool && (bool)value;
                        state.HasAnimChain = true;
                    }
                }
                catch (Exception)
                {
                    // A creature with no animator (a spawned prop) simply has no chain layer.
                }

                object current = HumanoidCurrentAttack != null
                    ? HumanoidCurrentAttack.GetValue(humanoid)
                    : null;

                // During damage resolution the attack that is swinging is the current one, but a
                // hit that lands on the frame an attack ends can still be resolved from the
                // previous attack. Falling back keeps the config fields attached to the blow.
                Attack attack = current as Attack;
                if (attack == null && HumanoidPreviousAttack != null)
                {
                    attack = HumanoidPreviousAttack.GetValue(humanoid) as Attack;
                }

                if (attack != null)
                {
                    state.HasAttack = true;
                    state.Attack = attack;

                    // The swing's real target count. Read here rather than in the postfix for the
                    // same reason as everything else in this prefix: by the time ApplyDamage returns,
                    // the game has moved on. See CleaveTracker for why this is not s_hitSet.
                    int swingTargets;
                    bool targetInSwing;
                    if (CleaveTracker.TryGet(attack, target, out swingTargets, out targetInSwing))
                    {
                        state.SwingTargets = swingTargets;
                        state.HasSwingTargets = true;
                        state.TargetInSwing = targetInSwing;
                        state.HasTargetInSwing = true;
                    }

                    if (AttackChainLevels != null)
                    {
                        object levels = AttackChainLevels.GetValue(attack);
                        if (levels is int)
                        {
                            state.ChainLevels = (int)levels;
                        }
                    }

                    if (AttackChainDamageMultiplier != null)
                    {
                        object multiplier = AttackChainDamageMultiplier.GetValue(attack);
                        if (multiplier is float)
                        {
                            state.LastChainDamageMultiplier = (float)multiplier;
                        }
                    }

                    if (AttackAnimation != null)
                    {
                        object animation = AttackAnimation.GetValue(attack);
                        state.Animation = animation as string ?? "";
                    }

                    if (AttackResetChainIfHit != null)
                    {
                        object reset = AttackResetChainIfHit.GetValue(attack);
                        if (reset != null)
                        {
                            // A DestructibleType mask: None / Default / Tree / Character /
                            // Everything. Names the contact that resets the chain.
                            state.ResetChainIfHit = reset.ToString();
                        }
                    }

                    ReadBoolean(AttackMultiHit, attack, ref state.MultiHit, ref state.HasMultiHit);
                    ReadBoolean(AttackLowerDamagePerHit, attack, ref state.LowerDamagePerHit,
                        ref state.HasLowerDamagePerHit);
                    ReadSingle(AttackRange, attack, ref state.AttackRange, ref state.HasAttackRange);
                    ReadSingle(AttackAngle, attack, ref state.AttackAngle, ref state.HasAttackAngle);

                    if (AttackCurrentChainLevel != null
                        && AttackCurrentChainLevel.GetValue(attack) is int currentLevel)
                    {
                        state.CurrentChainLevel = currentLevel;
                        state.HasCurrentChainLevel = true;
                    }

                    if (AttackNextChainLevel != null
                        && AttackNextChainLevel.GetValue(attack) is int nextLevel)
                    {
                        state.NextChainLevel = nextLevel;
                        state.HasNextChainLevel = true;
                    }
                }

                // The hit set is a static on Attack, shared by every attack in flight. It is read
                // as evidence rather than as certainty: with two creatures swinging at once the
                // count can belong to the other swing. Membership of THIS target is still the
                // strongest available answer to "has this swing hit it already".
                if (AttackHitSet != null)
                {
                    object hitSet = AttackHitSet.GetValue(null);
                    ICollection<GameObject> set = hitSet as ICollection<GameObject>;
                    if (set != null)
                    {
                        state.HitSetSize = set.Count;
                        state.HasHitSet = true;

                        try
                        {
                            if (target != null && target.gameObject != null)
                            {
                                state.TargetInHitSet = set.Contains(target.gameObject);
                                state.HasTargetInHitSet = true;
                            }
                        }
                        catch (Exception)
                        {
                            // The target died mid-resolution and its GameObject is gone.
                        }
                    }
                }

                return true;
            }
            catch (Exception exception)
            {
                if (!_reported)
                {
                    _reported = true;
                    Plugin.Log.LogWarning("chain reader unavailable: " + exception.Message);
                }

                return false;
            }
        }
    }

    /// <summary>
    /// The swing's real target list, captured where the game builds it.
    ///
    /// WHY THIS EXISTS - `hit_set_size` cannot answer the multitarget question it was believed to
    /// answer. Decompiled from the shipped assembly_valheim.dll: `Attack.s_hitSet` is written ONLY by
    /// `DoAreaAttack` (the sphere-overlap path). Every melee swing instead accumulates a LOCAL
    /// `List&lt;HitPoint&gt;` inside `DoMeleeAttack`, and that local is what the penalty actually counts:
    ///
    ///     num5 = GetRandomSkillFactor(...);
    ///     if (m_multiHit &amp;&amp; m_lowerDamagePerHit &amp;&amp; list.Count &gt; 1)
    ///         num5 /= (float)list.Count * 0.75f;      // the damage-scaling factor
    ///
    /// So a melee cleave never touched `s_hitSet` at all, which is exactly why the field read 0 on
    /// blows where a cleave was known to have happened. It was not stale by accident - it was
    /// reading a different code path entirely.
    ///
    /// The one call site of `AddHitPoint` is inside `DoMeleeAttack`'s target loop, so a postfix there
    /// sees the list grow one accepted target at a time, and `list.Count` at that moment is the
    /// number of things the swing had connected with so far. All `AddHitPoint` calls complete BEFORE
    /// the loop that calls `IDestructible.Damage`, so when a blow's ApplyDamage runs, the count held
    /// here is that swing's final target count. That is the number the penalty divides by.
    ///
    /// CAVEAT, stated because it bounds every claim made from this field: the divide above scales the
    /// per-hit damage FACTOR, not a separate "targets" term. The wiki's `4 / (3 x targets)` is the
    /// right SHAPE (a hit out of N takes 1/N of a fixed budget) but 1/0.75 = 1.333x stronger than the
    /// code does at N = 2. This instrument reports the target count; it does not assert the formula.
    /// </summary>
    internal static class CleaveTracker
    {
        /// <summary>Bound on tracked swings. One Attack instance per Humanoid, but a raid is dozens
        /// of creatures and the map is hundreds; without a cap this is a slow leak.</summary>
        private const int MaxTracked = 256;

        // Keyed on the Attack instance (a component on the wielder, so stable across its swings).
        // The value is overwritten on every accepted target, so it always describes the swing
        // currently in flight rather than the previous one. A swing that connects with nothing never
        // calls AddHitPoint and therefore never reaches ApplyDamage either, so a stale entry can
        // never be surfaced as if it belonged to a blow.
        private static readonly Dictionary<Attack, List<Attack.HitPoint>> BySwing =
            new Dictionary<Attack, List<Attack.HitPoint>>();

        /// <summary>Records the swing list this attack is currently building.</summary>
        public static void Note(Attack attack, List<Attack.HitPoint> list)
        {
            if (attack == null || list == null)
            {
                return;
            }

            if (BySwing.Count > MaxTracked)
            {
                BySwing.Clear();
            }

            BySwing[attack] = list;
        }

        /// <summary>
        /// Reads the swing's target count and whether this blow's target is one of them.
        /// Returns false when the swing was never observed (an area attack, a projectile, or a
        /// melee swing whose postfix did not bind) - which must stay distinguishable from a
        /// genuine single-target swing.
        /// </summary>
        public static bool TryGet(Attack attack, Character target, out int count, out bool targetInSwing)
        {
            count = -1;
            targetInSwing = false;

            if (attack == null)
            {
                return false;
            }

            List<Attack.HitPoint> list;
            if (!BySwing.TryGetValue(attack, out list) || list == null)
            {
                return false;
            }

            count = list.Count;

            if (target != null && target.gameObject != null)
            {
                try
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        Attack.HitPoint entry = list[i];
                        if (entry != null && entry.go == target.gameObject)
                        {
                            targetInSwing = true;
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    // The target died mid-resolution and its GameObject is gone.
                }
            }

            return true;
        }
    }

    /// <summary>One blow's attacker-side chain context. Sentinels mean "not readable".</summary>
    internal sealed class ChainState
    {
        /// <summary>
        /// Where this state was read from, and therefore how much to trust it.
        ///
        /// "prefix" — read in <c>Character.ApplyDamage</c>'s prefix, before the swing is consumed.
        /// This is the only value that can answer A1, and the only one written by schema v4.
        ///
        /// "postfix_late" — the prefix read was unavailable (a non-Humanoid attacker, or the
        /// prefix threw) and this is a fallback read after the game already advanced the swing.
        /// Every chain field on such a blow reads as a sentinel, exactly as all of schema v3 did.
        /// It is labelled rather than dropped so a v4 archive cannot be read as if all its blows
        /// carried a live chain read when only some did.
        /// </summary>
        public string Source = "";

        public Attack Attack;

        /// <summary>
        /// The swing's real target count, from where the game actually counts it (see
        /// <see cref="CleaveTracker"/>). Distinct from <see cref="HitSetSize"/>, which reads a
        /// different code path and cannot see a melee cleave at all.
        /// -1 means "not observed", never "no other targets".
        /// </summary>
        public int SwingTargets = -1;
        public bool HasSwingTargets;

        /// <summary>Whether this blow's own target is one of the swing's targets. On a genuine
        /// cleave every blow of the swing reports true.</summary>
        public bool TargetInSwing;
        public bool HasTargetInSwing;

        /// <summary>True when the game is about to advance a chain step. The per-blow chain label.</summary>
        public bool Queued;
        public bool HasQueued;

        public bool AnimChain;
        public bool HasAnimChain;

        public bool HasAttack;
        public int ChainLevels = -1;
        public float LastChainDamageMultiplier = -1f;
        public string Animation = "";
        public string ResetChainIfHit = "";

        public bool HasHitSet;
        public int HitSetSize = -1;

        public bool HasTargetInHitSet;
        public bool TargetInHitSet;

        /// <summary>
        /// The attack's own multitarget gate, read from the asset that is swinging. This is the
        /// field that decides whether <see cref="HitSetSize"/> can ever be non-zero: an attack with
        /// m_multiHit false never populates Attack.s_hitSet, so a run of zeroes from such an attack
        /// is the mechanic correctly reporting its absence, not a broken instrument.
        /// </summary>
        public bool MultiHit;
        public bool HasMultiHit;

        /// <summary>The second half of the multitarget rule: whether a victim after the first takes
        /// reduced damage. This is why a cleave shows as damage_dealt below the attack's own
        /// figure, and is the difference between "the mob could not cleave" and "it cleaved and the
        /// penalty fired".</summary>
        public bool LowerDamagePerHit;
        public bool HasLowerDamagePerHit;

        /// <summary>The sweep's geometry. Together these bound how much can be caught in one swing,
        /// so a wide arc that found nothing else to clip is distinguishable from a narrow stab that
        /// could never have caught anything.</summary>
        public float AttackRange = -1f;
        public bool HasAttackRange;
        public float AttackAngle = -1f;
        public bool HasAttackAngle;

        /// <summary>
        /// The live chain step for THIS blow, and the step the game is about to move to. Read as a
        /// pair because the counter alone cannot say which side of an advance a given blow landed
        /// on; current == next means the swing is not advancing, current != next means it is.
        /// </summary>
        public int CurrentChainLevel = -1;
        public bool HasCurrentChainLevel;
        public int NextChainLevel = -1;
        public bool HasNextChainLevel;
    }
}
