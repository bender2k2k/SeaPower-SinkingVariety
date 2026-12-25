using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace SinkingVariety.BreakInTwo
{
    /// <summary>
    /// Splits a mesh in two (stern / bow), giving each triangle to a side by its centroid.
    /// Also works with meshes the CPU cannot read (Read/Write off in the AssetBundles):
    /// in that case vertices and indices are read back from the GPU.
    /// The vertices are copied byte by byte with the same layout, so the original materials and shaders work.
    /// </summary>
    internal static class MeshSplitter
    {
        internal sealed class MeshData
        {
            public int VertexCount;
            public VertexAttributeDescriptor[] Attributes;
            public byte[][] Streams;
            public Vector3[] Positions;          // in mesh space
            public List<int[]> SubIndices;       // absolute indices (baseVertex already applied), triangles only
            public bool FromGpu;
        }

        public static bool TryRead(Mesh mesh, out MeshData data, out string why)
        {
            data = null; why = null;
            try
            {
                if (mesh == null) { why = "null mesh"; return false; }
                // Blend shapes and bone weights are ignored: the vertices are copied as they are (a MeshRenderer does not
                // use them, and skinned meshes are baked to their current pose before getting here).
                if (!mesh.HasVertexAttribute(VertexAttribute.Position)) { why = "no positions"; return false; }

                var d = new MeshData
                {
                    VertexCount = mesh.vertexCount,
                    Attributes = mesh.GetVertexAttributes(),
                    SubIndices = new List<int[]>(),
                };
                int streams = 0;
                foreach (var a in d.Attributes) streams = Math.Max(streams, a.stream + 1);
                d.Streams = new byte[streams][];

                if (mesh.isReadable)
                {
                    using (var arr = Mesh.AcquireReadOnlyMeshData(mesh))
                    {
                        var md = arr[0];
                        for (int s = 0; s < streams; s++)
                            d.Streams[s] = md.GetVertexData<byte>(s).ToArray();
                    }
                    for (int i = 0; i < mesh.subMeshCount; i++)
                    {
                        if (mesh.GetTopology(i) != MeshTopology.Triangles) { d.SubIndices.Add(new int[0]); continue; }
                        d.SubIndices.Add(mesh.GetIndices(i, true));
                    }
                }
                else
                {
                    d.FromGpu = true;
                    for (int s = 0; s < streams; s++)
                    {
                        int stride = mesh.GetVertexBufferStride(s);
                        using (var gb = mesh.GetVertexBuffer(s))
                        {
                            var bytes = ReadBack(gb);
                            if (bytes == null || bytes.Length < stride * d.VertexCount) { why = "GPU vertex read-back failed"; return false; }
                            if (bytes.Length > stride * d.VertexCount) Array.Resize(ref bytes, stride * d.VertexCount);
                            d.Streams[s] = bytes;
                        }
                    }
                    byte[] ib;
                    using (var gi = mesh.GetIndexBuffer()) ib = ReadBack(gi);
                    if (ib == null) { why = "GPU index read-back failed"; return false; }
                    bool i32 = mesh.indexFormat == IndexFormat.UInt32;
                    int isz = i32 ? 4 : 2;
                    for (int i = 0; i < mesh.subMeshCount; i++)
                    {
                        var sm = mesh.GetSubMesh(i);
                        if (sm.topology != MeshTopology.Triangles) { d.SubIndices.Add(new int[0]); continue; }
                        var idx = new int[sm.indexCount];
                        for (int k = 0; k < sm.indexCount; k++)
                        {
                            int o = (sm.indexStart + k) * isz;
                            if (o + isz > ib.Length) { why = "indices outside the buffer"; return false; }
                            idx[k] = (i32 ? BitConverter.ToInt32(ib, o) : BitConverter.ToUInt16(ib, o)) + sm.baseVertex;
                        }
                        d.SubIndices.Add(idx);
                    }
                }

                // Positions
                int ps = mesh.GetVertexAttributeStream(VertexAttribute.Position);
                int po = mesh.GetVertexAttributeOffset(VertexAttribute.Position);
                int pstride = mesh.GetVertexBufferStride(ps);
                var fmt = mesh.GetVertexAttributeFormat(VertexAttribute.Position);
                var src = d.Streams[ps];
                d.Positions = new Vector3[d.VertexCount];
                for (int v = 0; v < d.VertexCount; v++)
                {
                    int o = v * pstride + po;
                    if (fmt == VertexAttributeFormat.Float32)
                        d.Positions[v] = new Vector3(BitConverter.ToSingle(src, o), BitConverter.ToSingle(src, o + 4), BitConverter.ToSingle(src, o + 8));
                    else if (fmt == VertexAttributeFormat.Float16)
                        d.Positions[v] = new Vector3(Mathf.HalfToFloat(BitConverter.ToUInt16(src, o)), Mathf.HalfToFloat(BitConverter.ToUInt16(src, o + 2)), Mathf.HalfToFloat(BitConverter.ToUInt16(src, o + 4)));
                    else { why = "unsupported position format: " + fmt; return false; }
                }
                foreach (var idx in d.SubIndices)
                    foreach (int i in idx)
                        if (i < 0 || i >= d.VertexCount) { why = "index out of range"; return false; }

                data = d;
                return true;
            }
            catch (Exception ex)
            {
                why = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private static byte[] ReadBack(GraphicsBuffer buf)
        {
            if (buf == null) return null;
            var req = AsyncGPUReadback.Request(buf);
            req.WaitForCompletion();
            if (req.hasError) return null;
            return req.GetData<byte>().ToArray();
        }

        /// <summary>
        /// Splits the triangles: isFore receives the triangle's centroid transformed by toRoot (ship space).
        /// </summary>
        public static void Split(MeshData d, Matrix4x4 toRoot, Func<Vector3, bool> isFore,
                                 out List<int[]> aft, out List<int[]> fore, out int aftTris, out int foreTris)
        {
            aft = new List<int[]>(); fore = new List<int[]>();
            aftTris = 0; foreTris = 0;
            var local = new Vector3[d.VertexCount];
            for (int v = 0; v < d.VertexCount; v++) local[v] = toRoot.MultiplyPoint3x4(d.Positions[v]);
            var la = new List<int>(); var lf = new List<int>();
            foreach (var idx in d.SubIndices)
            {
                la.Clear(); lf.Clear();
                for (int k = 0; k + 2 < idx.Length; k += 3)
                {
                    Vector3 c = (local[idx[k]] + local[idx[k + 1]] + local[idx[k + 2]]) / 3f;
                    var dst = isFore(c) ? lf : la;
                    dst.Add(idx[k]); dst.Add(idx[k + 1]); dst.Add(idx[k + 2]);
                }
                aft.Add(la.ToArray()); fore.Add(lf.ToArray());
                aftTris += la.Count / 3; foreTris += lf.Count / 3;
            }
        }

        /// <summary>Makes a new mesh with the same vertices and only the given indices.</summary>
        public static Mesh Build(string name, MeshData d, List<int[]> subIndices, Bounds bounds)
        {
            var m = new Mesh { name = name };
            m.SetVertexBufferParams(d.VertexCount, d.Attributes);
            var flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontNotifyMeshUsers;
            for (int s = 0; s < d.Streams.Length; s++)
            {
                if (d.Streams[s] == null || d.Streams[s].Length == 0) continue;
                m.SetVertexBufferData(d.Streams[s], 0, 0, d.Streams[s].Length, s, flags);
            }
            int total = 0;
            foreach (var a in subIndices) total += Math.Max(a.Length, 3);
            var all = new int[total];
            var desc = new SubMeshDescriptor[subIndices.Count];
            int start = 0;
            for (int i = 0; i < subIndices.Count; i++)
            {
                var a = subIndices[i];
                if (a.Length == 0)
                {
                    // empty submesh: one degenerate triangle, invisible
                    all[start] = all[start + 1] = all[start + 2] = 0;
                    desc[i] = new SubMeshDescriptor(start, 3, MeshTopology.Triangles);
                    start += 3;
                }
                else
                {
                    Array.Copy(a, 0, all, start, a.Length);
                    desc[i] = new SubMeshDescriptor(start, a.Length, MeshTopology.Triangles);
                    start += a.Length;
                }
            }
            m.SetIndexBufferParams(total, IndexFormat.UInt32);
            m.SetIndexBufferData(all, 0, 0, total, flags);
            m.subMeshCount = subIndices.Count;
            for (int i = 0; i < desc.Length; i++) m.SetSubMesh(i, desc[i], flags);
            m.bounds = bounds;
            m.UploadMeshData(true);
            return m;
        }

        /// <summary>
        /// Section of the hull on the plane z = planeZ (ship space): convex hull of the intersection points.
        /// </summary>
        public static List<Vector2> Section(MeshData d, Matrix4x4 toRoot, float planeZ)
        {
            var local = new Vector3[d.VertexCount];
            for (int v = 0; v < d.VertexCount; v++) local[v] = toRoot.MultiplyPoint3x4(d.Positions[v]);
            var pts = new List<Vector2>();
            foreach (var idx in d.SubIndices)
            {
                for (int k = 0; k + 2 < idx.Length; k += 3)
                {
                    Edge(local[idx[k]], local[idx[k + 1]], planeZ, pts);
                    Edge(local[idx[k + 1]], local[idx[k + 2]], planeZ, pts);
                    Edge(local[idx[k + 2]], local[idx[k]], planeZ, pts);
                }
            }
            return ConvexHull(pts);
        }

        private static void Edge(Vector3 a, Vector3 b, float z, List<Vector2> pts)
        {
            float da = a.z - z, db = b.z - z;
            if ((da < 0f) == (db < 0f)) return;
            float t = da / (da - db);
            var p = Vector3.Lerp(a, b, t);
            pts.Add(new Vector2(p.x, p.y));
        }

        private static List<Vector2> ConvexHull(List<Vector2> p)
        {
            var res = new List<Vector2>();
            if (p.Count < 3) return res;
            p.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));
            var h = new Vector2[p.Count * 2];
            int k = 0;
            for (int i = 0; i < p.Count; i++)
            {
                while (k >= 2 && Cross(h[k - 2], h[k - 1], p[i]) <= 0f) k--;
                h[k++] = p[i];
            }
            for (int i = p.Count - 2, t = k + 1; i >= 0; i--)
            {
                while (k >= t && Cross(h[k - 2], h[k - 1], p[i]) <= 0f) k--;
                h[k++] = p[i];
            }
            for (int i = 0; i < k - 1; i++) res.Add(h[i]);
            return res;
        }

        private static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);

        /// <summary>Flat mesh (a fan) of the convex polygon, in the plane z = planeZ, visible from both sides.</summary>
        public static Mesh Cap(List<Vector2> poly, float planeZ)
        {
            var m = new Mesh { name = "SV_SectionCap" };
            int n = poly.Count;
            var v = new Vector3[n + 1];
            Vector2 c = Vector2.zero;
            foreach (var q in poly) c += q;
            c /= n;
            v[0] = new Vector3(c.x, c.y, planeZ);
            for (int i = 0; i < n; i++) v[i + 1] = new Vector3(poly[i].x, poly[i].y, planeZ);
            var t = new int[n * 6];
            for (int i = 0; i < n; i++)
            {
                int a = i + 1, b = (i + 1) % n + 1;
                t[i * 6 + 0] = 0; t[i * 6 + 1] = a; t[i * 6 + 2] = b;
                t[i * 6 + 3] = 0; t[i * 6 + 4] = b; t[i * 6 + 5] = a;
            }
            m.vertices = v;
            m.triangles = t;
            m.RecalculateNormals();
            m.RecalculateBounds();
            return m;
        }
    }
}
