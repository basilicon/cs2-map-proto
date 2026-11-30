using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Cs2MapProto.Model;

namespace Cs2MapProto.Geometry;

/// <summary>Lays a WallPattern over a mesh's vertical faces: each face is cut into rectangles along the pattern's
/// panel and stripe edges, and each piece takes the material over it (the topmost layer covering it, else the base).
/// The pattern runs from each face's left end (seen from outside) along it, and up from baseZ.</summary>
public static class PatternFaces
{
    const int MaxCuts = 1024; // per face and direction: a pattern finer than this leaves the face as it is

    /// <summary>The material at (x, y) on a face (x along it from its left end, y up from the base).</summary>
    public static Mat MaterialAt(WallPattern pattern, float x, float y)
    {
        for (int i = pattern.Layers.Count - 1; i >= 0; i--)
            if (Covers(pattern.Layers[i], x, y)) return LayerMat(pattern.Layers[i], pattern);
        return BaseMat(pattern);
    }

    public static Mat BaseMat(WallPattern p) => new(p.BaseMaterial, Mat.Valid(p.BaseTextureScale));
    public static Mat LayerMat(PatternLayer l, WallPattern p) =>
        string.IsNullOrWhiteSpace(l.Material) ? BaseMat(p) : new Mat(l.Material, Mat.Valid(l.TextureScale));

    public static bool Covers(PatternLayer l, float x, float y)
    {
        if (l.From is float lo && y < lo) return false;
        if (l.To is float hi && y >= hi) return false;
        bool inX = l.Kind == PatternLayerKind.HorizontalBands || InRepeat(x, l.OffsetX, l.SpacingX, l.Width);
        bool inY = l.Kind == PatternLayerKind.VerticalBands || InRepeat(y, l.OffsetY, l.SpacingY, l.Height);
        return inX && inY;
    }

    static bool InRepeat(float v, float offset, float spacing, float size)
    {
        if (size <= 0) return false;
        spacing = MathF.Max(1f, spacing);
        if (size >= spacing) return true;
        float m = (v - offset) % spacing;
        if (m < 0) m += spacing;
        return m < size;
    }

    /// <summary>Where pieces of a layer start and end along one direction, within [lo, hi].</summary>
    static void Cuts(List<float> into, float lo, float hi, float offset, float spacing, float size)
    {
        if (size <= 0) return;
        spacing = MathF.Max(1f, spacing);
        if (size >= spacing) return;
        float k0 = MathF.Floor((lo - offset) / spacing) - 1;
        for (float k = k0; ; k++)
        {
            float a = offset + k * spacing;
            if (a > hi) break;
            into.Add(a); into.Add(a + size);
            if (into.Count > MaxCuts * 2) return;
        }
    }

    /// <summary>Splits the mesh's vertical faces by the pattern (faces passing the filter only), then inserts every
    /// vertex lying on another face's edge into that edge, so the mesh stays closed with matching edges.</summary>
    public static void Apply(PolyMesh mesh, WallPattern pattern, float baseZ, Func<int, bool> filter = null)
    {
        if (pattern == null) return;
        var replace = new Dictionary<int, List<(List<int> loop, Mat mat)>>();
        int faceCount = mesh.Faces.Count;
        for (int f = 0; f < faceCount; f++)
        {
            if (filter != null && !filter(f)) continue;
            var n = mesh.FaceNormal(f);
            if (MathF.Abs(n.Z) > 1e-3f) continue;
            var nh = Vector2.Normalize(new Vector2(n.X, n.Y));
            var right = new Vector2(-nh.Y, nh.X); // cross(-n, up): the viewer's right, looking at the face from outside
            var loop = mesh.Faces[f];
            var uv = loop.Select(i => new Vector2(Vector2.Dot(new Vector2(mesh.Vertices[i].X, mesh.Vertices[i].Y), right), mesh.Vertices[i].Z - baseZ)).ToList();
            float c = Vector2.Dot(new Vector2(mesh.Vertices[loop[0]].X, mesh.Vertices[loop[0]].Y), nh);
            float u0 = uv.Min(p => p.X), u1 = uv.Max(p => p.X), v0 = uv.Min(p => p.Y), v1 = uv.Max(p => p.Y);
            if (u1 - u0 < 0.5f || v1 - v0 < 0.5f) continue;

            var rects = Rects(pattern, u1 - u0, v0, v1);
            if (rects == null || (rects.Count == 1 && rects[0].mat == mesh.FaceMaterial(f))) continue;

            // Each rectangle cut out of the face's own outline (which may slope along a ramp), back on the face.
            var pieces = new List<(List<int>, Mat)>();
            var outline = uv.Select(p => new Vector2(p.X - u0, p.Y)).ToList();
            foreach (var (x0, x1, y0, y1, mat) in rects)
            {
                var poly = ClipRect(outline, x0, x1, y0, y1);
                if (poly.Count < 3 || MathF.Abs(Poly2.SignedArea(poly)) < 0.05f) continue;
                var idx = new List<int>(poly.Count);
                foreach (var q in poly)
                {
                    var xy = right * (q.X + u0) + nh * c;
                    int vi = mesh.AddVertex(new Vector3(xy.X, xy.Y, q.Y + baseZ));
                    if (idx.Count == 0 || idx[^1] != vi) idx.Add(vi);
                }
                if (idx.Count > 1 && idx[0] == idx[^1]) idx.RemoveAt(idx.Count - 1);
                if (idx.Count >= 3) pieces.Add((idx, mat));
            }
            if (pieces.Count > 0) replace[f] = pieces;
        }
        if (replace.Count == 0) return;
        mesh.ReplaceFaces(replace);
        FixTJunctions(mesh);
    }

    /// <summary>The pattern over a face width wide, from v0 to v1 up: rectangles (x along the face from its left end,
    /// y up) each with its material, covering it exactly. Cells between all panel and stripe edges are merged: runs of
    /// one material along each row, then equal runs up the rows. Null when the pattern is too fine to lay out.</summary>
    public static List<(float x0, float x1, float y0, float y1, Mat mat)> Rects(WallPattern pattern, float width, float v0, float v1)
    {
        var xs = new List<float> { 0, width };
        var ys = new List<float> { v0, v1 };
        foreach (var l in pattern.Layers)
        {
            if (l.Kind != PatternLayerKind.HorizontalBands) Cuts(xs, 0, width, l.OffsetX, l.SpacingX, l.Width);
            if (l.Kind != PatternLayerKind.VerticalBands) Cuts(ys, v0, v1, l.OffsetY, l.SpacingY, l.Height);
            if (l.From is float lo) ys.Add(lo);
            if (l.To is float hi) ys.Add(hi);
        }
        if (xs.Count > MaxCuts * 2 || ys.Count > MaxCuts * 2) return null;
        var X = Distinct(xs, 0, width);
        var Y = Distinct(ys, v0, v1);
        var rects = new List<(float x0, float x1, float y0, float y1, Mat mat)>();
        var open = new Dictionary<(float, float, Mat), int>(); // run in the row below -> its rect
        for (int j = 0; j + 1 < Y.Count; j++)
        {
            float ym = (Y[j] + Y[j + 1]) * 0.5f;
            var next = new Dictionary<(float, float, Mat), int>();
            for (int i = 0; i + 1 < X.Count;)
            {
                var mat = MaterialAt(pattern, (X[i] + X[i + 1]) * 0.5f, ym);
                int k = i + 1;
                while (k + 1 < X.Count && MaterialAt(pattern, (X[k] + X[k + 1]) * 0.5f, ym) == mat) k++;
                var key = (X[i], X[k], mat);
                if (open.TryGetValue(key, out int r)) { rects[r] = rects[r] with { y1 = Y[j + 1] }; next[key] = r; }
                else { rects.Add((X[i], X[k], Y[j], Y[j + 1], mat)); next[key] = rects.Count - 1; }
                i = k;
            }
            open = next;
        }
        return rects;
    }

    static List<float> Distinct(List<float> v, float lo, float hi)
    {
        var r = new List<float>();
        foreach (var x in v.Select(x => Math.Clamp(x, lo, hi)).OrderBy(x => x))
            if (r.Count == 0 || x - r[^1] > 0.25f) r.Add(x);
        if (hi - r[^1] > 1e-4f) { if (hi - r[^1] <= 0.25f) r[^1] = hi; else r.Add(hi); }
        return r;
    }

    /// <summary>Sutherland-Hodgman: a convex polygon (any winding kept) cut to the rectangle.</summary>
    static List<Vector2> ClipRect(List<Vector2> poly, float x0, float x1, float y0, float y1)
    {
        var p = poly;
        p = Clip(p, q => q.X - x0, (a, b) => Lerp(a, b, (x0 - a.X) / (b.X - a.X)));
        p = Clip(p, q => x1 - q.X, (a, b) => Lerp(a, b, (x1 - a.X) / (b.X - a.X)));
        p = Clip(p, q => q.Y - y0, (a, b) => Lerp(a, b, (y0 - a.Y) / (b.Y - a.Y)));
        p = Clip(p, q => y1 - q.Y, (a, b) => Lerp(a, b, (y1 - a.Y) / (b.Y - a.Y)));
        return p;

        static Vector2 Lerp(Vector2 a, Vector2 b, float t) => a + (b - a) * t;
        static List<Vector2> Clip(List<Vector2> pts, Func<Vector2, float> inside, Func<Vector2, Vector2, Vector2> cross)
        {
            var res = new List<Vector2>();
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i]; var b = pts[(i + 1) % pts.Count];
                float da = inside(a), db = inside(b);
                if (da >= 0) res.Add(a);
                if ((da >= 0) != (db >= 0) && MathF.Abs(da - db) > 1e-9f) res.Add(cross(a, b));
            }
            // Drop repeats the clip can leave where a corner lands on the cut.
            for (int i = res.Count - 1; i >= 0 && res.Count > 0; i--)
                if (Vector2.DistanceSquared(res[i], res[(i + 1) % res.Count]) < 1e-6f) res.RemoveAt(i);
            return res;
        }
    }

    /// <summary>Every vertex lying inside another face's edge (a T-junction left by splitting a face) is inserted
    /// into that edge, so neighbouring faces share their edges exactly, as Hammer's half-edge meshes need.</summary>
    public static void FixTJunctions(PolyMesh mesh)
    {
        const float Cell = 32f, Tol = 0.02f;
        var grid = new Dictionary<(int, int, int), List<int>>();
        (int, int, int) Key(Vector3 p) => ((int)MathF.Floor(p.X / Cell), (int)MathF.Floor(p.Y / Cell), (int)MathF.Floor(p.Z / Cell));
        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            var k = Key(mesh.Vertices[i]);
            if (!grid.TryGetValue(k, out var l)) grid[k] = l = new List<int>();
            l.Add(i);
        }
        var cache = new Dictionary<(int, int), List<int>>();
        List<int> OnEdge(int a, int b)
        {
            if (cache.TryGetValue((a, b), out var hit)) return hit;
            var pa = mesh.Vertices[a]; var pb = mesh.Vertices[b];
            var d = pb - pa; float len2 = d.LengthSquared();
            var found = new List<(float t, int v)>();
            if (len2 > 1e-6f)
            {
                var lo = Key(Vector3.Min(pa, pb) - new Vector3(Tol)); var hi = Key(Vector3.Max(pa, pb) + new Vector3(Tol));
                for (int x = lo.Item1; x <= hi.Item1; x++)
                    for (int y = lo.Item2; y <= hi.Item2; y++)
                        for (int z = lo.Item3; z <= hi.Item3; z++)
                        {
                            if (!grid.TryGetValue((x, y, z), out var list)) continue;
                            foreach (int v in list)
                            {
                                if (v == a || v == b) continue;
                                float t = Vector3.Dot(mesh.Vertices[v] - pa, d) / len2;
                                if (t <= 1e-4f || t >= 1 - 1e-4f) continue;
                                if (Vector3.DistanceSquared(pa + d * t, mesh.Vertices[v]) < Tol * Tol) found.Add((t, v));
                            }
                        }
            }
            var res = found.OrderBy(x => x.t).Select(x => x.v).ToList();
            cache[(a, b)] = res;
            return res;
        }
        for (int f = 0; f < mesh.Faces.Count; f++)
        {
            var loop = mesh.Faces[f];
            List<int> fixedLoop = null;
            for (int i = 0; i < loop.Length; i++)
            {
                var extra = OnEdge(loop[i], loop[(i + 1) % loop.Length]);
                if (extra.Count == 0 && fixedLoop == null) continue;
                fixedLoop ??= loop.Take(i).ToList();
                fixedLoop.Add(loop[i]);
                foreach (int v in extra) if (!loop.Contains(v)) fixedLoop.Add(v);
            }
            if (fixedLoop != null) mesh.Faces[f] = fixedLoop.ToArray();
        }
    }
}
