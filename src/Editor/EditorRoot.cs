using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using Cs2MapProto.Export;
using Cs2MapProto.Geometry;
using Cs2MapProto.Model;
using Decal = Cs2MapProto.Model.Decal;

namespace Cs2MapProto.Editor;

public enum HandleType { None, PathPoint, RegionPoint, Spawn, TangentOut, TangentIn, Prop, Light, Decal, WallSection }

/// <summary>Something the user can pick. Point = -1 on a PathPoint/RegionPoint handle means the whole shape.</summary>
public readonly record struct Handle(HandleType Type, int Shape, int Point)
{
    public static readonly Handle None = new(HandleType.None, -1, -1);
    public bool IsNone => Type == HandleType.None;
    public bool IsWhole => Point < 0 && Type is HandleType.PathPoint or HandleType.RegionPoint;
    public bool IsTangent => Type is HandleType.TangentOut or HandleType.TangentIn;
    public static Handle WholePath(int s) => new(HandleType.PathPoint, s, -1);
    public static Handle WholeRegion(int s) => new(HandleType.RegionPoint, s, -1);
}

/// <summary>Owns the document and turns input into edits. Rebuilds the preview from MapBuilder whenever
/// the document changes, so the viewport always shows exactly what gets exported.</summary>
public partial class EditorRoot : Node3D
{
    [Export] public EditorUi Ui { get; set; }
    [Export] public CameraRig Rig { get; set; }
    [Export] public PreviewRenderer Preview { get; set; }
    [Export] public OverlayRenderer Overlay { get; set; }
    /// <summary>The preview's sun and environment, driven by the Lighting settings.</summary>
    [Export] public DirectionalLight3D Sun { get; set; }
    [Export] public WorldEnvironment World { get; set; }

    public MapDocument Doc { get; private set; } = MapDocument.CreateDemo();
    public Tool CurrentTool { get; private set; } = Tool.Select;
    public Handle Selected { get; private set; } = Handle.None;
    public Handle Hovered { get; private set; } = Handle.None;
    public float WorkZ { get; private set; }
    public readonly List<Vec3> Draft = new();
    public Vector3? CursorHammer { get; private set; }
    public BuiltMap Built { get; private set; }
    public string DocPath => _docPath;

    /// <summary>For plugins (via EditorHost): the document was edited or replaced / the build was refreshed.</summary>
    public event Action DocumentChanged, Rebuilt;
    /// <summary>RefreshSelectionUi ran: the selection or its properties changed.</summary>
    public event Action SelectionChanged;
    List<Plugins.IEditorPlugin> _plugins = new();

    /// <summary>Path whose curve handles are shown (selected path, point or tangent), or -1.</summary>
    public int SelectedPath => Selected.Type is HandleType.PathPoint or HandleType.TangentOut or HandleType.TangentIn ? Selected.Shape : -1;
    public int SelectedRegion => Selected.Type == HandleType.RegionPoint ? Selected.Shape : -1;
    public int SelectedWallSection => Selected.Type == HandleType.WallSection ? Selected.Shape : -1;

    readonly Stack<string> _undo = new(), _redo = new();
    string _docPath;
    bool _dirtyGeometry = true;
    bool _busy;
    Handle _branchFrom = Handle.None; // path point the current Path draft started on

    // Drag state
    bool _dragging, _dragVertical, _dragPushedUndo;
    Vector2 _dragStartMouse;
    Vec3 _dragAnchor;
    float _dragAccumZ;
    List<(Handle h, Vec3 start)> _dragItems = new();

    const float PickRadiusPx = 10f;

    /// <summary>Vertical gap that separates two levels, as the builder sees it: standing player height plus a
    /// floor slab. Shapes at least this far from the working elevation are on another level: drawn faded,
    /// picked after those on the working level, and hidden from the top view while they're above it.</summary>
    public float LevelGap => 72f + MathF.Max(1f, Doc.Build.FloorThickness);
    public bool OffLevel(float z) => MathF.Abs(z - WorkZ) >= LevelGap;

    // A click on the selected shape where others overlap moves on to the next one on release (unless it dragged).
    bool _cycleOnRelease;
    const float WeldEpsilon = 0.5f;

    /// <summary>Material for new Surface regions: the one last picked or used, and its texture scale.</summary>
    string _surfaceMaterial;
    float _surfaceScale = Mat.DefaultScale;
    /// <summary>Surface tool mode: false = paint (click a floor), true = clip (drag a line to split a surface).</summary>
    public bool SurfaceClipMode { get; private set; }
    /// <summary>Wall tool mode: false = pick (click a wall to select its stretch), true = split (click to cut it).</summary>
    public bool WallSplitMode { get; private set; }
    Vector2 _clipPress; // where the clip line's first point was pressed (screen), to tell a drag from a click

    /// <summary>Model the Prop tool places: the one last picked or placed.</summary>
    string _propModel;
    /// <summary>Yaw of the next prop placed (R rotates it while the Prop tool is active).</summary>
    float _propYaw;
    PropRenderer _props;
    public int SelectedProp => Selected.Type == HandleType.Prop ? Selected.Shape : -1;

    /// <summary>Settings of the next light the Light tool places; its Z is the height above the working elevation.</summary>
    readonly PointLight _lightTemplate = new() { Position = new Vec3(0, 0, 128) };
    LightRenderer _lights;
    DecalRenderer _decals;

    /// <summary>Settings of the next decal the Decal tool places (its material, size and rotation).</summary>
    readonly Decal _decalTemplate = new() { Material = null };
    /// <summary>Decal and Prop tools: place on walls (true) or floors.</summary>
    public bool MountOnWall { get; private set; }
    /// <summary>Where a Decal tool click would put the next decal (drawn as an outline), or null.</summary>
    public Decal DecalGhost { get; private set; }
    bool _colorPicking; // a colour picker is open and its first change already pushed the undo step

    public override void _Ready()
    {
        if (TryRunCli()) return;

        var previews = new MaterialPreviews { Name = "MaterialPreviews" };
        AddChild(previews);
        previews.OpenLibrary(Doc.Export.VmapPath);
        VmapExporter.TextureSize = m => previews.Library?.TextureSize(m);
        AddChild(new ModelPreviews { Name = "ModelPreviews" });
        _props = new PropRenderer { Name = "Props" };
        Preview.AddChild(_props);
        _lights = new LightRenderer { Name = "Lights" };
        Preview.AddChild(_lights);
        _decals = new DecalRenderer { Name = "Decals" };
        Preview.AddChild(_decals);

        // The capture copies of the preview are only for SceneCapture's camera.
        Rig.Camera.CullMask &= ~(PreviewRenderer.SemanticLayer | PreviewRenderer.DepthLayer);
        var capture = new SceneCapture { Name = "SceneCapture", Preview = Preview };
        AddChild(capture);
        _plugins = Plugins.PluginLoader.LoadAll(new Plugins.EditorHost(this, capture));

        Ui.SetTool(CurrentTool);
        Ui.ToolChosen += SetTool;
        Ui.NewRequested += () => { PushUndo(); Doc = new MapDocument(); _docPath = null; AfterDocReplaced("New map"); };
        Ui.OpenChosen += path =>
        {
            try { PushUndo(); Doc = MapDocument.Load(path); _docPath = path; AfterDocReplaced($"Opened {path}"); }
            catch (Exception e) { Ui.SetStatus($"Open failed: {e.Message}"); }
        };
        Ui.SaveChosen += SaveTo;
        Ui.SaveRequested += SaveCurrent;
        Ui.ExportRequested += () => _ = ExportAsync();
        Ui.UndoRequested += Undo;
        Ui.RedoRequested += Redo;
        Ui.ViewModeChosen += top => { if (Rig.IsTopDown != top) Rig.ToggleMode(); };
        Ui.PropertiesEdited += ApplyPropertyEdits;
        // Refresh the inspector too: path wall heights that follow the default show the new value.
        Ui.SettingsEdited += () => { ApplySettingsEdits(); MarkUnsaved(); RefreshSelectionUi(); };
        Rig.RightClicked += HandleRightClick;
        Ui.ProfileKindChanged += RefreshProfileUi;
        Ui.WallProfileRequested += () => { Ui.ProfileKind.Select(WallProfileKind); RefreshProfileUi(); };
        Ui.ProfileEditStarted += PushUndo;
        Ui.ProfileChanged += ApplyProfileEdit;
        Ui.ProfileEnabledToggled += SetProfileEnabled;
        Ui.ProfileResetRequested += ResetProfile;
        Ui.MaterialPickRequested += PickMaterialField;
        Ui.MaterialResetRequested += () => { if (SelectedWallSection >= 0) SetWallSectionMaterial(null); else SetObstacleMaterial(null); };
        Ui.SurfaceModeChosen += split => { if (CurrentTool == Tool.Wall) SetWallSplitMode(split); else SetSurfaceClipMode(split); };
        Ui.MountModeChosen += SetMountOnWall;
        Ui.BuildMaterialPickRequested += PickBuildMaterial;
        Ui.BuildMaterialResetRequested += which => SetBuildMaterial(which, BuildMaterialOf(new BuildSettings(), which));
        Ui.PropModelPickRequested += PickPropModel;
        Ui.SkyPickRequested += () => Ui.MaterialBrowser.Open(Doc.Lighting.SkyMaterial, SetSky, MaterialSet.Sky);
        Ui.SkyResetRequested += () => SetSky(LightingSettings.DefaultSky);
        Ui.ShapeWallMaterialPickRequested += () =>
        {
            if (SelectedWallOwner() is { } owner) Ui.MaterialBrowser.Open(owner.material ?? Doc.Build.WallMaterial, SetShapeWallMaterial);
        };
        Ui.ShapeWallMaterialResetRequested += () => SetShapeWallMaterial(null);
        var designer = Ui.PatternDesigner;
        designer.Document = () => Doc;
        designer.BeforeEdit = PushUndo;
        designer.AfterEdit = () => AfterEdit();
        designer.Browser = Ui.MaterialBrowser;
        designer.UseOnSelection = () => SelectionTakesPattern ? id => AssignPattern(id) : null;
        Ui.PatternChosen += ChoosePattern;
        Ui.PatternDesignRequested += () => designer.Open(SelectedPattern);
        Ui.ColorPickOpened += () => _colorPicking = false;
        Ui.ColorPickClosed += () => _colorPicking = false;
        // Default materials from CS2 show their textures once the paks are open, so rebuild the preview then.
        previews.LibraryOpened += () => { _dirtyGeometry = true; SyncSettingsToUi(); };

        // godot -- --load <layout.json> opens a layout at startup.
        var args = OS.GetCmdlineUserArgs();
        int li = Array.IndexOf(args, "--load");
        if (li >= 0 && li + 1 < args.Length)
        {
            try { Doc = MapDocument.Load(args[li + 1]); _docPath = args[li + 1]; AfterDocReplaced($"Opened {_docPath}"); return; }
            catch (Exception e) { GD.PrintErr($"--load failed: {e.Message}"); }
        }
        AfterDocReplaced("Demo layout loaded. 1-9 tools, Tab toggles view, F frames, Ctrl+E exports.");
    }

    // ------------------------------------------------------------------ CLI (headless testing / scripting)

    /// <summary>godot --headless -- --export &lt;in.json|demo&gt; &lt;out.vmap&gt; [--compile]</summary>
    bool TryRunCli()
    {
        var args = OS.GetCmdlineUserArgs();
        int i = Array.IndexOf(args, "--export");
        if (i < 0 || i + 2 >= args.Length) return false;
        int exitCode = 0;
        try
        {
            var doc = args[i + 1] == "demo" ? MapDocument.CreateDemo() : MapDocument.Load(args[i + 1]);
            var library = Cs2.MaterialLibrary.Open(args[i + 2]);
            VmapExporter.TextureSize = m => library?.TextureSize(m);
            var map = MapBuilder.Build(doc);
            foreach (var w in map.Warnings) GD.Print("warning: " + w);
            GD.Print(VmapExporter.Export(map, args[i + 2]));
            if (args.Contains("--compile")) GD.Print(Cs2Tools.Compile(args[i + 2], doc.Export.BakeLighting || args.Contains("--bake")).summary);
        }
        catch (Exception e) { GD.PrintErr(e.ToString()); exitCode = 1; }
        GetTree().Quit(exitCode);
        return true;
    }

    // ------------------------------------------------------------------ document lifecycle

    void AfterDocReplaced(string status)
    {
        Selected = Handle.None;
        Draft.Clear();
        SyncSettingsToUi();
        RefreshSelectionUi();
        _dirtyGeometry = true;
        RebuildNow();
        if (Built != null && Built.Meshes.Count > 0) FrameAll();
        Ui.SetStatus(status);
        _unsaved = false;
        RefreshDocInfo();
        DocumentChanged?.Invoke();
    }

    bool _unsaved;

    public override void _ExitTree()
    {
        foreach (var p in _plugins)
            try { p.Shutdown(); } catch (Exception e) { GD.PrintErr($"Plugin {p.Id} shutdown: {e}"); }
        _plugins.Clear();
    }

    internal void MarkUnsaved()
    {
        if (_unsaved) return;
        _unsaved = true;
        RefreshDocInfo();
    }

    void RefreshDocInfo() =>
        Ui.SetDocInfo(_docPath != null ? System.IO.Path.GetFileName(_docPath) : "Untitled layout", _unsaved);

    void PushUndo()
    {
        MarkUnsaved();
        _undo.Push(Doc.ToJson());
        _redo.Clear();
        if (_undo.Count > 200) { var keep = _undo.Take(200).Reverse().ToList(); _undo.Clear(); keep.ForEach(_undo.Push); }
    }

    void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(Doc.ToJson());
        Doc = MapDocument.FromJson(_undo.Pop());
        MarkUnsaved();
        SyncSettingsToUi();
        AfterEdit(keepSelection: false);
        Ui.SetStatus("Undo");
    }

    void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(Doc.ToJson());
        Doc = MapDocument.FromJson(_redo.Pop());
        MarkUnsaved();
        SyncSettingsToUi();
        AfterEdit(keepSelection: false);
        Ui.SetStatus("Redo");
    }

    void AfterEdit(bool keepSelection = true)
    {
        if (!keepSelection || !HandleExists(Selected)) Selected = Handle.None;
        _dirtyGeometry = true;
        RefreshSelectionUi();
        DocumentChanged?.Invoke();
    }

    void SaveTo(string path)
    {
        try { Doc.Save(path); _docPath = path; _unsaved = false; RefreshDocInfo(); Ui.SetStatus($"Saved {path}"); }
        catch (Exception e) { Ui.SetStatus($"Save failed: {e.Message}"); }
    }

    void SaveCurrent()
    {
        if (_docPath != null) SaveTo(_docPath);
        else Ui.SaveDialog.PopupCentered(new Vector2I(900, 600));
    }

    void RebuildNow()
    {
        if (!_dirtyGeometry) return;
        _dirtyGeometry = false;
        try
        {
            Built = MapBuilder.Build(Doc);
            Preview.Show(Built);
            _props?.Sync(Doc);
            _lights?.Sync(Doc, Sun, World);
            _decals?.Sync(Doc);
            Ui.SetWarnings(Built.Warnings.Distinct().ToList());
            Rebuilt?.Invoke();
        }
        catch (Exception e)
        {
            Ui.SetWarnings(Array.Empty<string>(), "Build error: " + e.Message);
            GD.PrintErr(e);
        }
    }

    void FrameAll()
    {
        var pts = AllHandles().Select(h => Space.ToGodot(PositionOf(h))).ToList();
        if (pts.Count == 0) return;
        var box = new Aabb(pts[0], Vector3.Zero);
        foreach (var p in pts) box = box.Expand(p);
        Rig.Frame(box);
    }

    // ------------------------------------------------------------------ export

    async Task ExportAsync()
    {
        if (_busy) return;
        ApplySettingsEdits();
        var path = Doc.Export.VmapPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            Ui.PromptExportPath(exportAfter: true);
            Ui.SetStatus("Choose where to write the .vmap: ...\\content\\csgo_addons\\<addon>\\maps\\<name>.vmap");
            return;
        }
        RebuildNow();
        _busy = true;
        Ui.SetStatus("Exporting...");
        var map = Built;
        bool binary = Doc.Export.ConvertToBinary, compile = Doc.Export.CompileAfterExport, bake = Doc.Export.BakeLighting;
        try
        {
            string result = await Task.Run(() =>
            {
                var msg = VmapExporter.Export(map, path, binary ? Cs2Tools.Tool(path, "dmxconvert.exe") : null);
                if (!Cs2Tools.IsInAddon(path, out _))
                    msg += " | Note: Hammer/the compiler only see maps in ...\\content\\csgo_addons\\<addon>\\maps\\";
                else if (compile) msg += " | " + Cs2Tools.Compile(path, bake).summary;
                else msg += " | Hammer: reopen this file to see it. The game still has the old build until you compile (tick 'Compile after export').";
                return msg;
            });
            Ui.SetStatus(result);
            Ui.SetLastExport(true, $"Exported {DateTime.Now:HH:mm}");
            if (_docPath != null) { Doc.Save(_docPath); _unsaved = false; RefreshDocInfo(); }
        }
        catch (Exception e) { Ui.SetStatus($"Export failed: {e.Message}"); Ui.SetLastExport(false, "Export failed"); GD.PrintErr(e); }
        finally { _busy = false; }
    }

    // ------------------------------------------------------------------ handles

    /// <summary>Every point marker (path points, region points, spawns). Curve handles are separate.</summary>
    public IEnumerable<Handle> AllHandles()
    {
        for (int s = 0; s < Doc.Paths.Count; s++)
            for (int p = 0; p < Doc.Paths[s].Points.Count; p++) yield return new Handle(HandleType.PathPoint, s, p);
        for (int s = 0; s < Doc.Regions.Count; s++)
        {
            // Surfaces follow floors (filled, then clipped), so their corners have no markers to drag.
            if (Doc.Regions[s].Kind == Model.RegionKind.Surface) continue;
            for (int p = 0; p < Doc.Regions[s].Points.Count; p++) yield return new Handle(HandleType.RegionPoint, s, p);
        }
        for (int s = 0; s < Doc.Spawns.Count; s++) yield return new Handle(HandleType.Spawn, s, 0);
        for (int s = 0; s < Doc.Props.Count; s++) yield return new Handle(HandleType.Prop, s, 0);
        for (int s = 0; s < Doc.Lights.Count; s++) yield return new Handle(HandleType.Light, s, 0);
        for (int s = 0; s < Doc.Decals.Count; s++) yield return new Handle(HandleType.Decal, s, 0);
    }

    /// <summary>Bezier handles of the selected path's curved points.</summary>
    public IEnumerable<Handle> TangentHandles()
    {
        int s = SelectedPath;
        if (s < 0 || s >= Doc.Paths.Count) yield break;
        var path = Doc.Paths[s];
        for (int i = 0; i < path.Points.Count; i++)
            if (path.IsCurved(i))
            {
                yield return new Handle(HandleType.TangentOut, s, i);
                yield return new Handle(HandleType.TangentIn, s, i);
            }
    }

    bool HandleExists(Handle h) => h.Type switch
    {
        HandleType.PathPoint or HandleType.TangentOut or HandleType.TangentIn =>
            h.Shape < Doc.Paths.Count && h.Point < Doc.Paths[h.Shape].Points.Count && (h.Point >= 0 || h.Type == HandleType.PathPoint),
        HandleType.RegionPoint => h.Shape < Doc.Regions.Count && h.Point < Doc.Regions[h.Shape].Points.Count,
        HandleType.Spawn => h.Shape < Doc.Spawns.Count,
        HandleType.Prop => h.Shape < Doc.Props.Count,
        HandleType.Light => h.Shape < Doc.Lights.Count,
        HandleType.Decal => h.Shape < Doc.Decals.Count,
        HandleType.WallSection => h.Shape < Doc.WallSections.Count,
        _ => false,
    };

    public Vec3 PositionOf(Handle h)
    {
        int pi = Math.Max(0, h.Point); // whole shapes are anchored on their first point
        switch (h.Type)
        {
            case HandleType.PathPoint: return Doc.Paths[h.Shape].Points[pi];
            case HandleType.RegionPoint:
                var r = Doc.Regions[h.Shape];
                return new Vec3(r.Points[pi].X, r.Points[pi].Y, r.Elevation);
            case HandleType.Spawn: return Doc.Spawns[h.Shape].Position;
            case HandleType.Prop: return Doc.Props[h.Shape].Position;
            case HandleType.Light: return Doc.Lights[h.Shape].Position;
            case HandleType.Decal: return Doc.Decals[h.Shape].Position;
            case HandleType.WallSection: return WallSectionAnchor(Doc.WallSections[h.Shape]);
            case HandleType.TangentOut or HandleType.TangentIn:
                var path = Doc.Paths[h.Shape];
                var p = path.Points[h.Point]; var t = path.TangentAt(h.Point);
                float sign = h.Type == HandleType.TangentOut ? 1 : -1;
                return new Vec3(p.X + t.X * sign, p.Y + t.Y * sign, p.Z);
        }
        return default;
    }

    /// <summary>Sets a single point handle (not whole shapes).</summary>
    void SetPosition(Handle h, Vec3 v)
    {
        switch (h.Type)
        {
            case HandleType.PathPoint: Doc.Paths[h.Shape].Points[h.Point] = v; break;
            case HandleType.RegionPoint:
                Doc.Regions[h.Shape].Points[h.Point] = new Vec3(v.X, v.Y, 0);
                Doc.Regions[h.Shape].Elevation = v.Z; // a region is flat: vertical moves shift the whole region
                break;
            case HandleType.Spawn: Doc.Spawns[h.Shape].Position = v; break;
            case HandleType.Prop: Doc.Props[h.Shape].Position = v; break;
            case HandleType.Light: Doc.Lights[h.Shape].Position = v; break;
            case HandleType.Decal: Doc.Decals[h.Shape].Position = v; break;
            case HandleType.TangentOut or HandleType.TangentIn:
                var path = Doc.Paths[h.Shape];
                var p = path.Points[h.Point];
                float sign = h.Type == HandleType.TangentOut ? 1 : -1;
                path.SetTangent(h.Point, new Vec3((v.X - p.X) * sign, (v.Y - p.Y) * sign, 0));
                break;
        }
    }

    static bool Same(Vec3 a, Vec3 b) =>
        MathF.Abs(a.X - b.X) < WeldEpsilon && MathF.Abs(a.Y - b.Y) < WeldEpsilon && MathF.Abs(a.Z - b.Z) < WeldEpsilon;

    /// <summary>The point handles that move together with h. Path points sitting exactly on top of each other
    /// (branch junctions, joined ends) are welded and move as one unless detach is set.</summary>
    List<Handle> MoveSet(Handle h, bool detach)
    {
        var set = new List<Handle>();
        switch (h.Type)
        {
            case HandleType.PathPoint when h.IsWhole:
                for (int i = 0; i < Doc.Paths[h.Shape].Points.Count; i++) set.Add(new Handle(HandleType.PathPoint, h.Shape, i));
                break;
            case HandleType.RegionPoint when h.IsWhole:
                for (int i = 0; i < Doc.Regions[h.Shape].Points.Count; i++) set.Add(new Handle(HandleType.RegionPoint, h.Shape, i));
                break;
            case HandleType.TangentOut or HandleType.TangentIn:
                set.Add(new Handle(HandleType.PathPoint, h.Shape, h.Point));
                break;
            default:
                set.Add(h);
                break;
        }
        if (detach) return set;

        // Pull in welded path points from other paths.
        var anchors = set.Where(x => x.Type == HandleType.PathPoint).Select(PositionOf).ToList();
        for (int s = 0; s < Doc.Paths.Count; s++)
        {
            if (h.IsWhole && h.Type == HandleType.PathPoint && s == h.Shape) continue;
            var pts = Doc.Paths[s].Points;
            for (int i = 0; i < pts.Count; i++)
            {
                var cand = new Handle(HandleType.PathPoint, s, i);
                if (!set.Contains(cand) && anchors.Any(a => Same(a, pts[i]))) set.Add(cand);
            }
        }
        return set;
    }

    Handle PickHandle(Vector2 mouse, bool includeTangents = true, Func<Handle, bool> filter = null)
    {
        var hits = PickHandles(mouse, includeTangents, filter);
        return hits.Count > 0 ? hits[0] : Handle.None;
    }

    /// <summary>Markers under the mouse, best first: those on the working level before those on other levels,
    /// then by distance on screen.</summary>
    List<Handle> PickHandles(Vector2 mouse, bool includeTangents = true, Func<Handle, bool> filter = null)
    {
        var cam = Rig.Camera;
        var hits = new List<(Handle h, bool off, float d)>();
        var candidates = includeTangents ? TangentHandles().Concat(AllHandles()) : AllHandles();
        foreach (var h in candidates)
        {
            if (filter != null && !filter(h)) continue;
            var pos = PositionOf(h);
            var g = Space.ToGodot(pos);
            if (cam.IsPositionBehind(g)) continue;
            float d = cam.UnprojectPosition(g).DistanceTo(mouse);
            // Prefer the selected shape's markers when they overlap others (e.g. at a branch junction).
            if (h.Shape == Selected.Shape && (h.Type == Selected.Type || (h.IsTangent && SelectedPath == h.Shape))) d -= 2f;
            if (h.IsTangent) d -= 1f;
            if (d < PickRadiusPx) hits.Add((h, OffLevel(pos.Z), d));
        }
        return hits.OrderBy(x => x.off).ThenBy(x => x.d).Select(x => x.h).ToList();
    }

    /// <summary>Finds the path or region edge under the mouse. For paths, insertAt is the index a new point would get.</summary>
    /// <summary>Path and region edges under the mouse, one per shape, best first (working level first, then
    /// distance on screen). For paths, insertAt is the index a new point would get.</summary>
    List<(HandleType type, int shape, int insertAt, float z)> PickEdges(Vector2 mouse)
    {
        var cam = Rig.Camera;
        var best = new Dictionary<(HandleType, int), (int insertAt, float z, float d)>();
        void Test(HandleType t, int s, Vec3 a, Vec3 b, int insertAt)
        {
            var ga = Space.ToGodot(a); var gb = Space.ToGodot(b);
            if (cam.IsPositionBehind(ga) || cam.IsPositionBehind(gb)) return;
            var sa = cam.UnprojectPosition(ga); var sb = cam.UnprojectPosition(gb);
            var closest = Geometry2D.GetClosestPointToSegment(mouse, sa, sb);
            float d = closest.DistanceTo(mouse);
            if (d >= PickRadiusPx || (best.TryGetValue((t, s), out var prev) && prev.d <= d)) return;
            float f = sa.DistanceTo(sb) > 0.01f ? sa.DistanceTo(closest) / sa.DistanceTo(sb) : 0;
            best[(t, s)] = (insertAt, a.Z + (b.Z - a.Z) * f, d);
        }
        for (int s = 0; s < Doc.Paths.Count; s++)
        {
            var samples = PathSampler.Flatten(Doc.Paths[s]);
            for (int i = 0; i + 1 < samples.Count; i++)
            {
                var a = samples[i].P; var b = samples[i + 1].P;
                Test(HandleType.PathPoint, s, new Vec3(a.X, a.Y, a.Z), new Vec3(b.X, b.Y, b.Z), samples[i].Segment + 1);
            }
        }
        for (int s = 0; s < Doc.Regions.Count; s++)
        {
            var r = Doc.Regions[s];
            float top = r.Kind is Model.RegionKind.Obstacle or Model.RegionKind.Ceiling or Model.RegionKind.Area ? r.Elevation + r.Height : r.Elevation;
            for (int i = 0; i < r.Points.Count; i++)
            {
                var a = r.Points[i]; var b = r.Points[(i + 1) % r.Points.Count];
                Test(HandleType.RegionPoint, s, new Vec3(a.X, a.Y, top), new Vec3(b.X, b.Y, top), i + 1);
            }
        }
        return best.OrderBy(kv => OffLevel(kv.Value.z)).ThenBy(kv => kv.Value.d)
            .Select(kv => (kv.Key.Item1, kv.Key.Item2, kv.Value.insertAt, kv.Value.z)).ToList();
    }

    Vector3? PickPlane(Vector2 mouse, float hammerZ)
    {
        var cam = Rig.Camera;
        var o = cam.ProjectRayOrigin(mouse);
        var d = cam.ProjectRayNormal(mouse);
        if (Mathf.Abs(d.Y) < 1e-5f) return null;
        float t = (hammerZ - o.Y) / d.Y;
        if (t < 0) return null;
        var g = o + d * t;
        var h = Space.ToHammer(g);
        return new Vector3(h.X, h.Y, hammerZ);
    }

    float Snap(float v) => Input.IsKeyPressed(Key.Alt) || Doc.GridSize <= 0 ? Mathf.Round(v) : Mathf.Round(v / Doc.GridSize) * Doc.GridSize;
    Vec3 SnapXY(Vector3 h) => new(Snap(h.X), Snap(h.Y), h.Z);

    // ------------------------------------------------------------------ input

    public override void _UnhandledInput(InputEvent e)
    {
        if (Rig.HandleInput(e)) { GetViewport().SetInputAsHandled(); return; }

        switch (e)
        {
            case InputEventKey { Pressed: true } k: HandleKey(k); break;
            case InputEventMouseButton mb: HandleMouseButton(mb); break;
            case InputEventMouseMotion mm: HandleMouseMotion(mm); break;
        }
    }

    void HandleKey(InputEventKey k)
    {
        bool ctrl = k.CtrlPressed;
        switch (k.Keycode)
        {
            case Key.Z when ctrl && k.ShiftPressed: Redo(); break;
            case Key.Z when ctrl: Undo(); break;
            case Key.Y when ctrl: Redo(); break;
            case Key.S when ctrl: SaveCurrent(); break;
            case Key.E when ctrl: _ = ExportAsync(); break;
            case Key.Tab: Rig.ToggleMode(); break;
            case Key.F when !ctrl: FrameAll(); break;
            case Key.C when !ctrl: ToggleCurve(); break;
            case Key.B when !ctrl: StartBranchFromSelection(); break;
            case Key.Key1: SetTool(Tool.Select); break;
            case Key.Key2: SetTool(Tool.Path); break;
            case Key.Key3: SetTool(Tool.Floor); break;
            case Key.Key4: SetTool(Tool.Obstacle); break;
            case Key.Key5: SetTool(Tool.Pit); break;
            case Key.Key6: SetTool(Tool.Ceiling); break;
            case Key.Key7: SetTool(Tool.SpawnT); break;
            case Key.Key8: SetTool(Tool.SpawnCT); break;
            case Key.Key9: SetTool(Tool.Surface); break;
            case Key.Key0: SetTool(Tool.Prop); break;
            case Key.L when !ctrl: SetTool(Tool.Light); break;
            case Key.O when !ctrl: SetTool(Tool.Decal); break;
            case Key.K when !ctrl: SetTool(Tool.Wall); break;
            case Key.X when !ctrl && CurrentTool == Tool.Wall: SetWallSplitMode(!WallSplitMode); break;
            case Key.X when !ctrl && CurrentTool is Tool.Decal or Tool.Prop: SetMountOnWall(!MountOnWall); break;
            case Key.R when !ctrl: Rotate(k.ShiftPressed ? -15f : 15f); break;
            case Key.D when ctrl: Duplicate(); break;
            case Key.X when !ctrl && CurrentTool == Tool.Surface: SetSurfaceClipMode(!SurfaceClipMode); break;
            case Key.Enter or Key.KpEnter: CommitDraft(); break;
            case Key.Escape:
                if (Draft.Count > 0) { Draft.Clear(); _branchFrom = Handle.None; Ui.SetStatus("Drawing cancelled"); }
                else { Selected = Handle.None; RefreshSelectionUi(); }
                break;
            case Key.Backspace when Draft.Count > 0: Draft.RemoveAt(Draft.Count - 1); break;
            case Key.Delete or Key.Backspace:
                if (k.ShiftPressed && !Selected.IsNone && !Selected.IsTangent && Selected.Type is not (HandleType.Spawn or HandleType.Prop or HandleType.Light or HandleType.Decal or HandleType.WallSection))
                    Delete(new Handle(Selected.Type, Selected.Shape, -1));
                else Delete(Selected);
                break;
            case Key.Pageup: Nudge(+StepZ()); break;
            case Key.Pagedown: Nudge(-StepZ()); break;
            default: return;
        }
        GetViewport().SetInputAsHandled();
    }

    float StepZ() => Doc.GridSize > 0 ? Doc.GridSize : 16f;

    /// <summary>PageUp/PageDown: raise/lower the selection (welded points follow); while drawing, the working height.</summary>
    void Nudge(float dz)
    {
        if (CurrentTool != Tool.Select || Selected.IsNone)
        {
            SetWorkZ(WorkZ + dz);
            Ui.SetStatus($"Working elevation {WorkZ}");
            return;
        }
        PushUndo();
        foreach (var h in MoveSet(Selected, Input.IsKeyPressed(Key.Ctrl)))
        {
            var p = PositionOf(h);
            SetPosition(h, new Vec3(p.X, p.Y, p.Z + dz));
        }
        AfterEdit();
    }

    /// <summary>Ctrl+wheel (top view): raise / lower the working elevation by one grid step, whatever is selected.
    /// The top view hides what's a level above it, so this also walks down and up through stacked levels.</summary>
    void StepLevel(int dir)
    {
        SetWorkZ(WorkZ + dir * StepZ());
        Ui.SetStatus($"Working elevation {WorkZ}u");
    }

    void SetWorkZ(float z)
    {
        WorkZ = z;
        Ui.Silently(() => Ui.WorkElevation.Value = z);
    }

    void HandleMouseButton(InputEventMouseButton mb)
    {
        // Ctrl+wheel in the top view: step the working elevation through the layout's floor heights.
        if (mb.Pressed && mb.CtrlPressed && Rig.IsTopDown && (mb.ButtonIndex == MouseButton.WheelUp || mb.ButtonIndex == MouseButton.WheelDown))
        {
            StepLevel(mb.ButtonIndex == MouseButton.WheelUp ? +1 : -1);
            GetViewport().SetInputAsHandled();
            return;
        }

        // Shift+wheel: vertical offset (same as PageUp/PageDown).
        if (mb.Pressed && mb.ShiftPressed && (mb.ButtonIndex == MouseButton.WheelUp || mb.ButtonIndex == MouseButton.WheelDown))
        {
            Nudge(mb.ButtonIndex == MouseButton.WheelUp ? StepZ() : -StepZ());
            GetViewport().SetInputAsHandled();
            return;
        }

        // In the free cam the right button is "look"; CameraRig reports quick clicks via RightClicked.
        if (mb.ButtonIndex == MouseButton.Right && mb.Pressed && Rig.IsTopDown)
        {
            HandleRightClick(mb.Position);
            GetViewport().SetInputAsHandled();
            return;
        }

        if (mb.ButtonIndex != MouseButton.Left) return;
        if (Input.IsKeyPressed(Key.Space)) return; // space-drag pans

        if (!mb.Pressed)
        {
            // Clip: releasing after a drag finishes the line (a plain click leaves it for a second click).
            if (CurrentTool == Tool.Surface && SurfaceClipMode && Draft.Count == 1 && mb.Position.DistanceTo(_clipPress) > 6f
                && PickPlane(mb.Position, WorkZ) is Vector3 end)
                FinishClip(SnapXY(end));
            if (_dragging) { _dragging = false; if (_dragPushedUndo) Ui.SetStatus("Moved"); }
            if (_cycleOnRelease && !_dragPushedUndo) CycleSelection(mb.Position);
            _cycleOnRelease = false;
            return;
        }

        switch (CurrentTool)
        {
            case Tool.Select: SelectClick(mb); break;
            case Tool.Path or Tool.Floor or Tool.Obstacle or Tool.Pit or Tool.Ceiling: DraftClick(mb); break;
            case Tool.Surface when !SurfaceClipMode: PaintAt(mb.Position); break;
            case Tool.Surface:
                if (PickPlane(mb.Position, WorkZ) is Vector3 cp)
                {
                    if (Draft.Count == 0) { Draft.Add(SnapXY(cp)); _clipPress = mb.Position; Ui.SetStatus("Clip: drag (or click a second point) across the floor to split."); }
                    else FinishClip(SnapXY(cp));
                }
                break;
            case Tool.Prop: PlaceProp(mb.Position); break;
            case Tool.Light: PlaceLight(mb.Position); break;
            case Tool.Decal: PlaceDecal(mb.Position); break;
            case Tool.Wall: WallClick(mb.Position); break;
            case Tool.SpawnT or Tool.SpawnCT:
                if (PickPlane(mb.Position, WorkZ) is Vector3 h)
                {
                    PushUndo();
                    Doc.Spawns.Add(new SpawnPoint { Team = CurrentTool == Tool.SpawnT ? Team.T : Team.CT, Position = SnapXY(h), Yaw = (float)Ui.SpawnYaw.Value });
                    Selected = new Handle(HandleType.Spawn, Doc.Spawns.Count - 1, 0);
                    AfterEdit();
                }
                break;
        }
        GetViewport().SetInputAsHandled();
    }

    /// <summary>Right-click: delete the marker under the cursor (draft point, placed point, spawn or curve handle).
    /// On empty space it finishes the current drawing, or clears the selection.</summary>
    void HandleRightClick(Vector2 mouse)
    {
        for (int i = Draft.Count - 1; i >= 0; i--)
        {
            if (Rig.Camera.UnprojectPosition(Space.ToGodot(Draft[i])).DistanceTo(mouse) < PickRadiusPx)
            {
                Draft.RemoveAt(i);
                if (i == 0) _branchFrom = Handle.None;
                Ui.SetStatus($"Removed draft point ({Draft.Count} left)");
                return;
            }
        }

        var h = PickHandle(mouse);
        if (!h.IsNone) { Delete(h); return; }

        if (Draft.Count > 0) CommitDraft();
        else { Selected = Handle.None; RefreshSelectionUi(); }
    }

    /// <summary>The shape a handle belongs to (its points, curve handles and the whole shape count as one).</summary>
    static (int kind, int shape) ShapeOf(Handle h) => (h.Type switch { HandleType.RegionPoint => 1, HandleType.Spawn => 2, HandleType.Prop => 3, HandleType.Light => 4, HandleType.Decal => 5, HandleType.WallSection => 6, _ => 0 }, h.Shape);

    /// <summary>The shapes a click here could select, best first, each by its best hit: a marker if one is under
    /// the cursor, otherwise the whole shape by its edge.</summary>
    List<Handle> ClickCandidates(Vector2 mouse) =>
        PickHandles(mouse).Concat(PickProps(mouse).Select(i => new Handle(HandleType.Prop, i, 0)))
            .Concat(PickEdges(mouse).Select(e => new Handle(e.type, e.shape, -1)))
            .GroupBy(ShapeOf).Select(g => g.First()).ToList();

    /// <summary>Props whose model (its bounding box, as placed) the mouse ray passes through, nearest first, those
    /// on the working level before the rest.</summary>
    List<int> PickProps(Vector2 mouse)
    {
        var cam = Rig.Camera;
        var o = cam.ProjectRayOrigin(mouse);
        var d = cam.ProjectRayNormal(mouse);
        var hits = new List<(int i, bool off, float t)>();
        for (int i = 0; i < Doc.Props.Count; i++)
        {
            var p = Doc.Props[i];
            var (min, max) = PropBounds(p.Model);
            // Into the prop's own (Godot-axis) space, where its box is axis aligned.
            var inv = PropRenderer.TransformOf(p.Position, p.Yaw, p.Scale).AffineInverse();
            var lo = inv * o; var ld = inv.Basis * d;
            var box = new Aabb(Space.ToGodot(min), Vector3.Zero).Expand(Space.ToGodot(max));
            if (RayBox(lo, ld, box) is float t) hits.Add((i, OffLevel(p.Position.Z), t));
        }
        return hits.OrderBy(h => h.off).ThenBy(h => h.t).Select(h => h.i).ToList();
    }

    /// <summary>Where along the ray (in units of dir) it enters the box, or null when it misses.</summary>
    static float? RayBox(Vector3 o, Vector3 d, Aabb box)
    {
        float t0 = 0, t1 = float.MaxValue;
        for (int a = 0; a < 3; a++)
        {
            float lo = box.Position[a], hi = box.End[a];
            if (Mathf.Abs(d[a]) < 1e-9f) { if (o[a] < lo || o[a] > hi) return null; continue; }
            float n = (lo - o[a]) / d[a], f = (hi - o[a]) / d[a];
            if (n > f) (n, f) = (f, n);
            t0 = Mathf.Max(t0, n); t1 = Mathf.Min(t1, f);
            if (t0 > t1) return null;
        }
        return t0;
    }

    /// <summary>A prop's bounds in its own Hammer space: the model's once loaded, else a 32u placeholder box.</summary>
    public static (System.Numerics.Vector3 min, System.Numerics.Vector3 max) PropBounds(string model)
    {
        var v = ModelPreviews.Instance?.Loaded(model);
        return v != null ? (v.Min, v.Max) : (new System.Numerics.Vector3(-16, -16, 0), new System.Numerics.Vector3(16, 16, 32));
    }

    /// <summary>A click (without dragging) on the selection where shapes overlap selects the next one: at a bridge
    /// over a corridor, click again to get the shape on the other level.</summary>
    void CycleSelection(Vector2 mouse)
    {
        var c = ClickCandidates(mouse);
        int i = c.FindIndex(h => ShapeOf(h) == ShapeOf(Selected));
        if (c.Count < 2 || i < 0) return;
        int next = (i + 1) % c.Count;
        Selected = c[next];
        RefreshSelectionUi();
        Ui.SetStatus($"Shape {next + 1} of {c.Count} under the cursor; click again for the next.");
    }

    void SelectClick(InputEventMouseButton mb)
    {
        bool ctrl = mb.CtrlPressed;
        // Pressing on the selection keeps it (so it can be dragged), unless another marker of the same shape is
        // closer (that one gets selected as usual). Releasing without a drag then moves on to the next shape under
        // the cursor.
        if (!ctrl && !Selected.IsNone)
        {
            var c = ClickCandidates(mb.Position);
            var markers = PickHandles(mb.Position);
            bool otherMarkerOfSelection = markers.Count > 0 && markers[0] != Selected && ShapeOf(markers[0]) == ShapeOf(Selected);
            // A selected marker must itself be under the cursor; a whole shape anywhere along it.
            bool onSelection = Selected.IsWhole || Selected.Type == HandleType.Prop ? c.Any(h => ShapeOf(h) == ShapeOf(Selected)) : markers.Contains(Selected);
            if (onSelection && !otherMarkerOfSelection)
            {
                _cycleOnRelease = c.Count > 1;
                BeginDrag(mb.Position, pushedUndo: false, detach: false);
                return;
            }
        }

        var hit = PickHandle(mb.Position);
        if (hit.IsNone && PickProps(mb.Position) is { Count: > 0 } props) hit = new Handle(HandleType.Prop, props[0], 0);
        if (!hit.IsNone)
        {
            Selected = hit;
            RefreshSelectionUi();
            BeginDrag(mb.Position, pushedUndo: false, detach: ctrl);
            if (ClickCandidates(mb.Position).Count > 1) Ui.SetStatus("Others overlap here; click again for the next.");
            else if (hit.Type == HandleType.Prop) Ui.SetStatus("Prop selected: drag to move (Shift = vertical), R / Shift+R rotates, Ctrl+D duplicates, Del deletes.");
            return;
        }

        var edges = PickEdges(mb.Position);
        if (edges.Count == 0)
        {
            Selected = Handle.None;
            RefreshSelectionUi();
            return;
        }
        var (type, shape, at, z) = edges[0];

        if (ctrl)
        {
            // Ctrl+click on an edge inserts a point there and starts dragging it.
            if (PickPlane(mb.Position, z) is not Vector3 h) return;
            PushUndo();
            var v = SnapXY(h);
            if (type == HandleType.PathPoint)
            {
                var path = Doc.Paths[shape];
                Doc.WallSectionsPointInserted(path.Id, at);
                path.InsertPoint(at, new Vec3(v.X, v.Y, Snap(z)));
                if (path.IsCurved(at - 1) || (at + 1 < path.Points.Count && path.IsCurved(at + 1)))
                    path.SetTangent(at, path.AutoTangent(at));
            }
            else { Doc.WallSectionsPointInserted(Doc.Regions[shape].Id, at); Doc.Regions[shape].Points.Insert(at, new Vec3(v.X, v.Y, 0)); }
            Selected = new Handle(type, shape, at);
            AfterEdit();
            BeginDrag(mb.Position, pushedUndo: true, detach: true);
            return;
        }

        // Plain click on a path/region line selects the whole shape (drag moves all of its points).
        Selected = new Handle(type, shape, -1);
        RefreshSelectionUi();
        BeginDrag(mb.Position, pushedUndo: false, detach: false);
        Ui.SetStatus(edges.Count > 1 ? "Whole shape selected; others overlap here: click again for the next."
            : "Whole shape selected: drag to move, PgUp/PgDn to raise/lower, C to curve, Del to delete.");
    }

    void BeginDrag(Vector2 mouse, bool pushedUndo, bool detach)
    {
        _dragging = true;
        _dragPushedUndo = pushedUndo;
        _dragStartMouse = mouse;
        _dragAnchor = PositionOf(Selected);
        _dragAccumZ = 0;
        _dragVertical = Input.IsKeyPressed(Key.Shift) && !Selected.IsTangent;
        _dragItems = Selected.IsTangent
            ? new List<(Handle, Vec3)> { (Selected, _dragAnchor) }
            : MoveSet(Selected, detach).Select(h => (h, PositionOf(h))).ToList();
    }

    void HandleMouseMotion(InputEventMouseMotion mm)
    {
        float hoverZ = !Selected.IsNone && CurrentTool == Tool.Select ? PositionOf(Selected).Z : WorkZ;
        CursorHammer = PickPlane(mm.Position, _dragging ? _dragAnchor.Z : hoverZ);
        if (CursorHammer is Vector3 c) CursorHammer = new Vector3(Snap(c.X), Snap(c.Y), c.Z);

        DecalGhost = CurrentTool == Tool.Decal && !_dragging ? DecalAt(mm.Position) : null;
        _propOnWall = CurrentTool == Tool.Prop && MountOnWall && !_dragging && _propModel != null ? PropOnWall(mm.Position) : null;
        if (!_dragging || Selected.IsNone)
        {
            Hovered = CurrentTool switch
            {
                Tool.Select => PickHandle(mm.Position) is { IsNone: false } hh ? hh
                    : PickProps(mm.Position) is { Count: > 0 } hp ? new Handle(HandleType.Prop, hp[0], 0) : Handle.None,
                Tool.Path => PickHandle(mm.Position, false, h => h.Type == HandleType.PathPoint), // branch targets
                _ => Handle.None,
            };
            return;
        }
        if (!_dragPushedUndo)
        {
            if (mm.Position.DistanceTo(_dragStartMouse) < 3f) return; // ignore click jitter
            PushUndo();
            _dragPushedUndo = true;
        }

        if (Selected.IsTangent)
        {
            // Curve handles move freely (no snapping) for smooth shapes.
            if (PickPlane(mm.Position, _dragAnchor.Z) is Vector3 raw)
                SetPosition(Selected, new Vec3(raw.X, raw.Y, _dragAnchor.Z));
        }
        else
        {
            float dx = 0, dy = 0, dz = 0;
            if (_dragVertical)
            {
                _dragAccumZ += -mm.Relative.Y * Rig.WorldPerPixel(Space.ToGodot(_dragAnchor));
                dz = Snap(_dragAnchor.Z + _dragAccumZ) - _dragAnchor.Z;
            }
            else if (PickPlane(mm.Position, _dragAnchor.Z) is Vector3 h)
            {
                // Snap the anchor to the grid; everything else moves by the same offset.
                var target = SnapXY(h);
                dx = target.X - _dragAnchor.X; dy = target.Y - _dragAnchor.Y;
            }
            foreach (var (item, start) in _dragItems)
            {
                if (item.Type == HandleType.Decal)
                {
                    // A decal slides over its own surface: drop the part of the move that would lift it off.
                    var n = Doc.Decals[item.Shape].Normal;
                    float len = MathF.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
                    float off = len > 1e-4f ? (dx * n.X + dy * n.Y + dz * n.Z) / (len * len) : 0;
                    SetPosition(item, new Vec3(start.X + dx - n.X * off, start.Y + dy - n.Y * off, start.Z + dz - n.Z * off));
                    continue;
                }
                SetPosition(item, new Vec3(start.X + dx, start.Y + dy, start.Z + dz));
            }
        }
        AfterEdit();
        GetViewport().SetInputAsHandled();
    }

    void Delete(Handle h)
    {
        if (h.IsNone || !HandleExists(h)) return;
        PushUndo();
        switch (h.Type)
        {
            case HandleType.PathPoint:
                var path = Doc.Paths[h.Shape];
                if (h.IsWhole || path.Points.Count <= 2) { Doc.Paths.RemoveAt(h.Shape); Doc.PruneWallSections(); }
                else { Doc.WallSectionsPointRemoved(path.Id, h.Point); path.RemovePoint(h.Point); }
                break;
            case HandleType.RegionPoint:
                var r = Doc.Regions[h.Shape];
                if (h.IsWhole || r.Points.Count <= 3) { Doc.Regions.RemoveAt(h.Shape); Doc.PruneWallSections(); }
                else { Doc.WallSectionsPointRemoved(r.Id, h.Point); r.Points.RemoveAt(h.Point); }
                break;
            case HandleType.WallSection: Doc.WallSections.RemoveAt(h.Shape); break;
            case HandleType.Spawn: Doc.Spawns.RemoveAt(h.Shape); break;
            case HandleType.Prop: Doc.Props.RemoveAt(h.Shape); break;
            case HandleType.Light: Doc.Lights.RemoveAt(h.Shape); break;
            case HandleType.Decal: Doc.Decals.RemoveAt(h.Shape); break;
            case HandleType.TangentOut or HandleType.TangentIn:
                Doc.Paths[h.Shape].SetTangent(h.Point, default); // removing a curve handle makes the point sharp
                Selected = new Handle(HandleType.PathPoint, h.Shape, h.Point);
                AfterEdit();
                Ui.SetStatus("Point made sharp");
                return;
        }
        if (h == Selected || (Selected.Shape == h.Shape && Selected.Type == h.Type)) Selected = Handle.None;
        AfterEdit();
        Ui.SetStatus("Deleted");
    }

    // ------------------------------------------------------------------ drawing

    void DraftClick(InputEventMouseButton mb)
    {
        Vec3 p;
        // Path tool: clicking an existing path marker snaps to it exactly, so new paths branch off or join it.
        var hit = CurrentTool == Tool.Path ? PickHandle(mb.Position, false, h => h.Type == HandleType.PathPoint) : Handle.None;
        if (!hit.IsNone)
        {
            p = PositionOf(hit);
            SetWorkZ(p.Z);
            if (Draft.Count == 0) _branchFrom = hit;
        }
        else
        {
            // The working elevation sets each new point's height, so changing it mid-path makes a ramp.
            if (PickPlane(mb.Position, WorkZ) is not Vector3 h) return;
            p = SnapXY(h);
        }

        // Clicking the first point closes a polygon.
        if (CurrentTool != Tool.Path && Draft.Count >= 3)
        {
            var first = Rig.Camera.UnprojectPosition(Space.ToGodot(Draft[0]));
            if (first.DistanceTo(mb.Position) < PickRadiusPx) { CommitDraft(); return; }
        }
        if (Draft.Count > 0 && Mathf.IsEqualApprox(Draft[^1].X, p.X) && Mathf.IsEqualApprox(Draft[^1].Y, p.Y))
        {
            if (mb.DoubleClick) CommitDraft();
            return;
        }
        Draft.Add(p);
        string from = !_branchFrom.IsNone && Draft.Count == 1 ? $" from path {_branchFrom.Shape}" : "";
        Ui.SetStatus($"{CurrentTool}{from}: {Draft.Count} point(s). Enter / right-click empty space to finish, right-click a point removes it, Esc cancels.");
    }

    /// <summary>B: start drawing a new path from the selected path point (extends the path if it's an end point).</summary>
    void StartBranchFromSelection()
    {
        if (Selected.Type != HandleType.PathPoint || Selected.IsWhole) { Ui.SetStatus("Select a path point first, then press B to branch from it."); return; }
        var from = Selected;
        SetTool(Tool.Path);
        var p = PositionOf(from);
        SetWorkZ(p.Z);
        Draft.Add(p);
        _branchFrom = from;
        var path = Doc.Paths[from.Shape];
        bool isEnd = from.Point == 0 || from.Point == path.Points.Count - 1;
        Ui.SetStatus(isEnd ? $"Extending path {from.Shape}: click to add points, Enter to finish." : $"Branching from path {from.Shape}: click to add points, Enter to finish.");
    }

    void CommitDraft()
    {
        if (Draft.Count == 0) return;
        if (CurrentTool == Tool.Path)
        {
            if (Draft.Count < 2) { Ui.SetStatus("A path needs at least 2 points."); return; }
            PushUndo();
            var branch = _branchFrom;
            bool canExtend = !branch.IsNone && HandleExists(branch) && Same(PositionOf(branch), Draft[0]);
            var target = canExtend ? Doc.Paths[branch.Shape] : null;
            if (target != null && branch.Point == target.Points.Count - 1)
            {
                foreach (var d in Draft.Skip(1)) target.AddPoint(d);
                Selected = new Handle(HandleType.PathPoint, branch.Shape, target.Points.Count - 1);
                Ui.SetStatus($"Extended path {branch.Shape}");
            }
            else if (target != null && branch.Point == 0)
            {
                foreach (var d in Draft.Skip(1)) { Doc.WallSectionsPointInserted(target.Id, 0); target.InsertPoint(0, d); }
                Selected = new Handle(HandleType.PathPoint, branch.Shape, 0);
                Ui.SetStatus($"Extended path {branch.Shape}");
            }
            else
            {
                var path = new PathShape { Width = target?.Width ?? (float)Ui.PathWidth.Value };
                foreach (var d in Draft) path.AddPoint(d);
                Doc.Paths.Add(path);
                Selected = new Handle(HandleType.PathPoint, Doc.Paths.Count - 1, path.Points.Count - 1);
                Ui.SetStatus(target != null ? $"Branch added off path {branch.Shape}" : "Path added");
            }
        }
        else
        {
            if (Draft.Count < 3) { Ui.SetStatus("A region needs at least 3 points."); return; }
            PushUndo();
            var kind = CurrentTool switch { Tool.Floor => Model.RegionKind.Floor, Tool.Obstacle => Model.RegionKind.Obstacle, Tool.Ceiling => Model.RegionKind.Ceiling, _ => Model.RegionKind.Pit };
            float height = kind switch { Model.RegionKind.Obstacle => 128f, Model.RegionKind.Pit => 256f, Model.RegionKind.Ceiling => Doc.Build.WallHeight, _ => 0f };
            Doc.Regions.Add(new RegionShape
            {
                Kind = kind, Elevation = Draft[0].Z, Height = height,
                Material = kind == Model.RegionKind.Obstacle ? _obstacleMaterial : null,
                TextureScale = kind == Model.RegionKind.Obstacle && _obstacleMaterial != null ? ScaleOrNull(_obstacleScale) : null,
                Points = Draft.Select(p => new Vec3(p.X, p.Y, 0)).ToList(),
            });
            Selected = new Handle(HandleType.RegionPoint, Doc.Regions.Count - 1, 0);
            Ui.SetStatus("Shape added");
        }
        Draft.Clear();
        _branchFrom = Handle.None;
        AfterEdit();
    }

    void SetSurfaceClipMode(bool clip)
    {
        SurfaceClipMode = clip;
        Draft.Clear();
        Ui.SetSurfaceMode(CurrentTool == Tool.Surface, clip);
        if (CurrentTool == Tool.Surface) Ui.SetStatus(SurfaceHint());
    }

    string SurfaceHint() => SurfaceClipMode
        ? "Clip: drag a line across a floor to split it in two (X switches back to Paint). Esc cancels."
        : "Paint: click a floor to give it the current material" +
          (_surfaceMaterial != null ? $" ({MaterialPreviews.ShortName(_surfaceMaterial)}; change it in the inspector)." : "; the first click asks which.") +
          " X switches to Clip, to split a floor into parts.";

    /// <summary>Paint mode click: the surface under the cursor takes the current material; bare floor gets a
    /// surface over the whole of it. The first click asks for a material.</summary>
    void PaintAt(Vector2 mouse)
    {
        if (_surfaceMaterial == null)
        {
            Ui.MaterialBrowser.Open(null, m => { _surfaceMaterial = m; PaintAt(mouse); });
            return;
        }
        int hit = SurfaceAt(mouse);
        if (hit >= 0)
        {
            var r = Doc.Regions[hit];
            Selected = Handle.WholeRegion(hit);
            if (r.Material != _surfaceMaterial || Mat.Valid(r.TextureScale) != _surfaceScale) { PushUndo(); r.Material = _surfaceMaterial; r.TextureScale = ScaleOrNull(_surfaceScale); }
            AfterEdit();
            Ui.SetStatus($"Painted with {MaterialPreviews.ShortName(_surfaceMaterial)}.");
            return;
        }
        if (Built != null)
            foreach (var (z, area) in Built.FloorAreas.OrderBy(f => MathF.Abs(f.Z - WorkZ)))
                if (PickPlane(mouse, z) is Vector3 h && FillFloor(z, area, h.X, h.Y))
                {
                    Ui.SetStatus($"Painted with {MaterialPreviews.ShortName(_surfaceMaterial)}. Clip (X) splits it into parts to paint differently.");
                    return;
                }
        Ui.SetStatus("No floor under the cursor to paint.");
    }

    /// <summary>The surface under the cursor, preferring the working level and the one painted last; or -1.</summary>
    int SurfaceAt(Vector2 mouse)
    {
        int best = -1;
        for (int i = Doc.Regions.Count - 1; i >= 0; i--)
        {
            var r = Doc.Regions[i];
            if (r.Kind != Model.RegionKind.Surface || r.Points.Count < 3) continue;
            if (PickPlane(mouse, r.Elevation) is not Vector3 h) continue;
            var outline = Poly2.Ccw(r.Points.Select(p => new System.Numerics.Vector2(p.X, p.Y)));
            if (Clipper2Lib.Clipper.PointInPolygon(new Clipper2Lib.PointD(h.X, h.Y), outline) == Clipper2Lib.PointInPolygonResult.IsOutside) continue;
            if (!OffLevel(r.Elevation)) return i;
            if (best < 0) best = i;
        }
        return best;
    }

    /// <summary>Clip mode: splits every surface on the working level that the line a-b crosses into the parts
    /// on either side (each keeps the material). Bare floor it crosses is first covered with the floor material.</summary>
    void FinishClip(Vec3 b)
    {
        var a = Draft.Count > 0 ? Draft[0] : b;
        Draft.Clear();
        var la = new System.Numerics.Vector2(a.X, a.Y);
        var lb = new System.Numerics.Vector2(b.X, b.Y);
        if (System.Numerics.Vector2.Distance(la, lb) < 1f) { Ui.SetStatus("Clip: the line is too short."); return; }

        var cuts = new List<(int index, List<List<System.Numerics.Vector2>> pieces)>();
        for (int i = 0; i < Doc.Regions.Count; i++)
        {
            var r = Doc.Regions[i];
            if (r.Kind != Model.RegionKind.Surface || r.Points.Count < 3 || OffLevel(r.Elevation)) continue;
            var pieces = Poly2.SplitAlongLine(r.Points.Select(p => new System.Numerics.Vector2(p.X, p.Y)).ToList(), la, lb);
            if (pieces.Count > 1) cuts.Add((i, pieces));
        }
        // Unpainted floor under the line: cover it with the floor material, split the same way.
        var bare = new List<(float z, List<List<System.Numerics.Vector2>> pieces)>();
        if (cuts.Count == 0 && Built != null)
            foreach (var (z, area) in Built.FloorAreas.Where(f => !OffLevel(f.Z)))
                foreach (var shape in Poly2.ToShapes(area))
                {
                    var pieces = Poly2.SplitAlongLine(shape.Outer, la, lb);
                    if (pieces.Count > 1) bare.Add((z, pieces));
                }
        if (cuts.Count == 0 && bare.Count == 0) { Ui.SetStatus("Clip: the line doesn't cross a floor on the working level."); return; }

        PushUndo();
        static List<Vec3> Pts(List<System.Numerics.Vector2> piece) => piece.Select(p => new Vec3(MathF.Round(p.X, 2), MathF.Round(p.Y, 2), 0)).ToList();
        int parts = 0;
        // Back to front, so indices stay valid; the pieces take the original's place in the paint order.
        foreach (var (index, pieces) in Enumerable.Reverse(cuts))
        {
            var r = Doc.Regions[index];
            r.Points = Pts(pieces[0]);
            for (int k = 1; k < pieces.Count; k++)
                Doc.Regions.Insert(index + k, new RegionShape { Kind = r.Kind, Elevation = r.Elevation, Height = r.Height, Material = r.Material, TextureScale = r.TextureScale, Points = Pts(pieces[k]) });
            parts += pieces.Count;
        }
        foreach (var (z, pieces) in bare)
            foreach (var piece in pieces)
            {
                Doc.Regions.Add(new RegionShape { Kind = Model.RegionKind.Surface, Elevation = z, Height = 0, Material = Doc.Build.FloorMaterial, TextureScale = ScaleOrNull(Doc.Build.FloorTextureScale), Points = Pts(piece) });
                parts++;
            }
        Selected = Handle.None;
        AfterEdit();
        Ui.SetStatus($"Split into {parts} parts. Switch to Paint (X) and click a part to give it another material.");
    }

    /// <summary>Adds a surface over the connected piece of floor area (at height z) that contains (x, y).</summary>
    bool FillFloor(float z, Clipper2Lib.PathsD area, double x, double y)
    {
        var pt = new Clipper2Lib.PointD(x, y);
        var shape = Poly2.ToShapes(area).FirstOrDefault(sh =>
            Clipper2Lib.Clipper.PointInPolygon(pt, Poly2.ToPath(sh.Outer)) != Clipper2Lib.PointInPolygonResult.IsOutside &&
            sh.Holes.All(hole => Clipper2Lib.Clipper.PointInPolygon(pt, Poly2.ToPath(hole)) == Clipper2Lib.PointInPolygonResult.IsOutside));
        if (shape == null) return false;
        PushUndo();
        Doc.Regions.Add(new RegionShape
        {
            Kind = Model.RegionKind.Surface, Elevation = z, Height = 0,
            Points = shape.Outer.Select(p => new Vec3(MathF.Round(p.X, 2), MathF.Round(p.Y, 2), 0)).ToList(),
            Material = _surfaceMaterial,
            TextureScale = ScaleOrNull(_surfaceScale),
        });
        Selected = Handle.WholeRegion(Doc.Regions.Count - 1);
        SetWorkZ(z);
        AfterEdit();
        return true;
    }

    /// <summary>A texture scale as stored on a shape: null for Hammer's default, so layout files stay lean.</summary>
    static float? ScaleOrNull(float scale) => MathF.Abs(scale - Mat.DefaultScale) < 1e-4f ? null : scale;

    static string BuildMaterialOf(BuildSettings b, BuildMaterial which) => which switch
    {
        BuildMaterial.Floor => b.FloorMaterial, BuildMaterial.Wall => b.WallMaterial,
        BuildMaterial.Obstacle => b.ObstacleMaterial, _ => b.CeilingMaterial,
    };

    void PickBuildMaterial(BuildMaterial which) =>
        Ui.MaterialBrowser.Open(BuildMaterialOf(Doc.Build, which), m => SetBuildMaterial(which, m));

    void SetBuildMaterial(BuildMaterial which, string material)
    {
        if (BuildMaterialOf(Doc.Build, which) == material) return;
        PushUndo();
        switch (which)
        {
            case BuildMaterial.Floor: Doc.Build.FloorMaterial = material; break;
            case BuildMaterial.Wall: Doc.Build.WallMaterial = material; break;
            case BuildMaterial.Obstacle: Doc.Build.ObstacleMaterial = material; break;
            default: Doc.Build.CeilingMaterial = material; break;
        }
        SyncSettingsToUi();
        AfterEdit();
        Ui.SetStatus($"{which} material: {material}");
    }

    /// <summary>Opens the CS2 material browser for the selected surface (or for the next one drawn).</summary>
    void PickSurfaceMaterial()
    {
        int region = SelectedRegion;
        var target = region >= 0 && Doc.Regions[region].Kind == Model.RegionKind.Surface ? Doc.Regions[region] : null;
        Ui.MaterialBrowser.Open(target?.Material ?? _surfaceMaterial, m =>
        {
            _surfaceMaterial = m;
            // Undo / redo replace the document, so only a region that's still there gets the material.
            if (target != null && region < Doc.Regions.Count && Doc.Regions[region] == target)
            {
                PushUndo();
                target.Material = m;
                AfterEdit();
            }
            else RefreshSelectionUi();
            Ui.SetStatus($"Surface material: {m}");
        });
    }

    const int SmoothCornerId = 3; // Corner dropdown: Model.CornerStyle values, then Smooth

    /// <summary>Corner dropdown id of a point: Smooth when it has a Bezier tangent, otherwise its corner style.</summary>
    static int CornerId(PathShape p, int i) => p.IsCurved(i) ? SmoothCornerId : (int)p.CornerAt(i);

    static void ApplyCorner(PathShape p, int i, int id)
    {
        if (id == SmoothCornerId) { if (!p.IsCurved(i)) p.SetTangent(i, p.AutoTangent(i)); return; }
        p.SetTangent(i, default);
        p.SetCorner(i, (CornerStyle)id);
    }

    /// <summary>C: toggle the selected path point between Smooth and its corner style (or the whole path if it's selected).</summary>
    void ToggleCurve()
    {
        int s = SelectedPath;
        if (s < 0) { Ui.SetStatus("Select a path point (or click a path line) first, then press C to curve it."); return; }
        PushUndo();
        var path = Doc.Paths[s];
        if (Selected.IsWhole)
        {
            bool makeCurved = !path.AnyCurved();
            var autos = Enumerable.Range(0, path.Points.Count).Select(path.AutoTangent).ToList();
            for (int i = 0; i < path.Points.Count; i++) path.SetTangent(i, makeCurved ? autos[i] : default);
            Ui.SetStatus(makeCurved ? "Path smooth (drag the handles to shape it)" : "Path corners back to their corner styles");
        }
        else
        {
            int i = Selected.Point;
            bool makeCurved = !path.IsCurved(i);
            path.SetTangent(i, makeCurved ? path.AutoTangent(i) : default);
            Selected = new Handle(HandleType.PathPoint, s, i);
            Ui.SetStatus(makeCurved ? "Point smooth (drag the handles to shape it)" : $"Point corner: {path.CornerAt(i)}");
        }
        AfterEdit();
    }

    void SetTool(Tool t)
    {
        if (Draft.Count > 0 && t != CurrentTool) { Draft.Clear(); _branchFrom = Handle.None; }
        CurrentTool = t;
        Ui.SetTool(t);
        Ui.SetSurfaceMode(t is Tool.Surface or Tool.Wall, t == Tool.Wall ? WallSplitMode : SurfaceClipMode, t == Tool.Wall);
        Ui.SetMountMode(t is Tool.Decal or Tool.Prop, MountOnWall);
        _propOnWall = null;
        DecalGhost = null;
        RefreshSelectionUi(); // with nothing selected the inspector shows this tool's settings
        Ui.SetStatus(t switch
        {
            Tool.Select => "Select: drag points (Shift = vertical, Ctrl = unweld), click a line to select the whole shape, Ctrl+click a line inserts a point, right-click deletes, C curves, B branches.",
            Tool.Path => "Path: click points at the working elevation (PgUp/PgDn changes it, so the next point ramps). Click an existing path point to branch from / join it. Enter finishes.",
            Tool.Floor => "Floor: click a polygon outline; Enter or click the first point closes it.",
            Tool.Obstacle => "Obstacle: click a polygon outline; solid block from the working elevation up.",
            Tool.Pit => "Pit: outline a hole in the floor at the working elevation.",
            Tool.Ceiling => "Ceiling: outline a roof over the floor at the working elevation; Height sets the clearance. Shown in the free camera only.",
            Tool.Surface => SurfaceHint(),
            Tool.Prop => PropHint(),
            Tool.Decal => DecalHint(),
            Tool.Wall => WallHint(),
            Tool.Light => "Light: click to place a point light (height above the working elevation, colour and brightness in the inspector). The sun and sky are in the Lighting section.",
            _ => "Spawn: click to place.",
        });
    }

    // ------------------------------------------------------------------ props

    string PropHint() => MountOnWall
        ? "Prop on walls: click a wall to mount the model on it, facing out, where you point (top view: the wall nearest the cursor, at the working elevation). R turns it relative to the wall; X back to Floor."
        : _propModel == null
            ? "Prop: click to place a CS2 model at the working elevation; the first click asks which. X switches to Wall, to mount it on a wall."
            : $"Prop: click to place {ModelPreviews.ShortName(_propModel)} (R / Shift+R rotates it, the inspector's Prop field changes it, X mounts it on walls).";

    /// <summary>Wall mode: where the prop the tool places would go, or null when there's no wall under the cursor.</summary>
    (Vec3 pos, float yaw)? _propOnWall;

    /// <summary>The current model mounted on the wall under the cursor: it faces out of the wall (a model's front is
    /// its +X, Source's convention; R adds a turn relative to that), its base at the height pointed at (top view:
    /// the working elevation), snapped along the wall, and pushed out until the back of its bounds touches the wall.</summary>
    (Vec3 pos, float yaw)? PropOnWall(Vector2 mouse)
    {
        if (_propModel == null || WallAt(mouse) is not var (p, n)) return null;
        p = SnapOnSurface(p, n);
        float yaw = Mathf.RadToDeg(MathF.Atan2(n.Y, n.X)) + _propYaw;
        float a = Mathf.DegToRad(yaw), cos = MathF.Cos(a), sin = MathF.Sin(a);
        var (min, max) = PropBounds(_propModel);
        float back = float.MaxValue;
        for (int i = 0; i < 8; i++)
        {
            float x = (i & 1) == 0 ? min.X : max.X, y = (i & 2) == 0 ? min.Y : max.Y;
            back = MathF.Min(back, (x * cos - y * sin) * n.X + (x * sin + y * cos) * n.Y);
        }
        var at = p - n * back;
        return (new Vec3(at.X, at.Y, p.Z), ((yaw % 360f) + 360f) % 360f);
    }

    /// <summary>Prop tool click: places the current model on the working elevation (the first click asks which).</summary>
    void PlaceProp(Vector2 mouse)
    {
        if (_propModel == null)
        {
            Ui.PropBrowser.Open(null, m => { _propModel = m; RefreshSelectionUi(); PlaceProp(mouse); });
            return;
        }
        if (MountOnWall)
        {
            if (PropOnWall(mouse) is not var (wpos, wyaw)) { Ui.SetStatus("No wall under the cursor (in the top view: none near it at the working elevation)."); return; }
            PushUndo();
            Doc.Props.Add(new PropInstance { Model = _propModel, Position = wpos, Yaw = wyaw });
            Selected = new Handle(HandleType.Prop, Doc.Props.Count - 1, 0);
            AfterEdit();
            Ui.SetStatus($"Mounted {ModelPreviews.ShortName(_propModel)} on the wall. Click again for another; R turns the next one relative to the wall.");
            return;
        }
        if (PickPlane(mouse, WorkZ) is not Vector3 h) return;
        PushUndo();
        Doc.Props.Add(new PropInstance { Model = _propModel, Position = SnapXY(h), Yaw = _propYaw });
        Selected = new Handle(HandleType.Prop, Doc.Props.Count - 1, 0);
        AfterEdit();
        Ui.SetStatus($"Placed {ModelPreviews.ShortName(_propModel)}. Click again for another; R rotates the next one.");
    }

    /// <summary>The inspector's model field: changes the selected prop's model, or the one the Prop tool places.</summary>
    void PickPropModel()
    {
        int sel = SelectedProp;
        var target = sel >= 0 ? Doc.Props[sel] : null;
        Ui.PropBrowser.Open(target?.Model ?? _propModel, m =>
        {
            _propModel = m;
            // Undo / redo replace the document, so only a prop that's still there gets the model.
            if (target != null && sel < Doc.Props.Count && Doc.Props[sel] == target && target.Model != m)
            {
                PushUndo();
                target.Model = m;
                AfterEdit();
            }
            else RefreshSelectionUi();
            Ui.SetStatus($"Prop model: {m}");
        });
    }

    /// <summary>R / Shift+R: turns the selected prop or spawn by 15 degrees (with the Prop tool and nothing
    /// selected, the next prop to place).</summary>
    void Rotate(float degrees)
    {
        if (Selected.Type is HandleType.Prop or HandleType.Spawn or HandleType.Decal)
        {
            PushUndo();
            if (Selected.Type == HandleType.Prop) { var p = Doc.Props[Selected.Shape]; p.Yaw = Wrap(p.Yaw + degrees); _propYaw = p.Yaw; }
            else if (Selected.Type == HandleType.Decal) { var d = Doc.Decals[Selected.Shape]; d.Rotation = Wrap(d.Rotation + degrees); _decalTemplate.Rotation = d.Rotation; }
            else { var s = Doc.Spawns[Selected.Shape]; s.Yaw = Wrap(s.Yaw + degrees); }
            AfterEdit();
            return;
        }
        if (CurrentTool == Tool.Decal) { _decalTemplate.Rotation = Wrap(_decalTemplate.Rotation + degrees); RefreshSelectionUi(); Ui.SetStatus($"Next decal rotation {_decalTemplate.Rotation:0}°"); }
        if (CurrentTool == Tool.Prop) { _propYaw = Wrap(_propYaw + degrees); Ui.SetStatus($"Next prop yaw {_propYaw:0}°"); }
        static float Wrap(float a) => ((a % 360f) + 360f) % 360f;
    }

    /// <summary>Ctrl+D: a copy of the selected prop or light, one grid step over, selected.</summary>
    void Duplicate()
    {
        float step = StepZ();
        Vec3 Over(Vec3 v) => new(v.X + step, v.Y + step, v.Z);
        switch (Selected.Type)
        {
            case HandleType.Prop:
                PushUndo();
                var p = Doc.Props[Selected.Shape];
                Doc.Props.Add(new PropInstance { Model = p.Model, Position = Over(p.Position), Yaw = p.Yaw, Scale = p.Scale });
                Selected = new Handle(HandleType.Prop, Doc.Props.Count - 1, 0);
                break;
            case HandleType.Decal:
                PushUndo();
                var dc = Doc.Decals[Selected.Shape];
                // One step along the surface (a decal on a wall stays on it).
                var dn = dc.Normal;
                float dl2 = dn.X * dn.X + dn.Y * dn.Y + dn.Z * dn.Z;
                float doff = dl2 > 1e-6f ? (step * dn.X + step * dn.Y) / dl2 : 0;
                var dpos = new Vec3(dc.Position.X + step - dn.X * doff, dc.Position.Y + step - dn.Y * doff, dc.Position.Z - dn.Z * doff);
                Doc.Decals.Add(new Decal { Material = dc.Material, Position = dpos, Normal = dc.Normal, Rotation = dc.Rotation, Width = dc.Width, Height = dc.Height });
                Selected = new Handle(HandleType.Decal, Doc.Decals.Count - 1, 0);
                break;
            case HandleType.Light:
                PushUndo();
                var l = Doc.Lights[Selected.Shape];
                Doc.Lights.Add(new PointLight { Position = Over(l.Position), Color = l.Color, Brightness = l.Brightness, Range = l.Range, CastShadows = l.CastShadows });
                Selected = new Handle(HandleType.Light, Doc.Lights.Count - 1, 0);
                break;
            default:
                Ui.SetStatus("Select a prop, light or decal first, then Ctrl+D duplicates it.");
                return;
        }
        AfterEdit();
        Ui.SetStatus("Duplicated; drag it into place.");
    }

    // ------------------------------------------------------------------ surfaces under the cursor (decals, wall props)

    static System.Numerics.Vector3 N(Vec3 v) => new(v.X, v.Y, v.Z);

    /// <summary>The nearest built face the mouse ray hits whose (outward) normal passes the filter, in Hammer space:
    /// the hit point and the face's normal. Faces hidden in the current view (roofs and upper levels in the top
    /// view) are skipped, and only faces turned towards the camera count.</summary>
    (System.Numerics.Vector3 p, System.Numerics.Vector3 n)? RayHit(Vector2 mouse, Func<System.Numerics.Vector3, bool> faceFilter, Func<MeshKind, bool> kindFilter = null) =>
        RayHitMesh(mouse, faceFilter, kindFilter) is var (p, n, _) ? (p, n) : null;

    /// <summary>RayHit, with the built mesh that was hit.</summary>
    (System.Numerics.Vector3 p, System.Numerics.Vector3 n, BuiltMesh mesh)? RayHitMesh(Vector2 mouse, Func<System.Numerics.Vector3, bool> faceFilter, Func<MeshKind, bool> kindFilter = null)
    {
        if (Built == null) return null;
        var cam = Rig.Camera;
        var o = N(Space.ToHammer(cam.ProjectRayOrigin(mouse)));
        var d = System.Numerics.Vector3.Normalize(N(Space.ToHammer(cam.ProjectRayNormal(mouse))));
        float best = float.MaxValue;
        (System.Numerics.Vector3, System.Numerics.Vector3, BuiltMesh)? hit = null;
        foreach (var bm in Built.Meshes)
        {
            if (kindFilter != null && !kindFilter(bm.Kind)) continue;
            if (bm.Kind == MeshKind.Ceiling && !Preview.ShowCeilings) continue;
            var m = bm.Mesh;
            var (min, max) = m.Bounds();
            if (min.Z >= Preview.HideAbove) continue;
            if (RayBox(new Vector3(o.X, o.Y, o.Z), new Vector3(d.X, d.Y, d.Z), new Aabb(new Vector3(min.X, min.Y, min.Z) - Vector3.One, new Vector3(max.X - min.X, max.Y - min.Y, max.Z - min.Z) + Vector3.One * 2)) is not float tb || tb > best) continue;
            for (int f = 0; f < m.Faces.Count; f++)
            {
                var n = m.FaceNormal(f);
                float dn = System.Numerics.Vector3.Dot(d, n);
                if (dn > -1e-4f || !faceFilter(n)) continue;
                var loop = m.Faces[f];
                float t = System.Numerics.Vector3.Dot(m.Vertices[loop[0]] - o, n) / dn;
                if (t < 0 || t >= best) continue;
                var p = o + d * t;
                bool inside = true;
                for (int i = 0; i < loop.Length && inside; i++)
                {
                    var a = m.Vertices[loop[i]]; var b = m.Vertices[loop[(i + 1) % loop.Length]];
                    inside = System.Numerics.Vector3.Dot(System.Numerics.Vector3.Cross(b - a, p - a), n) >= -0.01f;
                }
                if (!inside) continue;
                best = t;
                hit = (p, n, bm);
            }
        }
        return hit;
    }

    static bool IsWallFace(System.Numerics.Vector3 n) => MathF.Abs(n.Z) < 0.3f;

    /// <summary>A wall under the cursor: the vertical face the ray hits; in the top view (where rays only meet wall
    /// tops) the vertical face nearest the cursor at the working elevation, within a few pixels, facing it.</summary>
    (System.Numerics.Vector3 p, System.Numerics.Vector3 n)? WallAt(Vector2 mouse) =>
        WallMeshAt(mouse) is var (p, n, _) ? (p, n) : null;

    /// <summary>WallAt, with the built mesh the wall belongs to.</summary>
    (System.Numerics.Vector3 p, System.Numerics.Vector3 n, BuiltMesh mesh)? WallMeshAt(Vector2 mouse, Func<MeshKind, bool> kindFilter = null)
    {
        if (RayHitMesh(mouse, IsWallFace, kindFilter) is { } hit) return hit;
        if (!Rig.IsTopDown || Built == null || PickPlane(mouse, WorkZ) is not Vector3 c) return null;
        var p0 = new System.Numerics.Vector2(c.X, c.Y);
        float z = WorkZ + 1f, tol = Rig.WorldPerPixel(Space.ToGodot(new Vec3(c.X, c.Y, WorkZ))) * 24f, best = tol;
        (System.Numerics.Vector3, System.Numerics.Vector3, BuiltMesh)? found = null;
        foreach (var bm in Built.Meshes)
        {
            if (kindFilter != null && !kindFilter(bm.Kind)) continue;
            var m = bm.Mesh;
            var (min, max) = m.Bounds();
            if (min.Z > z || max.Z < z || p0.X < min.X - tol || p0.X > max.X + tol || p0.Y < min.Y - tol || p0.Y > max.Y + tol) continue;
            for (int f = 0; f < m.Faces.Count; f++)
            {
                var n = m.FaceNormal(f);
                if (!IsWallFace(n)) continue;
                var n2 = System.Numerics.Vector2.Normalize(new System.Numerics.Vector2(n.X, n.Y));
                var along = new System.Numerics.Vector2(-n2.Y, n2.X);
                float lo = float.MaxValue, hi = float.MinValue, zlo = float.MaxValue, zhi = float.MinValue;
                var a0 = new System.Numerics.Vector2(m.Vertices[m.Faces[f][0]].X, m.Vertices[m.Faces[f][0]].Y);
                foreach (int v in m.Faces[f])
                {
                    var q = m.Vertices[v];
                    float s = System.Numerics.Vector2.Dot(new System.Numerics.Vector2(q.X, q.Y) - a0, along);
                    lo = MathF.Min(lo, s); hi = MathF.Max(hi, s); zlo = MathF.Min(zlo, q.Z); zhi = MathF.Max(zhi, q.Z);
                }
                if (zlo > z || zhi < z) continue;
                float front = System.Numerics.Vector2.Dot(p0 - a0, n2);
                if (front < -1f || front >= best) continue;
                float sp = Math.Clamp(System.Numerics.Vector2.Dot(p0 - a0, along), lo, hi);
                var onWall = a0 + along * sp;
                float dist = System.Numerics.Vector2.Distance(p0, onWall);
                if (dist >= best) continue;
                best = dist;
                found = (new System.Numerics.Vector3(onWall.X, onWall.Y, WorkZ), new System.Numerics.Vector3(n2.X, n2.Y, 0), bm);
            }
        }
        return found;
    }

    /// <summary>A floor (or any upward face but a wall top) under the cursor; else the working plane.</summary>
    (System.Numerics.Vector3 p, System.Numerics.Vector3 n)? FloorAt(Vector2 mouse)
    {
        if (RayHit(mouse, n => n.Z > 0.5f, k => k != MeshKind.Wall) is { } hit) return hit;
        return PickPlane(mouse, WorkZ) is Vector3 c ? (new System.Numerics.Vector3(c.X, c.Y, c.Z), System.Numerics.Vector3.UnitZ) : null;
    }

    /// <summary>A point on a surface snapped to the grid without leaving the surface (Alt: no snapping).</summary>
    System.Numerics.Vector3 SnapOnSurface(System.Numerics.Vector3 p, System.Numerics.Vector3 n)
    {
        var s = new System.Numerics.Vector3(Snap(p.X), Snap(p.Y), Snap(p.Z));
        return s - n * System.Numerics.Vector3.Dot(s - p, n);
    }

    // ------------------------------------------------------------------ decals

    string DecalHint() => (MountOnWall ? "Decal on walls: click a wall (in the top view: near a wall, at the working elevation)." : "Decal on floors: click a floor.") +
        (_decalTemplate.Material != null ? $" Placing {MaterialPreviews.ShortName(_decalTemplate.Material)}; R rotates, X switches Floor / Wall." : " The first click asks which material.");

    void SetMountOnWall(bool wall)
    {
        MountOnWall = wall;
        Ui.SetMountMode(CurrentTool is Tool.Decal or Tool.Prop, wall);
        if (CurrentTool == Tool.Decal) Ui.SetStatus(DecalHint());
        if (CurrentTool == Tool.Prop) Ui.SetStatus(PropHint());
    }

    /// <summary>The decal a click here would place (template material, size and rotation), or null when there's no
    /// surface of the current kind under the cursor.</summary>
    Decal DecalAt(Vector2 mouse)
    {
        var t = _decalTemplate;
        if (MountOnWall)
        {
            if (WallAt(mouse) is not var (p, n)) return null;
            // In the top view the wall is found at the working elevation: lift the decal to eye level.
            if (Rig.IsTopDown && MathF.Abs(p.Z - WorkZ) < 0.5f) p.Z = WorkZ + MathF.Max(64f, t.Height * 0.5f);
            p = SnapOnSurface(p, n);
            return new Decal { Material = t.Material, Position = new Vec3(p.X, p.Y, p.Z), Normal = new Vec3(n.X, n.Y, n.Z), Rotation = t.Rotation, Width = t.Width, Height = t.Height };
        }
        if (FloorAt(mouse) is not var (fp, fn)) return null;
        fp = fn.Z > 0.99f ? new System.Numerics.Vector3(Snap(fp.X), Snap(fp.Y), fp.Z) : fp;
        return new Decal { Material = t.Material, Position = new Vec3(fp.X, fp.Y, fp.Z), Normal = new Vec3(fn.X, fn.Y, fn.Z), Rotation = t.Rotation, Width = t.Width, Height = t.Height };
    }

    void PlaceDecal(Vector2 mouse)
    {
        if (_decalTemplate.Material == null)
        {
            Ui.MaterialBrowser.Open(null, m => { SetDecalTemplateMaterial(m); PlaceDecal(mouse); }, MaterialSet.Decal);
            return;
        }
        if (DecalAt(mouse) is not { } d) { Ui.SetStatus(MountOnWall ? "No wall under the cursor." : "No floor under the cursor."); return; }
        PushUndo();
        Doc.Decals.Add(d);
        Selected = new Handle(HandleType.Decal, Doc.Decals.Count - 1, 0);
        AfterEdit();
        Ui.SetStatus($"Placed {MaterialPreviews.ShortName(d.Material)}. Drag slides it over its surface, R rotates, Ctrl+D duplicates.");
    }

    /// <summary>A new decal material for the tool; its size follows the texture's (at Hammer's default scale).</summary>
    void SetDecalTemplateMaterial(string material)
    {
        _decalTemplate.Material = material;
        if (MaterialPreviews.Instance?.Library?.TextureSize(material) is (int w, int h) && w > 0 && h > 0)
        {
            _decalTemplate.Width = MathF.Max(8, w * Mat.DefaultScale);
            _decalTemplate.Height = MathF.Max(8, h * Mat.DefaultScale);
        }
        RefreshSelectionUi();
    }

    /// <summary>Material of new obstacles (null = the map's obstacle material) and its texture scale.</summary>
    string _obstacleMaterial;
    float _obstacleScale = Mat.DefaultScale;

    /// <summary>The selected obstacle (or, with the Obstacle tool and nothing selected, the next one) gets this
    /// material; null = back to the map's obstacle material.</summary>
    void SetObstacleMaterial(string material)
    {
        int sel = SelectedRegion;
        if (sel >= 0 && Doc.Regions[sel].Kind == Model.RegionKind.Obstacle)
        {
            var r = Doc.Regions[sel];
            if (r.Material == material) return;
            PushUndo();
            r.Material = material;
            if (material == null) r.TextureScale = null;
            AfterEdit();
        }
        else if (Selected.IsNone && CurrentTool == Tool.Obstacle) { _obstacleMaterial = material; RefreshSelectionUi(); }
        else return;
        if (material != null) _obstacleMaterial = material;
        Ui.SetStatus(material == null ? "Obstacle back to the map's obstacle material." : $"Obstacle material: {material}");
    }

    /// <summary>The inspector's Material field: the selected decal's (or the Decal tool's) material, an obstacle's,
    /// else the surface's.</summary>
    void PickMaterialField()
    {
        if (SelectedWallSection is var ws && ws >= 0)
        {
            var w = Doc.WallSections[ws];
            Ui.MaterialBrowser.Open(w.Material ?? WallSectionDefaults(w).material, m =>
            {
                // Undo / redo replace the document: only a section that's still selected gets the material.
                if (SelectedWallSection == ws) SetWallSectionMaterial(m);
            });
            return;
        }
        int region = SelectedRegion;
        if ((region >= 0 && Doc.Regions[region].Kind == Model.RegionKind.Obstacle) || (Selected.IsNone && CurrentTool == Tool.Obstacle))
        {
            var current = region >= 0 ? Doc.Regions[region].Material : _obstacleMaterial;
            Ui.MaterialBrowser.Open(current ?? Doc.Build.ObstacleMaterial, SetObstacleMaterial);
            return;
        }
        if (Selected.Type == HandleType.Decal && Selected.Shape < Doc.Decals.Count)
        {
            int sel = Selected.Shape;
            var target = Doc.Decals[sel];
            Ui.MaterialBrowser.Open(target.Material, m =>
            {
                _decalTemplate.Material = m;
                if (sel < Doc.Decals.Count && Doc.Decals[sel] == target && target.Material != m)
                {
                    PushUndo();
                    target.Material = m;
                    // Keep the width, and the new texture's proportions.
                    if (MaterialPreviews.Instance?.Library?.TextureSize(m) is (int w, int h) && w > 0 && h > 0) target.Height = target.Width * h / w;
                    AfterEdit();
                }
                Ui.SetStatus($"Decal material: {m}");
            }, MaterialSet.Decal);
            return;
        }
        if (Selected.IsNone && CurrentTool == Tool.Decal)
        {
            Ui.MaterialBrowser.Open(_decalTemplate.Material, SetDecalTemplateMaterial, MaterialSet.Decal);
            return;
        }
        PickSurfaceMaterial();
    }

    void ShowDecal(Decal d)
    {
        Ui.MaterialRow.Visible = true; Ui.SetMaterial(d.Material);
        Ui.WidthRow.Visible = true; Ui.WidthLabel.Text = "Width"; Ui.PathWidth.Value = d.Width;
        Ui.HeightRow.Visible = true; Ui.HeightLabel.Text = "Height"; Ui.RegionHeight.Value = d.Height;
        Ui.YawRow.Visible = true; Ui.YawLabel.Text = "Rotation"; Ui.SpawnYaw.Value = d.Rotation;
    }

    void ReadDecal(Decal d)
    {
        d.Width = MathF.Max(1, (float)Ui.PathWidth.Value);
        d.Height = MathF.Max(1, (float)Ui.RegionHeight.Value);
        d.Rotation = (float)Ui.SpawnYaw.Value;
    }

    // ------------------------------------------------------------------ wall sections

    string WallHint() => WallSplitMode
        ? "Wall split: click a wall where it should be cut in two (snapped to the grid along it). X switches back to Pick."
        : "Wall: click a wall to select its stretch (one side of a path between two points, or one edge of a floor) and set its own height or material in the inspector. X switches to Split; Del puts a stretch back to its shape's walls.";

    void SetWallSplitMode(bool split)
    {
        WallSplitMode = split;
        Ui.SetSurfaceMode(CurrentTool is Tool.Surface or Tool.Wall, CurrentTool == Tool.Wall ? split : SurfaceClipMode, CurrentTool == Tool.Wall);
        if (CurrentTool == Tool.Wall) Ui.SetStatus(WallHint());
    }

    /// <summary>The shape whose wall stands at p (a point on a wall's face): its id, the side (+1 left / -1 right of a
    /// path, 0 for a floor region) and the position along it, as wall sections count them. The floor it stands on is
    /// below p with the wall reaching up to p; in the top view, the one on the working level.</summary>
    (Guid owner, int side, float t)? WallOwnerAt(System.Numerics.Vector3 p)
    {
        if (Built == null || Built.WallRefs.Count == 0) return null;
        var p2 = new System.Numerics.Vector2(p.X, p.Y);
        float thick = MathF.Max(1f, Doc.Build.FloorThickness);
        (WallRef w, float u, bool left, float score) best = (default, 0, false, float.MaxValue);
        for (int pass = 0; pass < 3 && best.score == float.MaxValue; pass++)
            foreach (var w in Built.WallRefs)
            {
                var near = MapBuilder.NearestWallRef(new List<WallRef> { w }, p2, false, null, Built.Headroom);
                if (near.score >= best.score) continue;
                float zf = w.ZAt(near.u);
                bool fits = pass switch
                {
                    0 when Rig.IsTopDown => MathF.Abs(zf - p.Z) < Built.Headroom,
                    0 => zf <= p.Z + 1f && p.Z - zf <= MathF.Max(MathF.Max(w.HeightAt(near.u, true), w.HeightAt(near.u, false)), float.IsNaN(w.Ceil) ? 0 : w.Ceil) + thick + 1f,
                    1 => zf <= p.Z + thick + 1f,
                    _ => true,
                };
                if (fits) best = near;
            }
        if (best.score == float.MaxValue) return null;
        var owner = best.w.Owner;
        int side = Doc.Paths.Any(x => x.Id == owner) ? (best.left ? 1 : -1) : 0;
        return (owner, side, best.w.TAt(best.u));
    }

    /// <summary>The stretch a new section takes when a wall without one is picked: its side of the path between the two
    /// points around t (or its edge of a floor region), short of any sections already on it.</summary>
    (float from, float to) DefaultWallRange(Guid owner, int side, float t)
    {
        int segments = Doc.Paths.FirstOrDefault(x => x.Id == owner) is { } path ? path.Points.Count - 1 : Doc.Regions.FirstOrDefault(x => x.Id == owner)?.Points.Count ?? 1;
        float lo = Math.Clamp(MathF.Floor(t), 0, Math.Max(0, segments - 1)), hi = lo + 1;
        foreach (var w in Doc.WallSections)
        {
            if (w.Owner != owner || w.Side != side) continue;
            if (w.To <= t + 1e-3f) lo = MathF.Max(lo, w.To);
            if (w.From >= t - 1e-3f) hi = MathF.Min(hi, w.From);
        }
        return (lo, hi);
    }

    /// <summary>Wall tool click. Pick: the wall's section is selected (one is made for the wall's stretch when it has
    /// none); an opening is picked by its outline. Split: the section at the wall point is cut in two there.</summary>
    void WallClick(Vector2 mouse)
    {
        if (Built == null) return;
        if (!Doc.Build.PerimeterWalls) { Ui.SetStatus("Walls are off for this map (Walls section, Select tool)."); return; }
        var hit = WallMeshAt(mouse, k => k == MeshKind.Wall);
        if (!WallSplitMode)
        {
            if (hit is { mesh.WallSection: var id } && id != Guid.Empty && Doc.WallSections.FindIndex(w => w.Id == id) is var si && si >= 0)
            {
                SelectWallSection(si, "Wall section selected: set its height or material in the inspector. Del puts it back to its shape's walls.");
                return;
            }
            if (hit == null)
            {
                int open = OpeningAt(mouse);
                if (open >= 0) SelectWallSection(open, "Opening selected: give it a height to put the wall back, or Del.");
                else Ui.SetStatus("No wall under the cursor (in the top view: none near it at the working elevation).");
                return;
            }
            if (WallOwnerAt(hit.Value.p) is not var (owner, side, t)) { Ui.SetStatus("That wall doesn't belong to a path or floor."); return; }
            int existing = Doc.WallSections.FindLastIndex(w => w.Covers(owner, side, t));
            if (existing >= 0) { SelectWallSection(existing, "Wall section selected."); return; }
            var (from, to) = DefaultWallRange(owner, side, t);
            if (to - from < 1e-3f) { Ui.SetStatus("No stretch of wall left here to pick."); return; }
            PushUndo();
            Doc.WallSections.Add(new WallSection { Owner = owner, Side = side, From = from, To = to });
            Selected = new Handle(HandleType.WallSection, Doc.WallSections.Count - 1, 0);
            AfterEdit();
            Ui.SetStatus("Wall picked: give it its own height or material in the inspector (X splits it further).");
            return;
        }

        if (hit is not var (hp, hn, _)) { Ui.SetStatus("No wall under the cursor to split."); return; }
        var at = SnapOnSurface(hp, hn);
        if (WallOwnerAt(at) is not var (o, sd, ts)) { Ui.SetStatus("That wall doesn't belong to a path or floor."); return; }
        int idx = Doc.WallSections.FindLastIndex(w => w.Covers(o, sd, ts));
        var (dfrom, dto) = idx >= 0 ? (Doc.WallSections[idx].From, Doc.WallSections[idx].To) : DefaultWallRange(o, sd, ts);
        if (ts <= dfrom + 0.01f || ts >= dto - 0.01f) { Ui.SetStatus("The wall already ends here; split it further along."); return; }
        PushUndo();
        if (idx < 0) { Doc.WallSections.Add(new WallSection { Owner = o, Side = sd, From = dfrom, To = dto }); idx = Doc.WallSections.Count - 1; }
        var sec = Doc.WallSections[idx];
        Doc.WallSections.Insert(idx + 1, new WallSection { Owner = sec.Owner, Side = sec.Side, From = ts, To = sec.To, Height = sec.Height, Material = sec.Material, TextureScale = sec.TextureScale });
        sec.To = ts;
        Selected = Handle.None;
        AfterEdit();
        Ui.SetStatus("Wall split in two. Switch to Pick (X) and click each part to give it its own height or material.");
    }

    void SelectWallSection(int index, string status)
    {
        Selected = new Handle(HandleType.WallSection, index, 0);
        RefreshSelectionUi();
        Ui.SetStatus(status);
    }

    /// <summary>A section without walls (an opening) whose outline is under the cursor, or -1.</summary>
    int OpeningAt(Vector2 mouse)
    {
        if (Built == null) return -1;
        for (int i = Doc.WallSections.Count - 1; i >= 0; i--)
        {
            if (Doc.WallSections[i].Height is not float h || h >= 0.5f) continue;
            if (!Built.WallSectionAreas.TryGetValue(Doc.WallSections[i].Id, out var areas)) continue;
            foreach (var (area, z) in areas)
            {
                if (PickPlane(mouse, z) is not Vector3 c) continue;
                var grown = Poly2.Inflate(area, Rig.WorldPerPixel(Space.ToGodot(new Vec3(c.X, c.Y, z))) * 6f);
                if (grown.Any(a => Clipper2Lib.Clipper.PointInPolygon(new Clipper2Lib.PointD(c.X, c.Y), a) != Clipper2Lib.PointInPolygonResult.IsOutside)) return i;
            }
        }
        return -1;
    }

    /// <summary>Where a section is (for the selection's position): the first corner of its built area, at its floor.</summary>
    Vec3 WallSectionAnchor(WallSection w)
    {
        if (Built != null && Built.WallSectionAreas.TryGetValue(w.Id, out var areas) && areas.Count > 0 && areas[0].Area.Count > 0 && areas[0].Area[0].Count > 0)
            return new Vec3((float)areas[0].Area[0][0].x, (float)areas[0].Area[0][0].y, areas[0].Z);
        return new Vec3(0, 0, WorkZ);
    }

    /// <summary>What a section takes from its shape when it has nothing of its own: the shape's name, its wall height
    /// at the middle of the stretch, and its wall material with the texture scale.</summary>
    (string name, float height, string material, float scale) WallSectionDefaults(WallSection w)
    {
        int pi = Doc.Paths.FindIndex(x => x.Id == w.Owner), ri = Doc.Regions.FindIndex(x => x.Id == w.Owner);
        string own = pi >= 0 ? Doc.Paths[pi].WallMaterial : ri >= 0 ? Doc.Regions[ri].WallMaterial : null;
        float? ownScale = pi >= 0 ? Doc.Paths[pi].WallTextureScale : ri >= 0 ? Doc.Regions[ri].WallTextureScale : null;
        string name = pi >= 0 ? $"Path {pi} · {(w.Side > 0 ? "left" : "right")} side" : ri >= 0 ? $"{Doc.Regions[ri].Kind} {ri}" : "Missing shape";
        float height = Doc.Build.WallHeight, mid = (w.From + w.To) * 0.5f;
        if (Built != null)
            foreach (var r in Built.WallRefs)
                if (r.Owner == w.Owner && r.TB > r.TA && mid >= r.TA - 1e-4f && mid <= r.TB + 1e-4f)
                {
                    height = r.HeightAt((mid - r.TA) / (r.TB - r.TA), w.Side >= 0);
                    break;
                }
        return (name, height, own ?? Doc.Build.WallMaterial, own != null ? Mat.Valid(ownScale) : Mat.Valid(Doc.Build.WallTextureScale));
    }

    static string WallRangeText(WallSection w, bool path)
    {
        static string F(float v) => MathF.Abs(v - MathF.Round(v)) < 0.005f ? $"{MathF.Round(v):0}" : $"{v:0.##}";
        string unit = path ? "point" : "corner";
        return MathF.Abs(w.To - w.From - 1) < 0.005f && MathF.Abs(w.From - MathF.Round(w.From)) < 0.005f
            ? $"{unit}s {F(w.From)}–{F(w.To)}" : $"from {unit} {F(w.From)} to {F(w.To)}";
    }

    // ------------------------------------------------------------------ wall patterns

    /// <summary>A wall section or an obstacle is selected: it can have a pattern.</summary>
    bool SelectionTakesPattern => SelectedWallSection >= 0 || (SelectedRegion >= 0 && Doc.Regions[SelectedRegion].Kind == Model.RegionKind.Obstacle);

    Guid? SelectedPattern => SelectedWallSection >= 0 ? Doc.WallSections[SelectedWallSection].Pattern
        : SelectedRegion >= 0 ? Doc.Regions[SelectedRegion].Pattern : null;

    void SetSelectedPattern(Guid? id)
    {
        if (SelectedWallSection >= 0) Doc.WallSections[SelectedWallSection].Pattern = id;
        else if (SelectedRegion >= 0) Doc.Regions[SelectedRegion].Pattern = id;
    }

    /// <summary>The selected wall section / obstacle gets this pattern on its sides (null = none).</summary>
    void AssignPattern(Guid? id)
    {
        if (!SelectionTakesPattern || SelectedPattern == id) return;
        PushUndo();
        SetSelectedPattern(id);
        AfterEdit();
        Ui.SetStatus(Doc.PatternById(id) is { } p ? $"Pattern: {p.Name}" : "No pattern.");
    }

    /// <summary>The inspector's Pattern field: a pattern by index, None (-1), or New pattern (-2): a new one to start from
    /// (glass windows in a steel frame), used on the selection and opened in the designer.</summary>
    void ChoosePattern(int choice)
    {
        if (choice == -1) { AssignPattern(null); return; }
        if (choice >= 0 && choice < Doc.Patterns.Count) { AssignPattern(Doc.Patterns[choice].Id); return; }
        if (choice != -2) return;
        PushUndo();
        int k = 1;
        while (Doc.Patterns.Any(p => p.Name == $"Pattern {k}")) k++;
        var created = WallPattern.Windows($"Pattern {k}");
        Doc.Patterns.Add(created);
        if (SelectionTakesPattern) SetSelectedPattern(created.Id);
        AfterEdit();
        Ui.PatternDesigner.Open(created.Id);
        Ui.SetStatus($"New pattern {created.Name}: shape it in the Pattern Designer.");
    }

    void ShowPatternRow(Guid? current)
    {
        Ui.PatternRow.Visible = true;
        Ui.SetPatterns(Doc.Patterns.Select(p => p.Name).ToList(), Doc.Patterns.FindIndex(p => p.Id == current));
    }

    /// <summary>The selected wall section gets this material; null = back to its shape's wall material.</summary>
    void SetWallSectionMaterial(string material)
    {
        int sel = SelectedWallSection;
        if (sel < 0 || Doc.WallSections[sel].Material == material) return;
        PushUndo();
        var w = Doc.WallSections[sel];
        w.Material = material;
        if (material == null) w.TextureScale = null;
        AfterEdit();
        Ui.SetStatus(material == null ? "Wall section back to its shape's wall material." : $"Wall section material: {material}");
    }

    // ------------------------------------------------------------------ lights

    /// <summary>Light tool click: a point light with the tool's settings, its height above the working elevation.</summary>
    void PlaceLight(Vector2 mouse)
    {
        if (PickPlane(mouse, WorkZ) is not Vector3 h) return;
        PushUndo();
        var t = _lightTemplate;
        var at = SnapXY(h);
        Doc.Lights.Add(new PointLight { Position = new Vec3(at.X, at.Y, WorkZ + t.Position.Z), Color = t.Color, Brightness = t.Brightness, Range = t.Range, CastShadows = t.CastShadows });
        Selected = new Handle(HandleType.Light, Doc.Lights.Count - 1, 0);
        AfterEdit();
        Ui.SetStatus($"Light placed {t.Position.Z:0}u above the working elevation. Drag it (Shift = vertical) to move it; Ctrl+D duplicates.");
    }

    /// <summary>The selected shape that can have its own wall material (a path, or a floor region) and that
    /// material; null when the selection has none.</summary>
    (object shape, string material)? SelectedWallOwner()
    {
        if (SelectedPath >= 0) return (Doc.Paths[SelectedPath], Doc.Paths[SelectedPath].WallMaterial);
        if (SelectedRegion >= 0 && Doc.Regions[SelectedRegion].Kind == Model.RegionKind.Floor) return (Doc.Regions[SelectedRegion], Doc.Regions[SelectedRegion].WallMaterial);
        return null;
    }

    /// <summary>Gives the selected path / floor region its own wall material (null = back to the map's).</summary>
    void SetShapeWallMaterial(string material)
    {
        if (SelectedWallOwner() is not { } owner || owner.material == material) return;
        PushUndo();
        // Undo replaced the document's objects: look the selection up again.
        if (SelectedPath >= 0) { Doc.Paths[SelectedPath].WallMaterial = material; if (material == null) Doc.Paths[SelectedPath].WallTextureScale = null; }
        else if (SelectedRegion >= 0) { Doc.Regions[SelectedRegion].WallMaterial = material; if (material == null) Doc.Regions[SelectedRegion].WallTextureScale = null; }
        AfterEdit();
        Ui.SetStatus(material == null ? "Walls back to the map's wall material." : $"Wall material: {material}");
    }

    void SetSky(string material)
    {
        if (Doc.Lighting.SkyMaterial == material) return;
        PushUndo();
        Doc.Lighting.SkyMaterial = material;
        SyncSettingsToUi();
        AfterEdit();
        Ui.SetStatus($"Skybox: {material}");
    }

    void ShowLight(PointLight l)
    {
        Ui.LightRow.Visible = true;
        Ui.LightColor.Color = EditorUi.FromHammerColor(l.Color);
        Ui.LightBrightness.Value = l.Brightness;
        Ui.LightRange.Value = l.Range;
        Ui.LightShadows.ButtonPressed = l.CastShadows;
    }

    void ReadLight(PointLight l)
    {
        l.Color = EditorUi.ToHammerColor(Ui.LightColor.Color);
        l.Brightness = (float)Ui.LightBrightness.Value;
        l.Range = (float)Ui.LightRange.Value;
        l.CastShadows = Ui.LightShadows.ButtonPressed;
    }

    // ------------------------------------------------------------------ properties panel

    void RefreshSelectionUi()
    {
        Ui.Silently(() =>
        {
            // Only the rows that apply to the selection are shown.
            Ui.KindRow.Visible = Ui.BombSiteRow.Visible = Ui.MaterialRow.Visible = Ui.ZRow.Visible = Ui.HeightRow.Visible = Ui.WidthRow.Visible = false;
            Ui.CornerRow.Visible = Ui.EndpointRow.Visible = Ui.YawRow.Visible = Ui.WallsRow.Visible = false;
            Ui.PropModelRow.Visible = Ui.ScaleRow.Visible = Ui.LightRow.Visible = Ui.ShapeWallRow.Visible = Ui.PatternRow.Visible = false;
            Ui.PropsSection.Title = "Properties";
            Ui.HeightRow.Modulate = Colors.White;
            Ui.WidthLabel.Text = "Width";
            Ui.YawLabel.Text = "Yaw";
            switch (Selected.Type)
            {
                case HandleType.PathPoint or HandleType.TangentOut or HandleType.TangentIn:
                {
                    var p = Doc.Paths[Selected.Shape];
                    int pi = Math.Max(0, Selected.Point);
                    bool endpoint = !Selected.IsWhole && Selected.Type == HandleType.PathPoint && IsEndpoint(p, pi);
                    string sub;
                    if (Selected.IsWhole) sub = $"Whole path · {p.Points.Count} points";
                    else
                    {
                        sub = endpoint ? (pi == 0 ? "Start point" : "End point") : "Point";
                        if (Selected.IsTangent) sub = "Curve handle";
                        if (Selected.Type == HandleType.PathPoint && MoveSet(Selected, false).Count > 1) sub += " · welded";
                    }
                    Ui.SetSelectionHeader(Tool.Path,
                        Selected.IsWhole ? $"Path {Selected.Shape}" : $"Path {Selected.Shape} · point {pi} of {p.Points.Count - 1}", sub);
                    Ui.PropsSection.Title = Selected.IsWhole ? "Path" : "Path point";
                    Ui.WidthRow.Visible = true; Ui.PathWidth.Value = p.Width;
                    Ui.ShapeWallRow.Visible = Doc.Build.PerimeterWalls;
                    Ui.SetShapeWallMaterial(p.WallMaterial, Doc.Build.WallMaterial);
                    Ui.ShapeWallScale.Value = p.WallMaterial != null ? Mat.Valid(p.WallTextureScale) : Doc.Build.WallTextureScale;
                    Ui.ZRow.Visible = true; Ui.ZLabel.Text = Selected.IsWhole ? "Z (first point)" : "Z";
                    Ui.PointZ.Value = p.Points[pi].Z;
                    Ui.CornerRow.Visible = true;
                    Ui.WallsRow.Visible = true;
                    Ui.WallLeftOn.ButtonPressed = p.WallLeft;
                    Ui.WallRightOn.ButtonPressed = p.WallRight;
                    Ui.WallLeftHeight.Value = p.WallHeightLeft ?? Doc.Build.WallHeight;
                    Ui.WallRightHeight.Value = p.WallHeightRight ?? Doc.Build.WallHeight;
                    Ui.PathCeilingOn.ButtonPressed = p.CeilingHeight != null;
                    Ui.PathCeilingHeight.Value = p.CeilingHeight ?? Doc.Build.WallHeight;
                    if (Selected.IsWhole)
                    {
                        // Whole path: show the shared corner option, or nothing when points differ.
                        var ids = Enumerable.Range(0, p.Points.Count).Select(i => CornerId(p, i)).Distinct().ToList();
                        Ui.SetCorner(ids.Count == 1 ? ids[0] : -1);
                    }
                    else Ui.SetCorner(CornerId(p, pi));
                    if (endpoint)
                    {
                        Ui.EndpointRow.Visible = true;
                        Ui.EndpointDepth.Value = (pi == 0 ? p.StartDepth : p.EndDepth) ?? p.Width * 0.5f;
                    }
                    break;
                }
                case HandleType.RegionPoint:
                {
                    var r = Doc.Regions[Selected.Shape];
                    var tool = r.Kind switch { Model.RegionKind.Floor => Tool.Floor, Model.RegionKind.Obstacle => Tool.Obstacle, Model.RegionKind.Ceiling => Tool.Ceiling, Model.RegionKind.Area => Tool.Floor, Model.RegionKind.Surface => Tool.Surface, _ => Tool.Pit };
                    string name = r.Kind == Model.RegionKind.Area && r.BombSite != Model.BombSite.None ? $"Bomb site {r.BombSite}" : $"{r.Kind} {Selected.Shape}";
                    Ui.SetSelectionHeader(tool, name,
                        r.Kind == Model.RegionKind.Surface ? "Painted floor" :
                        Selected.IsWhole ? $"Whole shape · {r.Points.Count} points" : $"Point {Selected.Point} of {r.Points.Count - 1}");
                    Ui.PropsSection.Title = r.Kind.ToString();
                    Ui.KindRow.Visible = true; Ui.RegionKind.Selected = (int)r.Kind;
                    if (r.Kind == Model.RegionKind.Area) { Ui.BombSiteRow.Visible = true; Ui.BombSite.Selected = (int)r.BombSite; }
                    if (r.Kind == Model.RegionKind.Surface) { Ui.MaterialRow.Visible = true; Ui.SetMaterial(r.Material); Ui.SurfaceScale.Value = Mat.Valid(r.TextureScale); }
                    if (r.Kind == Model.RegionKind.Obstacle)
                    {
                        Ui.MaterialRow.Visible = true;
                        Ui.SetOwnMaterial(r.Material, Doc.Build.ObstacleMaterial);
                        Ui.SurfaceScale.Value = r.Material != null ? Mat.Valid(r.TextureScale) : Mat.Valid(Doc.Build.ObstacleTextureScale);
                        ShowPatternRow(r.Pattern);
                    }
                    if (r.Kind == Model.RegionKind.Floor && Doc.Build.PerimeterWalls)
                    {
                        Ui.ShapeWallRow.Visible = true;
                        Ui.SetShapeWallMaterial(r.WallMaterial, Doc.Build.WallMaterial);
                        Ui.ShapeWallScale.Value = r.WallMaterial != null ? Mat.Valid(r.WallTextureScale) : Doc.Build.WallTextureScale;
                    }
                    Ui.ZRow.Visible = true; Ui.ZLabel.Text = "Elevation"; Ui.PointZ.Value = r.Elevation;
                    if (r.Kind != Model.RegionKind.Floor)
                    {
                        Ui.HeightRow.Visible = true;
                        Ui.HeightLabel.Text = r.Kind switch { Model.RegionKind.Pit => "Depth", Model.RegionKind.Ceiling => "Clearance", Model.RegionKind.Surface => "Reach up", _ => "Height" };
                        Ui.RegionHeight.Value = r.Height;
                    }
                    break;
                }
                case HandleType.Spawn:
                {
                    var s = Doc.Spawns[Selected.Shape];
                    Ui.SetSelectionHeader(s.Team == Team.T ? Tool.SpawnT : Tool.SpawnCT, $"{s.Team} spawn {Selected.Shape}",
                        $"x {s.Position.X:0}  y {s.Position.Y:0}");
                    Ui.PropsSection.Title = "Spawn";
                    Ui.ZRow.Visible = true; Ui.ZLabel.Text = "Z"; Ui.PointZ.Value = s.Position.Z;
                    Ui.YawRow.Visible = true; Ui.SpawnYaw.Value = s.Yaw;
                    break;
                }
                case HandleType.Prop:
                {
                    var pr = Doc.Props[Selected.Shape];
                    Ui.SetSelectionHeader(Tool.Prop, ModelPreviews.ShortName(pr.Model), $"Prop {Selected.Shape} · x {pr.Position.X:0}  y {pr.Position.Y:0}");
                    Ui.PropsSection.Title = "Prop";
                    Ui.PropModelRow.Visible = true; Ui.PropModelLabel.Text = "Model"; Ui.SetPropModel(pr.Model);
                    Ui.ZRow.Visible = true; Ui.ZLabel.Text = "Z"; Ui.PointZ.Value = pr.Position.Z;
                    Ui.YawRow.Visible = true; Ui.SpawnYaw.Value = pr.Yaw;
                    Ui.ScaleRow.Visible = true; Ui.PropScale.Value = pr.Scale;
                    break;
                }
                case HandleType.Decal:
                {
                    var d = Doc.Decals[Selected.Shape];
                    bool onWall = MathF.Abs(d.Normal.Z) < 0.7f;
                    Ui.SetSelectionHeader(Tool.Decal, MaterialPreviews.ShortName(d.Material), $"Decal {Selected.Shape} · on a {(onWall ? "wall" : "floor")}");
                    Ui.PropsSection.Title = "Decal";
                    Ui.ZRow.Visible = true; Ui.ZLabel.Text = "Z"; Ui.PointZ.Value = d.Position.Z;
                    ShowDecal(d);
                    break;
                }
                case HandleType.WallSection:
                {
                    var w = Doc.WallSections[Selected.Shape];
                    var (owner, height, material, scale) = WallSectionDefaults(w);
                    Ui.SetSelectionHeader(Tool.Wall, $"Wall section {Selected.Shape}", $"{owner} · {WallRangeText(w, w.Side != 0)}");
                    Ui.PropsSection.Title = "Wall section";
                    // Faded while it follows its shape's height; 0 leaves an opening.
                    Ui.HeightRow.Visible = true; Ui.HeightLabel.Text = "Wall height"; Ui.RegionHeight.Value = w.Height ?? height;
                    Ui.HeightRow.Modulate = w.Height == null ? new Color(1, 1, 1, 0.55f) : Colors.White;
                    Ui.HeightRow.TooltipText = w.Height == null
                        ? "Follows its shape's wall height. Change it to give this stretch its own (0 = no wall: an opening)."
                        : "This stretch's own wall height above the floor (0 = no wall). Set it to its shape's height to follow that again.";
                    Ui.MaterialRow.Visible = true;
                    Ui.SetOwnMaterial(w.Material, material, "its shape's wall material");
                    Ui.SurfaceScale.Value = w.Material != null ? Mat.Valid(w.TextureScale) : scale;
                    ShowPatternRow(w.Pattern);
                    break;
                }
                case HandleType.Light:
                {
                    var l = Doc.Lights[Selected.Shape];
                    Ui.SetSelectionHeader(Tool.Light, $"Light {Selected.Shape}", $"Point light · x {l.Position.X:0}  y {l.Position.Y:0}");
                    Ui.PropsSection.Title = "Light";
                    Ui.ZRow.Visible = true; Ui.ZLabel.Text = "Z"; Ui.PointZ.Value = l.Position.Z;
                    ShowLight(l);
                    break;
                }
                default:
                    // Nothing selected: the active tool's settings for what it places next (none for the Select
                    // tool, whose inspector is the map's own settings below).
                    switch (CurrentTool)
                    {
                        case Tool.Select:
                            Ui.SetSelectionHeader(null, "Nothing selected", "Map settings. Click a point to edit it, or a line to pick the whole shape.");
                            break;
                        case Tool.Path:
                            Ui.WidthRow.Visible = true; Ui.WidthLabel.Text = "Width";
                            break;
                        case Tool.SpawnT or Tool.SpawnCT:
                            Ui.YawRow.Visible = true;
                            break;
                        case Tool.Prop:
                            Ui.PropModelRow.Visible = true; Ui.PropModelLabel.Text = "Model"; Ui.SetPropModel(_propModel);
                            break;
                        case Tool.Surface:
                            Ui.MaterialRow.Visible = true; Ui.SetMaterial(_surfaceMaterial); Ui.SurfaceScale.Value = _surfaceScale;
                            break;
                        case Tool.Decal:
                            ShowDecal(_decalTemplate);
                            break;
                        case Tool.Obstacle:
                            Ui.MaterialRow.Visible = true;
                            Ui.SetOwnMaterial(_obstacleMaterial, Doc.Build.ObstacleMaterial);
                            Ui.SurfaceScale.Value = _obstacleMaterial != null ? _obstacleScale : Mat.Valid(Doc.Build.ObstacleTextureScale);
                            break;
                        case Tool.Light:
                            Ui.ZRow.Visible = true; Ui.ZLabel.Text = "Height"; Ui.PointZ.Value = _lightTemplate.Position.Z;
                            ShowLight(_lightTemplate);
                            break;
                    }
                    if (CurrentTool != Tool.Select)
                    {
                        string name = CurrentTool switch { Tool.SpawnT => "T spawn", Tool.SpawnCT => "CT spawn", var t => t.ToString() };
                        Ui.SetSelectionHeader(CurrentTool, $"{name} tool", "Nothing selected. Settings for the next one placed:");
                        Ui.PropsSection.Title = $"New {name.ToLowerInvariant()}";
                    }
                    break;
            }
            // Sections: the selection's (or the tool's) properties; the map-wide settings only with nothing selected
            // and the Select tool; walls also for a selected path (its own walls only). Drawing (working elevation,
            // grid) applies to placing and dragging alike, so it stays.
            // Texture scales sit under their material fields (a decal stretches its texture over itself instead).
            Ui.SurfaceScaleRow.Visible = Ui.MaterialRow.Visible && Selected.Type != HandleType.Decal && !(Selected.IsNone && CurrentTool == Tool.Decal);
            Ui.ShapeWallScaleRow.Visible = Ui.ShapeWallRow.Visible;
            bool mapSettings = Selected.IsNone && CurrentTool == Tool.Select;
            Ui.PropsSection.Visible = !Selected.IsNone || Ui.WidthRow.Visible || Ui.YawRow.Visible || Ui.PropModelRow.Visible || Ui.MaterialRow.Visible || Ui.LightRow.Visible;
            Ui.WallsSection.Visible = mapSettings || Ui.WallsRow.Visible;
            Ui.WallsSection.Title = Ui.WallsRow.Visible ? "Path walls" : "Walls";
            Ui.PerimeterWalls.Visible = Ui.MapWallRow.Visible = mapSettings;
            Ui.BuildSection.Visible = Ui.ExportSection.Visible = Ui.LightingSection.Visible = mapSettings;
        });
        Ui.SetPathWallsEnabled(Doc.Build.PerimeterWalls);
        if (Ui.PatternDesigner.Visible) Ui.PatternDesigner.Refresh(); // its Use button follows the selection
        RefreshProfileUi();
        SelectionChanged?.Invoke();
    }

    static bool IsEndpoint(PathShape p, int i) => i == 0 || i == p.Points.Count - 1;

    // ------------------------------------------------------------------ path profile curves

    const int WallProfileKind = 2; // ProfileKind dropdown: Width, Elevation, Wall height

    int ProfileKindIndex => Ui.ProfileKind.Selected < 0 ? 0 : Ui.ProfileKind.Selected;

    ProfileCurve CurrentProfile(PathShape p) => ProfileKindIndex switch
    {
        1 => p.ElevationCurve,
        2 => p.WallCurve,
        _ => p.WidthCurve,
    };

    (float min, float max, float def, string unit) ProfileRange() => ProfileKindIndex switch
    {
        1 => (-256f, 256f, 0f, "u"),  // elevation offset
        2 => (0f, 3f, 1f, "x"),       // wall height multiplier (0 = no wall)
        _ => (0.25f, 3f, 1f, "x"),    // width multiplier
    };

    void RefreshProfileUi()
    {
        int s = SelectedPath;
        Ui.ProfilePanel.Visible = s >= 0;
        if (s < 0) return;
        var curve = CurrentProfile(Doc.Paths[s]);
        var (min, max, def, unit) = ProfileRange();
        Ui.Silently(() => Ui.ProfileEnabled.ButtonPressed = curve.Enabled);
        Ui.ProfileEditor.SetCurve(curve, min, max, def, unit, curve.Enabled);
    }

    void ApplyProfileEdit()
    {
        int s = SelectedPath;
        if (s < 0) return;
        var target = CurrentProfile(Doc.Paths[s]);
        target.Keys = Ui.ProfileEditor.Curve.Clone().Keys;
        target.Enabled = true; // editing a curve switches it on
        Ui.Silently(() => Ui.ProfileEnabled.ButtonPressed = true);
        Ui.ProfileEditor.Active = true;
        _dirtyGeometry = true;
    }

    void SetProfileEnabled(bool on)
    {
        int s = SelectedPath;
        if (s < 0) return;
        PushUndo();
        CurrentProfile(Doc.Paths[s]).Enabled = on;
        _dirtyGeometry = true;
        RefreshProfileUi();
    }

    void ResetProfile()
    {
        int s = SelectedPath;
        if (s < 0) return;
        PushUndo();
        var p = Doc.Paths[s];
        switch (ProfileKindIndex)
        {
            case 1: p.ElevationCurve = ProfileCurve.Flat(0); break;
            case 2: p.WallCurve = ProfileCurve.Flat(1); break;
            default: p.WidthCurve = ProfileCurve.Flat(1); break;
        }
        _dirtyGeometry = true;
        RefreshProfileUi();
        Ui.SetStatus("Profile curve reset");
    }

    void ApplyPropertyEdits()
    {
        if (Selected.IsNone)
        {
            // The tool's settings for the next one placed: nothing in the document changes, so no undo.
            if (CurrentTool == Tool.Surface) _surfaceScale = Mat.Valid((float)Ui.SurfaceScale.Value);
            if (CurrentTool == Tool.Decal) ReadDecal(_decalTemplate);
            if (CurrentTool == Tool.Obstacle && _obstacleMaterial != null) _obstacleScale = Mat.Valid((float)Ui.SurfaceScale.Value);
            if (CurrentTool == Tool.Light)
            {
                ReadLight(_lightTemplate);
                _lightTemplate.Position = new Vec3(0, 0, (float)Ui.PointZ.Value);
            }
            return;
        }
        // Dragging across a colour picker changes it many times; one undo step covers the whole pick.
        bool picking = Ui.LightColor.GetPopup().Visible;
        if (!(picking && _colorPicking)) PushUndo();
        _colorPicking = picking;
        switch (Selected.Type)
        {
            case HandleType.PathPoint or HandleType.TangentOut or HandleType.TangentIn:
                var p = Doc.Paths[Selected.Shape];
                p.Width = (float)Ui.PathWidth.Value;
                p.WallLeft = Ui.WallLeftOn.ButtonPressed;
                p.WallRight = Ui.WallRightOn.ButtonPressed;
                // Heights stay on the build default until changed here, so they follow that setting.
                float wl = (float)Ui.WallLeftHeight.Value, wr = (float)Ui.WallRightHeight.Value;
                if (MathF.Abs(wl - (p.WallHeightLeft ?? Doc.Build.WallHeight)) > 0.01f) p.WallHeightLeft = wl;
                if (MathF.Abs(wr - (p.WallHeightRight ?? Doc.Build.WallHeight)) > 0.01f) p.WallHeightRight = wr;
                p.CeilingHeight = Ui.PathCeilingOn.ButtonPressed ? (float)Ui.PathCeilingHeight.Value : null;
                if (p.WallMaterial != null) p.WallTextureScale = ScaleOrNull((float)Ui.ShapeWallScale.Value);
                float newZ = (float)Ui.PointZ.Value;
                if (Selected.IsWhole)
                {
                    // Whole path: Z shows the first point; editing it shifts every point, keeping ramps intact.
                    float dz = newZ - p.Points[0].Z;
                    for (int i = 0; i < p.Points.Count; i++) p.Points[i] = new Vec3(p.Points[i].X, p.Points[i].Y, p.Points[i].Z + dz);
                    int want = Ui.CornerSelected;
                    if (want >= 0)
                        for (int i = 0; i < p.Points.Count; i++)
                            if (CornerId(p, i) != want) ApplyCorner(p, i, want);
                }
                else
                {
                    var pt = p.Points[Selected.Point];
                    p.Points[Selected.Point] = new Vec3(pt.X, pt.Y, newZ);
                    if (Selected.Type == HandleType.PathPoint && IsEndpoint(p, Selected.Point))
                    {
                        if (Selected.Point == 0) p.StartDepth = (float)Ui.EndpointDepth.Value;
                        else p.EndDepth = (float)Ui.EndpointDepth.Value;
                    }
                    int want = Ui.CornerSelected;
                    if (want >= 0 && want != CornerId(p, Selected.Point)) ApplyCorner(p, Selected.Point, want);
                }
                break;
            case HandleType.RegionPoint:
                var r = Doc.Regions[Selected.Shape];
                var kind = (Model.RegionKind)Ui.RegionKind.Selected;
                r.Elevation = (float)Ui.PointZ.Value;
                r.Height = (float)Ui.RegionHeight.Value;
                // A floor has no height of its own; one turned into an area gets a full storey.
                if (kind == Model.RegionKind.Area && r.Kind != kind && r.Height < 1) r.Height = Doc.Build.WallHeight;
                // The bomb site row only shows for areas; a region that stops being one stops being a site.
                if (kind == Model.RegionKind.Area && r.Kind == kind) r.BombSite = (Model.BombSite)Math.Max(0, Ui.BombSite.Selected);
                else if (kind != Model.RegionKind.Area) r.BombSite = Model.BombSite.None;
                // A region turned into a surface takes the current material; one that stops being a surface drops it.
                // A region keeps its Material while it stays a surface or an obstacle; changing kind starts afresh
                // (a surface takes the current paint, anything else the map's material).
                if (kind != r.Kind)
                {
                    r.Material = kind == Model.RegionKind.Surface ? _surfaceMaterial ?? r.Material : null;
                    r.TextureScale = kind == Model.RegionKind.Surface ? ScaleOrNull(_surfaceScale) : null;
                    if (kind == Model.RegionKind.Surface) r.Height = 0;
                }
                else if (kind == Model.RegionKind.Surface)
                {
                    r.TextureScale = ScaleOrNull((float)Ui.SurfaceScale.Value);
                    _surfaceScale = Mat.Valid(r.TextureScale);
                }
                else if (kind == Model.RegionKind.Obstacle && r.Material != null)
                {
                    r.TextureScale = ScaleOrNull((float)Ui.SurfaceScale.Value);
                    _obstacleScale = Mat.Valid(r.TextureScale);
                }
                if (kind == Model.RegionKind.Floor && r.Kind == kind && r.WallMaterial != null) r.WallTextureScale = ScaleOrNull((float)Ui.ShapeWallScale.Value);
                r.Kind = kind;
                break;
            case HandleType.Spawn:
                var s = Doc.Spawns[Selected.Shape];
                s.Position = new Vec3(s.Position.X, s.Position.Y, (float)Ui.PointZ.Value);
                s.Yaw = (float)Ui.SpawnYaw.Value;
                break;
            case HandleType.Prop:
                var pr = Doc.Props[Selected.Shape];
                pr.Position = new Vec3(pr.Position.X, pr.Position.Y, (float)Ui.PointZ.Value);
                pr.Yaw = (float)Ui.SpawnYaw.Value;
                pr.Scale = Mathf.Max(0.01f, (float)Ui.PropScale.Value);
                _propYaw = pr.Yaw;
                break;
            case HandleType.Decal:
                var dec = Doc.Decals[Selected.Shape];
                dec.Position = new Vec3(dec.Position.X, dec.Position.Y, (float)Ui.PointZ.Value);
                ReadDecal(dec);
                _decalTemplate.Rotation = dec.Rotation;
                break;
            case HandleType.WallSection:
                var ws = Doc.WallSections[Selected.Shape];
                float hv = (float)Ui.RegionHeight.Value, inherited = WallSectionDefaults(ws).height;
                // Back to the shape's height when set to it; its own otherwise.
                if (MathF.Abs(hv - (ws.Height ?? inherited)) > 0.01f) ws.Height = MathF.Abs(hv - inherited) < 0.01f ? null : hv;
                if (ws.Material != null) ws.TextureScale = ScaleOrNull((float)Ui.SurfaceScale.Value);
                break;
            case HandleType.Light:
                var li = Doc.Lights[Selected.Shape];
                li.Position = new Vec3(li.Position.X, li.Position.Y, (float)Ui.PointZ.Value);
                ReadLight(li);
                break;
        }
        AfterEdit();
    }

    void SyncSettingsToUi()
    {
        Ui.Silently(() =>
        {
            Ui.GridSize.Value = Doc.GridSize;
            Ui.WorkElevation.Value = WorkZ;
            Ui.PerimeterWalls.ButtonPressed = Doc.Build.PerimeterWalls;
            Ui.WallHeight.Value = Doc.Build.WallHeight;
            Ui.FloorThickness.Value = Doc.Build.FloorThickness;
            foreach (var which in Enum.GetValues<BuildMaterial>()) Ui.SetBuildMaterial(which, BuildMaterialOf(Doc.Build, which));
            Ui.FloorScale.Value = Mat.Valid(Doc.Build.FloorTextureScale);
            Ui.WallScale.Value = Mat.Valid(Doc.Build.WallTextureScale);
            Ui.ObstacleScale.Value = Mat.Valid(Doc.Build.ObstacleTextureScale);
            Ui.CeilingScale.Value = Mat.Valid(Doc.Build.CeilingTextureScale);
            Ui.VmapPath.Text = Doc.Export.VmapPath;
            Ui.ConvertBinary.ButtonPressed = Doc.Export.ConvertToBinary;
            Ui.CompileAfter.ButtonPressed = Doc.Export.CompileAfterExport;
            Ui.BakeLighting.ButtonPressed = Doc.Export.BakeLighting;
            var lit = Doc.Lighting;
            Ui.SunOn.ButtonPressed = lit.Sun;
            Ui.SunPitch.Value = lit.SunPitch;
            Ui.SunYaw.Value = lit.SunYaw;
            Ui.SunColor.Color = EditorUi.FromHammerColor(lit.SunColor);
            Ui.SunBrightness.Value = lit.SunBrightness;
            Ui.SunShadows.ButtonPressed = lit.SunShadows;
            Ui.AmbientColor.Color = EditorUi.FromHammerColor(lit.AmbientColor);
            Ui.AmbientIntensity.Value = lit.AmbientIntensity;
            Ui.SkyOn.ButtonPressed = lit.Sky;
            Ui.SetSkyMaterial(lit.SkyMaterial);
            Ui.SkyBrightness.Value = lit.SkyBrightness;
        });
    }

    void ApplySettingsEdits()
    {
        Doc.GridSize = (float)Ui.GridSize.Value;
        Doc.Build.PerimeterWalls = Ui.PerimeterWalls.ButtonPressed;
        Doc.Build.WallHeight = (float)Ui.WallHeight.Value;
        Doc.Build.FloorThickness = (float)Ui.FloorThickness.Value;
        Doc.Build.FloorTextureScale = Mat.Valid((float)Ui.FloorScale.Value);
        Doc.Build.WallTextureScale = Mat.Valid((float)Ui.WallScale.Value);
        Doc.Build.ObstacleTextureScale = Mat.Valid((float)Ui.ObstacleScale.Value);
        Doc.Build.CeilingTextureScale = Mat.Valid((float)Ui.CeilingScale.Value);
        Doc.Export.VmapPath = Ui.VmapPath.Text.Trim();
        Doc.Export.ConvertToBinary = Ui.ConvertBinary.ButtonPressed;
        Doc.Export.CompileAfterExport = Ui.CompileAfter.ButtonPressed;
        Doc.Export.BakeLighting = Ui.BakeLighting.ButtonPressed;
        var lit = Doc.Lighting;
        lit.Sun = Ui.SunOn.ButtonPressed;
        lit.SunPitch = (float)Ui.SunPitch.Value;
        lit.SunYaw = (float)Ui.SunYaw.Value;
        lit.SunColor = EditorUi.ToHammerColor(Ui.SunColor.Color);
        lit.SunBrightness = (float)Ui.SunBrightness.Value;
        lit.SunShadows = Ui.SunShadows.ButtonPressed;
        lit.AmbientColor = EditorUi.ToHammerColor(Ui.AmbientColor.Color);
        lit.AmbientIntensity = (float)Ui.AmbientIntensity.Value;
        lit.Sky = Ui.SkyOn.ButtonPressed;
        lit.SkyBrightness = (float)Ui.SkyBrightness.Value;
        _dirtyGeometry = true;
    }

    int _frames, _shotWait;
    bool _cliClicksPending;

    public override void _Process(double delta)
    {
        // Debug aid: --screenshot <png> [--free] [--select-path N] [--curve-demo] saves the viewport after a few frames and quits.
        ++_frames;
        Preview.ShowCeilings = !Rig.IsTopDown; // roofs would hide everything under them from above
        // Top view: meshes that start a level or more above the working elevation (a bridge over the corridor
        // being edited) would hide it, so they're left out; the free camera shows everything.
        Preview.HideAbove = Rig.IsTopDown ? WorkZ + LevelGap - MathF.Max(1f, Doc.Build.FloorThickness) : float.PositiveInfinity;
        ModelPreviews.Instance?.SetHideAbove(float.IsInfinity(Preview.HideAbove) ? 1e9f : Preview.HideAbove);
        if (CurrentTool == Tool.Prop && MountOnWall)
            _props?.SetGhost(_propOnWall is { } pw && !_dragging ? _propModel : null, _propOnWall?.pos ?? default, _propOnWall?.yaw ?? 0, 1f);
        else
            _props?.SetGhost(CurrentTool == Tool.Prop && CursorHammer is Vector3 && !_dragging ? _propModel : null,
                CursorHammer is Vector3 gp ? new Vec3(gp.X, gp.Y, WorkZ) : default, _propYaw, 1f);
        if (_frames == 2)
        {
            var args = OS.GetCmdlineUserArgs();
            if (args.Contains("--curve-demo"))
            {
                for (int p = 0; p < Doc.Paths.Count; p++)
                    for (int i = 1; i < Doc.Paths[p].Points.Count - 1; i++) Doc.Paths[p].SetTangent(i, Doc.Paths[p].AutoTangent(i));
                _dirtyGeometry = true;
            }
            // --cam px py pz tx ty tz (Hammer coords): free cam at p looking at t.
            int ci = Array.IndexOf(args, "--cam");
            if (ci >= 0 && ci + 6 < args.Length)
            {
                var v = args.Skip(ci + 1).Take(6).Select(a => float.Parse(a, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                Rig.LookFrom(Space.ToGodot(v[0], v[1], v[2]), Space.ToGodot(v[3], v[4], v[5]));
            }
            // --material-browser <search>: open the CS2 material browser with that search.
            int mb = Array.IndexOf(args, "--material-browser");
            if (mb >= 0 && mb + 1 < args.Length)
            {
                Ui.MaterialBrowser.Open(null, _ => { });
                Ui.MaterialBrowser.Search.Text = args[mb + 1];
                Ui.MaterialBrowser.Search.EmitSignal(LineEdit.SignalName.TextChanged, args[mb + 1]);
            }
            // --prop-browser <search>: open the CS2 prop browser with that search.
            int pb = Array.IndexOf(args, "--prop-browser");
            if (pb >= 0 && pb + 1 < args.Length)
            {
                Ui.PropBrowser.Open(null, _ => { });
                Ui.PropBrowser.Search.Text = args[pb + 1];
                Ui.PropBrowser.Search.EmitSignal(LineEdit.SignalName.TextChanged, args[pb + 1]);
            }
            // --place-prop x y z <model> [yaw] (repeatable): add a prop.
            for (int a = Array.IndexOf(args, "--place-prop"); a >= 0 && a + 4 < args.Length; a = Array.IndexOf(args, "--place-prop", a + 1))
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                float yaw = a + 5 < args.Length && float.TryParse(args[a + 5], System.Globalization.NumberStyles.Float, inv, out var y) ? y : 0;
                _propModel = args[a + 4];
                Doc.Props.Add(new PropInstance { Model = args[a + 4], Position = new Vec3(float.Parse(args[a + 1], inv), float.Parse(args[a + 2], inv), float.Parse(args[a + 3], inv)), Yaw = yaw });
                _dirtyGeometry = true;
            }
            // --place-light x y z (repeatable): add a point light.
            for (int a = Array.IndexOf(args, "--place-light"); a >= 0 && a + 3 < args.Length; a = Array.IndexOf(args, "--place-light", a + 1))
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                Doc.Lights.Add(new PointLight { Position = new Vec3(float.Parse(args[a + 1], inv), float.Parse(args[a + 2], inv), float.Parse(args[a + 3], inv)) });
                _dirtyGeometry = true;
            }
            // --fill x y: the Surface tool's fill at that point (Hammer x, y; floor nearest the working elevation).
            int fi = Array.IndexOf(args, "--fill");
            if (fi >= 0 && fi + 2 < args.Length)
            {
                RebuildNow();
                _surfaceMaterial ??= "materials/cbble/tile_floor_8/tile_floor_8.vmat";
                double fx = double.Parse(args[fi + 1], System.Globalization.CultureInfo.InvariantCulture);
                double fy = double.Parse(args[fi + 2], System.Globalization.CultureInfo.InvariantCulture);
                if (!Built.FloorAreas.OrderBy(f => MathF.Abs(f.Z - WorkZ)).Any(f => FillFloor(f.Z, f.Area, fx, fy)))
                    GD.PrintErr($"--fill: no floor at {fx}, {fy}");
            }
            // --tool <name> [--clip-mode]: start with that tool (e.g. surface).
            int ti = Array.IndexOf(args, "--tool");
            if (ti >= 0 && ti + 1 < args.Length && Enum.TryParse<Tool>(args[ti + 1], true, out var startTool))
            {
                SetTool(startTool);
                if (args.Contains("--clip-mode")) SetSurfaceClipMode(true);
            }
            // --clip ax ay bx by: the Surface tool's clip along that line (Hammer x, y at the working elevation).
            int ki = Array.IndexOf(args, "--clip");
            if (ki >= 0 && ki + 4 < args.Length)
            {
                RebuildNow();
                var k = args.Skip(ki + 1).Take(4).Select(a => float.Parse(a, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                Draft.Clear();
                Draft.Add(new Vec3(k[0], k[1], WorkZ));
                FinishClip(new Vec3(k[2], k[3], WorkZ));
                RebuildNow();
            }
            // --paint x y <material>: the Surface tool's paint click at Hammer (x, y), seen from straight above.
            int pi = Array.IndexOf(args, "--paint");
            if (pi >= 0 && pi + 3 < args.Length)
            {
                RebuildNow();
                _surfaceMaterial = args[pi + 3];
                var at = Space.ToGodot(float.Parse(args[pi + 1], System.Globalization.CultureInfo.InvariantCulture), float.Parse(args[pi + 2], System.Globalization.CultureInfo.InvariantCulture), WorkZ);
                PaintAt(Rig.Camera.UnprojectPosition(at));
                RebuildNow();
            }
            // --wall-click x y [z] (repeatable): the Wall tool's click at Hammer (x, y) at height z (default: the working
            // elevation), seen from the current camera; --wall-split-mode first makes those clicks split.
            if (args.Contains("--wall-split-mode")) { SetTool(Tool.Wall); SetWallSplitMode(true); }
            for (int a = Array.IndexOf(args, "--wall-click"); a >= 0 && a + 2 < args.Length; a = Array.IndexOf(args, "--wall-click", a + 1))
            {
                RebuildNow();
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                float wz = a + 3 < args.Length && float.TryParse(args[a + 3], System.Globalization.NumberStyles.Float, inv, out var zz) ? zz : WorkZ;
                if (CurrentTool != Tool.Wall) SetTool(Tool.Wall);
                WallClick(Rig.Camera.UnprojectPosition(Space.ToGodot(float.Parse(args[a + 1], inv), float.Parse(args[a + 2], inv), wz)));
                RebuildNow();
            }
            // --wall-height h / --wall-material <material>: set them on the selected wall section.
            int wh = Array.IndexOf(args, "--wall-height");
            if (wh >= 0 && wh + 1 < args.Length && SelectedWallSection >= 0)
            {
                Doc.WallSections[SelectedWallSection].Height = float.Parse(args[wh + 1], System.Globalization.CultureInfo.InvariantCulture);
                AfterEdit();
            }
            int wm = Array.IndexOf(args, "--wall-material");
            if (wm >= 0 && wm + 1 < args.Length && SelectedWallSection >= 0) { Doc.WallSections[SelectedWallSection].Material = args[wm + 1]; AfterEdit(); }
            // --select-wall N: select wall section N (0-based).
            int sw = Array.IndexOf(args, "--select-wall");
            if (sw >= 0 && sw + 1 < args.Length && int.TryParse(args[sw + 1], out int wallIdx) && wallIdx < Doc.WallSections.Count)
            {
                Selected = new Handle(HandleType.WallSection, wallIdx, 0);
                RefreshSelectionUi();
            }
            // --save <layout.json>: save the layout after the edits above (--fill, --clip, --paint, --wall-click).
            int sv = Array.IndexOf(args, "--save");
            if (sv >= 0 && sv + 1 < args.Length) Doc.Save(args[sv + 1]);
            // --select-region N: select region N (0-based), e.g. to see a surface's inspector.
            int sr = Array.IndexOf(args, "--select-region");
            if (sr >= 0 && sr + 1 < args.Length && int.TryParse(args[sr + 1], out int regionIdx) && regionIdx < Doc.Regions.Count)
            {
                Selected = Handle.WholeRegion(regionIdx);
                RefreshSelectionUi();
            }
            // --use-pattern N: put pattern N on the selection (after --select-region / --select-wall); --new-pattern
            // first adds a starting pattern. --pattern-designer [N]: open the Pattern Designer (on pattern N).
            if (args.Contains("--new-pattern")) Doc.Patterns.Add(WallPattern.Windows($"Pattern {Doc.Patterns.Count + 1}"));
            int up = Array.IndexOf(args, "--use-pattern");
            if (up >= 0 && up + 1 < args.Length && int.TryParse(args[up + 1], out int usePattern) && usePattern < Doc.Patterns.Count)
            {
                SetSelectedPattern(Doc.Patterns[usePattern].Id);
                AfterEdit();
                RebuildNow();
            }
            if ((args.Contains("--new-pattern") || up >= 0) && Array.IndexOf(args, "--save") is int sv2 && sv2 >= 0 && sv2 + 1 < args.Length) Doc.Save(args[sv2 + 1]);
            int pd = Array.IndexOf(args, "--pattern-designer");
            if (pd >= 0)
                Ui.PatternDesigner.Open(pd + 1 < args.Length && int.TryParse(args[pd + 1], out int pdi) && pdi < Doc.Patterns.Count ? Doc.Patterns[pdi].Id : null);
            int sq = Array.IndexOf(args, "--select-prop");
            if (sq >= 0 && sq + 1 < args.Length && int.TryParse(args[sq + 1], out int propIdx) && propIdx < Doc.Props.Count)
            {
                Selected = new Handle(HandleType.Prop, propIdx, 0);
                RefreshSelectionUi();
            }
            // --place-decal x y z nx ny nz w h <material> [rotation] (repeatable): add a decal.
            for (int a = Array.IndexOf(args, "--place-decal"); a >= 0 && a + 9 < args.Length; a = Array.IndexOf(args, "--place-decal", a + 1))
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                float Arg(int k) => float.Parse(args[a + k], inv);
                Doc.Decals.Add(new Decal
                {
                    Position = new Vec3(Arg(1), Arg(2), Arg(3)), Normal = new Vec3(Arg(4), Arg(5), Arg(6)), Width = Arg(7), Height = Arg(8), Material = args[a + 9],
                    Rotation = a + 10 < args.Length && float.TryParse(args[a + 10], System.Globalization.NumberStyles.Float, inv, out var rot) ? rot : 0,
                });
                _dirtyGeometry = true;
            }
            int sd = Array.IndexOf(args, "--select-decal");
            if (sd >= 0 && sd + 1 < args.Length && int.TryParse(args[sd + 1], out int decalIdx) && decalIdx < Doc.Decals.Count)
            {
                Selected = new Handle(HandleType.Decal, decalIdx, 0);
                RefreshSelectionUi();
            }
            int sl = Array.IndexOf(args, "--select-light");
            if (sl >= 0 && sl + 1 < args.Length && int.TryParse(args[sl + 1], out int lightIdx) && lightIdx < Doc.Lights.Count)
            {
                Selected = new Handle(HandleType.Light, lightIdx, 0);
                RefreshSelectionUi();
            }
            int sp = Array.IndexOf(args, "--select-path");
            if (sp >= 0 && sp + 1 < args.Length && int.TryParse(args[sp + 1], out int pathIdx) && pathIdx < Doc.Paths.Count)
            {
                Selected = Handle.WholePath(pathIdx);
                int pk = Array.IndexOf(args, "--profile");
                if (pk >= 0 && pk + 1 < args.Length && int.TryParse(args[pk + 1], out int kind)) Ui.ProfileKind.Select(kind);
                RefreshSelectionUi();
            }
        }
        if (_frames == 4)
        {
            // --decal-material <m>, --mount-wall, then --click-at x y z (repeatable): a left click of the current tool
            // where that Hammer point is on screen (after --cam / --tool), to test placing without a mouse.
            var args = OS.GetCmdlineUserArgs();
            int pm = Array.IndexOf(args, "--prop-model");
            if (pm >= 0 && pm + 1 < args.Length) { _propModel = args[pm + 1]; ModelPreviews.Instance?.Request(_propModel, _ => { }); }
            int dm = Array.IndexOf(args, "--decal-material");
            if (dm >= 0 && dm + 1 < args.Length) SetDecalTemplateMaterial(args[dm + 1]);
            if (args.Contains("--mount-wall")) SetMountOnWall(true);
            _cliClicksPending = args.Contains("--click-at");
        }
        // The clicks wait for models still loading (a prop on a wall needs its real bounds).
        if (_cliClicksPending && _frames > 4 && (ModelPreviews.Instance is not { Busy: true } || _frames > 600))
        {
            _cliClicksPending = false;
            var args = OS.GetCmdlineUserArgs();
            for (int a = Array.IndexOf(args, "--click-at"); a >= 0 && a + 3 < args.Length; a = Array.IndexOf(args, "--click-at", a + 1))
            {
                RebuildNow();
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var at = Rig.Camera.UnprojectPosition(Space.ToGodot(float.Parse(args[a + 1], inv), float.Parse(args[a + 2], inv), float.Parse(args[a + 3], inv)));
                HandleMouseButton(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = at });
                HandleMouseButton(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = at });
                RebuildNow();
            }
            int sv4 = Array.IndexOf(args, "--save");
            if (sv4 >= 0 && sv4 + 1 < args.Length && args.Contains("--click-at")) Doc.Save(args[sv4 + 1]);
        }
        // Screenshots wait (up to ~10 s) for CS2 textures that are still loading.
        if (_frames == 30 && (_cliClicksPending || MaterialPreviews.Instance is { Busy: true } || ModelPreviews.Instance is { Busy: true }) && _shotWait++ < 600) _frames = 29;
        if (_frames == 30)
        {
            var args = OS.GetCmdlineUserArgs();
            int si = Array.IndexOf(args, "--screenshot");
            if (si >= 0 && si + 1 < args.Length)
            {
                if (args.Contains("--free") && Rig.IsTopDown) { Rig.ToggleMode(); _frames = 3; }
                else { GetViewport().GetTexture().GetImage().SavePng(args[si + 1]); GetTree().Quit(); }
            }
        }

        if (Ui.WorkElevation != null && !Mathf.IsEqualApprox((float)Ui.WorkElevation.Value, WorkZ))
            WorkZ = (float)Ui.WorkElevation.Value;
        RebuildNow();
        UpdateHud();
        Overlay?.Draw(this);
    }

    /// <summary>Per-frame bits of the UI that track editor state: view switch, tool chip, cursor readout, undo buttons.</summary>
    void UpdateHud()
    {
        Ui.SetViewMode(Rig.IsTopDown);
        string tool = CurrentTool switch { Tool.SpawnT => "T spawn", Tool.SpawnCT => "CT spawn", Tool.Prop when _propModel != null => $"Prop: {ModelPreviews.ShortName(_propModel)}", var t => t.ToString() };
        string info = $"{tool}  ·  Z {WorkZ:0}u  ·  grid {Doc.GridSize:0}u";
        if (Draft.Count > 0) info += $"  ·  {Draft.Count} point{(Draft.Count == 1 ? "" : "s")}";
        Ui.SetToolInfo(info);
        string cursor = CursorHammer is Vector3 c ? $"x {c.X,6:0}  y {c.Y,6:0}  z {c.Z,5:0}" : "";
        if (_dragging && _dragPushedUndo && _dragAccumZ != 0) cursor += $"  Δz {_dragAccumZ:+0;-0}";
        Ui.SetCursor(cursor);
        Ui.SetUndoAvailable(_undo.Count > 0, _redo.Count > 0);
    }
}
