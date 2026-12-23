using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;
using UnityEngine.Rendering;

namespace SinkingVariety.BreakInTwo
{
    /// <summary>
    /// Esegue la rottura: la nave originale diventa il troncone di poppa (la sua fisica resta quella del gioco,
    /// guidata da Sinking Variety), il troncone di prua è un oggetto nuovo con fisica propria (BowSection).
    /// </summary>
    internal static class Breaker
    {
        private static readonly string[] SkipNames = { "wake", "foam", "bowwave", "trail", "splash", "spray", "decal", "particle", "flare" };

        public static bool Break(Compartments c, float cutZ, int seed)
        {
            var ob = c._baseObject;
            var obp = ob != null ? ob._obp : null;
            var rb = obp != null ? obp._rigidbody : null;
            if (rb == null) return false;
            Transform root = rb.transform;
            string name;
            try { name = ob.getUIDAndName(); } catch { name = root.name; }

            SinkingApi.ShipDimensions(c, out float L, out float W, out float H, out float lengthM);
            var rnd = new System.Random(seed ^ 0x5f3759df);
            float rag = BreakPlugin.Ragged.Value * L;
            float p1 = (float)rnd.NextDouble() * 6.283f, p2 = (float)rnd.NextDouble() * 6.283f, p3 = (float)rnd.NextDouble() * 6.283f;
            // Ragged fracture, identical for both halves
            Func<Vector3, float> cutAt = q => cutZ + rag * (0.55f * Mathf.Sin(q.x / W * 9.0f + p1) + 0.3f * Mathf.Sin(q.y / H * 13.0f + p2) + 0.15f * Mathf.Sin((q.x + q.y) / W * 3.0f + p3));
            Func<Vector3, bool> isFore = q => q.z > cutAt(q);

            Matrix4x4 w2r = root.worldToLocalMatrix;

            // Bow section object, initially on top of the ship
            var bowGo = new GameObject("SinkingVariety_BowSection_" + root.name);
            bowGo.transform.SetPositionAndRotation(root.position, root.rotation);
            var section = bowGo.AddComponent<BowSection>();

            int nFore = 0, nSplit = 0, nFail = 0, nSkinned = 0, nHidden = 0;
            float zFore = cutZ;
            MeshSplitter.MeshData hullData = null; Matrix4x4 hullM = Matrix4x4.identity; float hullArea = 0f;
            var made = new List<Mesh>();
            // original renderer -> replacements, to rebuild LOD groups
            var foreOf = new Dictionary<Renderer, Renderer>();
            var aftOf = new Dictionary<Renderer, Renderer>();
            bool anyGpu = false;

            try
            {
                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null) continue;
                    var smr = r as SkinnedMeshRenderer;
                    var mr = r as MeshRenderer;
                    if (smr == null && mr == null) continue;
                    if (Skip(r, ob, root)) continue;
                    // Already hidden by the game or by another mod (e.g. Hull Damage hides the original hull and shows
                    // a deformed skinned copy): nothing to show, nothing to copy
                    if (r.forceRenderingOff) { nHidden++; continue; }
                    if (smr != null && !smr.gameObject.activeSelf) continue;

                    Mesh mesh = smr != null ? smr.sharedMesh : (r.GetComponent<MeshFilter>()?.sharedMesh);
                    if (mesh == null || mesh.vertexCount == 0) continue;

                    Matrix4x4 M = w2r * r.transform.localToWorldMatrix;
                    GetZRange(mesh.bounds, M, out float zMin, out float zMax, out float sizeX);
                    if (zMax - zMin > 3f * L) continue; // huge objects (water planes etc.) are not part of the ship

                    if (zMax < cutZ - rag - 0.01f * L) continue; // entirely aft: stays as it is

                    // Skinned meshes (deformed hulls) are baked to a static mesh in their current pose
                    Mesh src = mesh;
                    if (smr != null)
                    {
                        src = new Mesh { name = mesh.name + "_SV_baked" };
                        smr.BakeMesh(src, false);
                        made.Add(src);
                        nSkinned++;
                    }

                    if (zMin > cutZ + rag + 0.01f * L)
                    {
                        foreOf[r] = section.AddProxy(r, src, true);
                        zFore = Mathf.Max(zFore, zMax);
                        nFore++;
                        continue;
                    }

                    // Across the cut: split
                    if (!MeshSplitter.TryRead(src, out var data, out string why))
                    {
                        nFail++;
                        SinkingApi.Log($"[Break] {name}: '{mesh.name}' cannot be split ({why}), assigned whole by its centre");
                        if (0.5f * (zMin + zMax) > cutZ)
                        {
                            foreOf[r] = section.AddProxy(r, src, true);
                            zFore = Mathf.Max(zFore, zMax);
                            nFore++;
                        }
                        else if (smr != null)
                        {
                            aftOf[r] = section.AddProxy(r, src, true, r.transform.parent);
                        }
                        continue;
                    }
                    anyGpu |= data.FromGpu;
                    MeshSplitter.Split(data, M, isFore, out var aft, out var fore, out int at, out int ft);
                    if (ft == 0) continue;
                    if (at == 0)
                    {
                        foreOf[r] = section.AddProxy(r, src, true);
                        zFore = Mathf.Max(zFore, zMax);
                        nFore++;
                        continue;
                    }

                    var aftMesh = MeshSplitter.Build(mesh.name + "_SV_aft", data, aft, src.bounds);
                    var foreMesh = MeshSplitter.Build(mesh.name + "_SV_fore", data, fore, src.bounds);
                    made.Add(aftMesh); made.Add(foreMesh);
                    if (smr != null)
                    {
                        // the skinned original is hidden; a static stern half takes its place on the ship
                        aftOf[r] = section.AddProxy(r, aftMesh, true, r.transform.parent);
                    }
                    else
                    {
                        r.GetComponent<MeshFilter>().sharedMesh = aftMesh; // this instance only: the class's shared mesh is untouched
                    }
                    foreOf[r] = section.AddProxy(r, foreMesh, false);
                    if (smr != null) { /* already hidden by the aft proxy call */ }
                    zFore = Mathf.Max(zFore, zMax);
                    nSplit++;

                    float area = sizeX * (zMax - zMin);
                    bool visible = smr != null ? smr.gameObject.activeSelf : r.gameObject.activeInHierarchy;
                    if (area > hullArea && visible) { hullArea = area; hullData = data; hullM = M; }
                }

                if (nFore == 0 && nSplit == 0)
                {
                    UnityEngine.Object.Destroy(bowGo);
                    SinkingApi.Log($"[Break] {name}: no mesh forward of the cut, break cancelled");
                    return false;
                }

                RebuildLodGroups(root, bowGo.transform, foreOf, aftOf);

                // Dark surfaces on the broken ends
                if (BreakPlugin.Caps.Value && hullData != null)
                {
                    var poly = MeshSplitter.Section(hullData, hullM, cutZ);
                    if (poly.Count >= 3)
                    {
                        var mat = DarkMaterial();
                        if (mat != null)
                        {
                            AddCap(root, MeshSplitter.Cap(poly, cutZ - rag), mat, "SV_CapAft");
                            AddCap(bowGo.transform, MeshSplitter.Cap(poly, cutZ + rag), mat, "SV_CapFore");
                        }
                    }
                }

                // water forward of the break (before the base plugin floods those sections)
                float sumF = 0f; int cntF = 0;
                float Lc = c.getBounds().size.z;
                for (int i = 0; i < c._compartmentsCount; i++)
                {
                    float zc = 0.5f * Lc - Lc * (0.5f + i) / 5f;
                    if (zc <= cutZ) continue;
                    sumF += Mathf.Clamp01(c._portCompartments[i]._currentFlooding / Mathf.Max(c._portCompartments[i]._maxFlooding, 1f));
                    sumF += Mathf.Clamp01(c._starboardCompartments[i]._currentFlooding / Mathf.Max(c._starboardCompartments[i]._maxFlooding, 1f));
                    cntF += 2;
                }
                section.Init(ob, rb, cutZ, zFore, L, W, H, lengthM, rnd, made, cntF > 0 ? sumF / cntF : 0.3f, SinkingApi.BreakIsImmediate);

                if (BreakPlugin.Effects.Value)
                {
                    if (SinkingApi.ApiVersion >= 6 && SinkingApi.BreakIsRam) section.StartRamTear(obp, root, cutZ, W, H, seed);
                    else section.StartCatastrophe(obp, root, cutZ, W, H, seed);
                }

                float u = Constants.UNITY_TO_METER;
                SinkingApi.Log($"[Break] {name}: broken {cutZ * u:+0;-0} m from the origin (length {lengthM:0} m, beam {W * u:0} m). " +
                               $"Bow section: {nFore} parts moved, {nSplit} meshes split" +
                               (nSkinned > 0 ? $", {nSkinned} skinned/deformed meshes baked" : "") +
                               (nHidden > 0 ? $", {nHidden} hidden renderers ignored" : "") +
                               (nFail > 0 ? $", {nFail} not splittable" : "") + (anyGpu ? " (read back from GPU)" : ""));
                if (nSplit == 0)
                    SinkingApi.Log($"[Break] {name}: WARNING no mesh was split: the hull may not look broken");
                return true;
            }
            catch (Exception ex)
            {
                SinkingApi.Log($"ERROR [Break] {name}: {ex}");
                try { section.Abort(); } catch { }
                return false;
            }
        }

        /// <summary>
        /// Ships that use Unity LOD groups: the bow section gets matching LOD groups with its copies, and in the ship's
        /// own groups the hidden skinned renderers are replaced by their static stern halves.
        /// </summary>
        private static void RebuildLodGroups(Transform root, Transform bow, Dictionary<Renderer, Renderer> foreOf, Dictionary<Renderer, Renderer> aftOf)
        {
            foreach (var g in root.GetComponentsInChildren<LODGroup>(true))
            {
                try
                {
                    var lods = g.GetLODs();
                    bool anyFore = false, anyAft = false;
                    var foreLods = new LOD[lods.Length];
                    for (int i = 0; i < lods.Length; i++)
                    {
                        var fr = new List<Renderer>();
                        var ar = new List<Renderer>();
                        foreach (var r in lods[i].renderers)
                        {
                            if (r == null) continue;
                            if (foreOf.TryGetValue(r, out var f) && f != null) { fr.Add(f); anyFore = true; }
                            ar.Add(r);
                            if (aftOf.TryGetValue(r, out var a) && a != null) { ar.Add(a); anyAft = true; }
                        }
                        foreLods[i] = new LOD(lods[i].screenRelativeTransitionHeight, fr.ToArray()) { fadeTransitionWidth = lods[i].fadeTransitionWidth };
                        if (anyAft) lods[i].renderers = ar.ToArray();
                    }
                    if (anyAft) g.SetLODs(lods);
                    if (anyFore)
                    {
                        var go = new GameObject("SV_LOD_" + g.name);
                        go.transform.SetParent(bow, false);
                        go.transform.SetPositionAndRotation(g.transform.position, g.transform.rotation);
                        var ng = go.AddComponent<LODGroup>();
                        ng.fadeMode = g.fadeMode;
                        ng.animateCrossFading = g.animateCrossFading;
                        ng.SetLODs(foreLods);
                        ng.localReferencePoint = g.localReferencePoint;
                        ng.size = g.size;
                    }
                }
                catch (Exception ex) { SinkingApi.Log("[Break] LOD group not rebuilt: " + ex.Message); }
            }
        }

        private static bool Skip(Renderer r, ObjectBase ob, Transform root)
        {
            // Oggetti di altre unità (es. aerei sul ponte) o dei compartimenti
            var owner = r.GetComponentInParent<ObjectBase>(true);
            if (owner != null && owner != ob) return true;
            for (var t = r.transform; t != null && t != root; t = t.parent)
            {
                string n = t.name.ToLowerInvariant();
                if (n == "compartments") return true;
                foreach (var s in SkipNames) if (n.Contains(s)) return true;
            }
            return false;
        }

        private static void GetZRange(Bounds mb, Matrix4x4 M, out float zMin, out float zMax, out float sizeX)
        {
            zMin = float.MaxValue; zMax = float.MinValue;
            float xMin = float.MaxValue, xMax = float.MinValue;
            Vector3 c = mb.center, e = mb.extents;
            for (int i = 0; i < 8; i++)
            {
                var p = new Vector3(c.x + ((i & 1) != 0 ? e.x : -e.x), c.y + ((i & 2) != 0 ? e.y : -e.y), c.z + ((i & 4) != 0 ? e.z : -e.z));
                var q = M.MultiplyPoint3x4(p);
                zMin = Mathf.Min(zMin, q.z); zMax = Mathf.Max(zMax, q.z);
                xMin = Mathf.Min(xMin, q.x); xMax = Mathf.Max(xMax, q.x);
            }
            sizeX = xMax - xMin;
        }

        private static Material _dark;

        private static Material DarkMaterial()
        {
            if (_dark != null) return _dark;
            foreach (var sn in new[] { "Sprites/Default", "Hidden/Internal-Colored", "Unlit/Color", "Legacy Shaders/Diffuse", "Standard" })
            {
                var sh = Shader.Find(sn);
                if (sh == null) continue;
                _dark = new Material(sh) { name = "SV_DarkSection" };
                var col = new Color(0.05f, 0.045f, 0.04f, 1f);
                if (_dark.HasProperty("_Color")) _dark.SetColor("_Color", col);
                if (_dark.HasProperty("_Cull")) _dark.SetInt("_Cull", 0);
                _dark.color = col;
                return _dark;
            }
            return null;
        }

        private static void AddCap(Transform parent, Mesh m, Material mat, string n)
        {
            var go = new GameObject(n);
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = m;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }

        /// <summary>0.4.0: a few seconds before a late break the hull gives way: a muffled explosion and fire at the cut.</summary>
        public static void Precursor(Compartments c, float cutZ)
        {
            if (!BreakPlugin.Enabled.Value || !BreakPlugin.Effects.Value) return;
            var ob = c != null ? c._baseObject : null;
            var obp = ob != null ? ob._obp : null;
            var rb = obp != null ? obp._rigidbody : null;
            var em = Singleton<EffectsManager>.Instance;
            if (rb == null || em == null) return;
            SinkingApi.ShipDimensions(c, out float L, out float W, out float H, out _);
            Transform root = rb.transform;
            Vector3 p = root.TransformPoint(new Vector3(UnityEngine.Random.Range(-0.35f, 0.35f) * W, 0.05f * H, cutZ + UnityEngine.Random.Range(-0.03f, 0.03f) * L));
            Try(() => { if (obp._secondaryExplosionEffect != null) em.spawnEffect(new EffectParameters(obp._secondaryExplosionEffect, root, p, false, 0.6f)); });
            Try(() => { if (obp._moderateFireEffect != null) em.spawnEffect(new EffectParameters(obp._moderateFireEffect, root, p)); });
            SinkingApi.Log($"[Break] {SafeName(ob)}: the hull is giving way");
        }

        private static string SafeName(ObjectBase ob)
        {
            try { return ob.getUIDAndName(); } catch { return "?"; }
        }

        internal static void Try(Action a)
        {
            try { a(); } catch (Exception ex) { SinkingApi.Log("[Break] effect failed: " + ex.Message); }
        }
    }
}
