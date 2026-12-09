using System;
using System.Collections.Generic;
using UnityEngine;

namespace ValheimCombatLog
{
    /// <summary>
    /// Reads a <see cref="HitData"/> into the flat numbers the log stores.
    ///
    /// This is the single place that knows how damage is laid out on a hit. Everything else - the
    /// writer, the summary, the tests - reads from here, so a change to the game's damage layout
    /// has exactly one place to be fixed.
    ///
    /// Every field and method name below was verified against the shipped assembly_valheim.dll;
    /// see references/api-verified.md.
    /// </summary>
    internal sealed class HitReader
    {
        /// <summary>Per-damage-kind totals of a single hit, indexed by <see cref="DamageSlot"/>.</summary>
        public readonly float[] ByKind = new float[Schema.SlotNames.Length];

        /// <summary>How much the blow was worth before resistances, armour and blocking.</summary>
        public float RawTotal;

        /// <summary>How much the blow was worth after them: what the target actually lost.</summary>
        public float MitigatedTotal;

        public float Blockable;

        /// <summary>How much a shield or a parry turned aside, i.e. the worth of the block.</summary>
        public float Blocked;

        public string AttackerZdo = "";
        public string HitType = "";
        public string Skill = "";
        public string SkillLevel = "";
        public string StatusEffect = "";
        public double StaggerMultiplier;
        public double BackstabMultiplier;
        public double PushForce;
        public double ItemLevel;
        public double HealthReturn;
        public Vector3 Direction;
        public Vector3 Point;

        /// <summary>
        /// The target's health measured directly in the ApplyDamage PREFIX, before the game applied
        /// this blow.
        ///
        /// WHY THIS EXISTS — `target_health_before` was arithmetic, not a measurement. The writer
        /// derived it as `healthAfter + damage`, so it is guaranteed to equal the previous blow's
        /// `after` on a quiet target and is simply wrong when anything else landed in between. In
        /// the 2★ Berserker engagements it produced a value equal to the blow's own damage, which
        /// reads as "the target had exactly the damage about to be dealt", and it was flagged as an
        /// unreliable field rather than fixed. A survivability metric built on it is unsound.
        ///
        /// This is the honest figure: read from the live character while the swing is in flight.
        /// </summary>
        public float HealthBefore = -1f;

        /// <summary>True when HealthBefore came from a live read rather than the fallback.</summary>
        public bool HasHealthBefore;

        /// <summary>
        /// Index of the body part the blow actually landed on, straight from the hit. This is the
        /// only field that can name the mechanism behind a x2: a Troll's head is a weak spot, and
        /// "tier 2" was unexplained precisely because the bone was never recorded.
        /// </summary>
        public int WeakSpot = -1;

        /// <summary>
        /// The name of the collider the blow struck, e.g. "head" or "body". Recorded alongside the
        /// index because the index alone is meaningless without the prefab's own collider order,
        /// and because the index is what the game feeds to GetDamageModifiers.
        /// </summary>
        public string HitColliderName = "";

        /// <summary>
        /// What each damage kind was worth AFTER the game applied resistances and armour, read by
        /// re-reading the same HitData in the postfix. <see cref="RawTotal"/> minus the sum of this
        /// is the total mitigation, and comparing them kind by kind is what makes a resistance
        /// interaction visible instead of assumed - which is the whole basis for calling a control
        /// target physically neutral.
        /// </summary>
        public readonly float[] MitigatedByKind = new float[Schema.SlotNames.Length];

        /// <summary>How many kinds carried a non-zero amount; tells a mixed blow from a pure one.</summary>
        public int KindCount;

        /// <summary>Kinds still ticking (fire, poison, spirit) after this blow landed.</summary>
        public bool HasOverTime;

        /// <summary>
        /// The attacker-side chain context, captured in the ApplyDamage PREFIX (schema v4).
        ///
        /// It lives on the reader rather than being passed alongside it because the reader is the
        /// one object that already rides prefix -> postfix as a Harmony __state field; a second
        /// __state would have to be wired through the same two signatures to no benefit.
        ///
        /// Null means the prefix could not read it. <see cref="ChainState.Source"/> then records
        /// whether a labelled fallback read happened in the postfix.
        /// </summary>
        public ChainState Chain;

        /// <summary>
        /// This blow's 0-based position in the attacker's current burst of closely spaced blows.
        /// A Berserker rage logs as 0, 1, 2 (see BurstTracker). Reconstructs a multi-strike
        /// animation after the fact without the record claiming to know the burst's length.
        /// </summary>
        public int BurstIndex;

        /// <summary>
        /// Seconds since the same attacker's previous blow, or -1 when it has none on record.
        /// This is what separates the two multi-strike cases: a rage's slams are sequential
        /// (~0.3 s apart) while one swing catching several victims lands them in the same frame
        /// (gap at or near 0).
        /// </summary>
        public float GapSinceSameAttacker = -1f;

        /// <summary>
        /// Copies a hit into this reader, capturing the pre-mitigation numbers.
        ///
        /// MUST run in a Harmony prefix. <c>ApplyDamage</c> mutates the HitData it is given, so
        /// reading it afterwards yields the post-mitigation figures and the raw numbers are gone.
        /// Safe to call on a null hit: it blanks the reader and reports no damage.
        /// </summary>
        public bool Read(HitData hit)
        {
            Array.Clear(ByKind, 0, ByKind.Length);
            RawTotal = 0f;
            MitigatedTotal = 0f;
            Blockable = 0f;
            Blocked = 0f;
            KindCount = 0;
            HasOverTime = false;
            AttackerZdo = "";
            HitType = "";
            Skill = "";
            SkillLevel = "";
            StatusEffect = "";
            StaggerMultiplier = 0d;
            BackstabMultiplier = 0d;
            PushForce = 0d;
            ItemLevel = 0d;
            HealthReturn = 0d;
            Direction = Vector3.zero;
            Point = Vector3.zero;
            WeakSpot = -1;
            HitColliderName = "";
            Array.Clear(MitigatedByKind, 0, MitigatedByKind.Length);

            if (hit == null)
            {
                return false;
            }

            HitData.DamageTypes damage = hit.m_damage;
            ByKind[(int)DamageSlot.Blunt] = damage.m_blunt;
            ByKind[(int)DamageSlot.Slash] = damage.m_slash;
            ByKind[(int)DamageSlot.Pierce] = damage.m_pierce;
            ByKind[(int)DamageSlot.Chop] = damage.m_chop;
            ByKind[(int)DamageSlot.Pickaxe] = damage.m_pickaxe;
            ByKind[(int)DamageSlot.Fire] = damage.m_fire;
            ByKind[(int)DamageSlot.Frost] = damage.m_frost;
            ByKind[(int)DamageSlot.Lightning] = damage.m_lightning;
            ByKind[(int)DamageSlot.Poison] = damage.m_poison;
            ByKind[(int)DamageSlot.Spirit] = damage.m_spirit;
            ByKind[(int)DamageSlot.Untyped] = damage.m_damage;

            for (int i = 0; i < ByKind.Length; i++)
            {
                if (ByKind[i] > 0f)
                {
                    KindCount++;
                    if (Schema.IsOverTime(i))
                    {
                        HasOverTime = true;
                    }
                }
            }

            RawTotal = hit.GetTotalDamage();
            Blockable = hit.GetTotalBlockableDamage();

            Direction = hit.m_dir;
            Point = hit.m_point;
            AttackerZdo = DescribeZdo(hit.m_attacker);
            HitType = DescribeEnum(hit.m_hitType);
            Skill = DescribeEnum(hit.m_skill);

            SkillLevel = hit.m_skillLevel > 0f
                ? hit.m_skillLevel.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)
                : "";
            StatusEffect = hit.m_statusEffectHash != 0
                ? hit.m_statusEffectHash.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "";
            StaggerMultiplier = hit.m_staggerMultiplier;
            BackstabMultiplier = hit.m_backstabBonus;
            PushForce = hit.m_pushForce;
            ItemLevel = hit.m_itemLevel;
            HealthReturn = hit.m_healthReturn;

            // The body part. m_weakSpot is the game's own index into the target's m_weakSpots
            // array; -1 is its "this is not a weak spot" value. The collider name is captured too
            // because the index only becomes readable once you know which part each index maps to,
            // and that mapping is per-prefab.
            WeakSpot = hit.m_weakSpot;
            HitColliderName = DescribeCollider(hit.m_hitCollider);

            return true;
        }

        /// <summary>
        /// Reads the post-mitigation damage kind by kind. Called in the postfix with the same
        /// HitData the prefix saw, after the game has rewritten it. The kinds themselves survive
        /// mitigation with their proportions intact, so this is the one place the applied figures
        /// can be compared against the raw ones.
        /// </summary>
        public void ReadApplied(HitData hit)
        {
            Array.Clear(MitigatedByKind, 0, MitigatedByKind.Length);

            if (hit == null)
            {
                return;
            }

            HitData.DamageTypes damage = hit.m_damage;
            MitigatedByKind[(int)DamageSlot.Blunt] = damage.m_blunt;
            MitigatedByKind[(int)DamageSlot.Slash] = damage.m_slash;
            MitigatedByKind[(int)DamageSlot.Pierce] = damage.m_pierce;
            MitigatedByKind[(int)DamageSlot.Chop] = damage.m_chop;
            MitigatedByKind[(int)DamageSlot.Pickaxe] = damage.m_pickaxe;
            MitigatedByKind[(int)DamageSlot.Fire] = damage.m_fire;
            MitigatedByKind[(int)DamageSlot.Frost] = damage.m_frost;
            MitigatedByKind[(int)DamageSlot.Lightning] = damage.m_lightning;
            MitigatedByKind[(int)DamageSlot.Poison] = damage.m_poison;
            MitigatedByKind[(int)DamageSlot.Spirit] = damage.m_spirit;
            MitigatedByKind[(int)DamageSlot.Untyped] = damage.m_damage;
        }

        /// <summary>Sum of the per-kind post-mitigation figures.</summary>
        public float MitigatedSum()
        {
            float total = 0f;
            for (int i = 0; i < MitigatedByKind.Length; i++)
            {
                total += MitigatedByKind[i];
            }

            return total;
        }

        /// <summary>The per-kind applied damage, encoded like <see cref="EncodeByKind"/>.</summary>
        public string EncodeMitigatedByKind()
        {
            List<KeyValuePair<string, double>> pairs =
                new List<KeyValuePair<string, double>>(MitigatedByKind.Length);
            for (int i = 0; i < MitigatedByKind.Length; i++)
            {
                if (MitigatedByKind[i] > 0f)
                {
                    pairs.Add(new KeyValuePair<string, double>(Schema.SlotNames[i], MitigatedByKind[i]));
                }
            }

            return JsonObject.EncodeMap(pairs);
        }

        /// <summary>
        /// A name for the collider a blow struck. Unity's collider names are the prefab's own bone
        /// names, which is exactly what is needed to tell a head hit from a body hit.
        /// </summary>
        public static string DescribeCollider(Collider collider)
        {
            try
            {
                if (collider == null)
                {
                    return "";
                }

                string name = collider.name;
                return string.IsNullOrEmpty(name) ? "" : name;
            }
            catch (Exception)
            {
                // Reading a Unity object from a destroyed entity throws; a missing name is not
                // worth losing the record over.
                return "";
            }
        }

        /// <summary>
        /// The target's own verdict on each damage kind: Weak, Resistant, Immune and so on. This is
        /// the game's live answer, not a table copied from a wiki, so it settles what a control
        /// target is actually resistant to instead of assuming it.
        /// </summary>
        public static string DescribeModifier(HitData.DamageModifier modifier)
        {
            try
            {
                return modifier.ToString();
            }
            catch (Exception)
            {
                return "";
            }
        }

        /// <summary>
        /// The post-mitigation figure, or -1 when the hit no longer carries one. Called with the
        /// same HitData after <c>ApplyDamage</c> has run. The damage kinds are untouched by
        /// mitigation, so only this total changes between prefix and postfix.
        /// </summary>
        public float ReadMitigated(HitData hit)
        {
            if (hit == null)
            {
                return -1f;
            }

            try
            {
                float total = hit.GetTotalDamage();
                return total >= 0f ? total : -1f;
            }
            catch (Exception)
            {
                return -1f;
            }
        }

        /// <summary>
        /// Physical damage is reduced by armour and, for a block, by the shield's own stats. The
        /// difference between the raw figure and the mitigated one is what the defence was worth.
        /// </summary>
        public float Mitigation()
        {
            if (MitigatedTotal < 0f)
            {
                return -1f;
            }

            return RawTotal - MitigatedTotal;
        }

        public string EncodeByKind()
        {
            List<KeyValuePair<string, double>> pairs = new List<KeyValuePair<string, double>>(ByKind.Length);
            for (int i = 0; i < ByKind.Length; i++)
            {
                if (ByKind[i] > 0f)
                {
                    pairs.Add(new KeyValuePair<string, double>(Schema.SlotNames[i], ByKind[i]));
                }
            }

            return JsonObject.EncodeMap(pairs);
        }

        /// <summary>The dominant kind of a mixed blow, i.e. the one carrying the most damage.</summary>
        public string DominantKind()
        {
            int best = -1;
            float bestValue = 0f;
            for (int i = 0; i < ByKind.Length; i++)
            {
                if (ByKind[i] > bestValue)
                {
                    bestValue = ByKind[i];
                    best = i;
                }
            }

            return best < 0 ? "none" : Schema.SlotNames[best];
        }

        /// <summary>Renders a ZDOID as "user:id", the form used throughout the log.</summary>
        public static string DescribeZdo(ZDOID id)
        {
            try
            {
                // Checked field-wise rather than via ZDOID.None == id: ZDOID is a value type whose
                // equality operator this build does not guarantee, and every "no attacker" case
                // arrives as a zero ID.
                if (id.UserID == 0 && id.ID == 0)
                {
                    return "";
                }

                return id.UserID.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ":" + id.ID.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return "";
            }
        }

        /// <summary>
        /// Renders an enum member, mapping the default member to an empty string. The game leaves
        /// hit-type and skill unset for environmental damage, and "Undefined" would read as a value
        /// when it means "not applicable".
        /// </summary>
        public static string DescribeEnum<T>(T value) where T : struct
        {
            string text = value.ToString();
            if (text == "None" || text == "Undefined" || text == "0" || text == "Invalid")
            {
                return "";
            }

            return text;
        }
    }
}
