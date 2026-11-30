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
    /// <summary>Solid but not drawn: the part of a wall's face in front of a recess, so players and bullets meet the
    /// flat wall while the recess behind it shows.</summary>
    public const string NoDraw = "materials/tools/toolsnodraw.vmat";
    /// <summary>Recesses shallower than this are left flush.</summary>
    public const float MinDepth = 0.5f;

    /// <summary>The material at (x, y) on a face (x along it from its left end, y up from the base).</summary>
    public static Mat MaterialAt(WallPattern pattern, float x, float y)
    {
        for (int i = pattern.Layers.Count - 1; i >= 0; i--)
            if (Covers(pattern.Layers[i], x, y)) return LayerMat(pattern.Layers[i], pattern);
        return BaseMat(pattern);
    }

    /// <summary>The layer showing at (x, y): the topmost covering it, or -1 for the base.</summary>
    public static int LayerAt(WallPattern pattern, float x, float y)
    {
        for (int i = pattern.Layers.Count - 1; i >= 0; i--)
            if (Covers(pattern.Layers[i], x, y)) return i;
        return -1;
    }

    /// <summary>Material and recess depth at (x, y).</summary>
    static (Mat mat, float depth) LookAt(WallPattern pattern, float x, float y)
    {
        int i = LayerAt(pattern, x, y);
        return i < 0 ? (BaseMat(pattern), 0f) : (LayerMat(pattern.Layers[i], pattern), MathF.Max(0, pattern.Layers[i].Depth));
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
    /// vertex lying on another face's edge into that edge, so the mesh stays closed with matching edges.
    /// Pieces of a layer with a recess depth stay on the face, solid but not drawn (NoDraw), so the mesh's collision is
    /// still the flat wall; the recesses themselves (the layer's material at the back, the base material on the
    /// reveals around it) come back as a separate mesh, for building without collision. Depths are capped at
    /// maxDepth (half the wall's thickness: recesses from both faces mustn't meet). Null when there are none.</summary>
    public static PolyMesh Apply(PolyMesh mesh, WallPattern pattern, float baseZ, float maxDepth = float.MaxValue, Func<int, bool> filter = null)
    {
        if (pattern == null) return null;
        PolyMesh recesses = null;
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
            if (rects == null || (rects.Count == 1 && rects[0].mat == mesh.FaceMaterial(f) && rects[0].depth < MinDepth)) continue;

            // Each rectangle cut out of the face's own outline (which may slope along a ramp), back on the face.
            var pieces = new List<(List<int>, Mat)>();
            var outline = uv.Select(p => new Vector2(p.X - u0, p.Y)).ToList();
            Vector3 OnFace(Vector2 q) { var xy = right * (q.X + u0) + nh * c; return new Vector3(xy.X, xy.Y, q.Y + baseZ); }
            var recessed = new List<(List<Vector2> poly, Mat mat, float depth)>();
            foreach (var (x0, x1, y0, y1, mat, depth) in rects)
            {
                var poly = ClipRect(outline, x0, x1, y0, y1);
                if (poly.Count < 3 || MathF.Abs(Poly2.SignedArea(poly)) < 0.05f) continue;
                float d = MathF.Min(depth, maxDepth);
                // A piece cut off by the face's side edge stays flush: at a corner the neighbouring face's recess
                // would put its reveal on the same edge, which Hammer's mesh format can't hold (non-manifold).
                if (x0 < 0.01f || x1 > u1 - u0 - 0.01f) d = 0f;
                var idx = new List<int>(poly.Count);
                foreach (var q in poly)
                {
                    int vi = mesh.AddVertex(OnFace(q));
                    if (idx.Count == 0 || idx[^1] != vi) idx.Add(vi);
                }
                if (idx.Count > 1 && idx[0] == idx[^1]) idx.RemoveAt(idx.Count - 1);
                if (idx.Count < 3) continue;
                if (d >= MinDepth) { pieces.Add((idx, (Mat)NoDraw)); recessed.Add((poly, mat, d)); }
                else pieces.Add((idx, mat));
            }
            if (pieces.Count > 0) replace[f] = pieces;

            // The recesses behind the face: the back (facing out) and a reveal along each edge (facing into the
            // recess), except where two recesses of one depth meet: there they're one opening.
            if (recessed.Count == 0) continue;
            recesses ??= new PolyMesh();
            var n3 = new Vector3(nh.X, nh.Y, 0);
            var edges = new HashSet<(long, long, long, long, float)>();
            static long K(float v) => (long)MathF.Round(v * 64f);
            foreach (var (poly, _, d) in recessed)
                for (int i = 0; i < poly.Count; i++)
                    edges.Add((K(poly[i].X), K(poly[i].Y), K(poly[(i + 1) % poly.Count].X), K(poly[(i + 1) % poly.Count].Y), d));
            var baseMat = BaseMat(pattern);
            foreach (var (poly, mat, d) in recessed)
            {
                var back = poly.Select(q => recesses.AddVertex(OnFace(q) - n3 * d)).ToList();
                recesses.AddFace(back, mat);
                for (int i = 0; i < poly.Count; i++)
                {
                    var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                    if (edges.Contains((K(b.X), K(b.Y), K(a.X), K(a.Y), d))) continue;
                    recesses.AddFace(new[] { recesses.AddVertex(OnFace(a)), recesses.AddVertex(OnFace(b)), back[(i + 1) % poly.Count], back[i] }, baseMat);
                }
            }
        }
        if (replace.Count == 0) return recesses;
        mesh.ReplaceFaces(replace);
        FixTJunctions(mesh);
        return recesses;
    }

    /// <summary>The pattern over a face width wide, from v0 to v1 up: rectangles (x along the face from its left end,
    /// y up) each with its material, covering it exactly. Cells between all panel and stripe edges are merged: runs of
    /// one material along each row, then equal runs up the rows. Null when the pattern is too fine to lay out.</summary>
    public static List<(float x0, float x1, float y0, float y1, Mat mat, float depth)> Rects(WallPattern pattern, float width, float v0, float v1)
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
        var rects = new List<(float x0, float x1, float y0, float y1, Mat mat, float depth)>();
        var open = new Dictionary<(float, float, Mat, float), int>(); // run in the row below -> its rect
        for (int j = 0; j + 1 < Y.Count; j++)
        {
            float ym = (Y[j] + Y[j + 1]) * 0.5f;
            var next = new Dictionary<(float, float, Mat, float), int>();
            for (int i = 0; i + 1 < X.Count;)
            {
                var (mat, depth) = LookAt(pattern, (X[i] + X[i + 1]) * 0.5f, ym);
                int k = i + 1;
                while (k + 1 < X.Count && LookAt(pattern, (X[k] + X[k + 1]) * 0.5f, ym) == (mat, depth)) k++;
                var key = (X[i], X[k], mat, depth);
                if (open.TryGetValue(key, out int r)) { rects[r] = rects[r] with { y1 = Y[j + 1] }; next[key] = r; }
                else { rects.Add((X[i], X[k], Y[j], Y[j + 1], mat, depth)); next[key] = rects.Count - 1; }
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
