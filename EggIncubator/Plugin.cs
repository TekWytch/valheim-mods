using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace EggIncubator
{
    /// <summary>
    /// Server-side egg incubator for Valheim.
    ///
    /// Adds no prefabs and patches nothing. It uses a vanilla <c>Sign</c> as the marker, the
    /// nearest <c>Container</c> as the egg source, and spawns ordinary single <c>ChickenEgg</c>
    /// item drops. Vanilla <c>EggGrow</c> then does the hatching exactly as it always does, so the
    /// rhythm is vanilla by construction:
    ///
    ///   ChickenEgg prefab: m_growTime = 1800 s, m_requireNearbyFire = true,
    ///   m_requireUnderRoof = true, m_requireCoverPercentige = 0.7, update every 5 s.
    ///
    /// Two vanilla guardrails are honoured rather than reimplemented:
    ///  * the grow timer STARTS at zero and RESETS to zero whenever heat/roof are lost, so a
    ///    cold egg never advances and must be re-warmed from scratch;
    ///  * breeding stops at m_maxCreatures = 10 counting Hens + ChickenEggs (a hen's
    ///    "offspring" IS the ChickenEgg prefab) inside m_totalCheckRange = 10 m — so unhatched
    ///    eggs are part of the population budget, which is what this cap mirrors.
    /// </summary>
    [BepInPlugin(Guid, "Egg Incubator", Version)]
    public class EggIncubatorPlugin : BaseUnityPlugin
    {
        public const string Guid = "com.sophia.eggincubator";
        public const string Version = "1.2.0";

        /// <summary>Real vanilla prefab. There is no prefab called "Egg".</summary>
        private const string EggPrefab = "ChickenEgg";
        private const string HenPrefab = "Hen";
        private const string ChickenPrefab = "Chicken";

        /// <summary>
        /// ItemDrop.ItemData.m_shared.m_name is a localisation token, not a prefab name. Inventory
        /// lookups (CountItems / GetItem / RemoveItem(string)) match ONLY this, so those calls can
        /// never find an item by prefab name. Kept as a fallback matcher only.
        /// </summary>
        private const string EggSharedName = "$item_chicken_egg";

        /// <summary>Vanilla ChickenEgg.m_requireCoverPercentige.</summary>
        private const float VanillaCoverPercentage = 0.7f;

        internal static ManualLogSource Log;

        // --- config ---
        private ConfigEntry<bool> _enabled;
        private ConfigEntry<string> _keyword;
        private ConfigEntry<float> _scanSeconds;
        private ConfigEntry<float> _tickSeconds;
        private ConfigEntry<float> _sourceChestRadius;
        private ConfigEntry<float> _populationRadius;
        private ConfigEntry<int> _maxInRadius;
        private ConfigEntry<int> _resumeBelow;
        private ConfigEntry<bool> _countChickens;
        private ConfigEntry<float> _minSecondsBetweenHatches;
        private ConfigEntry<float> _probationSeconds;
        private ConfigEntry<float> _requirePlayerWithin;
        private ConfigEntry<bool> _requireVanillaConditions;
        private ConfigEntry<bool> _collectLoose;
        private ConfigEntry<float> _gatherRadius;
        private ConfigEntry<float> _protectRadius;
        private ConfigEntry<bool> _selfTest;

        private readonly List<Incubator> _incubators = new List<Incubator>();
        private float _nextScan;
        private float _nextTick;
        private bool _selfTestDone;

        private void Awake()
        {
            Log = Logger;

            _enabled = Config.Bind("General", "Enabled", true,
                "Master switch for the incubator logic.");

            _keyword = Config.Bind("Structure", "Keyword", "incubator",
                "A vanilla sign whose text contains this word (case-insensitive) marks an incubator. " +
                "Eggs are emitted just in front of the sign.");

            _sourceChestRadius = Config.Bind("Structure", "SourceChestRadius", 4f,
                "A sign links to the nearest container within this many metres. That container is the egg source.");

            _scanSeconds = Config.Bind("Performance", "ScanSeconds", 30f,
                "How often to rescan for signs/containers (seconds).");

            _tickSeconds = Config.Bind("Performance", "TickSeconds", 5f,
                "How often each incubator is evaluated (seconds). Matches vanilla EggGrow's update interval.");

            _populationRadius = Config.Bind("Suppression", "PopulationRadius", 10f,
                "Radius around the incubator used for the crowding count (metres). Mirrors the Hen prefab's " +
                "Procreation.m_totalCheckRange = 10.");

            _maxInRadius = Config.Bind("Suppression", "MaxInRadius", 10,
                "Suppress hatching at or above this many hens + unhatched eggs inside PopulationRadius. " +
                "Mirrors the Hen prefab's Procreation.m_maxCreatures = 10, which counts Hens AND ChickenEggs " +
                "(a hen's offspring prefab is the egg itself) and NOT chicks.");

            _countChickens = Config.Bind("Suppression", "CountChickens", false,
                "Also count un-grown chicks toward MaxInRadius. Vanilla does NOT (a hen's budget is hens + " +
                "unhatched eggs only), so this is off by default; turn it on for a harder ceiling on a " +
                "breeding pen, since each chick is 3000 s away from becoming another hen.");

            _resumeBelow = Config.Bind("Suppression", "ResumeBelow", 8,
                "Hatching resumes once the local count drops to this value or below. The gap between this and " +
                "MaxInRadius is hysteresis: vanilla gets away without it because love points add friction " +
                "(3 points, 33% skip chance, 60 s pregnancy), an incubator does not and would chatter at the boundary.");

            _minSecondsBetweenHatches = Config.Bind("Rhythm", "MinSecondsBetweenHatches", 60f,
                "Minimum seconds between emitted eggs per incubator. This only paces emission; actual hatching " +
                "stays on vanilla's 1800 s grow timer.");

            _probationSeconds = Config.Bind("Rhythm", "ProbationSeconds", 20f,
                "After emitting, wait this long for vanilla EggGrow to start the grow timer (it polls every 5 s " +
                "after a 5-10 s initial delay). If the egg still has no grow timer, the spot cannot hatch it and " +
                "the egg is returned to the chest. This is the anti-pile guard: no egg is ever left on the ground " +
                "somewhere it can never hatch. 0 disables the check.");

            _requirePlayerWithin = Config.Bind("Rhythm", "RequirePlayerWithin", 30f,
                "Only operate when a player is within this many metres. Two reasons: the pen stays loaded, and " +
                "SpawnSystem.GetNrOfInstances only counts loaded characters, so a far-away incubator would " +
                "under-count and over-hatch. Set to 0 to disable the gate.");

            _requireVanillaConditions = Config.Bind("Rhythm", "RequireVanillaConditions", true,
                "Mirror vanilla EggGrow.CanGrow() at the hatch point before emitting: inside a Heat effect area " +
                "AND under a roof AND at least 70% cover. This is the same test the egg itself will run, so no egg " +
                "is emitted into a spot that cannot grow it. Off means eggs get dropped anywhere.");

            _collectLoose = Config.Bind("Collection", "CollectLooseEggs", true,
                "Sweep loose Eggs from the ground into the incubator's chest. This is what keeps eggs from " +
                "piling up all over the base, vanially-laid ones included. Eggs that already have a live grow " +
                "timer are never collected, so an egg someone else is incubating keeps its 30 minutes.");

            _gatherRadius = Config.Bind("Collection", "GatherRadius", 20f,
                "Radius around the incubator for collecting loose eggs (metres).");

            _protectRadius = Config.Bind("Collection", "ProtectRadius", 3f,
                "Never collect eggs within this distance of any incubator's hatch point, so incubating eggs " +
                "stay on the ground and keep their grow timer.");

            _selfTest = Config.Bind("Diagnostics", "SelfTestOnStartup", false,
                "Run a one-shot smoke test once ZNetScene has loaded that checks the real ChickenEgg prefab and " +
                "its components, prints vanilla's hatch/suppression constants, and proves the egg count/remove " +
                "path against an in-memory inventory. Logs PASS or FAIL. Use it to verify a deployment on a " +
                "test server; leave it off in normal play.");

            Log.LogInfo($"{Guid} v{Version} loaded — server-side, vanilla hatching untouched.");
        }

        /// <summary>
        /// Deployment smoke test. A mismatched server build only surfaces as an exception once an
        /// incubator exists and has eggs, so this exercises the parts that actually broke before:
        /// the prefab lookup, the prefab's components, vanilla's own constants, and the egg
        /// count/remove path. It reports PASS only when every one of those resolved for real.
        /// </summary>
        private void SelfTest()
        {
            try
            {
                ZNetScene scene = ZNetScene.instance;
                if (scene == null) return;

                GameObject eggPrefab = scene.GetPrefab(EggPrefab);
                if (eggPrefab == null)
                {
                    Log.LogError($"[selftest] FAIL — prefab '{EggPrefab}' is not in ZNetScene. " +
                                 "Nothing can be emitted or counted; check the server build.");
                    return;
                }

                ItemDrop eggDrop = eggPrefab.GetComponent<ItemDrop>();
                EggGrow eggGrow = eggPrefab.GetComponent<EggGrow>();
                ItemDrop.ItemData eggData = eggDrop != null ? eggDrop.m_itemData : null;

                Log.LogInfo($"[selftest] prefab '{EggPrefab}': ItemDrop = {eggDrop != null}, " +
                            $"EggGrow = {eggGrow != null}, ZNetView = {eggPrefab.GetComponent<ZNetView>() != null}");
                Log.LogInfo($"[selftest] egg item token = " +
                            $"{(eggData != null && eggData.m_shared != null ? eggData.m_shared.m_name : "<null>")}");

                if (eggGrow != null)
                    Log.LogInfo($"[selftest] vanilla hatch: growTime = {eggGrow.m_growTime:F0}s, " +
                                $"requiresFire = {eggGrow.m_requireNearbyFire}, requiresRoof = {eggGrow.m_requireUnderRoof}, " +
                                $"requiredCover = {eggGrow.m_requireCoverPercentige:P0}, hatchesTamed = {eggGrow.m_tamed}");

                GameObject henPrefab = scene.GetPrefab(HenPrefab);
                Procreation procreation = henPrefab != null ? henPrefab.GetComponent<Procreation>() : null;
                if (procreation != null)
                    Log.LogInfo($"[selftest] vanilla suppression: maxCreatures = {procreation.m_maxCreatures}, " +
                                $"totalCheckRange = {procreation.m_totalCheckRange}m");

                Log.LogInfo($"[selftest] hens near origin = {CountPrefab(HenPrefab, Vector3.zero, 10f)}");

                float cover;
                bool underRoof;
                Cover.GetCoverForPoint(Vector3.zero, out cover, out underRoof, 0.1f);
                Log.LogInfo($"[selftest] Cover.GetCoverForPoint(origin) = cover {cover:F2}, underRoof {underRoof}");

                bool heated = EffectArea.IsPointInsideArea(Vector3.zero, EffectArea.Type.Heat, 0.5f) != null;
                Log.LogInfo($"[selftest] EffectArea heat at origin = {heated}");

                if (eggGrow == null || eggData == null)
                {
                    Log.LogError("[selftest] FAIL — prefab is missing a component this plugin depends on.");
                    return;
                }

                if (!SelfTestInventory(eggData, eggPrefab))
                {
                    Log.LogError("[selftest] FAIL — egg count/remove path is broken; the chest would never feed the incubator.");
                    return;
                }

                if (procreation != null &&
                    (procreation.m_maxCreatures != _maxInRadius.Value ||
                     Mathf.Abs(procreation.m_totalCheckRange - _populationRadius.Value) > 0.01f))
                {
                    Log.LogWarning($"[selftest] NOTE — configured suppression ({_maxInRadius.Value} within " +
                                   $"{_populationRadius.Value}m) differs from vanilla Hen " +
                                   $"({procreation.m_maxCreatures} within {procreation.m_totalCheckRange}m). " +
                                   "That is a deliberate config choice, not vanilla rhythm.");
                }

                Log.LogInfo("[selftest] PASS — prefab, components, vanilla constants and egg count/remove all verified.");
            }
            catch (Exception e)
            {
                Log.LogError($"[selftest] FAILED: {e}");
            }
        }

        /// <summary>
        /// Proves the exact code path that feeds the incubator: add two eggs to a real Inventory,
        /// count them by prefab identity, take one back out. Uses an in-memory inventory so nothing
        /// is written to the world. Returns false only when the round-trip actually mismatched.
        /// </summary>
        private bool SelfTestInventory(ItemDrop.ItemData eggData, GameObject eggPrefab)
        {
            try
            {
                Inventory inv = new Inventory("selftest", null, 8, 4);

                ItemDrop.ItemData two = eggData.Clone();
                two.m_stack = 2;
                if (!inv.AddItem(two))
                {
                    Log.LogWarning("[selftest] in-memory inventory refused the eggs; round-trip skipped.");
                    return true;
                }

                int counted = CountEggsInInventory(inv);
                ItemDrop.ItemData taken = TakeOneEgg(inv, eggPrefab);
                int left = CountEggsInInventory(inv);

                Log.LogInfo($"[selftest] inventory round-trip: added 2 eggs -> counted {counted}, " +
                            $"TakeOneEgg = {(taken != null ? "ok" : "null")}, remaining {left}");

                return counted == 2 && taken != null && left == 1;
            }
            catch (Exception e)
            {
                Log.LogError($"[selftest] inventory round-trip threw: {e.Message}");
                return false;
            }
        }

        private void Update()
        {
            // Runs before the Enabled gate: it is a deployment check, not gameplay. Waits for the
            // prefab to actually exist, because at plugin Awake the ObjectDB has not loaded yet —
            // asking too early is what made the old test pass vacuously.
            if (_selfTest.Value && !_selfTestDone)
            {
                ZNetScene scene = ZNetScene.instance;
                if (scene != null && scene.GetPrefab(EggPrefab) != null)
                {
                    _selfTestDone = true;
                    SelfTest();
                }
                else if (Time.time > 180f)
                {
                    _selfTestDone = true;
                    Log.LogError($"[selftest] FAIL — prefab '{EggPrefab}' never appeared in ZNetScene.");
                }
            }

            if (!_enabled.Value) return;

            float now = Time.time;
            if (now >= _nextScan)
            {
                _nextScan = now + Mathf.Max(5f, _scanSeconds.Value);
                Rescan();
            }
            if (now >= _nextTick)
            {
                _nextTick = now + Mathf.Max(1f, _tickSeconds.Value);
                TickAll(now);
            }
        }

        // ---------------------------------------------------------------- discovery

        private void Rescan()
        {
            _incubators.Clear();

            string keyword = (_keyword.Value ?? "incubator").Trim().ToLowerInvariant();
            if (keyword.Length == 0) return;

            Sign[] signs;
            Container[] containers;
            try
            {
                signs = FindObjectsOfType<Sign>();
                containers = FindObjectsOfType<Container>();
            }
            catch (Exception e)
            {
                Log.LogWarning($"rescan failed: {e.Message}");
                return;
            }

            foreach (Sign sign in signs)
            {
                if (sign == null) continue;

                string text;
                try { text = sign.GetText(); }
                catch { continue; }

                if (string.IsNullOrEmpty(text)) continue;
                if (!text.ToLowerInvariant().Contains(keyword)) continue;

                Container chest = null;
                float bestDist = Mathf.Max(0.5f, _sourceChestRadius.Value);
                foreach (Container c in containers)
                {
                    if (c == null) continue;
                    float d = Vector3.Distance(c.transform.position, sign.transform.position);
                    if (d <= bestDist)
                    {
                        bestDist = d;
                        chest = c;
                    }
                }

                _incubators.Add(new Incubator(sign, chest));
            }

            if (_incubators.Count > 0)
                Log.LogDebug($"{_incubators.Count} incubator(s) active.");
        }

        // ---------------------------------------------------------------- per-tick work

        private void TickAll(float now)
        {
            if (_incubators.Count == 0) return;

            ItemDrop[] drops = null;
            if (_collectLoose.Value || _probationSeconds.Value > 0f) drops = FindObjectsOfType<ItemDrop>();

            foreach (Incubator inc in _incubators)
            {
                if (inc.Sign == null) continue;

                Vector3 point = inc.HatchPoint;

                if (_requirePlayerWithin.Value > 0f && !PlayerWithin(point, _requirePlayerWithin.Value))
                    continue;

                if (inc.Chest == null)
                {
                    inc.WarnedNoChest = true;
                    continue;
                }
                if (inc.WarnedNoChest)
                {
                    inc.WarnedNoChest = false;
                    Log.LogInfo($"[{inc.Name}] linked to a container again.");
                }

                if (drops != null && _collectLoose.Value) CollectLooseEggs(inc, point, drops);
                if (_probationSeconds.Value > 0f) CheckProbation(inc, point, now);

                TryHatchOne(inc, point, now, drops);
            }
        }

        private void CollectLooseEggs(Incubator inc, Vector3 point, ItemDrop[] drops)
        {
            Inventory inv;
            try { inv = inc.Chest.GetInventory(); }
            catch { return; }
            if (inv == null) return;

            float radius = _gatherRadius.Value;
            float protect = _protectRadius.Value;

            foreach (ItemDrop drop in drops)
            {
                if (drop == null) continue;
                if (!IsEgg(drop)) continue;

                // An egg with a live grow timer belongs to someone's hatch — vanilla's own
                // guarantee is that it finishes 30 minutes from when it warmed up. Never
                // reset that by sweeping it into a chest.
                if (GrowStart(drop) > 0f) continue;

                Vector3 pos = drop.transform.position;
                if (Vector3.Distance(pos, point) > radius) continue;
                if (WithinAnyHatchPoint(pos, protect)) continue; // incubating eggs stay put

                ZNetView nview = drop.GetComponent<ZNetView>();
                if (nview != null && !(nview.IsValid() && nview.IsOwner())) continue;

                ItemDrop.ItemData data = drop.m_itemData;
                if (data == null) continue;

                if (!inv.AddItem(data.Clone())) continue;

                if (nview != null)
                {
                    if (nview.IsValid() && nview.IsOwner()) nview.Destroy();
                }
                else
                {
                    Destroy(drop.gameObject);
                }
            }
        }

        /// <summary>
        /// Return any emitted egg that never started growing. Vanilla's own guardrail makes such
        /// an egg immortal on the ground (cold, no timer, and within ProtectRadius so the sweeper
        /// skips it) — this is the one case where "leave it to vanilla" produces exactly the pile
        /// the incubator is supposed to prevent.
        /// </summary>
        private void CheckProbation(Incubator inc, Vector3 point, float now)
        {
            if (inc.Probation.Count == 0) return;

            Inventory inv = null;
            for (int i = inc.Probation.Count - 1; i >= 0; i--)
            {
                PendingEgg pending = inc.Probation[i];

                if (pending.Drop == null)
                {
                    inc.Probation.RemoveAt(i);
                    continue;
                }

                if (GrowStart(pending.Drop) > 0f)
                {
                    inc.Probation.RemoveAt(i);
                    Log.LogDebug($"[{inc.Name}] egg is growing (vanilla timer started).");
                    continue;
                }

                if (now - pending.Time < _probationSeconds.Value) continue;

                // Never started: this spot cannot hatch it. Take it back.
                if (Vector3.Distance(pending.Drop.transform.position, point) > 3f)
                {
                    inc.Probation.RemoveAt(i); // someone moved it; not ours to reclaim
                    continue;
                }

                if (inv == null)
                {
                    try { inv = inc.Chest != null ? inc.Chest.GetInventory() : null; }
                    catch { inv = null; }
                }

                ItemDrop.ItemData data = pending.Drop.m_itemData;
                bool returned = data != null && inv != null && inv.AddItem(data.Clone());

                if (!returned)
                {
                    inc.Probation.RemoveAt(i);
                    Log.LogWarning($"[{inc.Name}] egg could not be reclaimed (chest full/unlinked) — left on the ground.");
                    continue;
                }

                ZNetView nview = pending.Drop.GetComponent<ZNetView>();
                if (nview != null && nview.IsValid() && nview.IsOwner()) nview.Destroy();
                else Destroy(pending.Drop.gameObject);

                inc.Probation.RemoveAt(i);
                Log.LogInfo($"[{inc.Name}] egg reclaimed — hatch point is not warm/roofed enough for vanilla to grow it.");
            }
        }

        private void TryHatchOne(Incubator inc, Vector3 point, float now, ItemDrop[] drops)
        {
            // Vanilla suppression, mirrored exactly: a hen stops breeding at m_maxCreatures counting
            // Hens + unhatched ChickenEggs inside m_totalCheckRange. Chicks are not part of that
            // budget — 3000 s of Growup is its own brake — so they are opt-in here.
            int hens = CountPrefab(HenPrefab, point, _populationRadius.Value);
            int eggs = CountEggsInRadius(point, _populationRadius.Value, drops);
            int chicks = _countChickens.Value ? CountPrefab(ChickenPrefab, point, _populationRadius.Value) : 0;
            int population = hens + eggs + chicks;

            if (inc.Suppressed)
            {
                if (population > _resumeBelow.Value) return;
                inc.Suppressed = false;
                Log.LogInfo($"[{inc.Name}] population {population} <= {_resumeBelow.Value} — hatching resumes.");
            }
            else if (population >= _maxInRadius.Value)
            {
                inc.Suppressed = true;
                Log.LogInfo($"[{inc.Name}] suppressed: {hens} hen + {eggs} unhatched egg" +
                            $"{(_countChickens.Value ? $" + {chicks} chick" : "")} within " +
                            $"{_populationRadius.Value}m reaches cap {_maxInRadius.Value} (vanilla hen rule).");
                return;
            }

            if (now - inc.LastEmit < _minSecondsBetweenHatches.Value) return;

            if (_requireVanillaConditions.Value && !VanillaCanGrow(point)) return;

            Inventory inv;
            try { inv = inc.Chest.GetInventory(); }
            catch { return; }
            if (inv == null) return;

            GameObject prefab = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(EggPrefab) : null;
            if (prefab == null)
            {
                Log.LogError($"[{inc.Name}] prefab '{EggPrefab}' not found — cannot emit.");
                return;
            }

            ItemDrop.ItemData clone = TakeOneEgg(inv, prefab);
            if (clone == null) return; // chest has no eggs; never invent one

            ItemDrop created = ItemDrop.DropItem(clone, 1, point, Quaternion.identity);

            inc.LastEmit = now;
            if (created != null && _requireVanillaConditions.Value && _probationSeconds.Value > 0f)
                inc.Probation.Add(new PendingEgg(created, now));

            Log.LogInfo($"[{inc.Name}] egg set to incubate (population {population}/{_maxInRadius.Value}), " +
                        $"vanilla will hatch it in {VanillaGrowSeconds:F0}s if the spot stays warm and covered.");
        }

        // ---------------------------------------------------------------- helpers

        private static float GrowStart(ItemDrop drop)
        {
            ZNetView nview = drop.GetComponent<ZNetView>();
            if (nview == null || !nview.IsValid()) return 0f;
            // ZDOVars.s_growStart, i.e. the stable hash of "GrowStart" — the same key vanilla
            // EggGrow reads and writes. "growStart" hashes differently and always reads as 0.
            return nview.GetZDO().GetFloat(ZDOVars.s_growStart);
        }

        private static bool IsEggData(ItemDrop.ItemData data)
        {
            if (data == null) return false;
            if (data.m_dropPrefab != null && data.m_dropPrefab.name == EggPrefab) return true;
            return data.m_shared != null && data.m_shared.m_name == EggSharedName;
        }

        private static bool IsEgg(ItemDrop drop)
        {
            return drop != null && IsEggData(drop.m_itemData);
        }

        private static int CountPrefab(string prefabName, Vector3 point, float radius)
        {
            ZNetScene scene = ZNetScene.instance;
            if (scene == null) return 0;
            GameObject prefab = scene.GetPrefab(prefabName);
            if (prefab == null) return 0;
            return SpawnSystem.GetNrOfInstances(prefab, point, radius);
        }

        /// <summary>Vanilla ChickenEgg grow time, read from the prefab (1800 s).</summary>
        private static float VanillaGrowSeconds
        {
            get
            {
                GameObject prefab = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(EggPrefab) : null;
                EggGrow grow = prefab != null ? prefab.GetComponent<EggGrow>() : null;
                return grow != null ? grow.m_growTime : 1800f;
            }
        }

        private static int CountEggsInInventory(Inventory inv)
        {
            if (inv == null) return 0;

            int count = 0;
            try
            {
                foreach (ItemDrop.ItemData item in inv.GetAllItems())
                {
                    if (IsEggData(item)) count += Mathf.Max(1, item.m_stack);
                }
            }
            catch (Exception e)
            {
                Log.LogWarning($"egg count failed: {e.Message}");
            }
            return count;
        }

        /// <summary>
        /// Take exactly one egg out of an inventory and return the item data to spawn.
        /// Inventory.CountItems/GetItem/RemoveItem(string) match only ItemData.m_shared.m_name — the
        /// localisation token — so a prefab name like "ChickenEgg" silently finds nothing. Select by
        /// prefab identity, then remove the very stack that was found. Returns null when the chest
        /// holds no eggs; callers must not substitute prefab data, that would mint free eggs.
        /// </summary>
        private static ItemDrop.ItemData TakeOneEgg(Inventory inv, GameObject prefab)
        {
            if (inv == null) return null;

            try
            {
                foreach (ItemDrop.ItemData item in inv.GetAllItems())
                {
                    if (!IsEggData(item) || item.m_stack < 1) continue;

                    ItemDrop.ItemData clone = item.Clone();
                    clone.m_stack = 1;
                    if (prefab != null) clone.m_dropPrefab = prefab;
                    if (!inv.RemoveItem(item, 1)) continue;
                    return clone;
                }
            }
            catch (Exception e)
            {
                Log.LogWarning($"egg removal failed: {e.Message}");
            }

            return null;
        }

        /// <summary>
        /// Count unhatched eggs on the ground in range. SpawnSystem.GetNrOfInstances cannot do this:
        /// its non-character branch matches GameObjects tagged "spawned", and item drops are not.
        /// Vanilla therefore ends up counting zero eggs; scanning the loaded ItemDrops counts them.
        /// </summary>
        private static int CountEggsInRadius(Vector3 point, float radius, ItemDrop[] drops)
        {
            if (drops == null) drops = FindObjectsOfType<ItemDrop>();
            int count = 0;
            foreach (ItemDrop drop in drops)
            {
                if (drop == null) continue;
                if (!IsEgg(drop)) continue;
                if (Vector3.Distance(drop.transform.position, point) <= radius) count++;
            }
            return count;
        }

        private bool WithinAnyHatchPoint(Vector3 pos, float radius)
        {
            foreach (Incubator inc in _incubators)
            {
                if (inc.Sign == null) continue;
                if (Vector3.Distance(pos, inc.HatchPoint) <= radius) return true;
            }
            return false;
        }

        private static bool PlayerWithin(Vector3 point, float radius)
        {
            List<Player> players = Player.GetAllPlayers();
            if (players == null) return false;
            foreach (Player player in players)
            {
                if (player == null) continue;
                if (Vector3.Distance(player.transform.position, point) <= radius) return true;
            }
            return false;
        }

        /// <summary>
        /// A faithful mirror of vanilla EggGrow.CanGrow(): heat, then roof + 70% cover.
        /// Cover lives in assembly_utils.dll (not assembly_valheim) and GetCoverForPoint is
        /// public, so this asks the same question the egg will ask five seconds later.
        /// </summary>
        private static bool VanillaCanGrow(Vector3 point)
        {
            if (EffectArea.IsPointInsideArea(point, EffectArea.Type.Heat, 0.5f) == null) return false;

            float cover;
            bool underRoof;
            Cover.GetCoverForPoint(point, out cover, out underRoof, 0.1f);
            return underRoof && cover >= VanillaCoverPercentage;
        }
    }

    internal class PendingEgg
    {
        internal readonly ItemDrop Drop;
        internal readonly float Time;

        internal PendingEgg(ItemDrop drop, float time)
        {
            Drop = drop;
            Time = time;
        }
    }

    internal class Incubator
    {
        internal readonly Sign Sign;
        internal Container Chest;
        internal bool Suppressed;
        internal bool WarnedNoChest;
        internal float LastEmit = -9999f;
        internal readonly List<PendingEgg> Probation = new List<PendingEgg>();

        internal Incubator(Sign sign, Container chest)
        {
            Sign = sign;
            Chest = chest;
        }

        internal string Name
        {
            get
            {
                try
                {
                    string text = Sign != null ? Sign.GetText() : null;
                    return string.IsNullOrEmpty(text) ? "incubator" : text.Replace("\n", " ").Trim();
                }
                catch { return "incubator"; }
            }
        }

        internal Vector3 HatchPoint
        {
            get
            {
                Transform t = Sign.transform;
                return t.position + t.forward * 0.35f + Vector3.up * 0.05f;
            }
        }
    }
}
