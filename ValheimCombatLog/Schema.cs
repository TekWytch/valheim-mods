using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ValheimCombatLog
{
    /// <summary>
    /// The damage kinds the game splits a single hit into. Order is part of the log schema;
    /// do not reorder without bumping the schema version in Plugin.
    /// </summary>
    internal enum DamageSlot
    {
        Blunt = 0,
        Slash = 1,
        Pierce = 2,
        Chop = 3,
        Pickaxe = 4,
        Fire = 5,
        Frost = 6,
        Lightning = 7,
        Poison = 8,
        Spirit = 9,

        /// <summary>HitData.DamageTypes.m_damage. Its role is not obvious from the game's own
        /// naming, so it is recorded under its own slot rather than folded into the others. If it
        /// turns out to always equal the sum, it can be dropped in schema v2.</summary>
        Untyped = 10,
    }

    internal static class Schema
    {
        /// <summary>Bumped whenever the shape of a record changes. Written on every line.
        /// v2 adds the target's own resistance verdict per damage kind, the weak-spot index and
        /// the hit collider — without these a resisted blow is indistinguishable from a weak one.
        /// v3 adds the attacker-side chain context (chain_queued, chain_levels,
        /// chain_damage_multiplier, chain_reset_if_hit, anim_chain) and the attack hit set
        /// (hit_set_size, target_in_hit_set), plus the new `sethealth` record type. The chain
        /// fields exist because a x2 is otherwise unlabellable: the damage pipeline flattens
        /// every multiplier into one number before any HitData hook can see it.
        /// v4 adds `chain_source` and MOVES the chain/hit-set capture into the ApplyDamage PREFIX.
        /// v3 read them in the postfix, where the game has already consumed the swing: every chain
        /// field came back a sentinel on all 8 blows of the first rung-4 run, including on the one
        /// x2 that was there to be labelled. `chain_source` says where a given blow's chain state
        /// was read from, so a v3-era record can be told apart from a v4 one inside the same
        /// archive instead of being silently averaged together.
        /// v5 makes the multitarget penalty observable and fixes two fields that were reported
        /// rather than measured. Added: `attack_multi_hit` / `attack_lower_damage_per_hit` (the
        /// penalty's own config, whose absence is why `hit_set_size` read 0 on known cleaves and
        /// could not be told from a non-multihit attack), `attack_range` / `attack_angle` (the
        /// sweep geometry), `chain_step_current` / `chain_step_next` (the live per-blow chain
        /// counter, replacing inference from ratio-to-median), and `health_before_measured`
        /// (whether `target_health_before` was read in the prefix or reconstructed as damage+after,
        /// which is arithmetically guaranteed to chain and therefore proves nothing).
        /// v6 makes multi-strike animation observable, which the archive previously could not see at
        /// all. Added: `burst_index` / `gap_since_same_attacker` (a blow's position in the attacker's
        /// current burst of closely spaced blows, and the seconds since that attacker's previous
        /// blow). A Fuling Berserker's rage is THREE ground slams in one animation and the wiki gives
        /// it the SAME damage composition as its regular swing (130 Blunt, 100 Chop, 40 Pickaxe, and
        /// the game strips the chop and pickaxe on a character target anyway, so every archived blow
        /// is blunt-only) - meaning damage kinds can never separate rage from swing. Timing can:
        /// consecutive slams land ~0.3 s apart, whereas a single swing catching several victims lands
        /// all its hits in the same frame, i.e. a gap at or near 0. Records the measurement, not a
        /// verdict; the burst's length is deliberately not asserted in a prefix, which cannot know
        /// the future. A v5-era record has neither field and cannot be compared on them.
        /// Also in v6: `swing_targets` / `target_in_swing` - the swing's REAL target count, taken
        /// from the local list `DoMeleeAttack` builds and the multitarget penalty divides by.
        /// `hit_set_size` was believed to be this and never was: decompilation of the shipped
        /// assembly shows `Attack.s_hitSet` is written ONLY by `DoAreaAttack`, so no melee cleave
        /// ever touched it, which is exactly why it read 0 on blows where a cleave was known to have
        /// happened. Defect A of the pack plan is closed by this, not by fixing the old field.</summary>
        public const int Version = 6;

        public static readonly string[] SlotNames =
        {
            "blunt", "slash", "pierce", "chop", "pickaxe",
            "fire", "frost", "lightning", "poison", "spirit", "untyped",
        };

        /// <summary>Fire, poison and spirit tick on the target after the blow, with no attacker.</summary>
        public static bool IsOverTime(int slot)
        {
            return slot == (int)DamageSlot.Fire
                || slot == (int)DamageSlot.Poison
                || slot == (int)DamageSlot.Spirit;
        }

        /// <summary>Chopping and mining: what tools do to trees and rock, not to creatures.</summary>
        public static bool IsToolDamage(int slot)
        {
            return slot == (int)DamageSlot.Chop || slot == (int)DamageSlot.Pickaxe;
        }

        /// <summary>
        /// Maps a slot to the game's own damage kind, so the target can be asked for its verdict on
        /// it. Written as a name-to-name switch rather than a cast on purpose: the two enums happen
        /// to agree today, and a cast would silently start reporting the wrong resistance if the
        /// game ever inserted a member instead of failing loudly.
        /// </summary>
        public static HitData.DamageType SlotDamageType(int slot)
        {
            switch (slot)
            {
                case (int)DamageSlot.Blunt: return HitData.DamageType.Blunt;
                case (int)DamageSlot.Slash: return HitData.DamageType.Slash;
                case (int)DamageSlot.Pierce: return HitData.DamageType.Pierce;
                case (int)DamageSlot.Chop: return HitData.DamageType.Chop;
                case (int)DamageSlot.Pickaxe: return HitData.DamageType.Pickaxe;
                case (int)DamageSlot.Fire: return HitData.DamageType.Fire;
                case (int)DamageSlot.Frost: return HitData.DamageType.Frost;
                case (int)DamageSlot.Lightning: return HitData.DamageType.Lightning;
                case (int)DamageSlot.Poison: return HitData.DamageType.Poison;
                case (int)DamageSlot.Spirit: return HitData.DamageType.Spirit;
                case (int)DamageSlot.Untyped: return HitData.DamageType.Damage;
                default: return (HitData.DamageType)(-1);
            }
        }
    }

    /// <summary>
    /// A minimal, dependency-free JSON object writer.
    ///
    /// Hand-rolled on purpose. The log is written from a Harmony patch on the game's hot damage
    /// path, and this keeps the plugin free of any assembly the game might already have loaded at
    /// a different version - a version clash there fails at runtime, not at build time. Valheim
    /// does ship Newtonsoft.Json, but relying on the game's copy would make the log depend on a
    /// library version the game is free to change.
    ///
    /// Every number is formatted with InvariantCulture. A culture that writes "1,5" for one and a
    /// half would otherwise emit JSON that no parser can read.
    /// </summary>
    internal sealed class JsonObject
    {
        private readonly StringBuilder _builder = new StringBuilder(512);
        private bool _first = true;

        public JsonObject()
        {
            _builder.Append('{');
        }

        private void Key(string name)
        {
            if (!_first)
            {
                _builder.Append(',');
            }

            _first = false;
            WriteString(_builder, name);
            _builder.Append(':');
        }

        public JsonObject Num(string name, double value)
        {
            Key(name);
            _builder.Append(value.ToString("0.###", CultureInfo.InvariantCulture));
            return this;
        }

        public JsonObject Int(string name, long value)
        {
            Key(name);
            _builder.Append(value.ToString(CultureInfo.InvariantCulture));
            return this;
        }

        public JsonObject Bool(string name, bool value)
        {
            Key(name);
            _builder.Append(value ? "true" : "false");
            return this;
        }

        public JsonObject Str(string name, string value)
        {
            Key(name);
            if (value == null)
            {
                _builder.Append("null");
            }
            else
            {
                WriteString(_builder, value);
            }

            return this;
        }

        /// <summary>Writes an already-encoded fragment (a nested object or array) verbatim.</summary>
        public JsonObject Raw(string name, string encoded)
        {
            Key(name);
            _builder.Append(encoded);
            return this;
        }

        public override string ToString()
        {
            return _builder.ToString() + "}";
        }

        /// <summary>
        /// Escapes a string for JSON. The game is fully localized and player names arrive from the
        /// network, so quotes, backslashes and control characters all have to be handled here.
        /// </summary>
        private static void WriteString(StringBuilder into, string value)
        {
            into.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': into.Append("\\\""); break;
                    case '\\': into.Append("\\\\"); break;
                    case '\n': into.Append("\\n"); break;
                    case '\r': into.Append("\\r"); break;
                    case '\t': into.Append("\\t"); break;
                    case '\b': into.Append("\\b"); break;
                    case '\f': into.Append("\\f"); break;
                    default:
                        if (c < ' ')
                        {
                            into.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            into.Append(c);
                        }

                        break;
                }
            }

            into.Append('"');
        }

        /// <summary>Encodes an object of string keys to numbers as a nested JSON object.</summary>
        public static string EncodeMap(IEnumerable<KeyValuePair<string, double>> pairs)
        {
            StringBuilder builder = new StringBuilder("{");
            bool first = true;
            foreach (KeyValuePair<string, double> pair in pairs)
            {
                if (pair.Value <= 0d)
                {
                    continue;
                }

                if (!first)
                {
                    builder.Append(',');
                }

                first = false;
                WriteString(builder, pair.Key);
                builder.Append(':');
                builder.Append(pair.Value.ToString("0.###", CultureInfo.InvariantCulture));
            }

            return builder.Append('}').ToString();
        }

        public static string EncodeStrings(IEnumerable<string> values)
        {
            StringBuilder builder = new StringBuilder("[");
            bool first = true;
            foreach (string value in values)
            {
                if (!first)
                {
                    builder.Append(',');
                }

                first = false;
                WriteString(builder, value);
            }

            return builder.Append(']').ToString();
        }

        /// <summary>Encodes an object of string keys to string values, e.g. the target's per-kind
        /// resistance verdicts. Values are skipped when empty so an unread kind is absent rather
        /// than present-and-null.</summary>
        public static string EncodeStringMap(IEnumerable<KeyValuePair<string, string>> pairs)
        {
            StringBuilder builder = new StringBuilder("{");
            bool first = true;
            foreach (KeyValuePair<string, string> pair in pairs)
            {
                if (string.IsNullOrEmpty(pair.Value))
                {
                    continue;
                }

                if (!first)
                {
                    builder.Append(',');
                }

                first = false;
                WriteString(builder, pair.Key);
                builder.Append(':');
                WriteString(builder, pair.Value);
            }

            return builder.Append('}').ToString();
        }

        /// <summary>Joins already-encoded JSON objects into an array. Used for the pet snapshot,
        /// where each element is built by its own JsonObject.</summary>
        public static string EncodeRawObjects(IEnumerable<string> encoded)
        {
            StringBuilder builder = new StringBuilder("[");
            bool first = true;
            foreach (string value in encoded)
            {
                if (!first)
                {
                    builder.Append(',');
                }

                first = false;
                builder.Append(value);
            }

            return builder.Append(']').ToString();
        }
    }
}
