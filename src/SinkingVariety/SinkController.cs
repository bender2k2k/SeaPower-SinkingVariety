using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SeaPower;
using UnityEngine;

namespace SinkingVariety
{
    /// <summary>
    /// Stato dell'affondamento di una singola nave.
    /// </summary>
    internal sealed class SinkState
    {
        public Scenario Scenario;
        public double StartTime;
        public int Side;          // +1 = si corica su babordo (rollio positivo), -1 = tribordo
        public int End;           // +1 = prua sotto, -1 = poppa sotto
        public float SizeFactor;  // durate: 1 = nave di ~120 m
        public float Length, Width, Height; // game units (1 unit = 67.2 m)
        public float LengthM;               // metres

        // Parametri dello scenario (gradi, secondi)
        public float RollStart, PitchStart;
        public float RollFinal, PitchInitial, PitchFinal;
        public float T1, THold, T2;
        public float TRelease;    // until then the ship is held near the surface (float assist)
        public float Y0, YDrop;   // float assist: root height at the start and how much it may sink meanwhile
        public float VertI;
        public float CutZ;        // BreakInTwo: posizione del taglio (z locale, + = prua)
        public float RefZ = float.NaN, StubLen; // BreakInTwo: centre and length of the stern section (local z)
        public int Seed;

        // 0.4.0 settling phase: after the killing blow she settles slowly and almost level; the ending starts after it
        public int Phase;                     // 0 = settling, 1 = the chosen ending
        public float TSettle, SettleRoll, SettlePitch, SettleY0, SettleDepth;
        public float SideAsym, EndAsym;
        public int Precursors;
        public float SnapUntil;               // ending time until which the pitch is not steered (break in two)
        public bool Immediate;                // catastrophic explosion: she breaks at once and goes fast
        public bool Ram;                      // 0.4.1: torn apart by a ram: at once, but no explosion and normal times
        public StubFate Stub;                 // what the stern section (the original ship) does after the break
        public float PullBoost = 1f;
        public float AwashDropU;              // 0.4.2: how far below her waterline she settles when swamped (game units)

        // Controllori
        public float RollUnwrapped;
        public bool RollInit;
        public float RollI, PitchI;

        public bool Released;
        public string Name;
        public string Reason;
    }

    /// <summary>0.4.0: fate of a broken section (the stern section is the original ship).</summary>
    internal enum StubFate { Rise, Plunge, Capsize, List, LongFloat }

    internal static class SinkController
    {
        private static readonly ConditionalWeakTable<Compartments, SinkState> States = new ConditionalWeakTable<Compartments, SinkState>();
        private static readonly List<WeakReference<Compartments>> Active = new List<WeakReference<Compartments>>();

        private const float Deg = Mathf.Rad2Deg;
        private const float Rad = Mathf.Deg2Rad;

        // ------------------------------------------------------------------ avvio

        public static void OnSinkStarted(Compartments c)
        {
            if (!Plugin.Enabled.Value) return;
            try
            {
                var ob = c._baseObject;
                if (ob == null || !(ob is Vessel) || ob is Submarine) return;
                var obp = ob._obp;
                if (obp == null || obp._rigidbody == null) return;
                if (obp._unitRoles.Contains(ObjectBaseParameters.UnitRoles.LifeRaft) ||
                    obp._unitRoles.Contains(ObjectBaseParameters.UnitRoles.SeaMine) ||
                    obp._unitRoles.Contains(ObjectBaseParameters.UnitRoles.Deco))
                    return;
                if (c._compartmentsCount < 5 || c._portCompartments == null || c._starboardCompartments == null) return;

                States.Remove(c);
                var s = Choose(c, ob);
                States.Add(c, s);
                Active.Add(new WeakReference<Compartments>(c));

                bool settle = Plugin.SettleEnabled.Value && !s.Immediate && SetupSettling(c, ob, s);
                if (!settle)
                {
                    s.Phase = 1;
                    ApplyInitialConditions(c, obp._rigidbody, s);
                    if (s.Scenario == Scenario.BreakInTwo) Snap(obp._rigidbody, ((Component)ob).transform, s);
                }

                string line = $"[Sink] {s.Name}: {s.Scenario} side={s.Side} end={s.End} " +
                              $"L={s.LengthM:0}m size={s.SizeFactor:0.00} T1={s.T1:0}s hold={s.THold:0}s T2={s.T2:0}s " +
                              $"roll={s.RollFinal:0}° pitch={s.PitchInitial:0}/{s.PitchFinal:0}° ({s.Reason})" +
                              (s.Phase == 0 ? $"; settling {s.TSettle:0}s first, {s.SettleDepth * Constants.UNITY_TO_METER:0.0} m down, roll {s.SettleRoll:0}° pitch {s.SettlePitch:0}°" : "");
                FileLog.Write(line);
                if (Plugin.VerboseLog.Value)
                    Plugin.Log.LogInfo($"[Sink] {s.Name}: {s.Scenario} side={s.Side} end={s.End} " +
                                       $"L={s.LengthM:0}m size={s.SizeFactor:0.00} T1={s.T1:0}s hold={s.THold:0}s T2={s.T2:0}s " +
                                       $"roll={s.RollFinal:0}° pitch={s.PitchInitial:0}/{s.PitchFinal:0}° ({s.Reason})");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("OnSinkStarted: " + ex);
                FileLog.Write("ERROR OnSinkStarted: " + ex);
            }
        }

        public static void Forget(Compartments c) => States.Remove(c);

        // ------------------------------------------------------------------ scelta

        private static float FloodOf(FloodingCompartment fc)
        {
            try { return fc._currentFloodingValue; }
            catch { return fc._currentFlooding; }
        }

        private static SinkState Choose(Compartments c, ObjectBase ob)
        {
            SinkingApi.ShipDimensions(c, out float dimL, out float dimW, out float dimH, out float lengthM);
            var s = new SinkState
            {
                StartTime = GameTime.missionElapsedTime,
                Length = dimL,   // game units
                Width = dimW,
                Height = dimH,
                LengthM = lengthM,
                Name = SafeName(ob),
            };
            // le dimensioni del gioco sono in unità Unity (1 unità = 67,2 m)
            s.SizeFactor = Mathf.Clamp(s.LengthM / 120f, 0.6f, 2.5f) * Plugin.TimeScale.Value;

            // Dove è entrata l'acqua
            float port = 0f, stbd = 0f, fwd = 0f, aft = 0f;
            int n = c._compartmentsCount;
            for (int i = 0; i < n; i++)
            {
                // _currentFloodingValue is what the buoyancy uses (Alternative Damage Model skews it port/starboard)
                float p = FloodOf(c._portCompartments[i]);
                float q = FloodOf(c._starboardCompartments[i]);
                port += p; stbd += q;
                if (i <= 1) fwd += p + q;
                if (i >= n - 2) aft += p + q;
            }
            float total = port + stbd + 1f;
            float sideAsym = (port - stbd) / total;   // >0: più acqua a babordo
            float endAsym = (fwd - aft) / total;      // >0: più acqua a prua

            Transform tr = ((Component)ob).transform;
            float roll = RollOf(tr);
            float pitch = PitchOf(tr);
            s.RollStart = roll;
            s.SideAsym = sideAsym;
            s.EndAsym = endAsym;
            s.PitchStart = pitch;

            // Seme: deterministico se c'è il multiplayer (host e client devono vedere la stessa cosa)
            int seed = Plugin.MultiplayerPresent
                ? unchecked(ob.UniqueID * 7919 + StableHash(s.Name))
                : unchecked(System.Environment.TickCount ^ (ob.UniqueID * 7919));
            var rnd = new System.Random(seed);
            s.Seed = seed;

            // Fattore taglia: le navi grandi non si capovolgono quasi mai
            float disp = Mathf.Max(c._displacement, 1f);
            float capsizeSize = disp < 1500f ? 1.6f : disp < 5000f ? 1.0f : disp < 12000f ? 0.6f : disp < 25000f ? 0.3f : 0.1f;
            float listSize = disp > 25000f ? 1.3f : 1f;

            float wEven = Plugin.WEven.Value;
            float wList = Plugin.WList.Value * listSize;
            float wCap = Plugin.WCapsize.Value * capsizeSize;
            float wBow = Plugin.WBow.Value;
            float wStern = Plugin.WStern.Value;
            // Rottura in due: il modulo fornisce una probabilità che dipende dalla causa dell'affondamento
            float pBreak = 0f;
            string breakWhy = null;
            try
            {
                if (SinkingApi.BreakHandler != null && SinkingApi.BreakChance != null)
                {
                    pBreak = Mathf.Clamp01(SinkingApi.BreakChance(c));
                    breakWhy = SinkingApi.BreakReason?.Invoke(c);
                }
            }
            catch (Exception ex) { FileLog.Write("ERROR BreakChance: " + ex.Message); }

            if (Plugin.UseDamageForChoice.Value)
            {
                float sa = Mathf.Abs(sideAsym), ea = Mathf.Abs(endAsym);
                wList *= 1f + 4f * sa + Mathf.Abs(roll) / 10f;
                wCap *= 1f + 3f * sa + Mathf.Abs(roll) / 15f;
                wBow *= 1f + 5f * Mathf.Max(endAsym, 0f) + Mathf.Max(pitch, 0f) / 2f;
                wStern *= 1f + 5f * Mathf.Max(-endAsym, 0f) + Mathf.Max(-pitch, 0f) / 2f;
                // Allagamento molto uniforme: più probabile l'affondamento dritto
                if (sa < 0.05f && ea < 0.05f) wEven *= 1.5f;

                // 0.3.3: when the water is clearly at one end (or on one side) that evidence dominates,
                // so the other kinds of sinking become rare instead of keeping their base share.
                float eDom = Mathf.Clamp01((ea - 0.15f) / 0.35f);
                float sDom = Mathf.Clamp01((sa - 0.15f) / 0.35f);
                float endDom = eDom * (1f - sDom);
                float sideDom = sDom * (1f - eDom);
                float kSide = Mathf.Lerp(1f, 0.15f, endDom);
                wList *= kSide;
                wCap *= kSide;
                wEven *= Mathf.Lerp(1f, 0.3f, endDom);
                if (endAsym > 0f) wStern *= Mathf.Lerp(1f, 0.3f, endDom);
                else wBow *= Mathf.Lerp(1f, 0.3f, endDom);
                float kEnd = Mathf.Lerp(1f, 0.3f, sideDom);
                wBow *= kEnd;
                wStern *= kEnd;
                wEven *= Mathf.Lerp(1f, 0.3f, sideDom);
            }

            Scenario sc = Plugin.ForceScenario.Value;
            if (sc == Scenario.Random)
            {
                float rb = (float)rnd.NextDouble(); // estratto sempre, così la sequenza casuale non cambia con o senza modulo
                if (pBreak > 0f && rb < pBreak)
                {
                    sc = Scenario.BreakInTwo;
                }
                else
                {
                    float sum = wEven + wList + wCap + wBow + wStern;
                    float r = (float)rnd.NextDouble() * Mathf.Max(sum, 0.0001f);
                    if ((r -= wEven) < 0f) sc = Scenario.EvenKeel;
                    else if ((r -= wList) < 0f) sc = Scenario.List;
                    else if ((r -= wCap) < 0f) sc = Scenario.Capsize;
                    else if ((r -= wBow) < 0f) sc = Scenario.Bow;
                    else sc = Scenario.Stern;
                }
                s.Reason = $"side asymmetry {sideAsym:+0.00;-0.00}, end asymmetry {endAsym:+0.00;-0.00}, roll {roll:0}°, pitch {pitch:0}°, displacement {disp:0} t" +
                           (SinkingApi.BreakHandler != null ? $"; break chance {pBreak:P0}{(breakWhy != null ? " (" + breakWhy + ")" : "")}" : "");
            }
            else s.Reason = "forced by config";
            // 0.4.2: a unit may declare its own fate ([SinkingVariety] Fate=Awash): wooden galleys swamp and float awash
            try
            {
                var obp0 = ob._obp;
                string folder = string.IsNullOrEmpty(obp0._objectIniFolder) ? "vessels" : obp0._objectIniFolder;
                var uini = Utils.openIniFile("/" + folder, "/" + obp0._objectIniName + ".ini", false);
                if (uini != null && uini.doesSectionExist("SinkingVariety") && Plugin.ForceScenario.Value == Scenario.Random &&
                    string.Equals(uini.readValue("SinkingVariety", "Fate", "", performLogging: false), "Awash", StringComparison.OrdinalIgnoreCase))
                {
                    float keepBreak = uini.readValue("SinkingVariety", "AwashBreakChance", 0.25f, performLogging: false);
                    s.AwashDropU = uini.readValue("SinkingVariety", "AwashDepth", 1.4f, performLogging: false) * Constants.METER_TO_UNITY;
                    if (!(sc == Scenario.BreakInTwo && rnd.NextDouble() < keepBreak)) { sc = Scenario.Awash; s.Reason += "; swamped: she stays awash"; }
                }
            }
            catch (Exception ex) { FileLog.Write("ERROR fate from ini: " + ex.Message); }
            if (sc == Scenario.BreakInTwo && SinkingApi.BreakHandler == null)
            {
                sc = Scenario.Bow;
                s.Reason += " (Break in Two module not installed: using Bow)";
            }
            s.Scenario = sc;

            // Lato: dove c'è più acqua, altrimenti dove è già inclinata, altrimenti a caso
            if (Mathf.Abs(sideAsym) > 0.03f) s.Side = sideAsym > 0f ? 1 : -1;
            else if (Mathf.Abs(roll) > 2f) s.Side = roll > 0f ? 1 : -1;
            else s.Side = rnd.Next(2) == 0 ? 1 : -1;

            s.End = sc == Scenario.Stern ? -1 : (sc == Scenario.Bow || sc == Scenario.BreakInTwo) ? 1
                : (Mathf.Abs(endAsym) > 0.03f ? (endAsym > 0f ? 1 : -1) : (rnd.Next(2) == 0 ? 1 : -1));

            float R(float a, float b2) => a + (float)rnd.NextDouble() * (b2 - a);
            float sf = s.SizeFactor;
            float hold = Plugin.HoldTimeScale.Value;
            s.Y0 = Mathf.Clamp(((Component)ob).transform.position.y, -0.3f * s.Height, 0.1f * s.Height);
            switch (sc)
            {
                case Scenario.List:
                    s.RollFinal = s.Side * R(Plugin.ListMin.Value, Plugin.ListMax.Value);
                    s.PitchInitial = 0f;
                    s.PitchFinal = s.End * R(3f, 12f);
                    s.T1 = R(45f, 80f) * sf;
                    s.THold = R(30f, 80f) * sf * hold;          // lying on her side, still afloat
                    s.TRelease = s.T1 + s.THold;
                    s.YDrop = 0.03f * s.Length;
                    break;
                case Scenario.Capsize:
                    s.RollFinal = s.Side * R(170f, 182f);
                    s.PitchFinal = s.End * R(25f, 50f);
                    s.T1 = R(30f, 55f) * sf;
                    s.THold = R(60f, 150f) * sf * hold;         // floating keel-up
                    s.T2 = R(40f, 70f) * sf;
                    s.TRelease = s.T1 + s.THold + 0.5f * s.T2;
                    s.YDrop = 0f;
                    break;
                case Scenario.Bow:
                case Scenario.Stern:
                    s.RollFinal = s.Side * R(0f, 12f);
                    s.PitchInitial = s.End * R(15f, 25f);
                    s.PitchFinal = s.End * R(Plugin.PlungeMin.Value, Plugin.PlungeMax.Value) * (sc == Scenario.Stern ? 0.9f : 1f);
                    s.T1 = R(25f, 45f) * sf;
                    s.T2 = R(30f, 60f) * sf;
                    s.THold = R(15f, 40f) * sf * hold;          // "Titanic": the other end high in the air
                    s.TRelease = s.T1 + s.T2 + s.THold;
                    s.YDrop = 0.08f * s.Length;
                    break;
                case Scenario.Awash:
                    s.RollFinal = s.Side * R(4f, 14f);
                    s.PitchInitial = 0f;
                    s.PitchFinal = s.End * R(1f, 5f);
                    s.T1 = R(40f, 90f) * sf;
                    s.THold = float.MaxValue;
                    s.TRelease = float.MaxValue;
                    s.YDrop = s.AwashDropU;
                    break;
                case Scenario.BreakInTwo:
                {
                    // Il troncone di poppa resta la nave originale: affonda dalla parte del taglio (prua giù)
                    s.RollFinal = s.Side * R(0f, 15f);
                    s.PitchInitial = R(20f, 30f);
                    s.PitchFinal = R(Plugin.PlungeMin.Value, Plugin.PlungeMax.Value);
                    s.T1 = R(10f, 20f) * sf;
                    s.T2 = R(25f, 50f) * sf;
                    s.THold = R(10f, 30f) * sf * hold;          // stern section standing up before she goes
                    s.TRelease = s.T1 + s.T2 + s.THold;
                    s.YDrop = 0.06f * s.Length;
                    // Taglio: nella sezione centrale più allagata (1..3), con un po' di variazione
                    int best = 2; float bestF = -1f;
                    for (int i = 1; i <= 3 && i < n; i++)
                    {
                        float f = c._portCompartments[i]._currentFlooding + c._starboardCompartments[i]._currentFlooding;
                        if (f > bestF + 1f) { bestF = f; best = i; }
                    }
                    float Lc = c.getBounds().size.z; float zc = 0.5f * Lc - Lc * (0.5f + best) / 5f; // section centre, exactly as in Compartments.Init
                    s.CutZ = Mathf.Clamp(0.6f * zc + R(-0.06f, 0.06f) * s.Length, -0.22f * s.Length, 0.22f * s.Length);
                    // Se il modulo sa dove è avvenuto il colpo decisivo, il taglio va lì
                    try
                    {
                        if (SinkingApi.BreakCut != null)
                        {
                            float z = SinkingApi.BreakCut(c, s.CutZ);
                            if (!float.IsNaN(z)) s.CutZ = Mathf.Clamp(z + R(-0.03f, 0.03f) * s.Length, -0.3f * s.Length, 0.3f * s.Length);
                        }
                    }
                    catch (Exception ex) { FileLog.Write("ERROR BreakCut: " + ex.Message); }
                    // Catastrophic explosion (Hood, Invincible): she breaks at once, no settling
                    try
                    {
                        float pi = SinkingApi.BreakImmediateChance != null ? Mathf.Clamp01(SinkingApi.BreakImmediateChance(c)) : 0f;
                        s.Immediate = pi > 0f && new System.Random(unchecked(seed ^ 0x1A3D)).NextDouble() < pi;
                        if (s.Immediate) s.Reason += "; breaks at once";
                    }
                    catch (Exception ex) { FileLog.Write("ERROR BreakImmediateChance: " + ex.Message); }
                    // 0.4.1: torn apart by a ram (asked by another mod): at once, without the catastrophe
                    try
                    {
                        if (SinkingApi.BreakIsRamFor != null && SinkingApi.BreakIsRamFor(c))
                        {
                            s.Ram = true;
                            s.Immediate = true;
                            s.Reason = s.Reason.Replace("; breaks at once", "") + "; torn apart at once";
                        }
                    }
                    catch (Exception ex) { FileLog.Write("ERROR BreakIsRamFor: " + ex.Message); }
                    break;
                }
            }
            return s;
        }

        // ------------------------------------------------------------------ condizioni iniziali

        private static void ApplyInitialConditions(Compartments c, Rigidbody rb, SinkState s)
        {
            if (s.Scenario == Scenario.EvenKeel || s.Scenario == Scenario.Awash) return;
            int n = c._compartmentsCount;
            if (s.Scenario == Scenario.BreakInTwo)
            {
                SetupStubFate(c, s);
                bool ok = false;
                SinkingApi.BreakIsImmediate = s.Immediate && !s.Ram;
                SinkingApi.BreakIsRam = s.Ram;
                try { ok = SinkingApi.BreakHandler(c, s.CutZ, s.Seed); }
                catch (Exception ex) { FileLog.Write("ERROR BreakHandler: " + ex); }
                if (!ok)
                {
                    FileLog.Write($"[Sink] {s.Name}: break failed, using Bow");
                    s.Scenario = Scenario.Bow;
                    s.Reason += " (break failed)";
                }
            }
            float bias = Plugin.FloodBias.Value;
            Vector3 com = rb.centerOfMass;

            switch (s.Scenario)
            {
                case Scenario.List:
                case Scenario.Capsize:
                {
                    // Lato basso: babordo se Side=+1
                    var low = s.Side > 0 ? c._portCompartments : c._starboardCompartments;
                    var high = s.Side > 0 ? c._starboardCompartments : c._portCompartments;
                    for (int i = 0; i < n; i++)
                    {
                        low[i]._floodingRate = Mathf.Max(low[i]._floodingRate, low[i]._maxFloodingRate * 0.5f * bias);
                        low[i]._currentFlooding += 25f * bias;
                        high[i]._floodingRate *= Mathf.Lerp(1f, 0.3f, Mathf.Clamp01(bias));
                    }
                    // Babordo = -x locale
                    com.x += -s.Side * 0.18f * s.Width * Mathf.Min(bias, 1.5f);
                    if (s.Scenario == Scenario.Capsize)
                        com.y += 0.25f * s.Height; // baricentro alto: la nave diventa instabile
                    break;
                }
                case Scenario.Bow:
                case Scenario.Stern:
                {
                    int a = s.End > 0 ? 0 : n - 2;
                    int b = s.End > 0 ? 1 : n - 1;
                    for (int i = 0; i < n; i++)
                    {
                        bool sunkEnd = i >= a && i <= b;
                        foreach (var fc in new[] { c._portCompartments[i], c._starboardCompartments[i] })
                        {
                            if (sunkEnd)
                            {
                                fc._floodingRate = Mathf.Max(fc._floodingRate, fc._maxFloodingRate * 0.6f * bias);
                                fc._currentFlooding += 40f * bias;
                            }
                            else
                            {
                                fc._floodingRate *= Mathf.Lerp(1f, 0.25f, Mathf.Clamp01(bias));
                            }
                        }
                    }
                    // Prua = +z locale
                    com.z += s.End * 0.12f * s.Length * Mathf.Min(bias, 1.5f);
                    break;
                }
                case Scenario.BreakInTwo:
                {
                    // Le sezioni a prua del taglio non esistono più: niente galleggiamento lì
                    for (int i = 0; i < n; i++)
                    {
                        float Lc = c.getBounds().size.z; float zc = 0.5f * Lc - Lc * (0.5f + i) / 5f;
                        foreach (var fc in new[] { c._portCompartments[i], c._starboardCompartments[i] })
                        {
                            if (zc > s.CutZ - 0.05f * s.Length)
                            {
                                fc._currentFlooding = fc._maxFlooding * 10f;
                                fc._floodingRate = fc._maxFloodingRate;
                            }
                            else
                            {
                                // the stern section's own flooding follows her fate
                                float k = s.Stub == StubFate.Plunge ? 0.5f : s.Stub == StubFate.LongFloat ? 0.03f : 0.15f;
                                if (s.Stub == StubFate.LongFloat) fc._floodingRate = Mathf.Min(fc._floodingRate, fc._maxFloodingRate * k);
                                else fc._floodingRate = Mathf.Max(fc._floodingRate, fc._maxFloodingRate * k);
                            }
                        }
                    }
                    // Baricentro al centro del troncone di poppa
                    float aftCentre = 0.5f * (s.CutZ - 0.5f * s.Length);
                    com.z = Mathf.Lerp(com.z, aftCentre, 0.7f);
                    // 0.3.4: the float assist holds the stern section's own centre at the surface, not the
                    // origin of the whole ship (which lies at or beyond the break and lifted the stern clear)
                    s.RefZ = aftCentre;
                    s.StubLen = Mathf.Max(s.CutZ + 0.5f * s.Length, 0.1f * s.Length);
                    break;
                }
            }
            rb.centerOfMass = com;
            rb.WakeUp();
        }

        // ------------------------------------------------------------------ 0.4.0: settling phase

        /// <summary>
        /// Sets up the settling phase. Returns false when it makes no sense (she is already rolling over).
        /// </summary>
        private static bool SetupSettling(Compartments c, ObjectBase ob, SinkState s)
        {
            if (c._capSized || Mathf.Abs(s.RollStart) > 45f || Mathf.Abs(s.PitchStart) > 20f) return false;
            var rnd = new System.Random(unchecked(s.Seed ^ 0x5E771E));
            float R(float a, float b) => a + (float)rnd.NextDouble() * (b - a);
            // A ship that has been flooding for a while (sinking started by the flooding itself) has already settled in part
            float flood = 0f;
            try { flood = c.FloodingPercentage; } catch { }
            float done = Mathf.Lerp(1f, 0.4f, Mathf.Clamp01((flood - 20f) / 40f));
            s.TSettle = R(60f, 130f) * s.SizeFactor * Plugin.SettleTimeScale.Value * done;
            if (s.TSettle < 5f) return false;
            // The water spreads through the ship: she straightens up a little and lists or trims only slightly
            s.SettleRoll = Mathf.Clamp(0.5f * s.RollStart + 20f * s.SideAsym + R(-1.5f, 1.5f), -8f, 8f);
            s.SettlePitch = s.Scenario == Scenario.BreakInTwo
                ? Mathf.Clamp(0.3f * s.PitchStart + R(-1f, 1f), -3f, 3f)          // sagging amidships
                : Mathf.Clamp(0.5f * s.PitchStart + 8f * s.EndAsym + R(-1f, 1f), -5f, 5f);
            s.SettleY0 = Mathf.Clamp(((Component)ob).transform.position.y, -0.3f * s.Height, 0.1f * s.Height);
            s.SettleDepth = Plugin.SettleDepth.Value * s.Length * done;
            s.Phase = 0;
            return true;
        }

        private static void Settle(Compartments c, Rigidbody rb, Transform tr, SinkState s, float t, float pitch)
        {
            float dt = Mathf.Max(Time.fixedDeltaTime, 0.001f);
            float strength = Plugin.AssistStrength.Value;
            float g = Physics.gravity.magnitude;
            if (strength > 0f)
            {
                float maxA = Plugin.MaxAssistAccel.Value * strength;
                float e = Ease(t / Mathf.Max(0.5f * s.TSettle, 1f));
                float rollT = Mathf.Lerp(s.RollStart, s.SettleRoll, e);
                float pitchT = Mathf.Lerp(s.PitchStart, s.SettlePitch, e);
                Vector3 rollAxis = tr.forward;
                float aRoll = Controller(rollT - s.RollUnwrapped, Vector3.Dot(rb.angularVelocity, rollAxis), rb.angularDamping, s.SizeFactor, dt, ref s.RollI, maxA);
                Vector3 pitchAxis = Vector3.Cross(Vector3.up, tr.forward);
                float aPitch = 0f;
                if (pitchAxis.sqrMagnitude > 0.01f)
                {
                    pitchAxis.Normalize();
                    aPitch = Controller(pitchT - pitch, Vector3.Dot(rb.angularVelocity, pitchAxis), rb.angularDamping, s.SizeFactor, dt, ref s.PitchI, maxA);
                }
                rb.AddTorque(rollAxis * aRoll + pitchAxis * aPitch, ForceMode.Acceleration);
            }
            // Slow, steady loss of freeboard, whatever the game's flooding does meanwhile
            float yT = s.SettleY0 - s.SettleDepth * Ease(t / Mathf.Max(s.TSettle, 1f));
            rb.AddForce(Vector3.up * VerticalAccel(yT - tr.position.y, rb.linearVelocity.y, rb.linearDamping, dt, ref s.VertI, g), ForceMode.Acceleration);

            // Break in two: the hull gives way a few seconds before she breaks
            if (s.Scenario == Scenario.BreakInTwo && SinkingApi.BreakPrecursor != null)
            {
                float left = s.TSettle - t;
                if ((s.Precursors == 0 && left < 9f) || (s.Precursors == 1 && left < 3.5f))
                {
                    s.Precursors++;
                    try { SinkingApi.BreakPrecursor(c, s.CutZ); }
                    catch (Exception ex) { FileLog.Write("ERROR BreakPrecursor: " + ex.Message); }
                }
            }
        }

        /// <summary>End of the settling phase: she has lost her stability and the chosen ending starts.</summary>
        private static void StartEnding(Compartments c, Rigidbody rb, Transform tr, SinkState s)
        {
            s.Phase = 1;
            s.StartTime = GameTime.missionElapsedTime;
            s.RollStart = s.RollUnwrapped;
            s.PitchStart = PitchOf(tr);
            s.RollI = s.PitchI = s.VertI = 0f;
            s.Y0 = Mathf.Clamp(tr.position.y, -0.3f * s.Height - s.SettleDepth, 0.1f * s.Height);
            // Stability is gone: the roll-over or the plunge comes faster than from an intact ship
            s.T1 *= 0.7f;
            s.T2 *= 0.85f;
            switch (s.Scenario)
            {
                case Scenario.List: s.TRelease = s.T1 + s.THold; break;
                case Scenario.Capsize: s.TRelease = s.T1 + s.THold + 0.5f * s.T2; break;
                case Scenario.Bow:
                case Scenario.Stern:
                case Scenario.BreakInTwo: s.TRelease = s.T1 + s.T2 + s.THold; break;
                case Scenario.Awash: s.TRelease = float.MaxValue; s.Y0 = s.SettleY0; break;   // the drop is measured from her own waterline
            }
            if (s.Scenario == Scenario.EvenKeel)
            {
                FileLog.Write($"[Sink] {s.Name}: settled, she goes down on an even keel");
                return;
            }
            ApplyInitialConditions(c, rb, s);
            if (s.Scenario == Scenario.BreakInTwo) Snap(rb, tr, s);
            FileLog.Write($"[Sink] {s.Name}: settled after {s.TSettle:0}s, now {s.Scenario} (roll {s.RollStart:0}°, pitch {s.PitchStart:0}°)");
        }

        /// <summary>
        /// 0.4.0: what the stern section (the original ship) does after the break, chosen on her own: a section
        /// already full of water tends to go down at once, a dry one to stay afloat; a catastrophic explosion
        /// makes the quick plunge and the "tombstone" more likely.
        /// </summary>
        private static void SetupStubFate(Compartments c, SinkState s)
        {
            var rnd = new System.Random(unchecked(s.Seed ^ 0x57B));
            float R(float a, float b) => a + (float)rnd.NextDouble() * (b - a);
            int n = c._compartmentsCount;
            float Lc = c.getBounds().size.z, sum = 0f; int cnt = 0;
            for (int i = 0; i < n; i++)
            {
                float zc = 0.5f * Lc - Lc * (0.5f + i) / 5f;
                if (zc > s.CutZ) continue;
                sum += Mathf.Clamp01(c._portCompartments[i]._currentFlooding / Mathf.Max(c._portCompartments[i]._maxFlooding, 1f));
                sum += Mathf.Clamp01(c._starboardCompartments[i]._currentFlooding / Mathf.Max(c._starboardCompartments[i]._maxFlooding, 1f));
                cnt += 2;
            }
            float f = cnt > 0 ? sum / cnt : 0.3f;
            float disp = Mathf.Max(c._displacement, 1f);
            float wRise = 40f * (1f + 0.5f * f), wPlunge = 20f * (1f + 3f * f), wCap = 15f * (disp > 25000f ? 0.3f : 1f), wList = 10f;
            float wLong = 15f * Mathf.Max(0.1f, 1f - 1.5f * f);
            if (s.Ram) { wPlunge *= 0.5f; wRise *= 0.7f; wLong *= 2.5f; wList *= 1.5f; }   // a torn hull: the stern floats on for a while
            else if (s.Immediate) { wPlunge *= 2f; wRise *= 1.5f; wLong *= 0.3f; wCap *= 0.6f; wList *= 0.6f; }
            float r = (float)rnd.NextDouble() * (wRise + wPlunge + wCap + wList + wLong);
            s.Stub = (r -= wRise) < 0f ? StubFate.Rise : (r -= wPlunge) < 0f ? StubFate.Plunge : (r -= wCap) < 0f ? StubFate.Capsize
                   : (r -= wList) < 0f ? StubFate.List : StubFate.LongFloat;

            float sf = s.SizeFactor, hold = Plugin.HoldTimeScale.Value;
            float k = s.Ram ? 1f : s.Immediate ? 0.6f : s.Phase == 1 && s.TSettle > 0f ? 0.8f : 1f;
            s.PullBoost = 1f;
            switch (s.Stub)
            {
                case StubFate.Plunge:
                    s.RollFinal = s.Side * R(0f, 12f);
                    s.PitchInitial = R(30f, 40f);
                    s.PitchFinal = R(60f, 85f);
                    s.T1 = R(5f, 10f) * sf * k; s.T2 = R(12f, 25f) * sf * k; s.THold = R(0f, 6f) * sf * hold * k;
                    s.TRelease = s.T1 + s.T2 + s.THold;
                    s.YDrop = 0.12f * s.Length;
                    s.PullBoost = 2.5f;
                    break;
                case StubFate.Capsize:
                    s.RollFinal = s.Side * R(165f, 182f);
                    s.PitchFinal = R(20f, 45f);
                    s.T1 = R(20f, 40f) * sf * k; s.THold = R(40f, 100f) * sf * hold * k; s.T2 = R(30f, 60f) * sf * k;
                    s.TRelease = s.T1 + s.THold + 0.5f * s.T2;
                    s.YDrop = 0f;
                    break;
                case StubFate.List:
                    s.RollFinal = s.Side * R(70f, 100f);
                    s.PitchFinal = R(10f, 25f);
                    s.T1 = R(25f, 45f) * sf * k; s.THold = R(30f, 70f) * sf * hold * k; s.T2 = 0f;
                    s.TRelease = s.T1 + s.THold;
                    s.YDrop = 0.03f * s.Length;
                    break;
                case StubFate.LongFloat:
                    s.RollFinal = s.Side * R(0f, 10f);
                    s.PitchInitial = R(4f, 12f);
                    s.PitchFinal = R(Plugin.PlungeMin.Value, Plugin.PlungeMax.Value);
                    s.T1 = R(15f, 30f) * sf * k; s.THold = R(180f, 420f) * Mathf.Sqrt(sf) * hold; s.T2 = R(30f, 60f) * sf * k;
                    s.TRelease = s.T1 + s.THold + 0.5f * s.T2;
                    s.YDrop = 0.04f * s.Length;
                    break;
                default:
                    s.RollFinal = s.Side * R(0f, 15f);
                    s.PitchInitial = R(20f, 30f);
                    s.PitchFinal = R(Plugin.PlungeMin.Value, Plugin.PlungeMax.Value);
                    s.T1 = R(10f, 20f) * sf * k; s.T2 = R(25f, 50f) * sf * k; s.THold = R(10f, 30f) * sf * hold * k;
                    s.TRelease = s.T1 + s.T2 + s.THold;
                    s.YDrop = 0.06f * s.Length;
                    break;
            }
            FileLog.Write($"[Break] {s.Name}: stern section {StubText(s.Stub)} (water aft of the break {f:P0}{(s.Ram ? ", rammed" : s.Immediate ? ", catastrophic" : "")})");
        }

        internal static string StubText(StubFate f)
        {
            switch (f)
            {
                case StubFate.Plunge: return "goes down at once";
                case StubFate.Capsize: return "capsizes and floats keel-up";
                case StubFate.List: return "rolls onto her side";
                case StubFate.LongFloat: return "stays afloat for a long time";
                default: return "rises with her stern in the air";
            }
        }

        /// <summary>Break in two: the stern section jerks with her broken end down; the pitch is not steered for a moment.</summary>
        private static void Snap(Rigidbody rb, Transform tr, SinkState s)
        {
            Vector3 pitchAxis = Vector3.Cross(Vector3.up, tr.forward);
            if (pitchAxis.sqrMagnitude < 0.01f) return;
            pitchAxis.Normalize();
            float deg = UnityEngine.Random.Range(5f, 9f) / Mathf.Sqrt(Mathf.Max(s.SizeFactor, 0.5f));
            rb.angularVelocity += pitchAxis * (deg * Rad);
            rb.AddForce(Vector3.down * (1.5f * Constants.METER_TO_UNITY), ForceMode.VelocityChange); // ~1.5 m/s
            s.SnapUntil = SinkingApi.SnapSeconds;
            rb.WakeUp();
        }

        // ------------------------------------------------------------------ guida per frame fisico

        public static void OnFixedUpdate(Compartments c)
        {
            if (!Plugin.Enabled.Value) return;
            if (!States.TryGetValue(c, out var s) || s.Released || (s.Scenario == Scenario.EvenKeel && s.Phase != 0)) return;
            try
            {
                var ob = c._baseObject;
                var rb = ob?._obp?._rigidbody;
                if (rb == null || rb.isKinematic || ob._turnOffRigidbodyTime > 0.0)
                {
                    s.Released = true; // sul fondale o fisica disattivata
                    return;
                }
                Transform tr = ((Component)ob).transform;

                // Molto in profondità la guida non serve più
                if (tr.position.y < -(0.6f * s.Length + 1.5f)) // ~100 m sotto la superficie oltre mezza lunghezza
                {
                    s.Released = true;
                    return;
                }

                float t = (float)(GameTime.missionElapsedTime - s.StartTime);
                if (t < 0f) t = 0f;

                // Misura (rollio "srotolato" per poter passare i 180°)
                float roll = RollOf(tr);
                if (!s.RollInit) { s.RollUnwrapped = roll; s.RollInit = true; }
                else s.RollUnwrapped += Mathf.DeltaAngle(Wrap(s.RollUnwrapped), roll);
                float pitch = PitchOf(tr);

                if (s.Phase == 0)
                {
                    if (t < s.TSettle)
                    {
                        Settle(c, rb, tr, s, t, pitch);
                        return;
                    }
                    StartEnding(c, rb, tr, s);
                    if (s.Released || s.Scenario == Scenario.EvenKeel) { s.Released = true; return; }
                    t = 0f;
                }

                // Assetto obiettivo
                float rollT, pitchT;
                Targets(s, t, out rollT, out pitchT);

                float dt = Mathf.Max(Time.fixedDeltaTime, 0.001f);
                float strength = Plugin.AssistStrength.Value;
                if (strength <= 0f) return;
                float maxA = Plugin.MaxAssistAccel.Value * strength;
                float damp = rb.angularDamping;

                // Rollio: asse = prua (rotazione positiva = babordo giù)
                Vector3 rollAxis = tr.forward;
                float rollRate = Vector3.Dot(rb.angularVelocity, rollAxis); // rad/s
                float aRoll = Controller(rollT - s.RollUnwrapped, rollRate, damp, s.SizeFactor, dt, ref s.RollI, maxA);

                // Beccheggio: asse orizzontale perpendicolare alla prua (rotazione positiva = prua giù),
                // valido anche con la nave coricata o capovolta
                Vector3 pitchAxis = Vector3.Cross(Vector3.up, tr.forward);
                float aPitch = 0f;
                if (pitchAxis.sqrMagnitude > 0.01f && t >= s.SnapUntil)
                {
                    pitchAxis.Normalize();
                    float pitchRate = Vector3.Dot(rb.angularVelocity, pitchAxis);
                    aPitch = Controller(pitchT - pitch, pitchRate, damp, s.SizeFactor, dt, ref s.PitchI, maxA);
                }

                rb.AddTorque(rollAxis * aRoll + pitchAxis * aPitch, ForceMode.Acceleration);

                // Float assist: keeps the ship near the surface while she rolls or stands on end, so the
                // attitude can be seen; then lets her go, with an extra pull for the final plunge
                float g = Physics.gravity.magnitude;
                float fa = Plugin.FloatAssist.Value;
                if (fa > 0f && t < s.TRelease)
                {
                    float yT = s.Y0 - s.YDrop * Ease(t / Mathf.Max(s.Scenario == Scenario.Awash ? s.T1 : s.TRelease, 1f));
                    float yRef = tr.position.y, vyRef = rb.linearVelocity.y;
                    if (!float.IsNaN(s.RefZ))
                    {
                        // stern section: its centre stays a little below the surface, so the broken end and
                        // about two thirds of her length are under water while the stern rises
                        Vector3 p = tr.TransformPoint(new Vector3(0f, 0f, s.RefZ));
                        float sinP = Mathf.Max(Mathf.Sin(pitch * Rad), 0f);
                        yRef = p.y + Plugin.BrokenSternDepth.Value * s.StubLen * tr.lossyScale.z * sinP;
                        vyRef = rb.GetPointVelocity(p).y;
                    }
                    rb.AddForce(Vector3.up * VerticalAccel(yT - yRef, vyRef, rb.linearDamping, dt, ref s.VertI, (s.Scenario == Scenario.Awash ? Mathf.Max(fa, 1.5f) : fa) * g), ForceMode.Acceleration);
                }
                else if (Plugin.FinalPlungePull.Value > 0f && s.TRelease > 0f)
                {
                    float pull = Plugin.FinalPlungePull.Value * s.PullBoost * g * Ease((t - s.TRelease) / 15f);
                    rb.AddForce(Vector3.down * pull, ForceMode.Acceleration);
                }
            }
            catch (Exception ex)
            {
                s.Released = true;
                Plugin.Log.LogWarning("OnFixedUpdate (steering disabled for this ship): " + ex.Message);
            }
        }

        /// <summary>
        /// Controllore di velocità angolare: vuole una velocità proporzionale all'errore d'angolo
        /// (limitata), compensa lo smorzamento angolare del rigidbody e aggiunge un integrale
        /// limitato per vincere il momento raddrizzante del galleggiamento.
        /// Ritorna un'accelerazione angolare in rad/s².
        /// </summary>
        internal static float Controller(float errDeg, float rateRad, float damping, float sizeFactor, float dt, ref float integ, float maxA)
        {
            float maxRateDeg = 6f / Mathf.Max(sizeFactor, 0.3f);
            float desiredDeg = Mathf.Clamp(errDeg * 0.5f, -maxRateDeg, maxRateDeg);
            float desired = desiredDeg * Rad;
            // 1) compensazione dello smorzamento angolare artificiale del rigidbody (in acqua è ~20/s):
            //    senza questa la nave non riuscirebbe a ruotare alla velocità voluta
            float dampComp = damping * desired;
            // 2) PI sulla velocità, limitato: è la parte che "vince" il momento raddrizzante
            float rateErr = desired - rateRad;
            integ = Mathf.Clamp(integ + rateErr * 1.5f * dt, -maxA, maxA);
            float pi = Mathf.Clamp(2.5f * rateErr + integ, -maxA, maxA);
            return dampComp + pi;
        }

        private static void Targets(SinkState s, float t, out float roll, out float pitch)
        {
            roll = 0f; pitch = 0f;
            switch (s.Scenario)
            {
                case Scenario.List:
                    roll = Mathf.Lerp(s.RollStart, s.RollFinal, Ease(t / s.T1));
                    pitch = Mathf.Lerp(s.PitchStart, s.PitchFinal, Ease(t / (s.T1 * 1.5f)));
                    break;
                case Scenario.Capsize:
                    roll = Mathf.Lerp(s.RollStart, s.RollFinal, Ease(t / s.T1));
                    pitch = Mathf.Lerp(s.PitchStart * (1f - Ease(t / s.T1)), s.PitchFinal, Ease((t - s.T1 - s.THold) / s.T2));
                    break;
                case Scenario.BreakInTwo when s.Stub == StubFate.Capsize:
                    roll = Mathf.Lerp(s.RollStart, s.RollFinal, Ease(t / s.T1));
                    pitch = Mathf.Lerp(s.PitchStart * (1f - Ease(t / s.T1)), s.PitchFinal, Ease((t - s.T1 - s.THold) / s.T2));
                    break;
                case Scenario.BreakInTwo when s.Stub == StubFate.List:
                    roll = Mathf.Lerp(s.RollStart, s.RollFinal, Ease(t / s.T1));
                    pitch = Mathf.Lerp(s.PitchStart, s.PitchFinal, Ease(t / (s.T1 * 1.5f)));
                    break;
                case Scenario.BreakInTwo when s.Stub == StubFate.LongFloat:
                    roll = Mathf.Lerp(s.RollStart, s.RollFinal, Ease(t / s.T1));
                    pitch = t < s.T1 + s.THold
                        ? Mathf.Lerp(s.PitchStart, s.PitchInitial, Ease(t / s.T1))
                        : Mathf.Lerp(s.PitchInitial, s.PitchFinal, Ease((t - s.T1 - s.THold) / s.T2));
                    break;
                case Scenario.Awash:
                    roll = Mathf.Lerp(s.RollStart, s.RollFinal, Ease(t / s.T1));
                    pitch = Mathf.Lerp(s.PitchStart, s.PitchFinal, Ease(t / s.T1));
                    break;
                case Scenario.Bow:
                case Scenario.Stern:
                case Scenario.BreakInTwo:
                    roll = Mathf.Lerp(s.RollStart, s.RollFinal, Ease(t / (s.T1 + s.T2)));
                    pitch = t < s.T1
                        ? Mathf.Lerp(s.PitchStart, s.PitchInitial, Ease(t / s.T1))
                        : Mathf.Lerp(s.PitchInitial, s.PitchFinal, Ease((t - s.T1) / s.T2));
                    break;
            }
        }

        // ------------------------------------------------------------------ utilità

        /// <summary>
        /// Vertical velocity controller (game units): wants a speed proportional to the height error, compensates
        /// the rigidbody's linear damping and adds a limited integral that stands in for the lost buoyancy.
        /// </summary>
        internal static float VerticalAccel(float errY, float vy, float damping, float dt, ref float integ, float maxA)
        {
            float vmax = 0.015f; // ~1 m/s
            float vDes = Mathf.Clamp(errY * 0.4f, -vmax, vmax);
            float e = vDes - vy;
            integ = Mathf.Clamp(integ + e * dt * 120f, -maxA, maxA);
            float a = damping * vDes + 3f * e + integ;
            return Mathf.Clamp(a, -1.5f * maxA, 1.5f * maxA);
        }

        internal static float Ease(float x)
        {
            x = Mathf.Clamp01(x);
            return x * x * (3f - 2f * x);
        }

        /// <summary>Rollio in gradi, positivo = babordo giù (come localEulerAngles.z nel gioco). Range ±180.</summary>
        internal static float RollOf(Transform tr) => Mathf.Atan2(tr.right.y, tr.up.y) * Deg;

        /// <summary>Beccheggio in gradi, positivo = prua giù. Range ±90.</summary>
        internal static float PitchOf(Transform tr) => Mathf.Asin(Mathf.Clamp(-tr.forward.y, -1f, 1f)) * Deg;

        internal static float Wrap(float a)
        {
            a %= 360f;
            if (a > 180f) a -= 360f;
            if (a < -180f) a += 360f;
            return a;
        }

        private static int StableHash(string str)
        {
            unchecked
            {
                int h = 23;
                foreach (char ch in str ?? "") h = h * 31 + ch;
                return h;
            }
        }

        private static string SafeName(ObjectBase ob)
        {
            try { return ob.getUIDAndName(); } catch { return ((UnityEngine.Object)ob).name; }
        }

        internal static IEnumerable<string> OverlayLines()
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                if (!Active[i].TryGetTarget(out var c) || c == null || c._baseObject == null || !States.TryGetValue(c, out _))
                    Active.RemoveAt(i);
            }
            foreach (var wr in Active)
            {
                if (!wr.TryGetTarget(out var c) || !States.TryGetValue(c, out var s)) continue;
                var tr = ((Component)c._baseObject).transform;
                float t = (float)(GameTime.missionElapsedTime - s.StartTime);
                float rt, pt;
                if (s.Phase == 0) { rt = s.SettleRoll; pt = s.SettlePitch; }
                else Targets(s, t, out rt, out pt);
                yield return $"{s.Name}: {s.Scenario}{(s.Phase == 0 ? " (settling)" : "")}{(s.Released ? " (released)" : "")}  t={t:0}s  roll {RollOf(tr):0}°→{rt:0}°  pitch {PitchOf(tr):0}°→{pt:0}°  y={tr.position.y:0}m";
            }
        }
    }
}
