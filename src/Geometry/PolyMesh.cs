using System;
using System.Collections.Generic;
using System.Numerics;

namespace Cs2MapProto.Geometry;

/// <summary>A material as a face carries it: the Hammer material path and its texture scale (Hammer units per
/// texel; 0.25 is Hammer's default, so a 512 px texture tiles every 128u). A plain path converts to the default scale.</summary>
public readonly record struct Mat(string Name, float Scale = Mat.DefaultScale)
{
    public const float DefaultScale = 0.25f;
    /// <remarks>Careful with `cond ? null : someMat`: the null converts through this to a Mat with no name; write
    /// `(Mat?)null` for "no material".</remarks>
    public static implicit operator Mat(string name) => new(name, DefaultScale);
    /// <summary>The scale, or the default when it's unset / not positive.</summary>
    public static float Valid(float? scale) => scale is float s && s > 0.001f ? s : DefaultScale;
}

/// <summary>Indexed polygon mesh in Hammer space. Faces are vertex loops, counter-clockwise when
/// seen from outside (the convention Hammer's CDmePolygonMesh uses). Vertices are welded on insert.</summary>
public sealed class PolyMesh
{
    public readonly List<Vector3> Vertices = new();
    public readonly List<int[]> Faces = new();
    public readonly List<int> FaceMaterials = new();
    /// <summary>Texture scale of each face (see Mat).</summary>
    public readonly List<float> FaceScales = new();
    public readonly List<string> Materials = new();
    /// <summary>Faces whose texture is stretched over them instead of tiled world-aligned (decals): texture
    /// coordinates are (dot(p - Origin, U) / Size.X, dot(p - Origin, V) / Size.Y), so Origin is the texture's
    /// top-left corner and Size the rectangle the whole texture covers.</summary>
    public readonly Dictionary<int, FaceUv> FaceUvs = new();

    public readonly record struct FaceUv(Vector3 Origin, Vector3 U, Vector3 V, Vector2 Size);

    readonly Dictionary<(long, long, long), int> _weld = new();
    const float WeldScale = 64f; // 1/64 unit

    public int AddVertex(Vector3 p)
    {
        var key = ((long)MathF.Round(p.X * WeldScale), (long)MathF.Round(p.Y * WeldScale), (long)MathF.Round(p.Z * WeldScale));
        if (_weld.TryGetValue(key, out int idx)) return idx;
        idx = Vertices.Count;
        Vertices.Add(p);
        _weld[key] = idx;
        return idx;
    }

    public int MaterialIndex(string material)
    {
        int i = Materials.IndexOf(material);
        if (i >= 0) return i;
        Materials.Add(material);
        return Materials.Count - 1;
    }

    public void AddFace(IReadOnlyList<int> loop, Mat material)
    {
        var clean = new List<int>(loop.Count);
        foreach (int v in loop)
            if (clean.Count == 0 || clean[^1] != v) clean.Add(v);
        while (clean.Count > 1 && clean[0] == clean[^1]) clean.RemoveAt(clean.Count - 1);
        if (clean.Count < 3) return;
        if (new HashSet<int>(clean).Count != clean.Count) return; // degenerate loop
        Faces.Add(clean.ToArray());
        FaceMaterials.Add(MaterialIndex(material.Name));
        FaceScales.Add(Mat.Valid(material.Scale));
    }

    /// <summary>Replaces faces by others (each original face index -> the faces that take its place, in its spot).
    /// Faces with their own texture coordinates (FaceUvs) keep them only when left alone.</summary>
    public void ReplaceFaces(Dictionary<int, List<(List<int> loop, Mat mat)>> replace)
    {
        var faces = new List<int[]>(Faces); var mats = new List<int>(FaceMaterials); var scales = new List<float>(FaceScales);
        var uvs = new Dictionary<int, FaceUv>(FaceUvs);
        Faces.Clear(); FaceMaterials.Clear(); FaceScales.Clear(); FaceUvs.Clear();
        for (int f = 0; f < faces.Count; f++)
        {
            if (replace.TryGetValue(f, out var with))
            {
                foreach (var (loop, mat) in with) AddFace(loop, mat);
                continue;
            }
            if (uvs.TryGetValue(f, out var uv)) FaceUvs[Faces.Count] = uv;
            Faces.Add(faces[f]); FaceMaterials.Add(mats[f]); FaceScales.Add(scales[f]);
        }
    }

    public Mat FaceMaterial(int f) => new(Materials[FaceMaterials[f]], FaceScales[f]);

    public void SetFaceMaterial(int f, Mat material)
    {
        FaceMaterials[f] = MaterialIndex(material.Name);
        FaceScales[f] = Mat.Valid(material.Scale);
    }

    public Vector3 FaceNormal(int f)
    {
        // Newell's method: robust for any planar-ish polygon.
        var loop = Faces[f];
        Vector3 n = Vector3.Zero;
        for (int i = 0; i < loop.Length; i++)
        {
            var p = Vertices[loop[i]];
            var q = Vertices[loop[(i + 1) % loop.Length]];
            n.X += (p.Y - q.Y) * (p.Z + q.Z);
            n.Y += (p.Z - q.Z) * (p.X + q.X);
            n.Z += (p.X - q.X) * (p.Y + q.Y);
        }
        float len = n.Length();
        return len > 1e-9f ? n / len : Vector3.UnitZ;
    }

    public (Vector3 min, Vector3 max) Bounds()
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var v in Vertices) { min = Vector3.Min(min, v); max = Vector3.Max(max, v); }
        return (min, max);
    }
}
