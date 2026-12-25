using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace SinkingVariety.BreakInTwo
{
    internal enum HitKind
    {
        Underwater,   // torpedoes, mines, depth charges, RBU, ASROC
        Internal,     // secondary explosion of the ship herself (magazines, launchers, fuel)
        Surface,      // missiles, bombs, shells
    }

    internal sealed class HitRec
    {
        public double Time;
        public HitKind Kind;
        public float LocalZ;        // where along the ship she was hit (game units, + = bow)
        public string Weapon;
    }

    internal sealed class ShipHits
    {
        public readonly List<HitRec> Recent = new List<HitRec>();
        public HitRec KeelBreak;     // the hit that took _limitIntegrity below zero
    }

    internal sealed class BlastCtx
    {
        public Vector3 Pos;
        public HitKind Kind;
        public ObjectBase Platform;
        public string Weapon;
        public float Radius;
        public int Frame;
    }

    /// <summary>
    /// Records the hits that ships take and their nature, to decide whether a ship breaks
    /// and where. Hooked to Blastzone.CreateExplosion, which handles both weapon hits and
    /// the secondary explosions inside the ship.
    /// </summary>
    [HarmonyPatch(typeof(Blastzone), nameof(Blastzone.CreateExplosion))]
    internal static class HitTracker
    {
        private static readonly ConditionalWeakTable<Compartments, ShipHits> Hits = new ConditionalWeakTable<Compartments, ShipHits>();
        private static readonly Stack<BlastCtx> Active = new Stack<BlastCtx>();

        private static readonly FieldInfo FAp = AccessTools.Field(typeof(Blastzone), "_ap");
        private static readonly FieldInfo FPos = AccessTools.Field(typeof(Blastzone), "_blastPosition");
        private static readonly FieldInfo FPlatform = AccessTools.Field(typeof(Blastzone), "_launchPlatform");
        private static readonly FieldInfo FImpact = AccessTools.Field(typeof(Blastzone), "_unitImpactData");
        private static readonly FieldInfo FChecked = AccessTools.Field(typeof(Blastzone), "_checkedObjects");

        public static bool Ok => FAp != null && FPos != null && FPlatform != null && (FImpact != null || FChecked != null);

        [HarmonyPrefix]
        private static void Prefix(Blastzone __instance, out BlastCtx __state)
        {
            __state = null;
            try
            {
                var ap = FAp?.GetValue(__instance) as AmmunitionParameters;
                var pos = FPos != null ? (Vector3)FPos.GetValue(__instance) : Vector3.zero;
                var ctx = new BlastCtx
                {
                    Pos = pos,
                    Platform = FPlatform?.GetValue(__instance) as ObjectBase,
                    Radius = Mathf.Max(__instance._impactSizeUnity, 0f),
                    Weapon = ap != null ? (string.IsNullOrEmpty(ap._displayedName) ? ap._type.ToString() : ap._displayedName) : "?",
                    Frame = Time.frameCount,
                };
                ctx.Kind = Classify(__instance, ap, pos);
                Active.Push(ctx);
                __state = ctx;
            }
            catch (Exception ex) { SinkingApi.Log("[Break] HitTracker.Prefix: " + ex.Message); }
        }

        [HarmonyPostfix]
        private static void Postfix(Blastzone __instance, BlastCtx __state)
        {
            if (__state == null) return;
            try
            {
                var seen = new HashSet<ObjectBase>();
                if (FImpact?.GetValue(__instance) is IDictionary dict)
                    foreach (var k in dict.Keys) if (k is ObjectBase ob) seen.Add(ob);
                if (FChecked?.GetValue(__instance) is IEnumerable set)
                    foreach (var k in set) if (k is ObjectBase ob) seen.Add(ob);
                // Secondary explosion: it always hits the ship that caused it
                if (__instance._isSecondaryExplosion && __state.Platform != null) seen.Add(__state.Platform);

                foreach (var ob in seen) Record(ob, __state);
            }
            catch (Exception ex) { SinkingApi.Log("[Break] HitTracker.Postfix: " + ex.Message); }
        }

        // Always runs, even if the explosion throws an exception: the context is never left hanging
        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception, BlastCtx __state)
        {
            if (__state != null && Active.Contains(__state))
                while (Active.Count > 0 && Active.Pop() != __state) { }
            return __exception;
        }

        private static HitKind Classify(Blastzone bz, AmmunitionParameters ap, Vector3 pos)
        {
            if (bz._isSecondaryExplosion) return HitKind.Internal;
            if (ap != null)
            {
                switch (ap._type)
                {
                    case Ammunition.Type.Torpedo:
                    case Ammunition.Type.ASROC:
                    case Ammunition.Type.RBU:
                    case Ammunition.Type.AirDepthCharge:
                        return HitKind.Underwater;
                }
            }
            // explosion below the surface (e.g. bombs close to the hull): counts as underwater
            return pos.y < -0.01f ? HitKind.Underwater : HitKind.Surface;
        }

        private static void Record(ObjectBase ob, BlastCtx ctx)
        {
            var c = ob.Compartments;
            if (c == null || !(ob is Vessel)) return;
            var root = ob._obp?._rigidbody != null ? ob._obp._rigidbody.transform : ((Component)ob).transform;
            var rec = new HitRec
            {
                Time = GameTime.missionElapsedTime,
                Kind = ctx.Kind,
                LocalZ = root.InverseTransformPoint(ctx.Pos).z,
                Weapon = ctx.Weapon,
            };
            var h = Hits.GetOrCreateValue(c);
            h.Recent.Add(rec);
            if (h.Recent.Count > 12) h.Recent.RemoveAt(0);
            if (h.KeelBreak == null && c._limitIntegrity < 0f) h.KeelBreak = rec;
        }

        // ------------------------------------------------------------------ decision

        internal struct Verdict
        {
            public float Chance;
            public float CutZ;   // NaN = use the default one
            public string Why;
            public float Immediate;  // 0.4.0: chance that she breaks at once (catastrophic explosion) instead of late
        }

        /// <summary>
        /// Judges the cause of the sinking at the moment it starts (inside Compartments.Sink).
        /// </summary>
        public static Verdict Judge(Compartments c)
        {
            var v = new Verdict { Chance = 0f, CutZ = float.NaN, Why = "" };
            var ob = c._baseObject;
            if (ob == null) return v;
            var root = ob._obp?._rigidbody != null ? ob._obp._rigidbody.transform : ((Component)ob).transform;
            float L = Mathf.Max(c.getBounds().size.z, 0.01f);
            Hits.TryGetValue(c, out var hits);

            // 1) She sinks during an explosion that concerns her: critical hit or internal explosion
            foreach (var ctx in Active)
            {
                if (ctx.Frame != Time.frameCount) continue; // context left over from an earlier frame
                bool own = ctx.Platform == ob && ctx.Kind == HitKind.Internal;
                float dist = Vector3.Distance(ctx.Pos, root.position);
                if (!own && dist > 0.75f * L + ctx.Radius) continue;
                float z = root.InverseTransformPoint(ctx.Pos).z;
                switch (ctx.Kind)
                {
                    case HitKind.Internal:
                        return Set(v, BreakPlugin.PMagazine.Value, z, "internal explosion (magazine)", BreakPlugin.ImmMagazine.Value);
                    case HitKind.Underwater:
                        return Set(v, BreakPlugin.PTorpedoCritical.Value, z, "critical underwater hit: " + ctx.Weapon, BreakPlugin.ImmUnderwater.Value);
                    default:
                        return Set(v, BreakPlugin.PCriticalOther.Value, z, "critical hit: " + ctx.Weapon);
                }
            }

            // 2) Hull girder gone (_limitIntegrity < 0): the game uses it as structural strength
            if (c._limitIntegrity < 0f)
            {
                var k = hits?.KeelBreak;
                if (k == null) return Set(v, BreakPlugin.PKeelOther.Value, float.NaN, "structural failure");
                switch (k.Kind)
                {
                    case HitKind.Underwater: return Set(v, BreakPlugin.PKeelTorpedo.Value, k.LocalZ, "keel broken by " + k.Weapon);
                    case HitKind.Internal: return Set(v, BreakPlugin.PMagazine.Value, k.LocalZ, "keel broken by internal explosion", BreakPlugin.ImmMagazine.Value);
                    default: return Set(v, BreakPlugin.PKeelOther.Value, k.LocalZ, "structural failure from " + k.Weapon);
                }
            }

            // 3) Recent internal explosion
            if (hits != null)
            {
                for (int i = hits.Recent.Count - 1; i >= 0; i--)
                {
                    var r = hits.Recent[i];
                    if (GameTime.missionElapsedTime - r.Time > 180.0) break;
                    if (r.Kind == HitKind.Internal)
                        return Set(v, BreakPlugin.PRecentInternal.Value, r.LocalZ, "recent internal explosion");
                }
            }

            // 4) Progressive flooding: rare, a little likelier if the water is amidships
            float total = 1f, mid = 0f;
            for (int i = 0; i < c._compartmentsCount; i++)
            {
                float f = c._portCompartments[i]._currentFlooding + c._starboardCompartments[i]._currentFlooding;
                total += f;
                if (i >= 1 && i <= 3) mid += f;
            }
            float share = mid / total;
            return Set(v, BreakPlugin.PFlooding.Value * (0.5f + share), float.NaN, "progressive flooding");
        }

        private static Verdict Set(Verdict v, float p, float z, string why, float immediate = 0f)
        {
            v.Immediate = Mathf.Clamp01(immediate);
            v.Chance = Mathf.Clamp01(p);
            v.CutZ = z;
            v.Why = why;
            return v;
        }
    }
}
