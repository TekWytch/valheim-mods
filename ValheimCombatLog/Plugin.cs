using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ValheimCombatLog
{
    /// <summary>
    /// Labels multi-strike animations and multitarget swings by their timing, because nothing else
    /// can tell them apart.
    ///
    /// WHY THIS EXISTS - a Fuling Berserker's rage attack is THREE ground slams in one animation:
    /// "Slams their club into the ground 3 times... stepping forward with each swing (130 Blunt, 100
    /// Chop and 40 Pickaxe damage each). They can do this every 20 seconds", and it can kill three
    /// 240 HP wolves in a single rage. It is the most likely way a wolf pack wipes, and until now it
    /// was invisible: the three slams arrive as three ordinary-looking `hit` records and nothing
    /// distinguished them from three separate swings.
    ///
    /// The obvious discriminator does not work. The wiki lists the rage and the regular swing with
    /// the SAME damage composition (130/100/40), and the game strips the Tier 2 Chop and Pickaxe on a
    /// character target anyway - every Berserker blow in the archive is blunt-only with kind_count=1,
    /// e.g. 233.458 = 130 x2 stars x0.898. Damage kinds therefore cannot separate rage from swing.
    ///
    /// Timing can, and it separates both multi-strike cases from each other too:
    ///   * rage, 3 slams in one animation ........... ~0.3 s apart, sequential
    ///   * multitarget, one swing catching N victims   ~0 s apart, i.e. same frame
    ///   * ordinary cadence ......................... 2 s apart (Berserker) or 5 s (wolf)
    ///
    /// A prefix can only know the past, so the burst LENGTH is deliberately not guessed here: the
    /// index plus the gaps let a reader reconstruct it afterwards without the record claiming to know
    /// more than it measured.
    /// </summary>
    internal static class BurstTracker
    {
        /// <summary>A gap at or below this counts as the same animation rather than a new swing.
        ///
        /// PROVISIONAL - re-derive once a real multi-slam rage is captured. The 15:35 run put a
        /// 2-star Berserker against two wolves and showed only ONE rage strike (t=117.897,
        /// GoblinBrute_RageAttack), so the ~0.3 s intra-rage spacing is still quoted from the wiki
        /// and has not been measured here. What WAS measured is the wolf's cadence: blows 1.158 s,
        /// 1.426 s and 1.427 s apart, alternating high (129-137) and low (62-67) damage. The
        /// previous value of 1.25 s therefore mislabelled that 1.158 s gap as "same animation",
        /// reporting burst_index=1 on a wolf's ordinary second swing. Tightened to sit clearly
        /// below the fastest measured real cadence (1.158 s) while still grouping same-frame
        /// multitarget hits (gap at or near 0) - which is the distinction this field exists for.
        ///
        /// `gap_since_same_attacker` is the exact measurement; this window only decides how to
        /// label it, so a wrong window costs a label, never a number.</summary>
        private const double Window = 0.75d;

        /// <summary>Bound on tracked attackers. A raid can spawn dozens of creatures and the map
        /// has hundreds; without a cap this dictionary is a slow leak across a long session.</summary>
        private const int MaxTracked = 512;

        private sealed class Entry
        {
            public double Last = -1d;
            public int Index;
        }

        private static readonly Dictionary<string, Entry> ByAttacker =
            new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>
        /// Records this blow and returns its position in the attacker's current burst.
        /// <paramref name="gap"/> is the seconds since that attacker's previous blow, or -1 when it
        /// has no previous blow on record.
        /// </summary>
        public static int Note(string attackerZdo, double now, out double gap)
        {
            gap = -1d;

            if (string.IsNullOrEmpty(attackerZdo))
            {
                return 0;
            }

            if (ByAttacker.Count > MaxTracked)
            {
                ByAttacker.Clear();
            }

            Entry entry;
            if (!ByAttacker.TryGetValue(attackerZdo, out entry))
            {
                entry = new Entry();
                ByAttacker[attackerZdo] = entry;
            }

            if (entry.Last >= 0d)
            {
                gap = now - entry.Last;
                if (gap <= Window)
                {
                    entry.Index++;
                }
                else
                {
                    entry.Index = 0;
                }
            }

            entry.Last = now;
            return entry.Index;
        }
    }

    [BepInPlugin(Guid, "Valheim Combat Log", BuildStamp)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "sophia.valheim.combatlog";

        internal static ManualLogSource Log;
        internal static Recorder Output;

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> RecordTaken;
        internal static ConfigEntry<bool> RecordHealing;
        internal static ConfigEntry<bool> RecordSetHealth;
        internal static ConfigEntry<bool> RecordBlocks;
        internal static ConfigEntry<bool> RecordEnvironment;
        internal static ConfigEntry<bool> IncludeToolDamage;
        internal static ConfigEntry<int> MaxFileMb;
        internal static ConfigEntry<string> Mark;
        internal static ConfigEntry<string> SummarySkill;
        internal static ConfigEntry<bool> RecordPetSnapshots;
        internal static ConfigEntry<int> PetSnapshotSeconds;

        internal static long MaxFileBytes = 128L * 1024L * 1024L;

        /// <summary>The label stamped on every record; see <see cref="Mark"/>.</summary>
        internal static ConfigEntry<string> MarkConfig;

        /// <summary>
        /// A file the mark is read from, so a run can be labelled from outside the game.
        ///
        /// The config-entry mark is the intended path and it has never once been used: every record
        /// across three sessions reads an empty mark, because setting it needs a deliberate trip
        /// into ConfigurationManager in the middle of a play session. A file removes the human step
        /// entirely - the harness writes one line over SSH and the very next record carries it.
        /// </summary>
        internal static ConfigEntry<string> MarkFileConfig;

        private static string _fileMark = "";
        private static double _fileMarkCheckedAt = -1000d;

        /// the file.</summary>
        internal static readonly Counters Stats = new Counters();

        private double _lastWarning;

        /// <summary>
        /// When the pet census last ran. Static because the mark refresh is static and a mark CHANGE
        /// now forces a census; the two must share one clock or the forced sample would not reset the
        /// regular cadence and the census would double-fire on the following tick.
        /// </summary>
        private static double _lastPetSnapshot;

        private double _lastStats;

        public void Awake()
        {
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true,
                "Record combat events to disk.");
            RecordTaken = Config.Bind("General", "RecordDamageTaken", true,
                "Also record damage you take, and deaths of players.");
            RecordHealing = Config.Bind("General", "RecordHealing", true,
                "Record healing received (food, mead, regeneration).");
            RecordSetHealth = Config.Bind("General", "RecordSetHealth", true,
                "Record every Character.SetHealth call: the absolute health write that bypasses both "
                + "ApplyDamage and Heal. This is the only record that can prove health moved without "
                + "a blow behind it; if it is ever noisy, set it false and the rest of the log is "
                + "unchanged.");
            RecordBlocks = Config.Bind("General", "RecordBlocks", true,
                "Record successful blocks.");
            RecordEnvironment = Config.Bind("General", "RecordEnvironment", false,
                "Record environmental damage (falls, drowning, smoke). Off by default: it is noisy.");
            IncludeToolDamage = Config.Bind("General", "IncludeToolDamage", false,
                "Record damage to trees, rock and buildings. Off by default.");
            MaxFileMb = Config.Bind("General", "MaxFileMb", 128,
                "Start a new file once the current file passes this size, in megabytes.");
            Mark = Config.Bind("General", "Mark", "",
                "A label stamped on every record. Set it before a fight you want to find later.");
            MarkFileConfig = Config.Bind("General", "MarkFile", "mark.txt",
                "A file under the game's CombatLog folder whose first line, if present, overrides "
                + "Mark. Lets the run be labelled from outside the game, with no ConfigurationManager "
                + "trip mid-session.");
            SummarySkill = Config.Bind("General", "SummarySkill", "Swords",
                "The skill whose level is tracked in the periodic summary line.");

            RecordPetSnapshots = Config.Bind("Pets", "RecordPetSnapshots", true,
                "Write a periodic health/hunger line for every tamed creature nearby. This is what "
                + "makes a pet fight readable as a timeline instead of a gap between hits.");
            PetSnapshotSeconds = Config.Bind("Pets", "PetSnapshotSeconds", 30,
                "How often to write the pet snapshot, in seconds.");

            Output = new Recorder();

            // PatchAll takes a single type and recurses into nested types from there. Called once
            // per patch class so that a failure to apply one set is reported for that set alone,
            // instead of one throw silently disabling every patch that came after it.
            Harmony harmony = new Harmony(Guid);
            Apply(harmony, "damage/death", typeof(Patches.Character_ApplyDamage));
            Apply(harmony, "rpc-damage", typeof(Patches.Character_RPC_Damage));
            Apply(harmony, "death", typeof(Patches.Character_OnDeath));
            // The melee cleave capture. MUST be registered here: PatchAll only recurses from the
            // root types passed to it, so a patch class left off this list is never bound - and a
            // postfix that never binds is completely silent. That is exactly what happened in
            // 0.9.0: swing_targets read -1 (unobserved) on every hit in the 15:35 run, because
            // this line was missing while the patch class itself was already written.
            Apply(harmony, "cleave", typeof(Patches.Attack_AddHitPoint));
            Apply(harmony, "block", typeof(Patches.Humanoid_BlockAttack));
            Apply(harmony, "heal", typeof(HealPatches.Character_Heal));
            Apply(harmony, "sethealth", typeof(HealPatches.Character_SetHealth));

            ReportBoundPatches(harmony);

            Logger.LogInfo("Valheim Combat Log " + BuildStamp + " loaded.");
            Logger.LogInfo("Output: " + Recorder.BuildPath(DateTime.Now, "world"));
        }

        /// <summary>
        /// Applies one patch class and says so in the log. A Harmony patch that fails to apply is
        /// otherwise completely silent: the plugin loads, the game runs, and the records are simply
        /// never produced.
        /// </summary>
        private static void Apply(Harmony harmony, string label, Type patchClass)
        {
            try
            {
                harmony.PatchAll(patchClass);
                RegisteredPatchClasses.Add(patchClass);
                Log.LogInfo("combat log: patch [" + label + "] applied");
            }
            catch (Exception exception)
            {
                Log.LogError("combat log: patch [" + label + "] FAILED to apply: " + exception);
            }
        }

        /// <summary>
        /// Reports, at startup, exactly which of this plugin's patches Harmony actually bound.
        ///
        /// WHY THIS EXISTS - a patch postfix that fails to bind is completely silent. The plugin
        /// loads, every log line says "applied", the game runs normally, and the only symptom is a
        /// field that reads "unobserved" forever. That is not hypothetical: 0.9.0 shipped a working
        /// `Attack_AddHitPoint` postfix that was never registered with PatchAll, and the result was
        /// `swing_targets = -1` on all 14 hits of a live 2-wolf-vs-Berserker run - a whole test
        /// wasted, with nothing in any log to point at the cause.
        ///
        /// This counts the patched methods whose owner is this assembly and logs the total, so a
        /// mismatch between declared and bound patches is visible on the first line of the log
        /// instead of being inferred from missing data hours later.
        /// </summary>
        private static void ReportBoundPatches(Harmony harmony)
        {
            try
            {
                MethodBase[] patched = harmony.GetPatchedMethods().ToArray();
                Log.LogInfo("combat log: " + patched.Length + " game methods patched:");

                foreach (MethodBase method in patched)
                {
                    // Fully qualified: this assembly has its own `Patches` class, so a bare
                    // `Patches` here would bind to ours, not Harmony's.
                    HarmonyLib.Patches patchInfo = Harmony.GetPatchInfo(method);
                    int owners = patchInfo == null ? 0 : patchInfo.Owners.Count;
                    Log.LogInfo("  - " + method.DeclaringType.Name + "." + method.Name
                                + " (owners=" + owners + ")");
                }

                // The check that would have caught 0.9.0 on line one. Enumerating what DID bind
                // still leaves you comparing two lists by eye; this decides it. A patch class can
                // be handed to PatchAll, bind nothing at all (every target already patched, or
                // every annotation wrong), and report success - so verify each registered class
                // actually owns at least one live patch.
                int verified = 0, empty = 0;
                foreach (Type patchClass in RegisteredPatchClasses)
                {
                    int owned = patched.Count(m =>
                    {
                        HarmonyLib.Patches info = Harmony.GetPatchInfo(m);
                        return info != null && info.Owners.Contains(harmony.Id)
                               && PatchClassOwns(patchClass, info);
                    });

                    if (owned > 0) verified++;
                    else
                    {
                        empty++;
                        Log.LogError("combat log: patch class " + patchClass.Name + " is REGISTERED "
                                     + "but bound NOTHING - its fields will record as unobserved, "
                                     + "exactly as 0.9.0's cleave patch did.");
                    }
                }

                Log.LogInfo("combat log: " + verified + "/" + RegisteredPatchClasses.Count
                            + " registered patch classes bound at least one method"
                            + (empty > 0 ? " (" + empty + " EMPTY - see errors above)" : ""));
            }
            catch (Exception exception)
            {
                Log.LogWarning("combat log: could not enumerate patched methods: " + exception.Message);
            }
        }

        /// <summary>
        /// True when any patch in <paramref name="info"/> came from <paramref name="patchClass"/>.
        /// Harmony stores patches as MethodInfo, so a class owns a method when the method's
        /// declaring type is that class (patches are static methods on the patch class itself).
        /// </summary>
        private static bool PatchClassOwns(Type patchClass, HarmonyLib.Patches info)
        {
            foreach (Patch patch in info.Postfixes) if (patch.PatchMethod.DeclaringType == patchClass) return true;
            foreach (Patch patch in info.Prefixes) if (patch.PatchMethod.DeclaringType == patchClass) return true;
            foreach (Patch patch in info.Transpilers) if (patch.PatchMethod.DeclaringType == patchClass) return true;
            foreach (Patch patch in info.Finalizers) if (patch.PatchMethod.DeclaringType == patchClass) return true;
            return false;
        }

        /// <summary>Patch classes successfully handed to PatchAll, for the startup binding audit.</summary>
        private static readonly List<Type> RegisteredPatchClasses = new List<Type>();

        internal const string BuildStamp = "0.9.1";

        public void Update()
        {
            double now = Time.realtimeSinceStartup;

            if (Output != null)
            {
                Output.Tick(now);
            }

            MaxFileBytes = Math.Max(1, MaxFileMb.Value) * 1024L * 1024L;

            // The mark file is re-read on a timer rather than per record: it is a small file read
            // and the damage path must not touch the disk. Once a second is indistinguishable from
            // instant when the label is set before spawning anything.
            if (now - _fileMarkCheckedAt >= 1d)
            {
                _fileMarkCheckedAt = now;
                RefreshFileMark();
            }

            // A write failure would otherwise be invisible: the game keeps running and the log
            // quietly stays empty.
            if (now - _lastWarning >= 60d)
            {
                _lastWarning = now;
                if (Output != null)
                {
                    if (Output.LastError.Length > 0)
                    {
                        Log.LogWarning("combat log: " + Output.LastError);
                    }

                    // The proof-of-life line. Without it a silent patch failure is indistinguishable
                    // from a quiet session, and both are indistinguishable from a broken plugin.
                    if (Output.Written > 0)
                    {
                        Log.LogInfo("combat log: " + Output.Written + " records -> "
                            + Output.Path + " | " + Stats);
                    }
                }

                // The pet snapshot rides the same 30-second heartbeat as the proof-of-life line.
                // It is emitted from here rather than its own timer so a fight that ends still gets
                // one final reading, and so nothing runs between records.
                if (RecordPetSnapshots != null && RecordPetSnapshots.Value)
                {
                    int interval = PetSnapshotSeconds != null ? Math.Max(1, PetSnapshotSeconds.Value) : 30;
                    if (now - _lastPetSnapshot >= interval)
                    {
                        _lastPetSnapshot = now;
                        Events.PetSnapshot();
                    }
                }
            }
        }

        public void OnDestroy()
        {
            if (Output != null)
            {
                Output.Close();
            }
        }

        /// <summary>
        /// The label to stamp on records: the mark file wins when it holds a line, so an external
        /// harness can name a run without touching the game. Falls back to the config entry, and
        /// to empty when neither is set.
        /// </summary>
        internal static string EffectiveMark
        {
            get
            {
                if (!string.IsNullOrEmpty(_fileMark))
                {
                    return _fileMark;
                }

                return Mark != null ? Mark.Value : "";
            }
        }

        /// <summary>
        /// Re-reads the mark file. Any failure (missing file, unreadable, empty) simply leaves the
        /// previous mark in place: a run must never lose its label because of a transient read.
        /// </summary>
        private static void RefreshFileMark()
        {
            try
            {
                string name = MarkFileConfig != null ? MarkFileConfig.Value : "";
                if (string.IsNullOrEmpty(name))
                {
                    _fileMark = "";
                    return;
                }

                string root = System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "CombatLog");
                string path = System.IO.Path.IsPathRooted(name)
                    ? name
                    : System.IO.Path.Combine(root, name);

                if (!System.IO.File.Exists(path))
                {
                    _fileMark = "";
                    return;
                }

                string[] lines = System.IO.File.ReadAllLines(path);
                foreach (string line in lines)
                {
                    string trimmed = line != null ? line.Trim() : "";
                    if (trimmed.Length > 0)
                    {
                        // A CHANGED mark means a new run is starting, so the roster is sampled right
                        // now rather than on the next heartbeat tick. The census cadence is 30-60 s
                        // against fights that can end in 4 s, so a run could previously begin and
                        // finish before any census saw the arena -- leaving the one measurement that
                        // says "who was actually here" absent for exactly the short fights that need
                        // it most.
                        //
                        // The harness writes this file in preflight, so the sample lands before the
                        // first blow by construction, with no operator step to forget.
                        if (trimmed != _fileMark)
                        {
                            _fileMark = trimmed;
                            // The same "definitely due" sentinel the mark poll uses. 0d would not
                            // fire a census on a game session younger than one interval.
                            _lastPetSnapshot = -1000d;

                            try
                            {
                                Events.PetSnapshot();
                            }
                            catch (Exception)
                            {
                                // A census is a convenience; never let it break the mark refresh.
                            }
                        }
                        else
                        {
                            _fileMark = trimmed;
                        }

                        return;
                    }
                }

                _fileMark = "";
            }
            catch (Exception)
            {
                // Deliberately quiet: the mark is a convenience, and a game that spams warnings
                // because a label file is locked would be worse than an unlabelled run.
            }
        }
    }

    /// <summary>Live counts, kept so a field test can be confirmed at a glance.</summary>
    internal sealed class Counters
    {
        public int Applied;
        public int SkippedTool;
        public int SkippedEnvironment;
        public int SkippedZero;
        public int Deaths;
        public int Blocks;
        public int Heals;
        public int OverTimeCredits;
        public int SetHealthWrites;

        public override string ToString()
        {
            return "recorded=" + Applied
                + " deaths=" + Deaths
                + " blocks=" + Blocks
                + " heals=" + Heals
                + " sethealth=" + SetHealthWrites
                + " | skipped: tool=" + SkippedTool
                + " environment=" + SkippedEnvironment
                + " zero=" + SkippedZero;
        }
    }

    /// <summary>
    /// The patches. A patch that throws must never take the game down with it: the first failure
    /// of each patch is logged and the rest are swallowed.
    /// </summary>
    internal static class Patches
    {
        internal static readonly HashSet<string> Reported = new HashSet<string>();

        internal static void Guard(string name, Action body)
        {
            if (!Plugin.Enabled.Value)
            {
                return;
            }

            try
            {
                body();
            }
            catch (Exception exception)
            {
                if (Reported.Add(name))
                {
                    Plugin.Log.LogError(name + " failed; those records will be missing: " + exception);
                }
            }
        }

        /// <summary>
        /// The damage a target actually took.
        ///
        /// Two halves on purpose. The prefix captures the hit before mitigation - the raw damage,
        /// the kind split, the multipliers, who swung - because ApplyDamage rewrites the HitData in
        /// place, destroying those figures. The postfix then reads the resulting health to get what
        /// the target really lost. Without the prefix there is no way to tell a resisted blow from
        /// a weak one: both look identical afterwards.
        ///
        /// Schema v4 moved the CHAIN capture up into the prefix for the same reason, and it is the
        /// only place it can work. v3 read it in the postfix, by which point the game has resolved
        /// and consumed the swing: HaveQueuedChain() and CharacterAnimEvent.m_chain are cleared and
        /// Attack.s_hitSet, if it is populated by the physics sweep at all, is populated late. All
        /// 8 blows of the first rung-4 run therefore logged sentinels - including the one x2 that
        /// was there to be labelled - which said nothing about the mechanic and everything about
        /// where the read happened.
        ///
        /// The postfix keeps a fallback read, but LABELS it: anything it produces is tagged
        /// "postfix_late" and must be read as the same sentinel the v3 fields were. It is kept
        /// rather than removed so that a non-Humanoid attacker (a projectile, a trap) still gets a
        /// row saying the state was unavailable, instead of a missing field that reads as zero.
        ///
        /// The game only runs this on the client that owns the target, so each blow is recorded
        /// exactly once, by the machine that really applied it.
        /// </summary>
        [HarmonyPatch(typeof(Character), "ApplyDamage")]
        internal static class Character_ApplyDamage
        {
            private static void Prefix(Character __instance, HitData hit, out HitReader __state)
            {
                __state = null;

                if (!Plugin.Enabled.Value || __instance == null || hit == null)
                {
                    return;
                }

                try
                {
                    // Mirrors the guard at the top of ApplyDamage. The game drops the whole call for
                    // a target in one of these states, so recording it would count damage the target
                    // never took.
                    if (__instance.IsDead() || __instance.IsTeleporting()
                        || __instance.InCutscene() || __instance.IsDebugFlying()
                        || CinematicsManager.IsPlaying())
                    {
                        return;
                    }

                    HitReader reader = new HitReader();
                    if (reader.Read(hit))
                    {
                        // The honest pre-blow health. Measured here, while the swing is live and the
                        // target still has the health this blow is about to remove. The postfix
                        // cannot reconstruct it -- see HitReader.HealthBefore.
                        try
                        {
                            float before = __instance.GetHealth();
                            if (before >= 0f)
                            {
                                reader.HealthBefore = before;
                                reader.HasHealthBefore = true;
                            }
                        }
                        catch (Exception)
                        {
                            // Leave it unmeasured; the writer falls back and says so.
                        }

                        // Burst timing. The Berserker's rage is 3 slams in one animation; they arrive
                        // as 3 separate ApplyDamage calls and are only distinguishable by how close
                        // together they land (see BurstTracker). Recorded for every attacker, not just
                        // the known rage user, because a pack run cares about the wolf side too: a
                        // multitarget swing that clipper N wolves lands its N hits in the SAME frame,
                        // which is a gap at or near 0 - a different signature from the rage's ~0.3 s.
                        //
                        // Note this measures the gap between BLOWS, so it cannot see damage the attacker
                        // deals with no blow behind it. The Berserker's rage is 3 ApplyDamage calls and
                        // is therefore in scope; anything driven by periodic effect ticks is not, and
                        // the writer does not claim otherwise.
                        try
                        {
                            double gap;
                            int burstIndex = BurstTracker.Note(
                                HitReader.DescribeZdo(hit.m_attacker), Time.realtimeSinceStartup, out gap);
                            reader.BurstIndex = burstIndex;
                            reader.GapSinceSameAttacker = (float)gap;
                        }
                        catch (Exception)
                        {
                            // Leave the burst fields at their defaults; timing is a label, not a fact
                            // the record depends on.
                        }

                        // THE v4 FIX. The swing is still live here, so this is the only read that
                        // can see what the game is about to do with it.
                        try
                        {
                            Character attacker = hit.GetAttacker();
                            ChainState chain;
                            if (ChainReader.TryRead(attacker, __instance, out chain))
                            {
                                chain.Source = "prefix";
                                reader.Chain = chain;
                            }
                        }
                        catch (Exception)
                        {
                            // Attacker unresolvable (a projectile in flight, an owner who left).
                            // Leave Chain null; the postfix labels what it can.
                        }

                        __state = reader;
                    }
                }
                catch (Exception exception)
                {
                    if (Reported.Add("ApplyDamage.prefix"))
                    {
                        Plugin.Log.LogError("ApplyDamage prefix failed: " + exception);
                    }

                    __state = null;
                }
            }

            private static void Postfix(Character __instance, HitData hit, HitReader __state)
            {
                Guard("Character.ApplyDamage", delegate
                {
                    if (__state == null || __instance == null || hit == null)
                    {
                        return;
                    }

                    // Fallback only. If the prefix got a live read, keep it -- re-reading here would
                    // overwrite the one honest reading with a sentinel and look like a regression.
                    if (__state.Chain == null)
                    {
                        try
                        {
                            ChainState late;
                            if (ChainReader.TryRead(hit.GetAttacker(), __instance, out late))
                            {
                                late.Source = "postfix_late";
                                __state.Chain = late;
                            }
                        }
                        catch (Exception)
                        {
                            // Still nothing to say about the attacker. The writer reports the
                            // sentinel, which is the correct answer.
                        }
                    }

                    float after = Events.SafeHealth(__instance);
                    __state.ReadApplied(hit);
                    Events.OnApplied(__instance, hit, __state, after);
                });
            }
        }

        /// <summary>
        /// A blow arriving at the target's owner, read only for who set the target alight. Fire,
        /// poison and spirit are stripped out of the blow and tick afterwards with no attacker
        /// attached, so the attribution has to be taken here or it is lost.
        /// </summary>
        [HarmonyPatch(typeof(Character), "RPC_Damage")]
        internal static class Character_RPC_Damage
        {
            private static void Prefix(HitData hit, out string __state)
            {
                __state = "";
                if (hit == null)
                {
                    return;
                }

                try
                {
                    if (hit.m_damage.m_fire > 0f || hit.m_damage.m_poison > 0f
                        || hit.m_damage.m_spirit > 0f)
                    {
                        __state = HitReader.DescribeZdo(hit.m_attacker);
                    }
                }
                catch (Exception)
                {
                    __state = "";
                }
            }

            private static void Postfix(Character __instance, string __state)
            {
                Guard("Character.RPC_Damage", delegate
                {
                    if (__instance != null && __state != null && __state.Length > 0)
                    {
                        Events.NoteOverTime(__state, __instance);
                        Plugin.Stats.OverTimeCredits++;
                    }
                });
            }
        }

        /// <summary>
        /// Deaths, so a kill can be tied to the damage that caused it. This is what turns a stream
        /// of hits into "how long did that fight take, and what ended it".
        /// </summary>
        [HarmonyPatch(typeof(Character), "OnDeath")]
        internal static class Character_OnDeath
        {
            private static void Postfix(Character __instance)
            {
                Guard("Character.OnDeath", delegate
                {
                    if (__instance != null)
                    {
                        Events.OnDeath(__instance);
                        Plugin.Stats.Deaths++;
                    }
                });
            }
        }

        /// <summary>
        /// Melee cleave capture. The game builds its list of swing targets in a local inside
        /// DoMeleeAttack and counts it for the multitarget penalty; this postfix is the only place
        /// that local is reachable. See CleaveTracker for why s_hitSet cannot serve.
        ///
        /// PatchVerify confirms this binds against the shipped method; if the game ever renames it
        /// the patch silently stops contributing and `swing_targets` reads unobserved (-1), which is
        /// a visible absence rather than a wrong number.
        /// </summary>
        [HarmonyPatch(typeof(Attack), "AddHitPoint")]
        internal static class Attack_AddHitPoint
        {
            private static void Postfix(Attack __instance, List<Attack.HitPoint> list)
            {
                Guard("Attack.AddHitPoint", delegate
                {
                    CleaveTracker.Note(__instance, list);
                });
            }
        }

        /// <summary>
        /// Blocks: the defensive half of a fight, and the only way to tell a hit that was turned
        /// aside from one that was simply survived. BlockAttack takes the attacker as its second
        /// argument, which is used only when the hit itself carries no attacker.
        /// </summary>
        [HarmonyPatch(typeof(Humanoid), "BlockAttack")]
        internal static class Humanoid_BlockAttack
        {
            private static void Postfix(Humanoid __instance, HitData hit, Character attacker, bool __result)
            {
                Guard("Humanoid.BlockAttack", delegate
                {
                    if (__result && Plugin.RecordBlocks.Value && __instance != null && hit != null)
                    {
                        Events.OnBlock(__instance, hit, attacker);
                        Plugin.Stats.Blocks++;
                    }
                });
            }
        }
    }

    /// <summary>The healing side: how a player or a fed wolf recovers between fights.</summary>
    internal static class HealPatches
    {
        [HarmonyPatch(typeof(Character), "Heal")]
        internal static class Character_Heal
        {
            /// <summary>The parameter is named hp in the game's method; Harmony injects by name, so
            /// it must be spelled the same here or it never binds.</summary>
            private static void Postfix(Character __instance, float hp, bool showText)
            {
                Patches.Guard("Character.Heal", delegate
                {
                    if (__instance != null && Plugin.RecordHealing.Value)
                    {
                        Events.OnHeal(__instance, hp);
                        Plugin.Stats.Heals++;
                    }
                });
            }
        }

        /// <summary>
        /// The absolute setter, patched because it is the one write to health that ApplyDamage
        /// cannot see.
        ///
        /// This closes a real blind spot rather than adding more of the same. Every other health
        /// movement in the game goes through ApplyDamage (loss) or Heal (gain), both already
        /// hooked. SetHealth is the unconditional "make health exactly this" call, and a ZDO
        /// health sync, a respawn, a console command or a mod writing the value directly all land
        /// here with no hit behind them. If health ever moves without a corresponding blow, the
        /// proof is in this record and nowhere else.
        ///
        /// Read as a before/after pair: the prefix captures the value on the way in, the postfix
        /// what the character actually holds afterwards. The two disagreeing is itself a signal.
        ///
        /// Deliberately not filtered to tames: the open question this answers is about hostile
        /// targets, and the whole point is to catch writes the damage path does not explain.
        /// </summary>
        [HarmonyPatch(typeof(Character), "SetHealth")]
        internal static class Character_SetHealth
        {
            private static void Prefix(Character __instance, out float __state)
            {
                __state = -1f;
                try
                {
                    if (__instance != null)
                    {
                        __state = __instance.GetHealth();
                    }
                }
                catch (Exception)
                {
                    __state = -1f;
                }
            }

            private static void Postfix(Character __instance, float health, float __state)
            {
                Patches.Guard("Character.SetHealth", delegate
                {
                    if (__instance == null || !Plugin.RecordSetHealth.Value)
                    {
                        return;
                    }

                    Events.OnSetHealth(__instance, health, __state);
                    Plugin.Stats.SetHealthWrites++;
                });
            }
        }
    }

    /// <summary>
    /// Builds and enqueues the records. Kept apart from the patches so the shape of a record is
    /// readable in one place.
    /// </summary>
    internal static class Events
    {
        /// <summary>Damage kinds last seen ticking on a target, keyed by ZDOID, so a tick with no
        /// attacker on it can still be credited to whoever lit the target.</summary>
        private static readonly Dictionary<string, string> OverTime = new Dictionary<string, string>();

        private static double Now
        {
            get { return Time.realtimeSinceStartup; }
        }

        private static string Key(Character character)
        {
            return HitReader.DescribeZdo(character.GetZDOID());
        }

        public static void OnApplied(Character target, HitData hit, HitReader reader, float healthAfter)
        {
            float dealt = healthAfter >= 0f ? healthAfter : SafeHealth(target);
            float raw = reader.RawTotal;

            // What the target actually lost, which is the honest figure for "how hard did that
            // land". Damage the game itself rounded away is not counted.
            float actual = raw;

            if (healthAfter < 0f)
            {
                // Health could not be read; fall back to the mitigated reading of the hit.
                float mitigated = reader.ReadMitigated(hit);
                if (mitigated >= 0f)
                {
                    actual = mitigated;
                }
            }

            // Measured, not derived. `healthBefore` is only recomputed as `dealt + actual` when the
            // prefix could not read the target's health; `health_before_measured` on the record says
            // which of the two a reader is looking at, so the fallback can never be silently trusted
            // again.
            float healthBefore = reader.HasHealthBefore ? reader.HealthBefore : dealt + actual;

            if (actual <= 0.1f)
            {
                Plugin.Stats.SkippedZero++;
                return;
            }

            bool toolDamage = reader.KindCount > 0 && AllToolDamage(reader);
            if (toolDamage && !Plugin.IncludeToolDamage.Value)
            {
                Plugin.Stats.SkippedTool++;
                return;
            }

            if (!toolDamage && reader.KindCount == 0 && !Plugin.RecordEnvironment.Value)
            {
                Plugin.Stats.SkippedEnvironment++;
                return;
            }

            Character attacker = null;
            try
            {
                attacker = hit != null ? hit.GetAttacker() : null;
            }
            catch (Exception)
            {
                attacker = null;
            }

            // Schema v4: the chain state rides on the reader, captured in the prefix while the swing
            // was still live. Do NOT re-read it here -- at this point in the pipeline the game has
            // consumed the swing and every field would come back a sentinel, which is precisely the
            // false negative schema v3 shipped. A null Chain means the prefix could not resolve an
            // attacker, and the writer reports that as an unknown rather than as a zero.
            ChainState chain = reader.Chain ?? new ChainState();

            WriteHit(target, hit, reader, attacker, toolDamage, actual, healthBefore, healthAfter, chain);
            Plugin.Stats.Applied++;
        }

        /// <summary>
        /// The target's own resistance verdict for every damage kind, straight from the live
        /// character. This exists because "the control target is physically neutral" was an
        /// assumption taken from a wiki table: with this field the run states which kinds the
        /// target is weak, resistant or immune to, measured rather than assumed.
        /// </summary>
        private static string TargetResistances(Character target)
        {
            List<KeyValuePair<string, string>> pairs =
                new List<KeyValuePair<string, string>>(Schema.SlotNames.Length);

            if (target == null)
            {
                return JsonObject.EncodeStringMap(pairs);
            }

            try
            {
                for (int i = 0; i < Schema.SlotNames.Length; i++)
                {
                    // Skip the composite slots: Damage.Physical/Elemental are groupings, not kinds,
                    // and asking for them returns a modifier that would read as a real entry.
                    if (i == (int)DamageSlot.Untyped)
                    {
                        continue;
                    }

                    HitData.DamageType type = Schema.SlotDamageType(i);
                    if ((int)type < 0)
                    {
                        continue;
                    }

                    HitData.DamageModifier modifier = target.m_damageModifiers.GetModifier(type);
                    pairs.Add(new KeyValuePair<string, string>(
                        Schema.SlotNames[i], HitReader.DescribeModifier(modifier)));
                }
            }
            catch (Exception exception)
            {
                if (Patches.Reported.Add("target_resist"))
                {
                    Plugin.Log.LogWarning("combat log: could not read target resistances: " + exception);
                }
            }

            return JsonObject.EncodeStringMap(pairs);
        }

        /// <summary>
        /// The weak spots the target prefab defines, as collider names. Recorded once per blow
        /// alongside the index so that a strike on index 0 is readable as "the head" rather than
        /// as an opaque integer - and so the x2 mechanism becomes namable instead of inferred.
        /// </summary>
        private static string TargetWeakSpots(Character target)
        {
            List<string> names = new List<string>();

            if (target == null)
            {
                return JsonObject.EncodeStrings(names);
            }

            try
            {
                WeakSpot[] spots = target.m_weakSpots;
                if (spots != null)
                {
                    for (int i = 0; i < spots.Length; i++)
                    {
                        WeakSpot spot = spots[i];
                        string collider = spot != null
                            ? HitReader.DescribeCollider(spot.m_collider)
                            : "";
                        names.Add(collider.Length > 0
                            ? collider
                            : "index" + i.ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
            catch (Exception exception)
            {
                if (Patches.Reported.Add("target_weak_spots"))
                {
                    Plugin.Log.LogWarning("combat log: could not read target weak spots: " + exception);
                }
            }

            return JsonObject.EncodeStrings(names);
        }

        /// <summary>Every kind on the hit was chop or pickaxe: a tree or an ore node was struck.</summary>
        private static bool AllToolDamage(HitReader reader)
        {
            for (int i = 0; i < reader.ByKind.Length; i++)
            {
                if (reader.ByKind[i] > 0f && !Schema.IsToolDamage(i))
                {
                    return false;
                }
            }

            return true;
        }

        private static void WriteHit(Character target, HitData hit, HitReader reader,
            Character attacker, bool toolDamage, float actual, float healthBefore, float healthAfter,
            ChainState chain)
        {
            float maxHealth = SafeMaxHealth(target);

            JsonObject json = Common("hit")
                .Str("target", Name(target))
                .Str("target_zdo", Key(target))
                .Str("target_kind", Kind(target))
                .Int("target_level", Level(target))
                .Num("target_health_before", healthBefore)
                .Num("target_health_after", healthAfter)
                .Num("target_health_max", maxHealth)
                // Whether `target_health_before` was MEASURED in the prefix or reconstructed as
                // damage+after. The reconstruction is arithmetically guaranteed to equal the
                // previous blow's `after`, so it is not evidence of anything -- survivability
                // metrics must filter on this flag. See HitReader.HealthBefore.
                .Bool("health_before_measured", reader.HasHealthBefore)
                // The pool the target's species starts with, unmodified by stars or by the
                // players-nearby bonus. Without it `target_health_max` cannot be turned into a
                // star count, and a 2-star Elite reports the same 200 a 0-star does.
                .Num("target_health_base", SafeMaxHealthBase(target))
                .Int("target_stars", Stars(target))
                .Bool("target_died", healthAfter <= 0f)
                .Raw("damage", reader.EncodeByKind())
                .Num("damage_raw", reader.RawTotal)
                .Num("damage_dealt", actual)
                .Num("damage_mitigated", reader.RawTotal - actual)
                .Num("damage_blockable", reader.Blockable)
                .Num("damage_blocked", reader.Blocked)
                .Str("damage_dominant", reader.DominantKind())
                .Int("damage_kinds", reader.KindCount)
                .Bool("damage_over_time", reader.HasOverTime)
                // The same hit re-read after the game applied resistances and armour. raw vs
                // applied, kind by kind, is what makes a resistance visible; the two matching
                // exactly means this target was neutral to that kind.
                .Raw("damage_applied", reader.EncodeMitigatedByKind())
                .Num("damage_applied_total", reader.MitigatedSum())
                // The target's own verdict per kind, taken from the live character rather than a
                // wiki table. Written as a map so a reader can see WHY a blow landed light.
                .Raw("target_resist", TargetResistances(target))
                .Raw("target_weak_spots", TargetWeakSpots(target))
                // Which body part was struck. The only field that can name the mechanism behind a
                // x2 (a Troll's head is a weak spot); -1 means the game did not mark one.
                .Int("weak_spot", reader.WeakSpot)
                .Str("hit_collider", reader.HitColliderName)
                .Str("attacker", attacker != null ? Name(attacker) : "")
                .Str("attacker_zdo", HitReader.DescribeZdo(hit != null ? hit.m_attacker : ZDOID.None))
                .Str("attacker_kind", attacker != null ? Kind(attacker) : "")
                .Str("hit_type", reader.HitType)
                .Str("skill", reader.Skill)
                .Str("skill_level", reader.SkillLevel)
                .Str("status_effect", reader.StatusEffect)
                .Num("stagger_multiplier", reader.StaggerMultiplier)
                .Num("backstab_multiplier", reader.BackstabMultiplier)
                // ---- attacker-side chain context (schema v3). These are the fields that make a
                // x2 self-labelling. Everything below this line is read from the LIVE attacker
                // while the blow is in flight, because the damage pipeline has already flattened
                // the multipliers into `damage_dealt` by the time this hook runs.
                //
                // chain_queued is the per-blow label: the game advances a chain step when it is
                // true. chain_levels / chain_damage_multiplier are the ATTACK ASSET's config and
                // carry -1 when unreadable; they are context, not proof of this blow's step.
                .Bool("chain_queued", chain.HasQueued && chain.Queued)
                .Bool("chain_queued_known", chain.HasQueued)
                .Str("chain_source", chain.Source)
                .Int("chain_levels", chain.ChainLevels)
                .Num("chain_damage_multiplier", chain.LastChainDamageMultiplier)
                .Str("chain_animation", chain.Animation)
                .Str("chain_reset_if_hit", chain.ResetChainIfHit)
                .Bool("anim_chain", chain.HasAnimChain && chain.AnimChain)
                // The attack's shared hit set. hit_set_size is the cleave count for this swing;
                // target_in_hit_set is TRUE when this specific target was already hit by the same
                // swing - a direct observation of the multitarget case that previously had to be
                // inferred by renormalising damage ratios.
                .Int("hit_set_size", chain.HitSetSize)
                // The swing's REAL target count, from the local list DoMeleeAttack builds and the
                // penalty divides by (see CleaveTracker). `hit_set_size` above reads Attack.s_hitSet,
                // which only DoAreaAttack ever writes - which is why it reported 0 on melee cleaves.
                .Int("swing_targets", chain.SwingTargets)
                .Bool("swing_targets_known", chain.HasSwingTargets)
                .Bool("target_in_swing", chain.HasTargetInSwing && chain.TargetInSwing)
                .Bool("target_in_swing_known", chain.HasTargetInSwing)
                .Bool("target_in_hit_set", chain.HasTargetInHitSet && chain.TargetInHitSet)
                .Bool("target_in_hit_set_known", chain.HasTargetInHitSet)
                // Whether this attack is even ALLOWED to multi-hit, and whether a second victim
                // would be reduced. Without m_multiHit a `hit_set_size` of 0 is ambiguous: it looks
                // the same whether the mechanic was absent or merely untaken. These two fields are
                // what turn the multitarget penalty from an inference into a reading.
                .Bool("attack_multi_hit", chain.MultiHit)
                .Bool("attack_multi_hit_known", chain.HasMultiHit)
                .Bool("attack_lower_damage_per_hit", chain.LowerDamagePerHit)
                .Bool("attack_lower_damage_known", chain.HasLowerDamagePerHit)
                // The sweep geometry. A wide arc that caught nothing is a different finding from a
                // narrow stab that could never have caught anything.
                .Num("attack_range", chain.AttackRange)
                .Bool("attack_range_known", chain.HasAttackRange)
                .Num("attack_angle", chain.AttackAngle)
                .Bool("attack_angle_known", chain.HasAttackAngle)
                // THIS blow's chain step, and where the game is about to move it. current == next
                // means the swing is not advancing; a difference means it is. This is the live
                // counter the config fields could never supply.
                .Int("chain_step_current", chain.CurrentChainLevel)
                .Bool("chain_step_current_known", chain.HasCurrentChainLevel)
                .Int("chain_step_next", chain.NextChainLevel)
                .Bool("chain_step_next_known", chain.HasNextChainLevel)
                // Burst timing. The Berserker's rage is 3 slams in one animation and the wiki gives
                // it the same damage composition as a regular swing, so timing is the ONLY thing that
                // separates them. `burst_index` 0/1/2 with sub-second gaps is a rage; a gap at or
                // near 0 is one swing catching several victims in the same frame. Neither is
                // asserted here -- the reader supplies the measurement and the analysis decides.
                .Int("burst_index", reader.BurstIndex)
                .Num("gap_since_same_attacker", reader.GapSinceSameAttacker)
                .Num("push_force", reader.PushForce)
                .Num("item_level", reader.ItemLevel)
                .Num("health_return", reader.HealthReturn)
                .Num("dir_x", reader.Direction.x)
                .Num("dir_y", reader.Direction.y)
                .Num("dir_z", reader.Direction.z)
                .Num("point_x", reader.Point.x)
                .Num("point_y", reader.Point.y)
                .Num("point_z", reader.Point.z)
                .Str("biome", WorldState.Biome());

            // A tamed creature needs to be identifiable by the name its owner gave it, and its
            // hunger state recorded at the moment of the blow: "the wolf out-damaged the lox" is
            // only meaningful if you also know the wolf was fed and the lox was starving.
            if (attacker != null && attacker.IsTamed())
            {
                json.Str("attacker_pet_name", PetName(attacker));
                json.Str("attacker_creature", Creature(attacker));
                json.Int("attacker_hungry", Hungry(attacker));
            }

            // The attacker's level matters for hostile mobs too: "spawn Wolf 1 3" produces a
            // 2-star creature with double health and +50% damage, so a result without the star
            // count on both sides is not reproducible.
            json.Int("attacker_level", Level(attacker));
            // The star count measured from health, not from the level field, which reads a stale
            // value on a tame: `spawn Wolf 1 1` sets the character level while the owner's tamed
            // instance keeps its own, so a one-star wolf can log level 3.
            json.Int("attacker_stars", Stars(attacker));

            // Some creatures roll their arms when they spawn - a Draugr is 75% axe and 25% bow - so
            // two fights against the same species, level and biome can still be two different
            // experiments: 48 Slash + 15 Chop in melee, versus 48 Pierce fired from up to 20 m.
            // Recording it per blow makes a mixed population visible instead of averaging two
            // weapons into one meaningless middle. Empty for tames, which fight unarmed.
            json.Str("attacker_weapon", Weapon(attacker));

            if (target.IsTamed())
            {
                json.Str("target_pet_name", PetName(target));
                json.Str("target_creature", Creature(target));
                json.Int("target_hungry", Hungry(target));
            }

            // Validity flag for a staged duel. "Do nothing and watch" is only a fair test if the
            // spawned enemy is actually fighting the pet: Valheim's AI picks its own target, so a
            // mob that has switched to the watching player (or wandered off) is measuring something
            // else entirely. Recording what the mob is locked onto turns a bad run into a visibly
            // bad run instead of a quietly meaningless number.
            if (target.IsTamed() && attacker != null && !IsPlayerSide(attacker))
            {
                Character mobTarget = AiTarget(attacker);
                json.Bool("mob_targeting_pet", mobTarget == target);
                json.Str("mob_target", mobTarget != null ? Name(mobTarget) : "");
                json.Str("mob_target_kind", mobTarget != null ? Kind(mobTarget) : "");
            }

            // Creature damage and effective health both scale with the number of players within
            // 100 m, and that scaling applies to tamed creatures. A pet tested with company present
            // is not comparable to the same pet tested alone, so the count is recorded rather than
            // assumed to be one.
            if (target.IsTamed() || (attacker != null && attacker.IsTamed()))
            {
                json.Int("players_in_range", PlayersNear(WorldState.Position(target)));
            }

            // Which client simulated each side. A pet fight happens wherever its owner stands, so
            // damage between two other players' pets is only ever visible here as a spectator's
            // approximation. Recording ownership turns "the numbers look low" into "this client
            // wasn't the authority" without a second experiment.
            json.Bool("target_local_owner", Owns(target));
            json.Bool("attacker_local_owner", Owns(attacker));

            if (toolDamage)
            {
                json.Str("channel", "object");
            }
            else if (target.IsPlayer() && IsPlayerSide(attacker))
            {
                // Player-versus-player, or a pet that has turned on its owner: neither side is
                // friendly to itself here.
                json.Str("channel", "mirror");
            }
            else if (target.IsPlayer())
            {
                json.Str("channel", "taken");
            }
            else if (IsPlayerSide(attacker))
            {
                json.Str("channel", target.IsTamed() ? "pet_mirror" : "dealt");
            }
            else if (target.IsTamed())
            {
                json.Str("channel", "pet_taken");
            }
            else if (reader.KindCount == 0)
            {
                json.Str("channel", "environment");
            }
            else
            {
                json.Str("channel", "incoming");
            }

            Emit(json);
        }

        /// <summary>
        /// True for the local player and anything that fights for them (tames, summons).
        ///
        /// The tame check comes first and is the reliable one: <c>monster.GetFollowTarget()</c>
        /// tracks whatever the AI is currently chasing, which for a pet in combat is the enemy -
        /// so a tamed wolf mid-fight would otherwise be read as hostile.
        /// </summary>
        private static bool IsPlayerSide(Character character)
        {
            try
            {
                if (character == null)
                {
                    return false;
                }

                if (character.IsPlayer() || character.IsTamed())
                {
                    return true;
                }

                BaseAI ai = character.GetBaseAI();
                MonsterAI monster = ai as MonsterAI;
                if (monster != null)
                {
                    GameObject follow = monster.GetFollowTarget();
                    if (follow != null && follow.GetComponent<Player>() != null)
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // An unattributable attacker is not player-side.
            }

            return false;
        }

        /// <summary>
        /// Whether a character is fed. A tamed creature regenerates health only while fed, so a
        /// pet's hunger state decides whether "it survived" means the pet held, or the food did.
        /// Returns -1 when there is no Tameable to ask.
        /// </summary>
        private static int Hungry(Character character)
        {
            try
            {
                if (character == null || !character.IsTamed())
                {
                    return -1;
                }

                Tameable tameable = character.GetComponent<Tameable>();
                if (tameable == null)
                {
                    return -1;
                }

                return tameable.IsHungry() ? 1 : 0;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        public static void NoteOverTime(string attackerZdo, Character target)
        {
            if (target == null)
            {
                return;
            }

            OverTime[Key(target)] = attackerZdo;
        }

        public static void OnDeath(Character character)
        {
            if (character == null)
            {
                return;
            }

            JsonObject json = Common("death")
                .Str("target", Name(character))
                .Str("target_zdo", Key(character))
                .Str("target_kind", Kind(character))
                .Int("target_level", Level(character))
                .Num("target_health_max", SafeMaxHealth(character))
                .Num("point_x", WorldState.Position(character).x)
                .Num("point_y", WorldState.Position(character).y)
                .Num("point_z", WorldState.Position(character).z)
                .Str("biome", WorldState.Biome());

            string credit;
            string key = Key(character);
            if (OverTime.TryGetValue(key, out credit))
            {
                json.Str("last_over_time_by", credit);
                OverTime.Remove(key);
            }

            Emit(json);
        }

        public static void OnBlock(Humanoid blocker, HitData hit, Character attacker)
        {
            HitReader reader = new HitReader();
            if (!reader.Read(hit))
            {
                return;
            }

            string attackerZdo = HitReader.DescribeZdo(hit.m_attacker);
            if (attackerZdo.Length == 0 && attacker != null)
            {
                // A block reports its attacker separately from the hit; prefer whichever is known.
                attackerZdo = HitReader.DescribeZdo(attacker.GetZDOID());
            }

            JsonObject json = Common("block")
                .Str("blocker", Name(blocker))
                .Str("blocker_zdo", HitReader.DescribeZdo(blocker.GetZDOID()))
                .Str("attacker", attacker != null ? Name(attacker) : "")
                .Str("attacker_zdo", attackerZdo)
                .Raw("damage", reader.EncodeByKind())
                .Num("damage_raw", reader.RawTotal)
                .Num("damage_blockable", reader.Blockable)
                .Str("damage_dominant", reader.DominantKind())
                .Str("skill", reader.Skill)
                .Num("stagger_multiplier", reader.StaggerMultiplier)
                .Num("push_force", reader.PushForce)
                .Num("point_x", WorldState.Position(blocker).x)
                .Num("point_y", WorldState.Position(blocker).y)
                .Num("point_z", WorldState.Position(blocker).z);

            Emit(json);
        }

        /// <summary>
        /// An absolute health write, caught on the way through the setter.
        ///
        /// This is the record that can prove a health change had no blow behind it. `heal` rows
        /// come from Character.Heal (a deliberate gain) and `hit` rows from ApplyDamage; anything
        /// that moves health by writing the value directly lands here and nowhere else, so a
        /// before/after pair that no other record explains is the signature of a bypassing write.
        ///
        /// `delta` is signed on purpose: a SetHealth that LOWERS health is a damage path the
        /// damage hooks never saw, which matters as much as a raise.
        /// </summary>
        public static void OnSetHealth(Character character, float health, float before)
        {
            if (character == null)
            {
                return;
            }

            float after = SafeHealth(character);
            double delta = before >= 0f ? (double)health - before : 0d;

            JsonObject json = Common("sethealth")
                .Str("target", Name(character))
                .Str("target_zdo", Key(character))
                .Str("target_kind", Kind(character))
                .Int("target_level", Level(character))
                .Num("health_before", before)
                .Num("health_set_to", health)
                .Num("health_after", after)
                .Num("delta", delta)
                .Num("target_health_max", SafeMaxHealth(character))
                .Bool("target_died", after <= 0f)
                .Str("biome", WorldState.Biome());

            if (character.IsTamed())
            {
                json.Str("pet_name", PetName(character));
                json.Int("pet_hungry", Hungry(character));
            }

            // Whether this client simulates the character. A health write on a character this
            // client does not own is a sync arriving from elsewhere, which is a different
            // phenomenon from a local write.
            json.Bool("local_owner", Owns(character));

            Emit(json);
        }

        public static void OnHeal(Character character, float amount)
        {
            if (character == null)
            {
                return;
            }

            JsonObject json = Common("heal")
                .Str("target", Name(character))
                .Str("target_zdo", Key(character))
                .Str("target_kind", Kind(character))
                .Num("amount", amount)
                .Num("target_health_after", SafeHealth(character))
                .Num("target_health_max", SafeMaxHealth(character));

            if (character.IsTamed())
            {
                json.Str("pet_name", PetName(character));
                json.Int("pet_hungry", Hungry(character));
            }

            Emit(json);
        }

        /// <summary>
        /// One line per known tame, every 30 seconds.
        ///
        /// Hits alone cannot answer the pet questions: whether a pet survived, whether it was
        /// regenerating (fed) or bleeding down (hungry), and how long a full-health pack lasts.
        /// A periodic health sample makes that a timeline instead of a gap between events.
        /// </summary>
        public static void PetSnapshot()
        {
            if (Plugin.RecordPetSnapshots == null || !Plugin.RecordPetSnapshots.Value)
            {
                return;
            }

            Character[] all;
            try
            {
                all = UnityEngine.Object.FindObjectsOfType<Character>();
            }
            catch (Exception exception)
            {
                if (!_snapshotReported)
                {
                    _snapshotReported = true;
                    Plugin.Log.LogWarning("pet snapshot unavailable: " + exception.Message);
                }

                return;
            }

            if (all == null)
            {
                return;
            }

            List<string> pets = new List<string>();
            List<string> hungry = new List<string>();

            foreach (Character character in all)
            {
                if (character == null)
                {
                    continue;
                }

                try
                {
                    if (!character.IsTamed())
                    {
                        continue;
                    }

                    string name = PetName(character);
                    float health = SafeHealth(character);
                    float max = SafeMaxHealth(character);

                    JsonObject pet = new JsonObject()
                        .Str("name", name)
                        .Str("zdo", Key(character))
                        .Str("creature", Creature(character))
                        .Num("health", health)
                        .Num("health_max", max)
                        .Num("health_pct", max > 0f ? (health / max) * 100d : 0d)
                        .Int("level", Level(character))
                        .Int("hungry", Hungry(character))
                        .Num("x", WorldState.Position(character).x)
                        .Num("y", WorldState.Position(character).y)
                        .Num("z", WorldState.Position(character).z);

                    pets.Add(pet.ToString());
                    if (Hungry(character) == 1)
                    {
                        hungry.Add(name);
                    }
                }
                catch (Exception)
                {
                    // A character that vanishes mid-scan is not a reason to drop the snapshot.
                }
            }

            if (pets.Count == 0)
            {
                return;
            }

            JsonObject json = Common("pets")
                .Raw("pets", JsonObject.EncodeRawObjects(pets))
                .Int("pet_count", pets.Count)
                .Int("pet_hungry_count", hungry.Count)
                .Int("players_in_range", PlayersNear(WorldState.Position(FindLocalPlayer())))
                .Str("biome", WorldState.Biome());

            Emit(json);
        }

        /// <summary>The local player, for anchoring a world-space measurement. Null when unavailable.</summary>
        private static Player FindLocalPlayer()
        {
            try
            {
                return Player.m_localPlayer;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// How many players are within the 100 m radius that scales creature damage and effective
        /// health. Tamed creatures scale too, so a pet tested with company present is a different
        /// measurement from the same pet tested alone.
        /// </summary>
        private static int PlayersNear(Vector3 position)
        {
            try
            {
                return Player.GetPlayersInRangeXZ(position, 100f);
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// What a hostile mob is currently locked onto. Used to validate a staged pet fight: if the
        /// enemy has switched to the watching player, the pet's damage numbers describe a fight that
        /// is not happening.
        /// </summary>
        private static Character AiTarget(Character character)
        {
            try
            {
                BaseAI ai = character != null ? character.GetBaseAI() : null;
                if (ai == null)
                {
                    return null;
                }

                return ai.GetTargetCreature();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Whether this client simulates the character. Damage between two creatures neither this
        /// client nor its owner is responsible for is reported, but not authoritatively computed.
        /// </summary>
        private static bool Owns(Character character)
        {
            try
            {
                return character != null && character.IsOwner();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool _snapshotReported;

        /// <summary>The save name of a tame, falling back to the creature type.</summary>
        private static string PetName(Character character)
        {
            try
            {
                Tameable tameable = character != null ? character.GetComponent<Tameable>() : null;
                if (tameable != null)
                {
                    string name = tameable.GetName();
                    if (!string.IsNullOrEmpty(name))
                    {
                        return name;
                    }
                }
            }
            catch (Exception)
            {
                // Fall through to the creature type.
            }

            return Creature(character);
        }

        /// <summary>
        /// The weapon the creature is currently wielding, e.g. "AxeIron" or "BowDraugrFang".
        ///
        /// Some creatures roll their arms on spawn — a Draugr is 75% axe and 25% bow — so two
        /// fights against the "same" mob can measure two different weapons (48 Slash+15 Chop
        /// against 48 Pierce), and the bow half also fights from up to 20 m away. The star count
        /// alone does not identify the fight.
        ///
        /// ItemData and SharedData are NESTED types (ItemDrop.ItemData[.SharedData]) — referring to
        /// them bare does not compile. GetRightItem()/GetLeftItem() are inaccessible; only
        /// GetCurrentWeapon() is public.
        /// </summary>
        private static string Weapon(Character character)
        {
            try
            {
                Humanoid humanoid = character as Humanoid;
                if (humanoid == null)
                {
                    return "";
                }

                ItemDrop.ItemData item = humanoid.GetCurrentWeapon();
                if (item == null)
                {
                    return "";
                }

                if (item.m_dropPrefab != null)
                {
                    return item.m_dropPrefab.name;
                }

                ItemDrop.ItemData.SharedData shared = item.m_shared;
                return shared != null ? shared.m_name : "";
            }
            catch (Exception)
            {
                return "";
            }
        }

        /// <summary>The creature type, independent of any player-given name: "wolf", "Lox", "Asksvin".</summary>
        private static string Creature(Character character)
        {
            try
            {
                string token = character != null ? character.m_name : null;
                if (string.IsNullOrEmpty(token))
                {
                    return "";
                }

                if (token.Length > 1 && token[0] == '$')
                {
                    // "$enemy_wolf" -> "wolf"; localization is applied on the rendered name instead,
                    // so the type stays stable across languages.
                    string trimmed = token.Substring(1);
                    int underscore = trimmed.LastIndexOf('_');
                    return underscore >= 0 && underscore + 1 < trimmed.Length
                        ? trimmed.Substring(underscore + 1)
                        : trimmed;
                }

                return token;
            }
            catch (Exception)
            {
                return "";
            }
        }

        /// <summary>The fields every record carries: identity, timing and the active label.</summary>
        private static JsonObject Common(string type)
        {
            return new JsonObject()
                .Int("v", Schema.Version)
                .Str("type", type)
                .Str("time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                .Num("t", Now)
                .Str("world", WorldState.Name())
                .Num("day_fraction", WorldState.DayFraction())
                .Str("build", Plugin.BuildStamp)
                .Str("mark", Plugin.EffectiveMark)
                .Str("skill_tracked", Plugin.SummarySkill.Value)
                .Num("skill_tracked_level", WorldState.SkillLevel(Plugin.SummarySkill.Value));
        }

        private static void Emit(JsonObject json)
        {
            if (Plugin.Output == null)
            {
                return;
            }

            if (Plugin.Output.Path.Length == 0)
            {
                Plugin.Output.Open(WorldState.Name());
            }

            try
            {
                Plugin.Output.Enqueue(json.ToString());
            }
            catch (Exception exception)
            {
                Plugin.Log.LogError("could not record event: " + exception);
            }
        }

        /// <summary>
        /// A readable name for anything. Players and tames carry a plain name; creatures carry a
        /// localization token that has to be resolved, or the log fills up with "$enemy_greydwarf".
        /// </summary>
        internal static string Name(Character character)
        {
            if (character == null)
            {
                return "";
            }

            try
            {
                Player player = character as Player;
                if (player != null)
                {
                    return player.GetPlayerName();
                }

                string hover = character.GetHoverName();
                if (!string.IsNullOrEmpty(hover))
                {
                    return Localize(hover);
                }

                return Localize(character.m_name);
            }
            catch (Exception)
            {
                return "";
            }
        }

        /// <summary>
        /// Localization lives in assembly_guiutils.dll, not in the game assembly, so this goes
        /// through the singleton rather than a direct static call.
        /// </summary>
        private static string Localize(string token)
        {
            if (string.IsNullOrEmpty(token))
            {
                return "";
            }

            try
            {
                if (token.Length > 1 && token[0] == '$')
                {
                    Localization localization = Localization.instance;
                    if (localization != null)
                    {
                        return localization.Localize(token);
                    }

                    return token.Substring(1);
                }
            }
            catch (Exception)
            {
                // Keep the raw token rather than losing the row.
            }

            return token;
        }

        private static string Kind(Character character)
        {
            if (character == null)
            {
                return "";
            }

            try
            {
                if (character.IsPlayer())
                {
                    return "player";
                }

                if (character.IsTamed())
                {
                    return "tame";
                }

                return character.IsBoss() ? "boss" : "creature";
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static int Level(Character character)
        {
            try
            {
                return character != null ? character.GetLevel() : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// The star count, read from the health the creature actually has rather than from its
        /// level field. This exists because the level field lies for a tame: a one-star wolf logged
        /// `attacker_level: 3` (= 2 stars) because `spawn Wolf 1 1` set the character level while
        /// the owner's tamed instance carried its own. Health is the observable that cannot
        /// disagree with itself, since two stars is exactly 3x the base pool.
        /// </summary>
        private static int Stars(Character character)
        {
            try
            {
                if (character == null)
                {
                    return 0;
                }

                float max = character.GetMaxHealth();
                float pool = character.GetMaxHealthBase();
                if (pool <= 0f || max <= 0f)
                {
                    return 0;
                }

                // 1 star is 2x the base pool, 2 stars is 3x. Rounded because floating-point
                // health pools do not divide exactly.
                float ratio = max / pool;
                int stars = (int)Math.Round(ratio) - 1;
                return stars < 0 ? 0 : stars;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        internal static float SafeHealth(Character character)
        {
            try
            {
                return character != null ? character.GetHealth() : -1f;
            }
            catch (Exception)
            {
                return -1f;
            }
        }

        /// <summary>The species' own pool, before stars and the players-nearby bonus.</summary>
        private static float SafeMaxHealthBase(Character character)
        {
            try
            {
                return character != null ? character.GetMaxHealthBase() : 0f;
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        private static float SafeMaxHealth(Character character)
        {
            try
            {
                return character != null ? character.GetMaxHealth() : 0f;
            }
            catch (Exception)
            {
                return 0f;
            }
        }
    }

    /// <summary>
    /// Helpers for the pieces of world state every record carries.
    ///
    /// Named WorldState, not World: the game has its own ZNet.World and a same-named helper here
    /// would silently shadow it inside this namespace.
    /// </summary>
    internal static class WorldState
    {
        public static string Name()
        {
            try
            {
                ZNet net = ZNet.instance;
                if (net != null)
                {
                    string name = net.GetWorldName();
                    if (!string.IsNullOrEmpty(name))
                    {
                        return name;
                    }
                }
            }
            catch (Exception)
            {
                // Not in a world yet.
            }

            return "";
        }

        /// <summary>
        /// The world's identity. Read from the World object's own fields: World derives from
        /// System.Object, not from UnityEngine.Object, so it has no name property to consult.
        /// </summary>
        public static string Seed()
        {
            try
            {
                World world = ZNet.World;
                if (world == null)
                {
                    return "";
                }

                string seed = world.m_seedName;
                if (!string.IsNullOrEmpty(seed))
                {
                    return seed;
                }

                return world.m_seed.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                // No world loaded.
            }

            return "";
        }

        public static double DayFraction()
        {
            try
            {
                EnvMan environment = EnvMan.instance;
                return environment != null ? environment.GetDayFraction() : 0d;
            }
            catch (Exception)
            {
                return 0d;
            }
        }

        public static string Biome()
        {
            try
            {
                Player local = Player.m_localPlayer;
                if (local != null)
                {
                    return HitReader.DescribeEnum(local.GetCurrentBiome());
                }
            }
            catch (Exception)
            {
                // No local player (a dedicated server) or the biome is not resolvable.
            }

            return "";
        }

        /// <summary>The local player's level in one skill, which is how a "before/after" pair for a
        /// grind test is read without a second data source.</summary>
        public static float SkillLevel(string skillName)
        {
            try
            {
                Player local = Player.m_localPlayer;
                if (local == null)
                {
                    return 0f;
                }

                Skills skills = local.GetSkills();
                if (skills == null)
                {
                    return 0f;
                }

                Skills.SkillType parsed;
                if (!TryParseSkill(skillName, out parsed))
                {
                    return 0f;
                }

                return skills.GetSkillLevel(parsed);
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        /// <summary>Parses a skill by name, ignoring case, so the config file can say "swords".</summary>
        private static bool TryParseSkill(string name, out Skills.SkillType skill)
        {
            skill = Skills.SkillType.None;
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            try
            {
                skill = (Skills.SkillType)Enum.Parse(typeof(Skills.SkillType), name.Trim(), true);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static Vector3 Position(Component behaviour)
        {
            try
            {
                return behaviour != null ? behaviour.transform.position : Vector3.zero;
            }
            catch (Exception)
            {
                return Vector3.zero;
            }
        }
    }
}
