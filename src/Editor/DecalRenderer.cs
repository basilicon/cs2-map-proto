using System.Collections.Generic;
using Godot;
using Cs2MapProto.Geometry;
using Cs2MapProto.Model;
using Decal = Cs2MapProto.Model.Decal;

namespace Cs2MapProto.Editor;

/// <summary>Shows the layout's decals: a quad per decal just off its surface, with the material's colour texture
/// (alpha kept, so cut-out lines and posters show their shape) once MaterialPreviews has it, a translucent colour
/// until then or without a CS2 install.</summary>
public partial class DecalRenderer : Node3D
{
    readonly List<MeshInstance3D> _quads = new();
    readonly Dictionary<string, StandardMaterial3D> _materials = new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>The preview lifts decals a little more than the export, so they never flicker against the floor.</summary>
    const float PreviewLift = 1f;

    public void Sync(MapDocument doc)
    {
        while (_quads.Count > doc.Decals.Count) { _quads[^1].QueueFree(); _quads.RemoveAt(_quads.Count - 1); }
        while (_quads.Count < doc.Decals.Count)
        {
            var mi = new MeshInstance3D { Layers = PreviewRenderer.PreviewLayer, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            AddChild(mi);
            _quads.Add(mi);
        }
        for (int i = 0; i < doc.Decals.Count; i++)
        {
            var d = doc.Decals[i];
            _quads[i].Mesh = Quad(d);
            _quads[i].MaterialOverride = string.IsNullOrEmpty(d.Material) ? null : MaterialFor(d.Material);
        }
    }

    static ArrayMesh Quad(Decal d)
    {
        var (c, r, u, n) = MapBuilder.DecalFrame(d);
        c += n * PreviewLift;
        Vector3 G(System.Numerics.Vector3 v) => Space.ToGodot(v);
        // Top-left, top-right, bottom-right, bottom-left, with the texture's corners.
        var pts = new[] { G(c - r + u), G(c + r + u), G(c + r - u), G(c - r - u) };
        var uvs = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
        var nrm = G(n);
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = pts;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Normal] = new[] { nrm, nrm, nrm, nrm };
        arrays[(int)Mesh.ArrayType.Index] = new[] { 0, 1, 2, 0, 2, 3 };
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    StandardMaterial3D MaterialFor(string material)
    {
        if (_materials.TryGetValue(material, out var m)) return m;
        var fallback = MaterialPreviews.FallbackColor(material);
        m = new StandardMaterial3D
        {
            AlbedoColor = fallback with { A = 0.6f },
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            Roughness = 0.9f,
        };
        _materials[material] = m;
        MaterialPreviews.Instance?.RequestWithAlpha(material, 256, r =>
        {
            if (r.Texture == null) return;
            m.AlbedoTexture = r.Texture;
            m.AlbedoColor = Colors.White;
        });
        return m;
    }
}
