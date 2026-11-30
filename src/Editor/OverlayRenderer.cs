using System;
using System.Collections.Generic;
using Godot;
using Cs2MapProto.Geometry;
using Cs2MapProto.Model;
using Decal = Cs2MapProto.Model.Decal;

namespace Cs2MapProto.Editor;

/// <summary>Immediate-mode editor overlay: grid at the working elevation, shape outlines, point handles,
/// spawns, the in-progress draft and the cursor. Redrawn every frame (it's a few hundred vertices).</summary>
public partial class OverlayRenderer : Node3D
{
    MeshInstance3D _onTop, _inWorld;
    ImmediateMesh _onTopMesh, _inWorldMesh;
    StandardMaterial3D _onTopMat, _inWorldMat;

    static readonly Color PathColor = new(0.35f, 0.85f, 1f);
    static readonly Color FloorColor = new(0.6f, 0.9f, 0.6f);
    static readonly Color ObstacleColor = new(1f, 0.6f, 0.3f);
    static readonly Color PitColor = new(0.85f, 0.4f, 0.9f);
    static readonly Color CeilingColor = new(0.7f, 0.62f, 0.95f);
    static readonly Color AreaColor = new(0.35f, 0.85f, 0.95f);
    static readonly Color BombSiteColor = new(1f, 0.45f, 0.2f);
    static readonly Color SurfaceColor = new(0.85f, 0.9f, 0.35f);
    static readonly Color WallSectionColor = new(0.86f, 0.74f, 0.58f);
    static readonly Color SelectedColor = new(1f, 1f, 0.2f);
    static readonly Color HoverColor = new(1f, 1f, 1f);
    static readonly Color DraftColor = new(1f, 0.95f, 0.4f);
    static readonly Color TangentColor = new(1f, 0.45f, 0.75f);
    static readonly Color CurvedPointColor = new(0.55f, 0.95f, 1f);
    static readonly Color TColor = new(0.95f, 0.65f, 0.2f);
    static readonly Color CTColor = new(0.35f, 0.55f, 1f);
    static readonly Color PropColor = new(0.5f, 0.88f, 0.72f);
    static readonly Color LightColor = new(1f, 0.84f, 0.36f);
    static readonly Color DecalColor = new(0.96f, 0.6f, 0.86f);

    public override void _Ready()
    {
        _onTopMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            NoDepthTest = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            RenderPriority = 10,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        };
        _inWorldMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        };
        _onTopMesh = new ImmediateMesh();
        _inWorldMesh = new ImmediateMesh();
        _onTop = new MeshInstance3D { Mesh = _onTopMesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _inWorld = new MeshInstance3D { Mesh = _inWorldMesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        // Own layer, so off-screen captures (SceneCapture) leave the handles and grid out.
        _onTop.Layers = _inWorld.Layers = PreviewRenderer.OverlayLayer;
        AddChild(_inWorld);
        AddChild(_onTop);
    }

    readonly List<(Vector3, Color)> _lines = new();
    readonly List<(Vector3, Color)> _tris = new();
    readonly List<(Vector3, Color)> _gridLines = new();

    void Line(Vec3 a, Vec3 b, Color c) { _lines.Add((Space.ToGodot(a), c)); _lines.Add((Space.ToGodot(b), c)); }

    static Color RegionColor(RegionKind k) => k switch
    {
        RegionKind.Floor => FloorColor, RegionKind.Obstacle => ObstacleColor, RegionKind.Ceiling => CeilingColor, RegionKind.Area => AreaColor, RegionKind.Surface => SurfaceColor, _ => PitColor,
    };

    public void Draw(EditorRoot ed)
    {
        _lines.Clear(); _tris.Clear(); _gridLines.Clear();
        var doc = ed.Doc;

        DrawGrid(ed);

        // Path centrelines (flattened, so curves show as curves).
        for (int s = 0; s < doc.Paths.Count; s++)
        {
            bool sel = ed.SelectedPath == s;
            bool whole = sel && ed.Selected.IsWhole;
            var col = whole ? SelectedColor : sel ? SelectedColor with { A = 0.75f } : PathColor;
            var samples = PathSampler.Flatten(doc.Paths[s]);
            for (int i = 0; i + 1 < samples.Count; i++)
                Line(Lift(V(samples[i].P)), Lift(V(samples[i + 1].P)), sel ? col : Faded(ed, col, samples[i].P.Z));
        }
        for (int s = 0; s < doc.Regions.Count; s++)
        {
            var r = doc.Regions[s];
            bool sel = ed.SelectedRegion == s;
            var baseCol = r.Kind == RegionKind.Area && r.BombSite != BombSite.None ? BombSiteColor : RegionColor(r.Kind);
            var col = sel ? SelectedColor : Faded(ed, baseCol, r.Elevation);
            float top = r.Kind is RegionKind.Obstacle or RegionKind.Ceiling or RegionKind.Area ? r.Elevation + r.Height : r.Elevation;
            for (int i = 0; i < r.Points.Count; i++)
            {
                var a = r.Points[i]; var b = r.Points[(i + 1) % r.Points.Count];
                Line(new Vec3(a.X, a.Y, top + 1), new Vec3(b.X, b.Y, top + 1), col);
                if (r.Kind == RegionKind.Area)
                {
                    // An area is a volume with nothing built to show it: draw its floor outline and corner posts too.
                    Line(new Vec3(a.X, a.Y, r.Elevation + 1), new Vec3(b.X, b.Y, r.Elevation + 1), col);
                    Line(new Vec3(a.X, a.Y, r.Elevation + 1), new Vec3(a.X, a.Y, top + 1), col);
                }
            }
        }

        // Wall sections: with the Wall tool, the outline of each (where it's cut off from the rest of the wall, and
        // openings, which build nothing); the selected one also as a wireframe of its walls.
        if (ed.Built != null && (ed.CurrentTool == Tool.Wall || ed.SelectedWallSection >= 0))
            for (int i = 0; i < doc.WallSections.Count; i++)
            {
                var w = doc.WallSections[i];
                bool sel = ed.SelectedWallSection == i;
                if (!sel && ed.CurrentTool != Tool.Wall) continue;
                if (ed.Built.WallSectionAreas.TryGetValue(w.Id, out var areas))
                    foreach (var (area, z) in areas)
                    {
                        var col = sel ? SelectedColor : Faded(ed, WallSectionColor, z);
                        foreach (var loop in area)
                            for (int k = 0; k < loop.Count; k++)
                            {
                                var a = loop[k]; var b = loop[(k + 1) % loop.Count];
                                Line(new Vec3((float)a.x, (float)a.y, z + 1), new Vec3((float)b.x, (float)b.y, z + 1), col);
                            }
                    }
                if (!sel) continue;
                foreach (var bm in ed.Built.Meshes)
                {
                    if (bm.WallSection != w.Id) continue;
                    var m = bm.Mesh;
                    foreach (var f in m.Faces)
                        for (int k = 0; k < f.Length; k++)
                            Line(V(m.Vertices[f[k]]), V(m.Vertices[f[(k + 1) % f.Length]]), SelectedColor);
                }
            }

        // Bezier handles of the selected path.
        foreach (var h in ed.TangentHandles())
        {
            if (h.Type != HandleType.TangentOut) continue;
            var pIn = ed.PositionOf(h with { Type = HandleType.TangentIn });
            var pOut = ed.PositionOf(h);
            Line(Lift(pIn), Lift(pOut), TangentColor with { A = 0.7f });
        }

        // Draft.
        var draft = ed.Draft;
        for (int i = 0; i + 1 < draft.Count; i++) Line(Lift(draft[i]), Lift(draft[i + 1]), DraftColor);
        if (draft.Count > 0 && ed.CursorHammer is Vector3 c)
        {
            var cv = new Vec3(c.X, c.Y, ed.WorkZ);
            Line(Lift(draft[^1]), Lift(cv), DraftColor with { A = 0.6f });
            if (ed.CurrentTool != Tool.Path && draft.Count >= 2) Line(Lift(cv), Lift(draft[0]), DraftColor with { A = 0.3f });
        }

        // Handles.
        foreach (var h in ed.AllHandles())
        {
            var pos = ed.PositionOf(h);
            Color col;
            float size = 5f;
            bool inWholeSelection = ed.Selected.IsWhole && h.Type == ed.Selected.Type && h.Shape == ed.Selected.Shape;
            if (h == ed.Selected || inWholeSelection) { col = SelectedColor; size = h == ed.Selected ? 7f : 6f; }
            else if (h == ed.Hovered) { col = HoverColor; size = 7f; }
            else if (h.Type == HandleType.Spawn) col = doc.Spawns[h.Shape].Team == Team.T ? TColor : CTColor;
            else if (h.Type == HandleType.Prop) col = PropColor;
            else if (h.Type == HandleType.Light) col = LightColor;
            else if (h.Type == HandleType.Decal) col = DecalColor;
            else if (h.Type == HandleType.PathPoint) col = doc.Paths[h.Shape].IsCurved(h.Point) ? CurvedPointColor : PathColor;
            else col = RegionColor(doc.Regions[h.Shape].Kind);
            bool ofSelection = h.Shape == ed.Selected.Shape && (h.Type == ed.Selected.Type || (h.Type == HandleType.PathPoint && ed.SelectedPath == h.Shape));
            if (h != ed.Hovered && !ofSelection) col = Faded(ed, col, pos.Z);
            Square(ed, Space.ToGodot(Lift(pos)), size, col);
            if (h.Type == HandleType.Spawn) SpawnMarker(ed, doc.Spawns[h.Shape], col);
            if (h.Type == HandleType.Light) LightMarker(ed, doc.Lights[h.Shape], col, h == ed.Selected);
            if (h.Type == HandleType.Decal) DecalOutline(doc.Decals[h.Shape], h == ed.Selected || h == ed.Hovered ? col : col with { A = col.A * 0.45f });
            // Props show their model; the box marks the selected / hovered one, or stands in for a model not shown.
            if (h.Type == HandleType.Prop && (h == ed.Selected || h == ed.Hovered || ModelPreviews.Instance?.Loaded(doc.Props[h.Shape].Model) == null))
                PropBox(doc.Props[h.Shape], col);
        }
        foreach (var h in ed.TangentHandles())
        {
            var col = h == ed.Selected ? SelectedColor : h == ed.Hovered ? HoverColor : TangentColor;
            Diamond(ed, Space.ToGodot(Lift(ed.PositionOf(h))), h == ed.Selected ? 7f : 5.5f, col);
        }
        foreach (var d in draft) Square(ed, Space.ToGodot(Lift(d)), 5f, DraftColor);
        if (ed.DecalGhost is { } ghost) DecalOutline(ghost, DraftColor with { A = 0.8f });
        if (ed.CursorHammer is Vector3 cur && ed.CurrentTool != Tool.Select)
            Square(ed, Space.ToGodot(new Vec3(cur.X, cur.Y, ed.WorkZ)), 4f, DraftColor with { A = 0.7f });

        Flush(_onTopMesh, _onTopMat, _lines, _tris);
        Flush(_inWorldMesh, _inWorldMat, _gridLines, null);
    }

    /// <summary>Shapes on another level than the working elevation are drawn faint.</summary>
    static Color Faded(EditorRoot ed, Color c, float z) => ed.OffLevel(z) ? c with { A = c.A * 0.3f } : c;

    static Vec3 Lift(Vec3 v) => new(v.X, v.Y, v.Z + 1f);
    static Vec3 V(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);

    void Diamond(EditorRoot ed, Vector3 g, float px, Color c)
    {
        var cam = ed.Rig.Camera;
        float r = ed.Rig.WorldPerPixel(g) * px;
        var right = cam.GlobalBasis.X * r; var up = cam.GlobalBasis.Y * r;
        _tris.Add((g - right, c)); _tris.Add((g + up, c)); _tris.Add((g + right, c));
        _tris.Add((g - right, c)); _tris.Add((g + right, c)); _tris.Add((g - up, c));
    }

    void Square(EditorRoot ed, Vector3 g, float px, Color c)
    {
        var cam = ed.Rig.Camera;
        float r = ed.Rig.WorldPerPixel(g) * px;
        var right = cam.GlobalBasis.X * r; var up = cam.GlobalBasis.Y * r;
        var a = g - right - up; var b = g + right - up; var cc = g + right + up; var d = g - right + up;
        _tris.Add((a, c)); _tris.Add((cc, c)); _tris.Add((b, c));
        _tris.Add((a, c)); _tris.Add((d, c)); _tris.Add((cc, c));
    }

    void SpawnMarker(EditorRoot ed, SpawnPoint s, Color c)
    {
        // Player-sized box outline (32x32x72) plus a facing arrow.
        var p = s.Position;
        float yaw = Mathf.DegToRad(s.Yaw);
        var f = new Vec3(Mathf.Cos(yaw) * 40, Mathf.Sin(yaw) * 40, 0);
        Line(new Vec3(p.X, p.Y, p.Z + 2), new Vec3(p.X + f.X, p.Y + f.Y, p.Z + 2), c);
        for (int i = 0; i < 4; i++)
        {
            float a0 = Mathf.Pi / 4 + i * Mathf.Pi / 2, a1 = a0 + Mathf.Pi / 2;
            var q0 = new Vec3(p.X + Mathf.Cos(a0) * 22.6f, p.Y + Mathf.Sin(a0) * 22.6f, p.Z);
            var q1 = new Vec3(p.X + Mathf.Cos(a1) * 22.6f, p.Y + Mathf.Sin(a1) * 22.6f, p.Z);
            Line(q0, q1, c);
            Line(new Vec3(q0.X, q0.Y, p.Z + 72), new Vec3(q1.X, q1.Y, p.Z + 72), c);
            Line(q0, new Vec3(q0.X, q0.Y, p.Z + 72), c);
        }
    }

    /// <summary>A light: a small star, a drop line to the working elevation (lights hang in the air, so this shows
    /// where they are from above), and its range on the floor when selected.</summary>
    void LightMarker(EditorRoot ed, PointLight l, Color c, bool selected)
    {
        var p = l.Position;
        const float r = 10f;
        Line(new Vec3(p.X - r, p.Y, p.Z), new Vec3(p.X + r, p.Y, p.Z), c);
        Line(new Vec3(p.X, p.Y - r, p.Z), new Vec3(p.X, p.Y + r, p.Z), c);
        Line(new Vec3(p.X, p.Y, p.Z - r), new Vec3(p.X, p.Y, p.Z + r), c);
        if (MathF.Abs(p.Z - ed.WorkZ) > 1f) Line(new Vec3(p.X, p.Y, p.Z), new Vec3(p.X, p.Y, ed.WorkZ), c with { A = c.A * 0.35f });
        if (!selected) return;
        const int n = 48;
        for (int i = 0; i < n; i++)
        {
            float a0 = Mathf.Tau * i / n, a1 = Mathf.Tau * (i + 1) / n;
            Line(new Vec3(p.X + Mathf.Cos(a0) * l.Range, p.Y + Mathf.Sin(a0) * l.Range, ed.WorkZ + 1),
                 new Vec3(p.X + Mathf.Cos(a1) * l.Range, p.Y + Mathf.Sin(a1) * l.Range, ed.WorkZ + 1), c with { A = 0.5f });
        }
    }

    /// <summary>A decal's rectangle, with a tick on its top edge so its rotation reads.</summary>
    void DecalOutline(Decal d, Color c)
    {
        var (ctr, r, u, n) = MapBuilder.DecalFrame(d);
        ctr += n * 1.5f;
        Vec3 V3(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);
        var pts = new[] { ctr - r - u, ctr + r - u, ctr + r + u, ctr - r + u };
        for (int i = 0; i < 4; i++) Line(V3(pts[i]), V3(pts[(i + 1) % 4]), c);
        var top = ctr + u;
        var tick = System.Numerics.Vector3.Normalize(u) * MathF.Min(12f, u.Length());
        Line(V3(top), V3(top + tick), c);
    }

    /// <summary>The prop's bounding box as placed (yaw and scale applied).</summary>
    void PropBox(PropInstance p, Color c)
    {
        var (min, max) = EditorRoot.PropBounds(p.Model);
        var xf = PropRenderer.TransformOf(p.Position, p.Yaw, p.Scale);
        var corners = new Vector3[8];
        for (int i = 0; i < 8; i++)
            corners[i] = xf * Space.ToGodot((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
        foreach (var (a, b) in new[] { (0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7) })
        {
            _lines.Add((corners[a], c));
            _lines.Add((corners[b], c));
        }
    }

    void DrawGrid(EditorRoot ed)
    {
        var cam = ed.Rig.Camera;
        var vp = ed.GetViewport().GetVisibleRect().Size;
        // Centre the grid on where the camera looks at the working plane.
        var o = cam.ProjectRayOrigin(vp / 2); var d = cam.ProjectRayNormal(vp / 2);
        float z = ed.WorkZ;
        Vector3 center = Mathf.Abs(d.Y) > 1e-4f && (z - o.Y) / d.Y > 0 ? o + d * ((z - o.Y) / d.Y) : new Vector3(o.X, z, o.Z);
        float extent = ed.Rig.IsTopDown ? ed.Rig.TopDownSize * 0.9f * Mathf.Max(1f, vp.X / vp.Y) : 4096f;
        float step = Mathf.Max(ed.Doc.GridSize, 16f);
        while (extent / step > 80) step *= 2;
        float x0 = Mathf.Floor((center.X - extent) / step) * step, x1 = center.X + extent;
        float z0 = Mathf.Floor((center.Z - extent) / step) * step, z1 = center.Z + extent;
        float y = z - 0.5f;
        for (float x = x0; x <= x1; x += step)
        {
            var col = Mathf.IsZeroApprox(Mathf.PosMod(x, step * 8)) ? new Color(1, 1, 1, 0.22f) : new Color(1, 1, 1, 0.08f);
            _gridLines.Add((new Vector3(x, y, z0), col)); _gridLines.Add((new Vector3(x, y, z1), col));
        }
        for (float zz = z0; zz <= z1; zz += step)
        {
            var col = Mathf.IsZeroApprox(Mathf.PosMod(zz, step * 8)) ? new Color(1, 1, 1, 0.22f) : new Color(1, 1, 1, 0.08f);
            _gridLines.Add((new Vector3(x0, y, zz), col)); _gridLines.Add((new Vector3(x1, y, zz), col));
        }
    }

    static void Flush(ImmediateMesh mesh, Material mat, List<(Vector3, Color)> lines, List<(Vector3, Color)> tris)
    {
        mesh.ClearSurfaces();
        if (lines.Count > 0)
        {
            mesh.SurfaceBegin(Mesh.PrimitiveType.Lines, mat);
            foreach (var (p, c) in lines) { mesh.SurfaceSetColor(c); mesh.SurfaceAddVertex(p); }
            mesh.SurfaceEnd();
        }
        if (tris != null && tris.Count > 0)
        {
            mesh.SurfaceBegin(Mesh.PrimitiveType.Triangles, mat);
            foreach (var (p, c) in tris) { mesh.SurfaceSetColor(c); mesh.SurfaceAddVertex(p); }
            mesh.SurfaceEnd();
        }
    }
}
