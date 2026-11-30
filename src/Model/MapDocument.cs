using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cs2MapProto.Model;

// All coordinates are in Hammer units, Hammer axes: X east, Y north, Z up.
// The editor converts to Godot space (Y up) only for display; see Space.cs.

[JsonConverter(typeof(Vec3JsonConverter))]
public struct Vec3
{
    public float X, Y, Z;
    public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }
    public override string ToString() => $"({X}, {Y}, {Z})";
}

/// <summary>A walkable corridor: a polyline with a width. Each point carries its own floor height,
/// so consecutive points at different Z become ramps.</summary>
/// <summary>How the corridor's outer edge turns at a path point.</summary>
public enum CornerStyle
{
    /// <summary>Edges meet in a point (mitred; very acute corners are bevelled so they can't spike out).</summary>
    Sharp,
    /// <summary>Corner cut off with one straight edge.</summary>
    Bevel,
    /// <summary>Corner rounded with an arc around the point.</summary>
    Round,
}

public sealed class PathShape
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public List<Vec3> Points { get; set; } = new();
    public float Width { get; set; } = 192f;

    /// <summary>Per-point Bezier tangent (XY offset to the outgoing control point; the incoming one is mirrored).
    /// Zero = sharp corner. Kept parallel to Points; use the helpers below to edit both together.</summary>
    public List<Vec3> Tangents { get; set; } = new();

    /// <summary>Per-point corner style (only matters at interior points). Kept parallel to Points.</summary>
    public List<CornerStyle> Corners { get; set; } = new();

    /// <summary>How far the floor extends past the first / last point when that end is a free, flat end
    /// (0 = stop exactly at the point). Independent of Width; older files default to half the width.</summary>
    public float? StartDepth { get; set; }
    public float? EndDepth { get; set; }

    /// <summary>Optional variation along the path's length (t = 0 at the first point, 1 at the last).</summary>
    public ProfileCurve WidthCurve { get; set; } = ProfileCurve.Flat(1);     // multiplier of Width
    public ProfileCurve ElevationCurve { get; set; } = ProfileCurve.Flat(0); // offset added to point heights (u)
    public ProfileCurve WallCurve { get; set; } = ProfileCurve.Flat(1);      // multiplier of the wall height

    /// <summary>Walls along each side of the path (left/right as seen walking from the first point to the last).
    /// Off leaves that edge open, e.g. a drop or a view into another area; the end walls at free ends stay.</summary>
    public bool WallLeft { get; set; } = true;
    public bool WallRight { get; set; } = true;
    /// <summary>Wall height on each side; null = the build's default wall height. The wall profile scales it.</summary>
    public float? WallHeightLeft { get; set; }
    public float? WallHeightRight { get; set; }
    /// <summary>Roof over the path: clearance from the floor to the ceiling's underside, following ramps and the
    /// elevation profile. null = open to the sky.</summary>
    public float? CeilingHeight { get; set; }
    /// <summary>Material of the walls along this path; null = the build's wall material.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string WallMaterial { get; set; }
    /// <summary>Texture scale of WallMaterial; null = Hammer's default (0.25).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? WallTextureScale { get; set; }

    public bool AnyProfile => WidthCurve.Enabled || ElevationCurve.Enabled || WallCurve.Enabled;

    public void Normalize()
    {
        WidthCurve ??= ProfileCurve.Flat(1);
        ElevationCurve ??= ProfileCurve.Flat(0);
        WallCurve ??= ProfileCurve.Flat(1);
        StartDepth ??= Width * 0.5f;
        EndDepth ??= Width * 0.5f;
        while (Tangents.Count < Points.Count) Tangents.Add(default);
        if (Tangents.Count > Points.Count) Tangents.RemoveRange(Points.Count, Tangents.Count - Points.Count);
        Corners ??= new();
        while (Corners.Count < Points.Count) Corners.Add(CornerStyle.Sharp);
        if (Corners.Count > Points.Count) Corners.RemoveRange(Points.Count, Corners.Count - Points.Count);
    }

    public CornerStyle CornerAt(int i) => i >= 0 && i < Corners.Count ? Corners[i] : CornerStyle.Sharp;
    public void SetCorner(int i, CornerStyle c) { Normalize(); Corners[i] = c; }

    public Vec3 TangentAt(int i) => i >= 0 && i < Tangents.Count ? Tangents[i] : default;
    public static bool IsZero(Vec3 t) => MathF.Abs(t.X) < 0.01f && MathF.Abs(t.Y) < 0.01f;
    public bool IsCurved(int i) => !IsZero(TangentAt(i));
    public bool AnyCurved() { for (int i = 0; i < Points.Count; i++) if (IsCurved(i)) return true; return false; }

    public void SetTangent(int i, Vec3 t) { Normalize(); Tangents[i] = new Vec3(t.X, t.Y, 0); }
    public void InsertPoint(int i, Vec3 p, Vec3 tangent = default, CornerStyle corner = CornerStyle.Sharp) { Normalize(); Points.Insert(i, p); Tangents.Insert(i, tangent); Corners.Insert(i, corner); }
    public void AddPoint(Vec3 p, Vec3 tangent = default, CornerStyle corner = CornerStyle.Sharp) => InsertPoint(Points.Count, p, tangent, corner);
    public void RemovePoint(int i) { Normalize(); Points.RemoveAt(i); Tangents.RemoveAt(i); Corners.RemoveAt(i); }

    /// <summary>Catmull-Rom style tangent through the neighbours: a sensible default curve.</summary>
    public Vec3 AutoTangent(int i)
    {
        if (Points.Count < 2) return default;
        var prev = Points[Math.Max(0, i - 1)];
        var next = Points[Math.Min(Points.Count - 1, i + 1)];
        float k = (i == 0 || i == Points.Count - 1) ? 1f / 3f : 1f / 6f;
        return new Vec3((next.X - prev.X) * k, (next.Y - prev.Y) * k, 0);
    }

    /// <summary>Reverses direction (tangents flip so the curve keeps its shape).</summary>
    public void Reverse()
    {
        Normalize();
        Points.Reverse();
        Tangents.Reverse();
        Corners.Reverse();
        (StartDepth, EndDepth) = (EndDepth, StartDepth);
        (WallLeft, WallRight) = (WallRight, WallLeft);
        (WallHeightLeft, WallHeightRight) = (WallHeightRight, WallHeightLeft);
        for (int i = 0; i < Tangents.Count; i++) Tangents[i] = new Vec3(-Tangents[i].X, -Tangents[i].Y, 0);
    }
}

public enum RegionKind
{
    /// <summary>Extra walkable floor (sites, open areas). Merged with paths at the same height.</summary>
    Floor,
    /// <summary>Solid block rising from Elevation by Height. Taller than ~64u can't be jumped on.</summary>
    Obstacle,
    /// <summary>Hole cut out of every floor it overlaps. Height = drop depth to the pit bottom (0 = bottomless).</summary>
    Pit,
    /// <summary>Roof slab over the floor at Elevation. Height = clearance from that floor to the slab's underside.</summary>
    Ceiling,
    /// <summary>Builds nothing: marks the space from Elevation up by Height, e.g. for plugins to attach meaning to
    /// ("subway", "market") or as a planning note.</summary>
    Area,
    /// <summary>Paints the floors it covers with Material: the tops of flat floors and ramps from Elevation up to
    /// Elevation + Height. Builds no geometry of its own; the floors are split along its outline.</summary>
    Surface,
}

/// <summary>A closed flat polygon at one elevation. Points' Z is ignored; Elevation applies to all.</summary>
public sealed class RegionShape
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public RegionKind Kind { get; set; }
    public List<Vec3> Points { get; set; } = new();
    public float Elevation { get; set; }
    public float Height { get; set; } = 128f;
    /// <summary>Area regions only: exports the volume as a func_bomb_target trigger for that site.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BombSite BombSite { get; set; }
    /// <summary>Surface regions only: the Hammer material path, e.g. "materials/de_dust/....vmat".</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Material { get; set; }
    /// <summary>Texture scale of Material (Hammer units per texel); null = Hammer's default (0.25).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? TextureScale { get; set; }
    /// <summary>Obstacles only: id of the WallPattern on its sides (over Material); null = none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Pattern { get; set; }
    /// <summary>Floor regions only: material of the walls along its edges; null = the build's wall material.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string WallMaterial { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? WallTextureScale { get; set; }
}

public enum BombSite { None, A, B }

/// <summary>How a pattern layer repeats over a wall.</summary>
public enum PatternLayerKind
{
    /// <summary>Panels Width x Height, one every SpacingX along the wall and every SpacingY up it (windows).</summary>
    Grid,
    /// <summary>Stripes Height tall across the whole wall, one every SpacingY up it (floor slabs, trims).</summary>
    HorizontalBands,
    /// <summary>Stripes Width wide up the whole wall, one every SpacingX along it (columns, mullions).</summary>
    VerticalBands,
}

/// <summary>One material laid over a pattern's base in a repeating arrangement. Distances are Hammer units on the
/// wall's face: X along the wall, Y up from the bottom of what the pattern is on (an obstacle's elevation, the
/// floor a wall stands on).</summary>
public sealed class PatternLayer
{
    public PatternLayerKind Kind { get; set; } = PatternLayerKind.Grid;
    public string Material { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? TextureScale { get; set; }
    public float SpacingX { get; set; } = 128f;
    public float SpacingY { get; set; } = 128f;
    public float Width { get; set; } = 96f;
    public float Height { get; set; } = 96f;
    /// <summary>Where the first panel / stripe starts.</summary>
    public float OffsetX { get; set; } = 16f;
    public float OffsetY { get; set; } = 16f;
    /// <summary>Only between these heights (Y, as above); null = no limit. E.g. no windows on the ground floor.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? From { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? To { get; set; }
    /// <summary>How far its pieces are set back into the wall (0 = flush). The recess is built for looks only: the
    /// wall's collision stays flat across it, so nobody can stand on a sill. At most half the wall's thickness.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public float Depth { get; set; }

    public PatternLayer Clone() => (PatternLayer)MemberwiseClone();
}

/// <summary>A wall texturing pattern, made in the Pattern Designer: a base material (e.g. a steel frame) with layers
/// of other materials over it (glass panels, concrete bands). Later layers cover earlier ones. Wall sections and
/// obstacles use one by its Id; their vertical faces are then split into pieces with the pattern's materials.</summary>
public sealed class WallPattern
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Pattern";
    public string BaseMaterial { get; set; } = "materials/dev/dev_measuregeneric01.vmat";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? BaseTextureScale { get; set; }
    public List<PatternLayer> Layers { get; set; } = new();

    /// <summary>A starting point: glass windows set 6u back in a frame, the skyscraper look.</summary>
    public static WallPattern Windows(string name) => new()
    {
        Name = name,
        BaseMaterial = "materials/de_train/hr_train_s2/metal/hrts2_metal_panelling_02.vmat",
        Layers =
        {
            new PatternLayer { Kind = PatternLayerKind.Grid, Material = "materials/glass/window_opaque_1c.vmat", SpacingX = 128, SpacingY = 128, Width = 96, Height = 80, OffsetX = 16, OffsetY = 32, Depth = 6 },
        },
    };

    public WallPattern Clone(string name) => new()
    {
        Name = name, BaseMaterial = BaseMaterial, BaseTextureScale = BaseTextureScale,
        Layers = Layers.ConvertAll(l => l.Clone()),
    };
}

/// <summary>A stretch of the walls along one side of a path, or along a floor region's outline, with its own height
/// and / or material. It's tied to its shape by a range along it, so it follows when the shape is edited: for a path
/// From / To count path points (1.5 = halfway between points 1 and 2; a range reaching the first or last point takes
/// that end's wall too), for a floor region they count outline edges (edge i runs from point i to i + 1).</summary>
public sealed class WallSection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Id of the path or floor region whose walls these are.</summary>
    public Guid Owner { get; set; }
    /// <summary>Paths: +1 = left side, -1 = right side (seen walking from the first point to the last). Regions: 0.</summary>
    public int Side { get; set; }
    public float From { get; set; }
    public float To { get; set; }
    /// <summary>Wall height above the floor; null = the shape's (its side's height and wall profile). 0 = no wall
    /// along this stretch (an opening).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? Height { get; set; }
    /// <summary>Material of these walls; null = the shape's wall material.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Material { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? TextureScale { get; set; }
    /// <summary>Id of the WallPattern on these walls' faces (over Material); null = none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Pattern { get; set; }

    public bool Covers(Guid owner, int side, float t) => owner == Owner && side == Side && t >= From - 1e-3f && t <= To + 1e-3f;
}

public enum Team { T, CT }

public sealed class SpawnPoint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Team Team { get; set; }
    public Vec3 Position { get; set; }
    public float Yaw { get; set; }
}

/// <summary>A CS2 model placed in the map (exported as a prop_static), standing on its origin.</summary>
public sealed class PropInstance
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>The Hammer model path, e.g. "models/props/de_dust/....vmdl".</summary>
    public string Model { get; set; } = "";
    public Vec3 Position { get; set; }
    /// <summary>Rotation about Z in degrees (Hammer's yaw).</summary>
    public float Yaw { get; set; }
    /// <summary>Uniform scale (Hammer's transform scale).</summary>
    public float Scale { get; set; } = 1f;
}

/// <summary>A decal / overlay: a material on a flat rectangle laid over a floor or wall (crosswalks, lane lines,
/// graffiti, posters). Exported as a thin mesh just off the surface, without collision, like Hammer's overlays.</summary>
public sealed class Decal
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Material { get; set; } = "";
    /// <summary>Centre of the rectangle, on the surface.</summary>
    public Vec3 Position { get; set; }
    /// <summary>Direction the decal faces (out of the surface): (0, 0, 1) on a floor, horizontal on a wall.</summary>
    public Vec3 Normal { get; set; } = new(0, 0, 1);
    /// <summary>Turn about the normal, in degrees (floors: 0 = the texture's top towards +Y; walls: 0 = upright).</summary>
    public float Rotation { get; set; }
    public float Width { get; set; } = 128f;
    public float Height { get; set; } = 128f;
}

/// <summary>A point light (CS2's light_omni2: a small sphere light), baked into the lightmap.</summary>
public sealed class PointLight
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Vec3 Position { get; set; }
    /// <summary>Hammer color255: "r g b" (0-255).</summary>
    public string Color { get; set; } = "255 226 186";
    /// <summary>Brightness in lumens (light_omni2's default unit).</summary>
    public float Brightness { get; set; } = 1000f;
    /// <summary>How far the light reaches (Hammer units).</summary>
    public float Range { get; set; } = 512f;
    public bool CastShadows { get; set; } = true;
}

/// <summary>The sun (light_environment) and the skybox (env_sky).</summary>
public sealed class LightingSettings
{
    public bool Sun { get; set; } = true;
    /// <summary>Degrees below the horizon the sunlight points (Hammer pitch; 90 = straight down).</summary>
    public float SunPitch { get; set; } = 50f;
    /// <summary>Compass direction the sunlight travels towards (Hammer yaw; 0 = +X / east, 90 = +Y / north).</summary>
    public float SunYaw { get; set; } = 35f;
    public string SunColor { get; set; } = "255 244 224";
    public float SunBrightness { get; set; } = 2f;
    public bool SunShadows { get; set; } = true;
    /// <summary>Flat sky light (light_environment's simple sky colour), filling the shadows.</summary>
    public string AmbientColor { get; set; } = "160 190 230";
    public float AmbientIntensity { get; set; } = 1f;
    public bool Sky { get; set; } = true;
    public string SkyMaterial { get; set; } = DefaultSky;
    public float SkyBrightness { get; set; } = 1f;

    public const string DefaultSky = "materials/skybox/sky_cs15_daylight01_hdr.vmat";
}

public sealed class BuildSettings
{
    public float FloorThickness { get; set; } = 16f;
    public bool PerimeterWalls { get; set; } = true;
    public float WallHeight { get; set; } = 192f;
    public float WallThickness { get; set; } = 16f;
    public float ObstacleUnjumpableHeight { get; set; } = 65f;
    public string FloorMaterial { get; set; } = "materials/dev/reflectivity_30.vmat";
    public string WallMaterial { get; set; } = "materials/dev/dev_measuregeneric01.vmat";
    public string ObstacleMaterial { get; set; } = "materials/dev/dev_measuregeneric01.vmat";
    public string CeilingMaterial { get; set; } = "materials/dev/dev_measuregeneric01.vmat";
    /// <summary>Texture scales of the materials above (Hammer units per texel; 0.25 is Hammer's default).</summary>
    public float FloorTextureScale { get; set; } = 0.25f;
    public float WallTextureScale { get; set; } = 0.25f;
    public float ObstacleTextureScale { get; set; } = 0.25f;
    public float CeilingTextureScale { get; set; } = 0.25f;
}

public sealed class ExportSettings
{
    /// <summary>Full path of the .vmap to write, e.g. ...\content\csgo_addons\myaddon\maps\proto.vmap</summary>
    public string VmapPath { get; set; } = "";
    /// <summary>Convert the text DMX to binary with CS2's dmxconvert.exe (what Hammer saves itself).</summary>
    public bool ConvertToBinary { get; set; }
    /// <summary>Run CS2's resourcecompiler after exporting so the map can be loaded with `map name` right away.</summary>
    public bool CompileAfterExport { get; set; }
    /// <summary>Bake lighting in that compile (slower). Without it the sun and point lights don't light the map.</summary>
    public bool BakeLighting { get; set; }
}

public sealed class MapDocument
{
    public int Version { get; set; } = 1;
    public float GridSize { get; set; } = 16f;
    public List<PathShape> Paths { get; set; } = new();
    public List<RegionShape> Regions { get; set; } = new();
    public List<SpawnPoint> Spawns { get; set; } = new();
    public List<PropInstance> Props { get; set; } = new();
    public List<PointLight> Lights { get; set; } = new();
    public List<Decal> Decals { get; set; } = new();
    /// <summary>Stretches of path / floor walls with their own height or material (see WallSection).</summary>
    public List<WallSection> WallSections { get; set; } = new();
    /// <summary>Wall texturing patterns (Pattern Designer), used by wall sections and obstacles.</summary>
    public List<WallPattern> Patterns { get; set; } = new();
    public LightingSettings Lighting { get; set; } = new();
    public BuildSettings Build { get; set; } = new();
    public ExportSettings Export { get; set; } = new();
    /// <summary>Add-on data by plugin id (see Plugins.IEditorHost.SetDocumentData). Left out of the file when empty.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement> Plugins { get; set; }

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);
    public static MapDocument FromJson(string json)
    {
        var d = JsonSerializer.Deserialize<MapDocument>(json, JsonOpts) ?? new MapDocument();
        foreach (var p in d.Paths) p.Normalize(); // older files have no Tangents
        d.Props ??= new();
        d.Lights ??= new();
        d.Decals ??= new();
        d.WallSections ??= new();
        d.Patterns ??= new();
        d.Lighting ??= new();
        return d;
    }
    public MapDocument Clone() => FromJson(ToJson());

    public void Save(string path) => File.WriteAllText(path, ToJson());

    /// <summary>Keeps the wall sections of a shape in place when its points change: map takes a position along the
    /// old shape (path points or region edges) to the new one; flip swaps the sides (a reversed path).</summary>
    public void RemapWallSections(Guid owner, Func<float, float> map, bool flip = false)
    {
        foreach (var w in WallSections)
        {
            if (w.Owner != owner) continue;
            float a = MathF.Max(0, map(w.From)), b = MathF.Max(0, map(w.To));
            (w.From, w.To) = a <= b ? (a, b) : (b, a);
            if (flip) w.Side = -w.Side;
        }
        WallSections.RemoveAll(w => w.Owner == owner && w.To - w.From < 1e-3f);
    }

    /// <summary>A point inserted at index i of a path or region outline: positions past it move up by one, and the
    /// old segment it splits maps (evenly) onto the two new ones.</summary>
    public void WallSectionsPointInserted(Guid owner, int i) => RemapWallSections(owner, t =>
        t >= i ? t + 1 : t > i - 1 ? (i - 1) + (t - (i - 1)) * 2f : t);

    /// <summary>Point i of a shape removed: the two segments next to it become one.</summary>
    public void WallSectionsPointRemoved(Guid owner, int i) => RemapWallSections(owner, t =>
        t >= i + 1 ? t - 1 : t > i - 1 ? (i - 1) + (t - (i - 1)) * 0.5f : t);

    public WallPattern PatternById(Guid? id) => id is Guid g ? Patterns.Find(p => p.Id == g) : null;

    /// <summary>Drops wall sections whose shape no longer exists.</summary>
    public void PruneWallSections()
    {
        var ids = new HashSet<Guid>();
        foreach (var p in Paths) ids.Add(p.Id);
        foreach (var r in Regions) ids.Add(r.Id);
        WallSections.RemoveAll(w => !ids.Contains(w.Owner));
    }
    public static MapDocument Load(string path) => FromJson(File.ReadAllText(path));

    /// <summary>A small layout that exercises every feature: two levels, ramps, an obstacle, a pit, a covered
    /// corridor with an overpass across it, a ceiling region, spawns.</summary>
    public static MapDocument CreateDemo()
    {
        var d = new MapDocument();
        d.Paths.Add(new PathShape
        {
            Width = 256,
            Points = { new(-1024, -768, 0), new(-1024, 256, 0), new(0, 256, 0), new(512, 256, 64), new(1024, 256, 64), new(1024, 1024, 64) },
        });
        d.Paths.Add(new PathShape
        {
            Width = 160,
            CeilingHeight = 160,
            Points = { new(0, 256, 0), new(0, -768, 0), new(1024, -768, 0) },
        });
        // Overpass: off the west corridor, up a ramp and across the covered corridor.
        d.Paths.Add(new PathShape
        {
            Width = 128,
            Points = { new(-1024, -512, 0), new(-768, -512, 0), new(-256, -512, 256), new(384, -512, 256) },
        });
        d.Regions.Add(new RegionShape
        {
            Kind = RegionKind.Floor, Elevation = 64,
            Points = { new(768, 896, 0), new(1408, 896, 0), new(1408, 1408, 0), new(768, 1408, 0) },
        });
        d.Regions.Add(new RegionShape
        {
            Kind = RegionKind.Obstacle, Elevation = 64, Height = 128,
            Points = { new(1024, 1088, 0), new(1152, 1088, 0), new(1152, 1216, 0), new(1024, 1216, 0) },
        });
        d.Regions.Add(new RegionShape
        {
            Kind = RegionKind.Obstacle, Elevation = 0, Height = 48,
            Points = { new(-1088, -64, 0), new(-1008, -64, 0), new(-1008, 16, 0), new(-1088, 16, 0) },
        });
        d.Regions.Add(new RegionShape
        {
            Kind = RegionKind.Pit, Elevation = 0, Height = 256,
            Points = { new(-64, -448, 0), new(64, -448, 0), new(64, -256, 0), new(-64, -256, 0) },
        });
        d.Regions.Add(new RegionShape
        {
            Kind = RegionKind.Ceiling, Elevation = 64, Height = 224,
            Points = { new(1088, 896, 0), new(1408, 896, 0), new(1408, 1408, 0), new(1088, 1408, 0) },
        });
        // 64u apart, two rows: well clear of each other and the walls.
        for (int i = 0; i < 5; i++)
        {
            d.Spawns.Add(new SpawnPoint { Team = Team.T, Position = new(-1088 + (i % 3) * 64, -768 + (i / 3) * 64, 0), Yaw = 90 });
            d.Spawns.Add(new SpawnPoint { Team = Team.CT, Position = new(864 + (i % 3) * 64, 1280 + (i / 3) * 64, 64), Yaw = 270 });
        }
        return d;
    }
}

public sealed class Vec3JsonConverter : JsonConverter<Vec3>
{
    public override Vec3 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var a = JsonSerializer.Deserialize<float[]>(ref reader, options) ?? Array.Empty<float>();
        return new Vec3(a.Length > 0 ? a[0] : 0, a.Length > 1 ? a[1] : 0, a.Length > 2 ? a[2] : 0);
    }

    public override void Write(Utf8JsonWriter writer, Vec3 v, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(v.X);
        writer.WriteNumberValue(v.Y);
        writer.WriteNumberValue(v.Z);
        writer.WriteEndArray();
    }
}
