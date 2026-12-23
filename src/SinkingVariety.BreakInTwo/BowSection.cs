using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;
using UnityEngine.Rendering;

namespace SinkingVariety.BreakInTwo
{
    /// <summary>
    /// Troncone di prua: copie visive delle parti a prua del taglio, un Rigidbody proprio e un galleggiamento
    /// semplificato (6 punti) che si esaurisce nel tempo, più la stessa guida d'assetto di Sinking Variety.
    /// </summary>
    internal sealed class BowSection : MonoBehaviour
    {
        private struct Proxy
        {
            public Renderer Orig;
            public MeshRenderer Copy;
            public bool OrigKeepsAft; // l'originale mostra ancora la parte di poppa
        }

        private readonly List<Proxy> _proxies = new List<Proxy>();
        private readonly List<Mesh> _meshes = new List<Mesh>();
        private Rigidbody _rb;
        private ObjectBase _ship;
        private Transform _shipRoot;
        private Vector3 _lastShipPos;
        private bool _ready, _grounded;
        private double _t0;
        private float _len, _wid, _hgt, _sf;
        private Vector3[] _pts;
        private float[] _ptLife;   // secondi di galleggiamento residuo per punto
        private float _rollFinal, _pitchFinal, _tPitch, _tRelease, _y0, _yDrop, _vertI;
        private float _rollI, _pitchI;
        private float _nextGroundCheck;
        private float _weightPerPoint;
        // Moto orizzontale: nel gioco le navi avanzano in modo cinematico (transform.Translate con _velocityInKnots),
        // non tramite la velocità del Rigidbody. Il troncone deve quindi "ereditare" quella deriva.
        private Vector3 _drift0, _sep0;
        private float _shipSpeed0, _ratio = 1f;
        private float _coastTau, _sepTau, _coast = 1f;
        // 0.4.0: what the bow section does: rises with the bow in the air, capsizes and floats keel-up, or plunges bow first
        internal enum Fate { Rise, Capsize, Plunge, List, LongFloat }
        private Fate _fate;
        private const float SnapTime = 3f;
        private float _roll0, _pitch0, _rollUnw, _pitchMid, _tHoldEnd, _tPlunge;
        private bool _rollInit;

        private readonly List<Renderer> _keepHidden = new List<Renderer>();

        /// <summary>
        /// Static copy of a renderer with the given mesh. parent == null: on the bow section (world pose of the original);
        /// otherwise under parent with the original's local pose (used for the stern half of a baked skinned mesh).
        /// The copy follows the original's enabled / active state. hideOrig: the original is kept hidden from now on.
        /// </summary>
        public MeshRenderer AddProxy(Renderer orig, Mesh mesh, bool hideOrig, Transform parent = null)
        {
            var go = new GameObject(orig.name + "_SV");
            go.layer = orig.gameObject.layer;
            if (parent == null)
            {
                go.transform.SetParent(transform, false);
                go.transform.SetPositionAndRotation(orig.transform.position, orig.transform.rotation);
                go.transform.localScale = orig.transform.lossyScale;
            }
            else
            {
                go.transform.SetParent(parent, false);
                go.transform.localPosition = parent.InverseTransformPoint(orig.transform.position);
                go.transform.localRotation = Quaternion.Inverse(parent.rotation) * orig.transform.rotation;
                var ps = parent.lossyScale; var os = orig.transform.lossyScale;
                go.transform.localScale = new Vector3(os.x / Mathf.Max(ps.x, 1e-6f), os.y / Mathf.Max(ps.y, 1e-6f), os.z / Mathf.Max(ps.z, 1e-6f));
            }
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterials = orig.sharedMaterials;
            mr.shadowCastingMode = orig.shadowCastingMode;
            mr.receiveShadows = orig.receiveShadows;
            mr.lightProbeUsage = orig.lightProbeUsage;
            mr.reflectionProbeUsage = orig.reflectionProbeUsage;
            mr.enabled = orig.enabled && orig.gameObject.activeInHierarchy;
            if (hideOrig) { orig.forceRenderingOff = true; _keepHidden.Add(orig); }
            _proxies.Add(new Proxy { Orig = orig, Copy = mr, OrigKeepsAft = !hideOrig });
            return mr;
        }

        public void Init(ObjectBase ship, Rigidbody shipRb, float cutZ, float zFore, float L, float W, float H, float lengthM, System.Random rnd, List<Mesh> meshes,
                         float bowFlood, bool immediate)
        {
            // Fate, chosen on her own: a section already full of water tends to go down at once (and a ship down
            // by the head sends her bow section down bow first, as Titanic did), a dry one to stay afloat;
            // a catastrophic explosion makes the quick plunge and the "tombstone" more likely
            float shipPitch = SinkingApi.PitchOf(shipRb.transform);
            float fl = Mathf.Clamp01(bowFlood);
            float wRise = 40f * (1f + 0.5f * fl), wPlunge = 15f * (1f + 3f * fl) * (shipPitch > 4f ? 3f : 1f), wCap = 20f, wList = 10f;
            float wLong = 15f * Mathf.Max(0.1f, 1f - 1.5f * fl);
            if (immediate) { wPlunge *= 2f; wRise *= 1.5f; wLong *= 0.3f; wCap *= 0.6f; wList *= 0.6f; }
            float pick = (float)rnd.NextDouble() * (wRise + wPlunge + wCap + wList + wLong);
            _fate = (pick -= wRise) < 0f ? Fate.Rise : (pick -= wPlunge) < 0f ? Fate.Plunge : (pick -= wCap) < 0f ? Fate.Capsize
                  : (pick -= wList) < 0f ? Fate.List : Fate.LongFloat;
            float kT = immediate ? 0.6f : 1f;
            _ship = ship;
            _shipRoot = shipRb.transform;
            _lastShipPos = _shipRoot.position;
            _meshes.AddRange(meshes);
            _t0 = GameTime.missionElapsedTime;
            _len = L; _wid = W; _hgt = H;
            _sf = Mathf.Clamp(lengthM / 120f, 0.6f, 2.5f) * SinkingApi.TimeScale;

            float zA = cutZ, zB = zFore > cutZ ? zFore : 0.5f * L;   // extent of the bow section (local z, game units)
            float lb = Mathf.Max(zB - zA, 0.02f * L);
            float frac = Mathf.Clamp(lb / L, 0.15f, 0.85f);
            float zMid = 0.5f * (zA + zB);

            _rb = gameObject.AddComponent<Rigidbody>();
            _rb.mass = Mathf.Max(shipRb.mass * frac, 1f);
            _rb.useGravity = true;
            _rb.interpolation = RigidbodyInterpolation.Interpolate;
            _rb.centerOfMass = new Vector3(0f, -0.05f * H, zMid);
            float m = _rb.mass;
            _rb.inertiaTensor = new Vector3(m / 12f * (H * H + lb * lb), m / 12f * (W * W + lb * lb), m / 12f * (W * W + H * H));
            _rb.inertiaTensorRotation = Quaternion.identity;
            _rb.linearDamping = 1f;
            _rb.angularDamping = 1f;

            // Velocità iniziale: quella fisica (verticale, rotazioni) dal Rigidbody della nave...
            Vector3 comWorld = transform.TransformPoint(_rb.centerOfMass);
            Vector3 pv = shipRb.GetPointVelocity(comWorld);
            _rb.linearVelocity = new Vector3(0f, pv.y, 0f);
            _rb.angularVelocity = shipRb.angularVelocity;
            // ...e quella di avanzamento dalla velocità cinematica della nave, più la spinta di separazione
            _drift0 = ship._velocityVecInUnity; _drift0.y = 0f;
            float loss = Mathf.Clamp01(BreakPlugin.AftSpeedLoss.Value);
            // riferimento = velocità della poppa già frenata: la prua non subisce la frenata
            _shipSpeed0 = _drift0.magnitude * (1f - loss);
            Vector3 fwdH = transform.forward; fwdH.y = 0f;
            if (fwdH.sqrMagnitude < 1e-4f) fwdH = Vector3.forward;
            _sep0 = fwdH.normalized * (BreakPlugin.Separation.Value * Constants.METER_TO_UNITY);
            _sepTau = R(rnd, 3f, 6f);
            // 0.4.0: a broken hull, open at one end, loses her way within seconds, faster still once she tilts
            _coastTau = R(rnd, 8f, 16f) * Mathf.Sqrt(_sf);
            // Il colpo che spezza la nave frena il troncone di poppa
            ship._velocityInKnots *= 1f - loss;

            // Punti di galleggiamento: 3 lungo il troncone × 2 lati, alla linea di galleggiamento
            _pts = new Vector3[6];
            _ptLife = new float[6];
            float[] zs = { zA + 0.15f * lb, zMid, zB - 0.12f * lb };
            float tSink = R(rnd, 70f, 140f) * _sf;
            for (int i = 0; i < 3; i++)
            {
                for (int s = 0; s < 2; s++)
                {
                    _pts[i * 2 + s] = new Vector3((s == 0 ? -0.4f : 0.4f) * W, 0f, zs[i]);
                    // il lato del taglio perde galleggiamento prima: la prua si alza (plunge: the flooded bow goes first)
                    int k = _fate == Fate.Plunge ? 2 - i : i;
                    float life = tSink * (k == 0 ? 0.3f : k == 1 ? 0.6f : 1f) * R(rnd, 0.85f, 1.15f);
                    _ptLife[i * 2 + s] = _fate == Fate.Capsize ? life * 1.6f : _fate == Fate.Plunge ? life * 0.7f * kT
                                       : _fate == Fate.LongFloat ? life * 5f : _fate == Fate.List ? life * 1.3f : life * kT;
                }
            }
            _weightPerPoint = m * Physics.gravity.magnitude / _pts.Length;

            float side = rnd.Next(2) == 0 ? 1f : -1f;
            _roll0 = SinkingApi.RollOf(transform);
            _pitch0 = SinkingApi.PitchOf(transform);
            _y0 = Mathf.Clamp(transform.TransformPoint(_rb.centerOfMass).y, -0.3f * H, 0.1f * H);
            switch (_fate)
            {
                case Fate.Capsize:
                    // rolls over and floats keel-up for a while, then goes down by the broken end
                    _rollFinal = side * R(rnd, 165f, 182f);
                    _pitchFinal = -R(rnd, 20f, 40f);
                    _tPitch = R(rnd, 25f, 45f) * _sf;
                    _tRelease = _tPitch + R(rnd, 30f, 70f) * _sf * SinkingApi.HoldTimeScale;
                    _yDrop = 0.03f * lb;
                    break;
                case Fate.Plunge:
                    // flooded forward: she goes down bow first, steeply, the broken end lifting
                    _rollFinal = side * R(rnd, 0f, 15f);
                    _pitchFinal = R(rnd, 35f, 60f);
                    _tPitch = R(rnd, 15f, 30f) * _sf * kT;
                    _tRelease = _tPitch * 0.6f + R(rnd, 5f, 15f) * _sf * SinkingApi.HoldTimeScale * kT;
                    _yDrop = 0.12f * lb;
                    break;
                case Fate.List:
                    // rolls onto her side and lies there for a while
                    _rollFinal = side * R(rnd, 70f, 100f);
                    _pitchFinal = -R(rnd, 10f, 25f);
                    _tPitch = R(rnd, 25f, 45f) * _sf;
                    _tRelease = _tPitch + R(rnd, 30f, 70f) * _sf * SinkingApi.HoldTimeScale;
                    _yDrop = 0.03f * lb;
                    break;
                case Fate.LongFloat:
                    // her bulkheads hold: she floats, low and trimmed by the broken end, for a long time, then goes
                    _rollFinal = side * R(rnd, 0f, 10f);
                    _pitchMid = -R(rnd, 4f, 12f);
                    _pitchFinal = -R(rnd, SinkingApi.PlungeMin, SinkingApi.PlungeMax);
                    _tPitch = R(rnd, 15f, 30f) * _sf;
                    _tHoldEnd = _tPitch + R(rnd, 180f, 420f) * Mathf.Sqrt(_sf) * SinkingApi.HoldTimeScale;
                    _tPlunge = R(rnd, 30f, 60f) * _sf;
                    _tRelease = _tHoldEnd + 0.5f * _tPlunge;
                    _yDrop = 0.04f * lb;
                    break;
                default:
                    // the broken end floods first: the bow rises into the air (the two halves form a V)
                    _rollFinal = side * R(rnd, 0f, 20f);
                    _pitchFinal = -R(rnd, SinkingApi.PlungeMin, SinkingApi.PlungeMax);
                    _tPitch = R(rnd, 20f, 45f) * _sf * kT;
                    _tRelease = _tPitch + R(rnd, 15f, 40f) * _sf * SinkingApi.HoldTimeScale * kT;
                    _yDrop = 0.05f * lb;
                    break;
            }
            // The break: the section jerks with her broken end down (plunge: the bow down)
            Vector3 pAx = Vector3.Cross(Vector3.up, transform.forward);
            if (pAx.sqrMagnitude > 0.01f)
            {
                float snap = R(rnd, 5f, 9f) / Mathf.Sqrt(Mathf.Max(_sf, 0.5f)) * Mathf.Deg2Rad;
                _rb.angularVelocity += pAx.normalized * (_fate == Fate.Plunge ? snap : -snap);
            }
            _rb.linearVelocity += Vector3.down * (1.5f * Constants.METER_TO_UNITY);
            _ready = true;
            SinkingApi.Log($"[Break] bow section: {FateText(_fate)} (water forward of the break {fl:P0}, ship trim {shipPitch:0}°{(immediate ? ", catastrophic" : "")})");
        }

        public void Abort()
        {
            foreach (var p in _proxies)
                if (p.Orig != null && !p.OrigKeepsAft) p.Orig.forceRenderingOff = false;
            Destroy(gameObject);
        }

        private static float R(System.Random r, float a, float b) => a + (float)r.NextDouble() * (b - a);

        // ------------------------------------------------------------------ 0.4.0: the catastrophe

        public void StartCatastrophe(ObjectBaseParameters obp, Transform aft, float cutZ, float W, float H, int seed)
        {
            StartCoroutine(Catastrophe(obp, aft, cutZ, W, H, new System.Random(seed ^ 0x0BADF00D)));
        }

        /// <summary>
        /// The break as a sequence: the main explosion with a camera shake, a column of water and debris at the
        /// fracture, fires on both broken ends, a chain of secondary explosions along the fracture, then burning
        /// fuel and oil spreading on the water while the halves fall back.
        /// </summary>
        private System.Collections.IEnumerator Catastrophe(ObjectBaseParameters obp, Transform aft, float cutZ, float W, float H, System.Random rnd)
        {
            var em = Singleton<EffectsManager>.Instance;
            if (em == null || obp == null) yield break;
            Transform fore = transform;
            Vector3 Cut(Transform t, float dx, float dy) => t != null ? t.TransformPoint(new Vector3(dx, dy, cutZ)) : fore.position;
            Vector3 Surface(Vector3 p) { p.y = 0f; return p; }

            Vector3 c0 = Cut(aft, 0f, 0f);
            Breaker.Try(() => { if (obp._killExplosionEffect != null) em.spawnEffect(new EffectParameters(obp._killExplosionEffect, aft, c0, true, 1f)); });
            Breaker.Try(() => { if (obp._hitWaterEffect != null) em.spawnEffect(new EffectParameters(obp._hitWaterEffect, Surface(c0), true, 1f)); });
            Breaker.Try(() => { if (obp._waterDebrisEffect != null) em.spawnEffect(new EffectParameters(obp._waterDebrisEffect, null, Surface(c0))); });
            Breaker.Try(() => { if (obp._severeFireEffect != null) em.spawnEffect(new EffectParameters(obp._severeFireEffect, fore, Cut(fore, 0f, 0.1f * H))); });
            Breaker.Try(() => { if (obp._severeFireEffect != null) em.spawnEffect(new EffectParameters(obp._severeFireEffect, aft, Cut(aft, 0f, 0.1f * H))); });
            Breaker.Try(() => { if (obp._sinkingBubblesEffect != null) em.spawnEffect(new EffectParameters(obp._sinkingBubblesEffect, fore, Cut(fore, 0f, 0f))); });
            Breaker.Try(() => { if (obp._sinkingBubblesEffect != null) em.spawnEffect(new EffectParameters(obp._sinkingBubblesEffect, aft, Cut(aft, 0f, 0f))); });

            int n = 2 + rnd.Next(3);
            for (int i = 0; i < n; i++)
            {
                yield return new WaitForSeconds(R(rnd, 0.3f, 1.2f));
                Transform t = (i & 1) == 0 ? aft : fore;
                if (t == null) continue;
                Vector3 p = Cut(t, R(rnd, -0.45f, 0.45f) * W, R(rnd, -0.05f, 0.25f) * H);
                bool shake = i == 0;
                Breaker.Try(() => { if (obp._secondaryExplosionEffect != null) em.spawnEffect(new EffectParameters(obp._secondaryExplosionEffect, t, p, shake, 0.8f)); });
            }

            yield return new WaitForSeconds(R(rnd, 0.5f, 1.5f));
            Vector3 c1 = Surface(Cut(aft, 0f, 0f));
            Breaker.Try(() => { if (obp._surfaceBurningEffect != null) em.spawnEffect(new EffectParameters(obp._surfaceBurningEffect, null, c1)); });
            Breaker.Try(() => { if (obp._oilSlickEffect != null) em.spawnEffect(new EffectParameters(obp._oilSlickEffect, null, c1)); });
            Breaker.Try(() => { if (obp._waterOilSlickEffect != null) em.spawnEffect(new EffectParameters(obp._waterOilSlickEffect, null, c1)); });

            // the broken ends slam back into the sea
            yield return new WaitForSeconds(R(rnd, 1.5f, 3f));
            Breaker.Try(() => { if (obp._hitWaterEffect != null) em.spawnEffect(new EffectParameters(obp._hitWaterEffect, Surface(Cut(fore, 0f, 0f)), false, 1f)); });
        }

        // ------------------------------------------------------------------ 0.4.1: torn apart by a ram

        public void StartRamTear(ObjectBaseParameters obp, Transform aft, float cutZ, float W, float H, int seed)
        {
            StartCoroutine(RamTear(obp, aft, cutZ, W, H, new System.Random(seed ^ 0x0A11CE)));
        }

        /// <summary>
        /// A hull torn open by a ram: no explosion. Spray and debris where the sea rushes in, steam and air
        /// bubbling out of both broken ends, a fire on the torn ends (fuel, wiring), then oil spreading on the water.
        /// </summary>
        private System.Collections.IEnumerator RamTear(ObjectBaseParameters obp, Transform aft, float cutZ, float W, float H, System.Random rnd)
        {
            var em = Singleton<EffectsManager>.Instance;
            if (em == null || obp == null) yield break;
            Transform fore = transform;
            Vector3 Cut(Transform t, float dx, float dy) => t != null ? t.TransformPoint(new Vector3(dx, dy, cutZ)) : fore.position;
            Vector3 Surface(Vector3 p) { p.y = 0f; return p; }

            Vector3 c0 = Cut(aft, 0f, 0f);
            Breaker.Try(() => { if (obp._hitWaterEffect != null) em.spawnEffect(new EffectParameters(obp._hitWaterEffect, Surface(c0), true, 0.6f)); });
            Breaker.Try(() => { if (obp._waterDebrisEffect != null) em.spawnEffect(new EffectParameters(obp._waterDebrisEffect, null, Surface(c0))); });
            Breaker.Try(() => { if (obp._sinkingBubblesEffect != null) em.spawnEffect(new EffectParameters(obp._sinkingBubblesEffect, fore, Cut(fore, 0f, 0f))); });
            Breaker.Try(() => { if (obp._sinkingBubblesEffect != null) em.spawnEffect(new EffectParameters(obp._sinkingBubblesEffect, aft, Cut(aft, 0f, 0f))); });

            yield return new WaitForSeconds(R(rnd, 1f, 3f));
            Transform tf = rnd.NextDouble() < 0.5 ? aft : fore;
            Breaker.Try(() => { if (obp._moderateFireEffect != null && tf != null) em.spawnEffect(new EffectParameters(obp._moderateFireEffect, tf, Cut(tf, R(rnd, -0.3f, 0.3f) * W, 0.1f * H))); });

            yield return new WaitForSeconds(R(rnd, 3f, 6f));
            Vector3 c1 = Surface(Cut(aft, 0f, 0f));
            Breaker.Try(() => { if (obp._oilSlickEffect != null) em.spawnEffect(new EffectParameters(obp._oilSlickEffect, null, c1)); });
            Breaker.Try(() => { if (obp._waterOilSlickEffect != null) em.spawnEffect(new EffectParameters(obp._waterOilSlickEffect, null, c1)); });
        }

        private static string FateText(Fate f)
        {
            switch (f)
            {
                case Fate.Plunge: return "plunges bow first";
                case Fate.Capsize: return "capsizes and floats keel-up";
                case Fate.List: return "rolls onto her side";
                case Fate.LongFloat: return "stays afloat for a long time";
                default: return "rises with the bow in the air";
            }
        }

        private static float SinkController_Wrap(float a)
        {
            a %= 360f;
            if (a > 180f) a -= 360f;
            if (a < -180f) a += 360f;
            return a;
        }

        private void LateUpdate()
        {
            // La nave è stata rimossa dal gioco: via anche il troncone
            if (_ready && (_shipRoot == null || _ship == null)) { Destroy(gameObject); return; }
            // Other mods (e.g. Euromod Hull Damage) may switch renderers back on: keep the replaced ones hidden
            for (int i = 0; i < _keepHidden.Count; i++)
                if (_keepHidden[i] != null && !_keepHidden[i].forceRenderingOff) _keepHidden[i].forceRenderingOff = true;
            for (int i = 0; i < _proxies.Count; i++)
            {
                var p = _proxies[i];
                if (p.Copy == null) continue;
                bool on = p.Orig != null && p.Orig.enabled && p.Orig.gameObject.activeInHierarchy;
                if (p.Copy.enabled != on) p.Copy.enabled = on;
            }
        }

        private void FixedUpdate()
        {
            if (!_ready || _rb == null || _grounded) return;
            try
            {
                // Eventuale spostamento dell'origine del mondo: la nave si sposta senza velocità corrispondente
                if (_shipRoot != null)
                {
                    Vector3 d = _shipRoot.position - _lastShipPos;
                    _lastShipPos = _shipRoot.position;
                    if (d.sqrMagnitude > 2500f) _rb.position += d;
                }

                float t = (float)(GameTime.missionElapsedTime - _t0);
                float dtf = Mathf.Max(Time.fixedDeltaTime, 0.001f);

                // Abbrivio: segue la decelerazione della nave (rapporto tra velocità attuale e iniziale),
                // più una perdita propria e la spinta di separazione che si esaurisce in pochi secondi
                if (_ship != null && _shipSpeed0 > 1e-6f)
                {
                    Vector3 sv = _ship._velocityVecInUnity; sv.y = 0f;
                    _ratio = Mathf.Min(_ratio, Mathf.Clamp01(sv.magnitude / _shipSpeed0 + 0.05f));
                }
                else _ratio *= Mathf.Exp(-dtf / 60f);
                // her own loss of way grows with the attitude: an open hull standing on end does not make headway
                float tilt = Mathf.Abs(SinkingApi.PitchOf(transform)) / 15f + Mathf.Abs(SinkingApi.RollOf(transform)) / 30f;
                _coast *= Mathf.Exp(-dtf * (1f + tilt) / Mathf.Max(_coastTau, 1f));
                Vector3 drift = _drift0 * (_ratio * _coast) + _sep0 * Mathf.Exp(-t / _sepTau);
                // stesso passo che il gioco usa per far avanzare le navi (vale anche con la compressione del tempo)
                if (_grounded == false && drift.sqrMagnitude > 0f)
                    _rb.position += drift * GameTime.fixedDeltaTime;
                float g = Physics.gravity.magnitude;
                float h = Mathf.Max(0.5f * _hgt, 0.002f);
                float sub = 0f;
                for (int i = 0; i < _pts.Length; i++)
                {
                    Vector3 wp = transform.TransformPoint(_pts[i]);
                    float frac = Mathf.Clamp01(-wp.y / h + 0.5f);
                    sub += frac;
                    float life = Mathf.Clamp01(1f - t / Mathf.Max(_ptLife[i], 1f));
                    float f = _weightPerPoint * 2f * frac * life;
                    if (f > 0f) _rb.AddForceAtPosition(Vector3.up * f, wp, ForceMode.Force);
                }
                sub /= _pts.Length;
                _rb.linearDamping = Mathf.Lerp(1f, 20f, sub);
                _rb.angularDamping = 2f * Mathf.Lerp(1f, 20f, sub);

                // Discesa verso il fondo, come fa il gioco per le navi che affondano
                float y = transform.position.y;
                if (y < -2f)
                {
                    float a = Mathf.Max(Mathf.Min(y + 2f, t / 3f), -10f);
                    _rb.AddForce(new Vector3(0f, a, 0f), ForceMode.Acceleration);
                }

                // Guida d'assetto (stesso controllore del plugin principale)
                float dt = Mathf.Max(Time.fixedDeltaTime, 0.001f);
                float maxA = SinkingApi.MaxAssistAccel;
                if (maxA > 0f)
                {
                    float e = SinkingApi.Ease(t / _tPitch);
                    float rollT = Mathf.Lerp(_roll0, _rollFinal, e);
                    // capsize: she rolls over first, then the broken end goes down
                    float pitchT;
                    if (_fate == Fate.Capsize)
                        pitchT = Mathf.Lerp(_pitch0 * (1f - e), _pitchFinal, SinkingApi.Ease((t - _tPitch) / Mathf.Max(_tRelease - _tPitch, 1f)));
                    else if (_fate == Fate.LongFloat)
                        pitchT = t < _tHoldEnd ? Mathf.Lerp(_pitch0, _pitchMid, e)
                                               : Mathf.Lerp(_pitchMid, _pitchFinal, SinkingApi.Ease((t - _tHoldEnd) / Mathf.Max(_tPlunge, 1f)));
                    else
                        pitchT = Mathf.Lerp(_pitch0, _pitchFinal, e);
                    float rNow = SinkingApi.RollOf(transform);
                    if (!_rollInit) { _rollUnw = rNow; _rollInit = true; }
                    else _rollUnw += Mathf.DeltaAngle(SinkController_Wrap(_rollUnw), rNow);
                    Vector3 rollAxis = transform.forward;
                    float aRoll = SinkingApi.AssistAccel(rollT - _rollUnw, Vector3.Dot(_rb.angularVelocity, rollAxis), _rb.angularDamping, _sf, dt, ref _rollI, maxA);
                    Vector3 pitchAxis = Vector3.Cross(Vector3.up, transform.forward);
                    float aPitch = 0f;
                    if (pitchAxis.sqrMagnitude > 0.01f && t >= SnapTime)
                    {
                        pitchAxis.Normalize();
                        aPitch = SinkingApi.AssistAccel(pitchT - SinkingApi.PitchOf(transform), Vector3.Dot(_rb.angularVelocity, pitchAxis), _rb.angularDamping, _sf, dt, ref _pitchI, maxA);
                    }
                    _rb.AddTorque(rollAxis * aRoll + pitchAxis * aPitch, ForceMode.Acceleration);
                }

                // Float assist, as for the stern section: afloat with the bow up for a while, then the plunge
                float fa = SinkingApi.FloatAssist;
                if (fa > 0f && t < _tRelease)
                {
                    float yT = _y0 - _yDrop * SinkingApi.Ease(t / Mathf.Max(_tRelease, 1f));
                    float yc = _rb.worldCenterOfMass.y;
                    _rb.AddForce(Vector3.up * SinkingApi.FloatAccel(yT - yc, _rb.linearVelocity.y, _rb.linearDamping, dt, ref _vertI, fa * g), ForceMode.Acceleration);
                }
                else if (SinkingApi.FinalPlungePull > 0f)
                {
                    _rb.AddForce(Vector3.down * (SinkingApi.FinalPlungePull * g * SinkingApi.Ease((t - _tRelease) / 15f)), ForceMode.Acceleration);
                }

                // Fondale: il troncone non ha collider, quindi controlla con un raggio verso il basso
                if (Time.time >= _nextGroundCheck)
                {
                    _nextGroundCheck = Time.time + 0.5f;
                    Vector3 c = _rb.worldCenterOfMass;
                    if (Physics.Raycast(c + Vector3.up * 20f, Vector3.down, out var hit, 4000f, ~0, QueryTriggerInteraction.Ignore))
                    {
                        bool own = _shipRoot != null && hit.collider.transform.IsChildOf(_shipRoot);
                        if (!own && hit.collider.name.Contains("Terrain") && c.y - hit.point.y < 0.35f * _hgt)
                        {
                            _grounded = true;
                            _rb.linearVelocity = Vector3.zero;
                            _rb.angularVelocity = Vector3.zero;
                            _rb.isKinematic = true;
                            SinkingApi.Log($"[Break] bow section resting on the seabed at {c.y * Constants.UNITY_TO_METER:0} m");
                        }
                    }
                }

                // Molto in profondità: non serve più
                if (y < -(_len + 45f)) Destroy(gameObject); // ~3 km
            }
            catch (Exception ex)
            {
                _grounded = true;
                SinkingApi.Log("ERROR [Break] bow section physics: " + ex.Message);
            }
        }

        private void OnDestroy()
        {
            // Free only the meshes shown by the bow section itself; the stern half's meshes stay with the ship
            foreach (var mf in GetComponentsInChildren<MeshFilter>(true))
                if (mf != null && mf.sharedMesh != null && _meshes.Contains(mf.sharedMesh)) Destroy(mf.sharedMesh);
        }
    }
}
