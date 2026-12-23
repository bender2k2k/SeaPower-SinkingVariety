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
        Underwater,   // siluri, mine, bombe di profondità, RBU, ASROC
        Internal,     // esplosione secondaria della nave stessa (depositi munizioni, lanciatori, carburante)
        Surface,      // missili, bombe, proiettili
    }

    internal sealed class HitRec
    {
        public double Time;
        public HitKind Kind;
        public float LocalZ;        // posizione longitudinale del colpo sulla nave (unità del gioco, + = prua)
        public string Weapon;
    }

    internal sealed class ShipHits
    {
        public readonly List<HitRec> Recent = new List<HitRec>();
        public HitRec KeelBreak;     // il colpo che ha portato _limitIntegrity sotto zero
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
    /// Registra i colpi che le navi ricevono e la loro natura, per decidere se la nave si spezza
    /// e dove. Si aggancia a Blastzone.CreateExplosion, che gestisce sia i colpi delle armi sia le
    /// esplosioni secondarie interne alla nave.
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
                // Esplosione secondaria: colpisce comunque la nave che l'ha generata
                if (__instance._isSecondaryExplosion && __state.Platform != null) seen.Add(__state.Platform);

                foreach (var ob in seen) Record(ob, __state);
            }
            catch (Exception ex) { SinkingApi.Log("[Break] HitTracker.Postfix: " + ex.Message); }
        }

        // Gira sempre, anche se l'esplosione lancia un'eccezione: il contesto non resta mai appeso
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
            // esplosione sotto la superficie (es. bombe vicine allo scafo): conta come subacquea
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

        // ------------------------------------------------------------------ decisione

        internal struct Verdict
        {
            public float Chance;
            public float CutZ;   // NaN = usa quello predefinito
            public string Why;
            public float Immediate;  // 0.4.0: chance that she breaks at once (catastrophic explosion) instead of late
        }

        /// <summary>
        /// Valuta la causa dell'affondamento nel momento in cui inizia (dentro Compartments.Sink).
        /// </summary>
        public static Verdict Judge(Compartments c)
        {
            var v = new Verdict { Chance = 0f, CutZ = float.NaN, Why = "" };
            var ob = c._baseObject;
            if (ob == null) return v;
            var root = ob._obp?._rigidbody != null ? ob._obp._rigidbody.transform : ((Component)ob).transform;
            float L = Mathf.Max(c.getBounds().size.z, 0.01f);
            Hits.TryGetValue(c, out var hits);

            // 1) Affonda durante un'esplosione che la riguarda: colpo critico o esplosione interna
            foreach (var ctx in Active)
            {
                if (ctx.Frame != Time.frameCount) continue; // contesto rimasto da un frame precedente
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

            // 2) Trave di scafo ceduta (_limitIntegrity < 0): il gioco la usa come resistenza strutturale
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

            // 3) Esplosione interna recente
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

            // 4) Allagamento progressivo: raro, un po' più probabile se l'acqua è al centro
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
