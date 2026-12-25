using System;
using SeaPower;
using UnityEngine;

namespace SinkingVariety
{
    /// <summary>
    /// Public extension point for optional modules (e.g. SinkingVariety.BreakInTwo.dll).
    /// With no module registered the plugin works on its own with the basic endings.
    /// </summary>
    public static class SinkingApi
    {
        /// <summary>Version of the API, to be checked by the modules.</summary>
        public const int ApiVersion = 6;

        /// <summary>API 3: true when Seapower Multiplayer is installed (random draws must then be deterministic).</summary>
        public static bool MultiplayerPresent => Plugin.MultiplayerPresent;

        /// <summary>
        /// Chance (0..1) that this ship breaks in two, judged when she starts to sink.
        /// Drawn before the other endings. Null = no module.
        /// </summary>
        public static Func<Compartments, float> BreakChance;

        /// <summary>Short explanation of the chance, for the log (optional).</summary>
        public static Func<Compartments, string> BreakReason;

        /// <summary>
        /// Position of the cut (local z in game units, + towards the bow): receives the default one
        /// and returns a better one, or NaN to leave it unchanged (optional).
        /// </summary>
        public static Func<Compartments, float, float> BreakCut;

        /// <summary>
        /// Carries out the break: (compartments, local z of the cut with + towards the bow, seed).
        /// Returns false if it failed: the plugin then uses the Bow ending.
        /// The original ship becomes the stern section; the module creates and runs the bow section.
        /// </summary>
        public static Func<Compartments, float, int, bool> BreakHandler;

        /// <summary>API 4: called a few seconds before a late break, to show the hull giving way (cut z local).</summary>
        public static Action<Compartments, float> BreakPrecursor;

        /// <summary>API 4: true while the stern section is in the first seconds after the break (no pitch steering).</summary>
        public static float SnapSeconds => 3f;

        /// <summary>API 5: chance that the break comes at once (catastrophic explosion) instead of late.</summary>
        public static Func<Compartments, float> BreakImmediateChance;

        /// <summary>API 5: set by the base plugin while it calls BreakHandler: true for an immediate (catastrophic) break.</summary>
        public static bool BreakIsImmediate { get; internal set; }

        /// <summary>
        /// API 6: asked when the break is judged, normally by another mod (e.g. Ramming &amp; Collisions): true when the ship
        /// was torn apart by a ram. Such a break comes at once, without settling, but it is not an explosion: no
        /// catastrophe sequence, normal sinking times, and the halves are more likely to stay afloat for a while.
        /// </summary>
        public static Func<Compartments, bool> BreakIsRamFor;

        /// <summary>API 6: set by the base plugin while it calls BreakHandler: true for a break caused by a ram.</summary>
        public static bool BreakIsRam { get; internal set; }

        public static void Log(string msg) => FileLog.Write(msg);

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Compartments, float[]> DimCache =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Compartments, float[]>();

        /// <summary>
        /// Ship dimensions. L, W, H in game units (1 unit = 67.2 m), measured in the ship's own frame;
        /// lengthM is the length in metres from the unit's ini (fallback: the game's collider bounds).
        /// Compartments.getBounds() is a world-space box taken at spawn, so it is not used for beam and height.
        /// </summary>
        public static void ShipDimensions(Compartments c, out float L, out float W, out float H, out float lengthM)
        {
            if (DimCache.TryGetValue(c, out var d)) { L = d[0]; W = d[1]; H = d[2]; lengthM = d[3]; return; }
            var b = c.getBounds();
            var ob = c._baseObject;
            var obp = ob != null ? ob._obp : null;
            lengthM = obp != null && obp._length > 1f ? obp._length : b.size.z * Constants.UNITY_TO_METER;
            L = Mathf.Max(lengthM * Constants.METER_TO_UNITY, 0.01f);
            W = b.size.x; H = b.size.y;
            try
            {
                Transform root = obp != null && obp._rigidbody != null ? obp._rigidbody.transform : ((Component)ob).transform;
                Matrix4x4 w2r = root.worldToLocalMatrix;
                float x0 = float.MaxValue, x1 = float.MinValue, y0 = float.MaxValue, y1 = float.MinValue;
                foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    var mesh = mf.sharedMesh;
                    if (mesh == null || mf.GetComponent<MeshRenderer>() == null) continue;
                    var owner = mf.GetComponentInParent<ObjectBase>(true);
                    if (owner != null && owner != ob) continue;
                    Matrix4x4 M = w2r * mf.transform.localToWorldMatrix;
                    Vector3 cc = mesh.bounds.center, e = mesh.bounds.extents;
                    float zx0 = float.MaxValue, zx1 = float.MinValue, xa = float.MaxValue, xb = float.MinValue, ya = float.MaxValue, yb = float.MinValue;
                    for (int i = 0; i < 8; i++)
                    {
                        var q = M.MultiplyPoint3x4(new Vector3(cc.x + ((i & 1) != 0 ? e.x : -e.x), cc.y + ((i & 2) != 0 ? e.y : -e.y), cc.z + ((i & 4) != 0 ? e.z : -e.z)));
                        zx0 = Mathf.Min(zx0, q.z); zx1 = Mathf.Max(zx1, q.z);
                        xa = Mathf.Min(xa, q.x); xb = Mathf.Max(xb, q.x);
                        ya = Mathf.Min(ya, q.y); yb = Mathf.Max(yb, q.y);
                    }
                    if (zx1 - zx0 > 1.6f * L || xb - xa > L) continue; // not part of the ship (water planes, effects)
                    x0 = Mathf.Min(x0, xa); x1 = Mathf.Max(x1, xb); y0 = Mathf.Min(y0, ya); y1 = Mathf.Max(y1, yb);
                }
                if (x1 > x0) W = x1 - x0;
                if (y1 > y0) H = y1 - y0;
            }
            catch { }
            W = Mathf.Clamp(W, 0.05f * L, 0.4f * L);
            H = Mathf.Clamp(H, 0.03f * L, 0.6f * L);
            DimCache.Add(c, new[] { L, W, H, lengthM });
        }

        /// <summary>Roll in degrees, positive = port side down.</summary>
        public static float RollOf(Transform tr) => SinkController.RollOf(tr);

        /// <summary>Pitch in degrees, positive = bow down.</summary>
        public static float PitchOf(Transform tr) => SinkController.PitchOf(tr);

        public static float Ease(float x) => SinkController.Ease(x);

        /// <summary>Angular velocity controller used by the plugin (returns rad/s²).</summary>
        public static float AssistAccel(float errDeg, float rateRad, float damping, float sizeFactor, float dt, ref float integ, float maxA)
            => SinkController.Controller(errDeg, rateRad, damping, sizeFactor, dt, ref integ, maxA);

        /// <summary>Vertical velocity controller used by the float assist (returns an acceleration, game units/s²).</summary>
        public static float FloatAccel(float errY, float vy, float damping, float dt, ref float integ, float maxA)
            => SinkController.VerticalAccel(errY, vy, damping, dt, ref integ, maxA);

        public static float FloatAssist => Plugin.FloatAssist.Value;
        public static float HoldTimeScale => Plugin.HoldTimeScale.Value;
        public static float FinalPlungePull => Plugin.FinalPlungePull.Value;

        public static float MaxAssistAccel => Plugin.MaxAssistAccel.Value * Plugin.AssistStrength.Value;
        public static float TimeScale => Plugin.TimeScale.Value;
        public static float PlungeMin => Plugin.PlungeMin.Value;
        public static float PlungeMax => Plugin.PlungeMax.Value;
    }
}
