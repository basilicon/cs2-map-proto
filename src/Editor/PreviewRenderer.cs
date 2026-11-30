using System.Collections.Generic;
using Godot;
using Cs2MapProto.Geometry;

namespace Cs2MapProto.Editor;

/// <summary>Shows the exact meshes the exporter will write, colored by kind with a world-space grid.</summary>
public partial class PreviewRenderer : Node3D
{
    [Export] public Shader PreviewShader { get; set; }
    /// <summary>Flat-colour / depth shader for the off-screen capture copies (SceneCapture).</summary>
    [Export] public Shader CaptureShader { get; set; }

    /// <summary>Visual layers: the editor camera sees Preview (and the overlay on its own layer); the capture
    /// copies sit on layers only SceneCapture's camera renders.</summary>
    public const uint PreviewLayer = 1, OverlayLayer = 1 << 1, SemanticLayer = 1 << 18, DepthLayer = 1 << 19;

    readonly Dictionary<MeshKind, ShaderMaterial> _materials = new();
    /// <summary>CS2 materials (painted by surfaces, or chosen as a build default), textured once MaterialPreviews
    /// loads them. Materials outside CS2's paks (the dev defaults) keep the colour of their mesh kind.</summary>
    readonly Dictionary<(string, float), ShaderMaterial> _surfaceMaterials = new();
    readonly Dictionary<MeshKind, ShaderMaterial> _semanticMaterials = new();
    MeshInstance3D _instance, _semantic, _depth;
    ShaderMaterial _depthMaterial;

    public ShaderMaterial DepthMaterial => _depthMaterial;

    static readonly Dictionary<MeshKind, Color> Colors = new()
    {
        [MeshKind.Floor] = new Color(0.62f, 0.66f, 0.70f),
        [MeshKind.Ramp] = new Color(0.55f, 0.70f, 0.55f),
        [MeshKind.Wall] = new Color(0.42f, 0.44f, 0.52f),
        [MeshKind.Obstacle] = new Color(0.85f, 0.52f, 0.30f),
        [MeshKind.PitBottom] = new Color(0.30f, 0.28f, 0.34f),
        [MeshKind.PitLiner] = new Color(0.36f, 0.34f, 0.40f),
        [MeshKind.Ceiling] = new Color(0.58f, 0.52f, 0.66f),
    };

    MeshInstance3D _ceilings;
    float _hideAbove = float.PositiveInfinity;

    /// <summary>Meshes whose lowest point is at or above this height (Hammer Z) aren't drawn. The capture copies
    /// always draw everything.</summary>
    public float HideAbove
    {
        get => _hideAbove;
        set
        {
            if (value == _hideAbove) return;
            _hideAbove = value;
            foreach (var m in _materials.Values) m.SetShaderParameter("hide_above", float.IsInfinity(value) ? 1e9f : value);
            foreach (var m in _surfaceMaterials.Values) m.SetShaderParameter("hide_above", float.IsInfinity(value) ? 1e9f : value);
        }
    }

    /// <summary>Roofs hide what's under them, so the editor turns them off in the top-down view. The capture
    /// copies always include them.</summary>
    public bool ShowCeilings
    {
        get => _showCeilings;
        set { _showCeilings = value; UpdateVisibility(); }
    }

    bool _showCeilings = true;
    MeshInstance3D _overrideMain, _overrideCeilings;

    /// <summary>Shows a plugin's meshes (e.g. a textured version of the map) instead of the editor's own preview;
    /// null restores it. The ceilings mesh follows ShowCeilings. The capture copies are unaffected.</summary>
    public void SetOverride(Mesh main, Mesh ceilings)
    {
        _overrideMain.Mesh = main;
        _overrideCeilings.Mesh = main != null ? ceilings : null;
        UpdateVisibility();
    }

    void UpdateVisibility()
    {
        bool over = _overrideMain?.Mesh != null;
        if (_instance != null) _instance.Visible = !over;
        if (_ceilings != null) _ceilings.Visible = !over && _showCeilings;
        if (_overrideMain != null) _overrideMain.Visible = over;
        if (_overrideCeilings != null) _overrideCeilings.Visible = over && _showCeilings;
    }

    public override void _Ready()
    {
        _instance = new MeshInstance3D { Name = "PreviewMesh", Layers = PreviewLayer };
        AddChild(_instance);
        _ceilings = new MeshInstance3D { Name = "PreviewCeilings", Layers = PreviewLayer };
        AddChild(_ceilings);
        _overrideMain = new MeshInstance3D { Name = "OverrideMesh", Layers = PreviewLayer };
        _overrideCeilings = new MeshInstance3D { Name = "OverrideCeilings", Layers = PreviewLayer };
        AddChild(_overrideMain);
        AddChild(_overrideCeilings);
        if (CaptureShader == null) return;
        _depthMaterial = new ShaderMaterial { Shader = CaptureShader };
        _depthMaterial.SetShaderParameter("mode", 1);
        var noShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        _semantic = new MeshInstance3D { Name = "SemanticMesh", Layers = SemanticLayer, CastShadow = noShadow };
        _depth = new MeshInstance3D { Name = "DepthMesh", Layers = DepthLayer, CastShadow = noShadow, MaterialOverride = _depthMaterial };
        AddChild(_semantic);
        AddChild(_depth);
    }

    Material SemanticMaterialFor(MeshKind kind)
    {
        if (_semanticMaterials.TryGetValue(kind, out var m)) return m;
        m = new ShaderMaterial { Shader = CaptureShader };
        m.SetShaderParameter("mode", 0);
        m.SetShaderParameter("flat_color", Plugins.CapturePalette.Kinds[kind]);
        _semanticMaterials[kind] = m;
        return m;
    }

    Material MaterialFor(MeshKind kind)
    {
        if (_materials.TryGetValue(kind, out var m)) return m;
        m = new ShaderMaterial { Shader = PreviewShader };
        m.SetShaderParameter("base_color", Colors[kind]);
        m.SetShaderParameter("hide_above", float.IsInfinity(_hideAbove) ? 1e9f : _hideAbove);
        _materials[kind] = m;
        return m;
    }

    Material SurfaceMaterialFor(Mat mat)
    {
        string material = mat.Name;
        var key = (material.ToLowerInvariant(), mat.Scale);
        if (_surfaceMaterials.TryGetValue(key, out var m)) return m;
        m = new ShaderMaterial { Shader = PreviewShader };
        m.SetShaderParameter("base_color", MaterialPreviews.FallbackColor(material));
        m.SetShaderParameter("hide_above", float.IsInfinity(_hideAbove) ? 1e9f : _hideAbove);
        _surfaceMaterials[key] = m;
        MaterialPreviews.Instance?.Request(material, MaterialPreviews.PreviewSize, r =>
        {
            if (r.Texture == null) return;
            m.SetShaderParameter("albedo_texture", r.Texture);
            m.SetShaderParameter("tex_world_size", new Vector2(r.FullWidth, r.FullHeight) * mat.Scale);
            m.SetShaderParameter("use_texture", true);
        });
        return m;
    }

    public void Show(BuiltMap map)
    {
        var mesh = new ArrayMesh();      // everything (capture copies)
        var preview = new ArrayMesh();   // everything but ceilings
        var ceilings = new ArrayMesh();
        // Faces by kind, and by material where it's one of CS2's (textured).
        var library = MaterialPreviews.Instance?.Library;
        var byKind = new Dictionary<(MeshKind kind, Mat? surface), (List<Vector3> v, List<Vector3> n, List<Vector2> b)>();
        foreach (var bm in map.Meshes)
        {
            var pm = bm.Mesh;
            // Every vertex carries its mesh's lowest height (UV2.x), so the shader can hide whole meshes by level.
            float baseZ = float.MaxValue;
            foreach (var v in pm.Vertices) baseZ = Mathf.Min(baseZ, v.Z);
            var b = new Vector2(baseZ, 0);
            for (int f = 0; f < pm.Faces.Count; f++)
            {
                var faceMat = pm.FaceMaterial(f);
                // Solid but not drawn (in front of pattern recesses): the recess behind it shows.
                if (string.Equals(faceMat.Name, PatternFaces.NoDraw, System.StringComparison.OrdinalIgnoreCase)) continue;
                // CS2 materials get their texture; without a CS2 install, surfaces still get a colour each.
                bool textured = library != null ? library.Contains(faceMat.Name) : map.SurfaceMaterials.Contains(faceMat.Name);
                var key = (bm.Kind, textured ? faceMat with { Name = faceMat.Name.ToLowerInvariant() } : (Mat?)null);
                if (!byKind.TryGetValue(key, out var lists)) byKind[key] = lists = (new(), new(), new());
                var loop = pm.Faces[f];
                var nrm = Space.ToGodot(pm.FaceNormal(f));
                // Godot treats clockwise triangles as front-facing; our loops are counter-clockwise, so fan in reverse.
                for (int i = 1; i < loop.Length - 1; i++)
                {
                    lists.v.Add(Space.ToGodot(pm.Vertices[loop[0]]));
                    lists.v.Add(Space.ToGodot(pm.Vertices[loop[i + 1]]));
                    lists.v.Add(Space.ToGodot(pm.Vertices[loop[i]]));
                    lists.n.Add(nrm); lists.n.Add(nrm); lists.n.Add(nrm);
                    lists.b.Add(b); lists.b.Add(b); lists.b.Add(b);
                }
            }
        }

        foreach (var ((kind, painted), (v, n, b)) in byKind)
        {
            if (v.Count == 0) continue;
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = v.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = n.ToArray();
            arrays[(int)Mesh.ArrayType.TexUV2] = b.ToArray();
            foreach (var target in new[] { mesh, kind == MeshKind.Ceiling ? ceilings : preview })
            {
                target.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
                target.SurfaceSetMaterial(target.GetSurfaceCount() - 1, painted is Mat pm ? SurfaceMaterialFor(pm) : MaterialFor(kind));
            }
        }
        _instance.Mesh = preview;
        _ceilings.Mesh = ceilings;
        if (_semantic == null) return;
        // The capture copies share the mesh; the semantic one swaps each kind's surface for its flat colour.
        _semantic.Mesh = _depth.Mesh = mesh;
        int surface = 0;
        foreach (var ((kind, _), (v, _, _)) in byKind)
            if (v.Count > 0) _semantic.SetSurfaceOverrideMaterial(surface++, SemanticMaterialFor(kind));
    }
}
