using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using UnityEngine;

namespace TameFence
{
    /// <summary>
    /// Answers one question: "is this world position inside a pen?" — and remembers where each
    /// tame's pen is so an escaped animal can be walked home.
    ///
    /// Zone sources are unioned, so a base with walls AND a ward AND a pen sign is one pen.
    /// </summary>
    internal static class FenceZone
    {
        private struct Circle
        {
            public Vector3 Center;
            public float Radius;
            public string Kind;
        }

        private const string AnchorKey = "tamefence_anchor";
        private const float AnchorMoveThreshold = 2f;   // metres before the stored anchor is rewritten
        private const float NoteInterval = 2f;          // seconds between anchor writes per creature

        private static readonly List<Circle> Circles = new List<Circle>();
        private static float lastRefresh = -9999f;
        private static readonly Dictionary<int, float> noteStamp = new Dictionary<int, float>();

        // m_nview is protected on Character; read it through Harmony rather than GetComponent.
        private static readonly AccessTools.FieldRef<Character, ZNetView> CharNetView =
            AccessTools.FieldRefAccess<Character, ZNetView>("m_nview");

        internal static int ZoneCount => Circles.Count;

        /// <summary>
        /// Rescan wards and signs at most once per RefreshInterval. Called from the patch, so it
        /// must stay cheap: an early float compare on the hot path, real work only on the tick.
        /// </summary>
        internal static void EnsureFresh()
        {
            float now = Time.time;
            if (now - lastRefresh < TameFencePlugin.RefreshInterval.Value) return;
            lastRefresh = now;

            Circles.Clear();

            if (TameFencePlugin.UseWards.Value)
            {
                foreach (PrivateArea area in UnityEngine.Object.FindObjectsByType<PrivateArea>(FindObjectsSortMode.None))
                {
                    if (area == null) continue;
                    // Non-zero faction = a creature/generated ward, not a player's guard stone.
                    if ((int)area.m_ownerFaction != 0) continue;
                    if (area.m_radius <= 0f) continue;
                    Circles.Add(new Circle
                    {
                        Center = area.transform.position,
                        Radius = area.m_radius + TameFencePlugin.WardExtraMargin.Value,
                        Kind = "ward"
                    });
                }
            }

            if (TameFencePlugin.UseSigns.Value)
            {
                string keyword = (TameFencePlugin.SignKeyword.Value ?? string.Empty).Trim();
                if (keyword.Length > 0)
                {
                    foreach (Sign sign in UnityEngine.Object.FindObjectsByType<Sign>(FindObjectsSortMode.None))
                    {
                        if (sign == null) continue;
                        string text;
                        try { text = sign.GetText(); }
                        catch { continue; }
                        if (!TryParseMarker(text, keyword, out float radius)) continue;
                        Circles.Add(new Circle
                        {
                            Center = sign.transform.position,
                            Radius = radius,
                            Kind = "sign"
                        });
                    }
                }
            }

            if (TameFencePlugin.Verbose.Value)
            {
                TameFencePlugin.Log.LogInfo($"[refresh] {Circles.Count} marker zone(s)");
                foreach (Circle c in Circles)
                {
                    TameFencePlugin.Log.LogInfo(
                        $"  {c.Kind} at {c.Center.x:F0},{c.Center.z:F0} r={c.Radius:F1}");
                }
            }
        }

        /// <summary>
        /// Marker text match with optional per-sign radius: "tamefence" or "tamefence:25".
        /// Comparison is case- and whitespace-insensitive so a sloppy sign still works.
        /// </summary>
        private static bool TryParseMarker(string text, string keyword, out float radius)
        {
            radius = TameFencePlugin.SignRadius.Value;
            if (string.IsNullOrEmpty(text)) return false;

            string value = text.Trim();
            int split = value.IndexOf(':');
            string head = split >= 0 ? value.Substring(0, split).Trim() : value;
            if (!string.Equals(head, keyword, System.StringComparison.OrdinalIgnoreCase)) return false;

            if (split >= 0)
            {
                string tail = value.Substring(split + 1).Trim();
                if (float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                    && parsed > 0f)
                {
                    radius = Mathf.Clamp(parsed, 2f, 128f);
                }
            }
            return true;
        }

        internal static bool Contains(Vector3 point, float margin)
        {
            EnsureFresh();

            if (TameFencePlugin.UsePlayerBase.Value)
            {
                float pad = margin + TameFencePlugin.PlayerBaseMargin.Value;
                if (EffectArea.IsPointInsideArea(point, EffectArea.Type.PlayerBase, pad) != null)
                {
                    return true;
                }
            }

            for (int i = 0; i < Circles.Count; i++)
            {
                Circle c = Circles[i];
                if (Utils.DistanceXZ(point, c.Center) <= c.Radius + margin) return true;
            }

            return false;
        }

        /// <summary>Record the pen a tame is standing in. Owner-only, throttled, and only when it moved.</summary>
        internal static void NoteInside(Character ch)
        {
            int id = ch.GetInstanceID();
            float now = Time.time;
            if (noteStamp.TryGetValue(id, out float stamp) && now - stamp < NoteInterval) return;
            noteStamp[id] = now;
            if (noteStamp.Count > 256) noteStamp.Clear();

            ZDO zdo = GetZdo(ch);
            if (zdo == null || !zdo.IsOwner()) return;

            Vector3 pos = ch.transform.position;
            Vector3 current = zdo.GetVec3(AnchorKey, Vector3.zero);
            if (current != Vector3.zero && Utils.DistanceXZ(current, pos) < AnchorMoveThreshold) return;

            zdo.Set(AnchorKey, pos);
        }

        /// <summary>The pen a tame belongs to, if one has ever been recorded for it.</summary>
        internal static bool TryGetAnchor(Character ch, out Vector3 anchor)
        {
            anchor = Vector3.zero;
            ZDO zdo = GetZdo(ch);
            if (zdo == null) return false;
            anchor = zdo.GetVec3(AnchorKey, Vector3.zero);
            return anchor != Vector3.zero;
        }

        private static ZDO GetZdo(Character ch)
        {
            ZNetView nview = CharNetView(ch);
            if (nview == null || !nview.IsValid()) return null;
            return nview.GetZDO();
        }
    }
}
