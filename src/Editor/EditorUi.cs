using System;
using System.Collections.Generic;
using Godot;

namespace Cs2MapProto.Editor;

public enum Tool { Select, Path, Floor, Obstacle, Pit, Ceiling, SpawnT, SpawnCT, Surface, Prop, Light, Decal, Wall }

/// <summary>The build's default materials, as the inspector's Build section lists them.</summary>
public enum BuildMaterial { Floor, Wall, Obstacle, Ceiling }

/// <summary>Thin binding layer over the scene's premade controls. Every control is an [Export] so the
/// layout can be rearranged freely in the Godot editor (the scene binds them by unique name, %Name);
/// EditorRoot only talks to the events and setters here. Look and feel lives in ui/editor_theme.tres.</summary>
public partial class EditorUi : Control
{
    [ExportGroup("Top bar")]
    [Export] public MenuButton FileMenu { get; set; }
    /// <summary>Plugin commands; hidden until a plugin adds one.</summary>
    [Export] public MenuButton ToolsMenu { get; set; }
    [Export] public Button ExportButton { get; set; }
    [Export] public Button UndoButton { get; set; }
    [Export] public Button RedoButton { get; set; }
    [Export] public Button TopViewButton { get; set; }
    [Export] public Button FreeViewButton { get; set; }
    [Export] public Label DocName { get; set; }
    [Export] public Control DirtyChip { get; set; }
    [Export] public FileDialog OpenDialog { get; set; }
    [Export] public FileDialog SaveDialog { get; set; }
    [Export] public FileDialog ExportDialog { get; set; }
    [Export] public MaterialBrowser MaterialBrowser { get; set; }
    [Export] public PropBrowser PropBrowser { get; set; }

    [ExportGroup("Tool rail")]
    [Export] public Button SelectTool { get; set; }
    [Export] public Button PathTool { get; set; }
    [Export] public Button FloorTool { get; set; }
    [Export] public Button ObstacleTool { get; set; }
    [Export] public Button PitTool { get; set; }
    [Export] public Button CeilingTool { get; set; }
    [Export] public Button SurfaceTool { get; set; }
    [Export] public Button PropTool { get; set; }
    [Export] public Button LightTool { get; set; }
    [Export] public Button DecalTool { get; set; }
    [Export] public Button WallTool { get; set; }
    [Export] public Button SpawnTTool { get; set; }
    [Export] public Button SpawnCTTool { get; set; }

    [ExportGroup("Viewport overlay")]
    [Export] public Label ToolInfo { get; set; }
    /// <summary>Surface tool modes, shown under the tool chip while that tool is active.</summary>
    [Export] public Control SurfaceModeBar { get; set; }
    [Export] public Button SurfacePaint { get; set; }
    [Export] public Button SurfaceClip { get; set; }
    /// <summary>Where the Decal (and Prop) tool places things: on the floor or on a wall.</summary>
    [Export] public Control MountModeBar { get; set; }
    [Export] public Button MountFloor { get; set; }
    [Export] public Button MountWall { get; set; }
    [Export] public Button WarningButton { get; set; }
    [Export] public Control WarningsPopover { get; set; }
    [Export] public Button WarningsClose { get; set; }
    [Export] public Label Warnings { get; set; }

    [ExportGroup("Inspector: selection")]
    [Export] public TextureRect SelectionIcon { get; set; }
    [Export] public Label SelectionLabel { get; set; }
    [Export] public Label SelectionSub { get; set; }
    [Export] public FoldableContainer PropsSection { get; set; }
    [Export] public Control KindRow { get; set; }
    [Export] public OptionButton RegionKind { get; set; }
    /// <summary>Area regions only: which bomb site the volume is (none, A, B). Index matches Model.BombSite.</summary>
    [Export] public Control BombSiteRow { get; set; }
    [Export] public OptionButton BombSite { get; set; }
    /// <summary>Surface regions only: the CS2 material, shown with its thumbnail; pressing opens the browser.</summary>
    [Export] public Control MaterialRow { get; set; }
    [Export] public Button MaterialPick { get; set; }
    /// <summary>Texture scale of the material beside it (Hammer units per texel). Each material field has one.</summary>
    [Export] public SpinBox SurfaceScale { get; set; }
    [Export] public Control SurfaceScaleRow { get; set; }
    [Export] public Control ShapeWallScaleRow { get; set; }
    /// <summary>Paths and floor regions: the material of their walls (empty = the map's wall material).</summary>
    [Export] public Control ShapeWallRow { get; set; }
    /// <summary>Wall sections and obstacles: the pattern on their sides, and a button opening the Pattern Designer.</summary>
    [Export] public Control PatternRow { get; set; }
    [Export] public OptionButton PatternPick { get; set; }
    [Export] public Button PatternEdit { get; set; }
    [Export] public PatternDesigner PatternDesigner { get; set; }
    [Export] public Button ShapeWallMaterialPick { get; set; }
    [Export] public SpinBox ShapeWallScale { get; set; }
    /// <summary>Props: the CS2 model (thumbnail and name); pressing opens the prop browser. With nothing
    /// selected it shows the model the Prop tool places.</summary>
    [Export] public Control PropModelRow { get; set; }
    [Export] public Label PropModelLabel { get; set; }
    [Export] public Button PropModelPick { get; set; }
    [Export] public Control ScaleRow { get; set; }
    [Export] public SpinBox PropScale { get; set; }
    [Export] public Control ZRow { get; set; }
    [Export] public Label ZLabel { get; set; }
    [Export] public SpinBox PointZ { get; set; }
    [Export] public Control HeightRow { get; set; }
    [Export] public Label HeightLabel { get; set; }
    [Export] public SpinBox RegionHeight { get; set; }
    [Export] public Control WidthRow { get; set; }
    [Export] public Label WidthLabel { get; set; }
    [Export] public SpinBox PathWidth { get; set; }
    [Export] public Control CornerRow { get; set; }
    [Export] public Button CornerSharp { get; set; }
    [Export] public Button CornerBevel { get; set; }
    [Export] public Button CornerRound { get; set; }
    [Export] public Button CornerSmooth { get; set; }
    [Export] public Control EndpointRow { get; set; }
    [Export] public SpinBox EndpointDepth { get; set; }
    [Export] public Control YawRow { get; set; }
    [Export] public Label YawLabel { get; set; }
    [Export] public SpinBox SpawnYaw { get; set; }
    /// <summary>Point lights: colour, brightness (lumens), range, shadows. With the Light tool and nothing selected,
    /// the settings of the next light placed.</summary>
    [Export] public Control LightRow { get; set; }
    [Export] public ColorPickerButton LightColor { get; set; }
    [Export] public SpinBox LightBrightness { get; set; }
    [Export] public SpinBox LightRange { get; set; }
    [Export] public CheckBox LightShadows { get; set; }

    [ExportGroup("Inspector: sections")]
    /// <summary>Map-wide sections, shown only when nothing is selected and the Select tool is active (Walls holds
    /// both the map's wall settings, MapWallRow and PerimeterWalls, and the selected path's WallsRow).</summary>
    [Export] public FoldableContainer DrawSection { get; set; }
    [Export] public FoldableContainer BuildSection { get; set; }
    [Export] public FoldableContainer ExportSection { get; set; }
    [Export] public Control MapWallRow { get; set; }

    [ExportGroup("Inspector: drawing")]
    [Export] public SpinBox WorkElevation { get; set; }
    [Export] public SpinBox GridSize { get; set; }

    [ExportGroup("Path profile")]
    [Export] public Control ProfilePanel { get; set; }
    [Export] public OptionButton ProfileKind { get; set; }
    [Export] public CheckBox ProfileEnabled { get; set; }
    [Export] public Button ProfileReset { get; set; }
    [Export] public CurveEditor ProfileEditor { get; set; }

    [ExportGroup("Inspector: walls")]
    [Export] public FoldableContainer WallsSection { get; set; }
    [Export] public CheckBox PerimeterWalls { get; set; }
    [Export] public SpinBox WallHeight { get; set; }
    /// <summary>Per-path part of the section, shown while a path is selected.</summary>
    [Export] public Control WallsRow { get; set; }
    [Export] public CheckBox WallLeftOn { get; set; }
    [Export] public SpinBox WallLeftHeight { get; set; }
    [Export] public CheckBox WallRightOn { get; set; }
    [Export] public SpinBox WallRightHeight { get; set; }
    [Export] public Button WallProfile { get; set; }
    /// <summary>Roof over the selected path, and its clearance above the floor.</summary>
    [Export] public CheckBox PathCeilingOn { get; set; }
    [Export] public SpinBox PathCeilingHeight { get; set; }

    [ExportGroup("Inspector: build")]
    [Export] public SpinBox FloorThickness { get; set; }
    /// <summary>Default materials of the build; each opens the material browser, right-click resets it.</summary>
    [Export] public Button FloorMaterialPick { get; set; }
    [Export] public Button WallMaterialPick { get; set; }
    [Export] public Button ObstacleMaterialPick { get; set; }
    [Export] public Button CeilingMaterialPick { get; set; }
    [Export] public SpinBox FloorScale { get; set; }
    [Export] public SpinBox WallScale { get; set; }
    [Export] public SpinBox ObstacleScale { get; set; }
    [Export] public SpinBox CeilingScale { get; set; }

    [ExportGroup("Inspector: lighting")]
    /// <summary>The sun (light_environment) and skybox (env_sky); map-wide, shown with the other map settings.</summary>
    [Export] public FoldableContainer LightingSection { get; set; }
    [Export] public CheckBox SunOn { get; set; }
    [Export] public SpinBox SunPitch { get; set; }
    [Export] public SpinBox SunYaw { get; set; }
    [Export] public ColorPickerButton SunColor { get; set; }
    [Export] public SpinBox SunBrightness { get; set; }
    [Export] public CheckBox SunShadows { get; set; }
    [Export] public ColorPickerButton AmbientColor { get; set; }
    [Export] public SpinBox AmbientIntensity { get; set; }
    [Export] public CheckBox SkyOn { get; set; }
    [Export] public Button SkyMaterialPick { get; set; }
    [Export] public SpinBox SkyBrightness { get; set; }

    [ExportGroup("Inspector: export")]
    [Export] public LineEdit VmapPath { get; set; }
    [Export] public Button BrowseVmap { get; set; }
    [Export] public CheckBox ConvertBinary { get; set; }
    [Export] public CheckBox CompileAfter { get; set; }
    [Export] public CheckBox BakeLighting { get; set; }

    [ExportGroup("Status bar")]
    [Export] public Label Status { get; set; }
    [Export] public Label CursorLabel { get; set; }
    [Export] public Label LastExport { get; set; }

    public event Action<Tool> ToolChosen;
    public event Action NewRequested, SaveRequested, ExportRequested, UndoRequested, RedoRequested;
    public event Action<bool> ViewModeChosen;  // true = top-down
    public event Action<bool> SurfaceModeChosen; // true = clip
    public event Action<bool> MountModeChosen;   // true = wall
    public event Action<string> OpenChosen, SaveChosen;
    public event Action PropertiesEdited;   // any selection property control changed
    public event Action SettingsEdited;     // build/export/grid controls changed
    public event Action WallProfileRequested, MaterialPickRequested, PropModelPickRequested;
    /// <summary>The Material field was right-clicked: back to the map's material (obstacles).</summary>
    public event Action MaterialResetRequested;
    /// <summary>A build material field was clicked (pick) or right-clicked (reset).</summary>
    public event Action<BuildMaterial> BuildMaterialPickRequested, BuildMaterialResetRequested;
    public event Action ProfileKindChanged, ProfileResetRequested, ProfileEditStarted, ProfileChanged;
    public event Action<bool> ProfileEnabledToggled;
    /// <summary>The selected shape's wall material field was clicked (pick) or right-clicked (back to the map's).</summary>
    public event Action ShapeWallMaterialPickRequested, ShapeWallMaterialResetRequested;
    /// <summary>The Pattern field: a pattern picked (its index in the document), None (-1) or New pattern (-2); and
    /// the Design button.</summary>
    public event Action<int> PatternChosen;
    public event Action PatternDesignRequested;
    /// <summary>The skybox field was clicked (pick) or right-clicked (reset).</summary>
    public event Action SkyPickRequested, SkyResetRequested;
    /// <summary>A colour picker of the selection opened / closed: one undo step covers the whole pick.</summary>
    public event Action ColorPickOpened, ColorPickClosed;

    enum FileItem { New, Open, Save, SaveAs }

    bool _silent;
    bool _exportAfterPick;
    readonly ButtonGroup _toolGroup = new(), _viewGroup = new(), _cornerGroup = new(), _surfaceModeGroup = new(), _mountModeGroup = new();
    Button[] _corners;

    public override void _Ready()
    {
        void BindTool(Button b, Tool t)
        {
            if (b == null) return;
            b.ToggleMode = true;
            b.ButtonGroup = _toolGroup;
            b.Pressed += () => ToolChosen?.Invoke(t);
        }
        BindTool(SelectTool, Tool.Select);
        BindTool(PathTool, Tool.Path);
        BindTool(FloorTool, Tool.Floor);
        BindTool(ObstacleTool, Tool.Obstacle);
        BindTool(PitTool, Tool.Pit);
        BindTool(CeilingTool, Tool.Ceiling);
        BindTool(SurfaceTool, Tool.Surface);
        BindTool(PropTool, Tool.Prop);
        BindTool(LightTool, Tool.Light);
        BindTool(DecalTool, Tool.Decal);
        BindTool(WallTool, Tool.Wall);
        BindTool(SpawnTTool, Tool.SpawnT);
        BindTool(SpawnCTTool, Tool.SpawnCT);

        // File menu
        var menu = FileMenu.GetPopup();
        if (menu.ItemCount == 0)
        {
            menu.AddItem("New map", (int)FileItem.New);
            menu.AddItem("Open layout...", (int)FileItem.Open);
            menu.AddSeparator();
            menu.AddItem("Save  (Ctrl+S)", (int)FileItem.Save);
            menu.AddItem("Save as...", (int)FileItem.SaveAs);
        }
        menu.IdPressed += id =>
        {
            switch ((FileItem)id)
            {
                case FileItem.New: NewRequested?.Invoke(); break;
                case FileItem.Open: OpenDialog.PopupCentered(new Vector2I(900, 600)); break;
                case FileItem.Save: SaveRequested?.Invoke(); break;
                case FileItem.SaveAs: SaveDialog.PopupCentered(new Vector2I(900, 600)); break;
            }
        };

        if (ToolsMenu != null)
        {
            ToolsMenu.Visible = false;
            ToolsMenu.GetPopup().IdPressed += id => { if (id >= 0 && id < _toolsActions.Count) _toolsActions[(int)id](); };
        }

        ExportButton.Pressed += () => ExportRequested?.Invoke();
        UndoButton.Pressed += () => UndoRequested?.Invoke();
        RedoButton.Pressed += () => RedoRequested?.Invoke();
        foreach (var (b, top) in new[] { (TopViewButton, true), (FreeViewButton, false) })
        {
            b.ToggleMode = true;
            b.ButtonGroup = _viewGroup;
            b.Pressed += () => ViewModeChosen?.Invoke(top);
        }
        PressOnly(TopViewButton);
        foreach (var (b, clip) in new[] { (SurfacePaint, false), (SurfaceClip, true) })
        {
            b.ToggleMode = true;
            b.ButtonGroup = _surfaceModeGroup;
            b.Pressed += () => SurfaceModeChosen?.Invoke(clip);
        }
        PressOnly(SurfacePaint);
        foreach (var (b, wall) in new[] { (MountFloor, false), (MountWall, true) })
        {
            b.ToggleMode = true;
            b.ButtonGroup = _mountModeGroup;
            b.Pressed += () => MountModeChosen?.Invoke(wall);
        }
        PressOnly(MountFloor);

        BrowseVmap.Pressed += () => PromptExportPath(exportAfter: false);
        OpenDialog.FileSelected += p => OpenChosen?.Invoke(p);
        SaveDialog.FileSelected += p => SaveChosen?.Invoke(p);
        ExportDialog.FileSelected += p =>
        {
            if (!p.EndsWith(".vmap", StringComparison.OrdinalIgnoreCase)) p += ".vmap";
            VmapPath.Text = p;
            SettingsEdited?.Invoke();
            // Picking a file from the Export button exports straight away (no second click needed).
            if (_exportAfterPick) { _exportAfterPick = false; ExportRequested?.Invoke(); }
        };
        ExportDialog.Canceled += () => _exportAfterPick = false;

        // Warnings popover
        WarningButton.ToggleMode = true;
        WarningButton.Toggled += on => WarningsPopover.Visible = on;
        WarningsClose.Pressed += () => WarningButton.ButtonPressed = false;
        WarningsPopover.Visible = false;

        if (RegionKind != null && RegionKind.ItemCount == 0)
        {
            RegionKind.AddItem("Floor", 0);
            RegionKind.AddItem("Obstacle", 1);
            RegionKind.AddItem("Pit", 2);
            RegionKind.AddItem("Ceiling", 3);
            RegionKind.AddItem("Area (builds nothing)", 4);
            RegionKind.AddItem("Surface (paints floors)", 5);
        }
        if (BombSite != null && BombSite.ItemCount == 0)
        {
            BombSite.AddItem("None", 0);
            BombSite.AddItem("A", 1);
            BombSite.AddItem("B", 2);
        }

        foreach (var s in new[] { PathWidth, EndpointDepth, PointZ, RegionHeight, SpawnYaw, PropScale, WallLeftHeight, WallRightHeight, PathCeilingHeight, LightBrightness, LightRange, SurfaceScale, ShapeWallScale })
            s.ValueChanged += _ => { if (!_silent) PropertiesEdited?.Invoke(); };
        WallLeftOn.Toggled += _ => { if (!_silent) PropertiesEdited?.Invoke(); };
        WallRightOn.Toggled += _ => { if (!_silent) PropertiesEdited?.Invoke(); };
        PathCeilingOn.Toggled += _ => { if (!_silent) PropertiesEdited?.Invoke(); };
        LightShadows.Toggled += _ => { if (!_silent) PropertiesEdited?.Invoke(); };
        LightColor.ColorChanged += _ => { if (!_silent) PropertiesEdited?.Invoke(); };
        LightColor.Pressed += () => ColorPickOpened?.Invoke();
        LightColor.PopupClosed += () => ColorPickClosed?.Invoke();
        WallProfile.Pressed += () => WallProfileRequested?.Invoke();
        BindPick(MaterialPick, () => MaterialPickRequested?.Invoke(), () => MaterialResetRequested?.Invoke());
        PropModelPick.Pressed += () => PropModelPickRequested?.Invoke();
        foreach (var (b, which) in BuildMaterialButtons())
        {
            b.Pressed += () => BuildMaterialPickRequested?.Invoke(which);
            b.GuiInput += e =>
            {
                if (e is InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: true })
                {
                    BuildMaterialResetRequested?.Invoke(which);
                    b.AcceptEvent();
                }
            };
        }
        RegionKind.ItemSelected += _ => { if (!_silent) PropertiesEdited?.Invoke(); };
        BombSite.ItemSelected += _ => { if (!_silent) PropertiesEdited?.Invoke(); };

        // Corner segmented control. Index matches Model.CornerStyle, plus Smooth (a Bezier point) last.
        _corners = new[] { CornerSharp, CornerBevel, CornerRound, CornerSmooth };
        foreach (var b in _corners)
        {
            b.ToggleMode = true;
            b.ButtonGroup = _cornerGroup;
            b.Pressed += () => { if (!_silent) PropertiesEdited?.Invoke(); };
        }

        if (ProfileKind != null && ProfileKind.ItemCount == 0)
        {
            ProfileKind.AddItem("Width", 0);
            ProfileKind.AddItem("Elevation", 1);
            ProfileKind.AddItem("Wall height", 2);
        }
        ProfileKind.ItemSelected += _ => { if (!_silent) ProfileKindChanged?.Invoke(); };
        ProfileEnabled.Toggled += on => { if (!_silent) ProfileEnabledToggled?.Invoke(on); };
        ProfileReset.Pressed += () => ProfileResetRequested?.Invoke();
        ProfileEditor.EditStarted += () => ProfileEditStarted?.Invoke();
        ProfileEditor.Changed += () => ProfileChanged?.Invoke();

        foreach (var s in new[] { WallHeight, FloorThickness, GridSize, SunPitch, SunYaw, SunBrightness, AmbientIntensity, SkyBrightness, FloorScale, WallScale, ObstacleScale, CeilingScale })
            s.ValueChanged += _ => { if (!_silent) SettingsEdited?.Invoke(); };
        foreach (var c in new[] { SunOn, SunShadows, SkyOn, BakeLighting })
            c.Toggled += _ => { if (!_silent) SettingsEdited?.Invoke(); };
        foreach (var c in new[] { SunColor, AmbientColor })
            c.ColorChanged += _ => { if (!_silent) SettingsEdited?.Invoke(); };
        BindPick(SkyMaterialPick, () => SkyPickRequested?.Invoke(), () => SkyResetRequested?.Invoke());
        // Item ids: None 0, pattern i is i + 1, New pattern NewPatternId (an id of -1 would mean "the index" to Godot).
        PatternPick.ItemSelected += i =>
        {
            if (_silent) return;
            int id = PatternPick.GetItemId((int)i);
            PatternChosen?.Invoke(id == NewPatternId ? -2 : id - 1);
        };
        PatternEdit.Pressed += () => PatternDesignRequested?.Invoke();
        BindPick(ShapeWallMaterialPick, () => ShapeWallMaterialPickRequested?.Invoke(), () => ShapeWallMaterialResetRequested?.Invoke());
        PerimeterWalls.Toggled += _ => { if (!_silent) SettingsEdited?.Invoke(); };
        ConvertBinary.Toggled += _ => { if (!_silent) SettingsEdited?.Invoke(); };
        CompileAfter.Toggled += _ => { if (!_silent) SettingsEdited?.Invoke(); };
        VmapPath.TextSubmitted += _ => SettingsEdited?.Invoke();
        VmapPath.FocusExited += () => SettingsEdited?.Invoke();

        LastExport.Text = "";
    }

    /// <summary>A material field: click picks, right-click resets.</summary>
    static void BindPick(Button b, Action pick, Action reset)
    {
        b.Pressed += pick;
        b.GuiInput += e =>
        {
            if (e is InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: true })
            {
                reset();
                b.AcceptEvent();
            }
        };
    }

    readonly List<Action> _toolsActions = new();

    /// <summary>Adds a plugin command to the Tools menu (and shows the menu).</summary>
    public void AddToolsItem(string label, Action onPressed)
    {
        if (ToolsMenu == null) return;
        ToolsMenu.GetPopup().AddItem(label, _toolsActions.Count);
        _toolsActions.Add(onPressed);
        ToolsMenu.Visible = true;
    }

    /// <summary>Opens the .vmap save dialog, starting in the current target's folder or, if none is set, in
    /// CS2's content\csgo_addons folder. With exportAfter, choosing a file also runs the export.</summary>
    public void PromptExportPath(bool exportAfter)
    {
        _exportAfterPick = exportAfter;
        var current = VmapPath.Text.Trim();
        string dir = !string.IsNullOrEmpty(current) ? System.IO.Path.GetDirectoryName(current) : Export.Cs2Tools.FindAddonsContentDir();
        if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir)) ExportDialog.CurrentDir = dir;
        ExportDialog.CurrentFile = !string.IsNullOrEmpty(current) ? System.IO.Path.GetFileName(current) : "proto.vmap";
        ExportDialog.PopupCentered(new Vector2I(900, 600));
    }

    /// <summary>Run UI updates without echoing them back as user edits.</summary>
    public void Silently(Action a)
    {
        _silent = true;
        try { a(); } finally { _silent = false; }
    }

    Button ToolButton(Tool t) => t switch
    {
        Tool.Select => SelectTool, Tool.Path => PathTool, Tool.Floor => FloorTool, Tool.Obstacle => ObstacleTool,
        Tool.Pit => PitTool, Tool.Ceiling => CeilingTool, Tool.Surface => SurfaceTool, Tool.Prop => PropTool, Tool.Light => LightTool, Tool.Decal => DecalTool, Tool.Wall => WallTool, Tool.SpawnT => SpawnTTool, _ => SpawnCTTool,
    };

    /// <summary>SetPressedNoSignal doesn't release the rest of a ButtonGroup, so release them here.</summary>
    static void PressOnly(Button b)
    {
        if (b == null || b.ButtonPressed) return;
        if (b.ButtonGroup != null)
            foreach (var other in b.ButtonGroup.GetButtons()) if (other != b) other.SetPressedNoSignal(false);
        b.SetPressedNoSignal(true);
    }

    public void SetTool(Tool t) => PressOnly(ToolButton(t));

    public void SetViewMode(bool topDown) => PressOnly(topDown ? TopViewButton : FreeViewButton);

    /// <summary>Shows the Paint / Clip bar (Surface tool) with the given mode pressed; for the Wall tool (walls) the
    /// same bar reads Pick / Split.</summary>
    public void SetSurfaceMode(bool visible, bool clip, bool walls = false)
    {
        SurfaceModeBar.Visible = visible;
        SurfacePaint.Text = walls ? "Pick" : "Paint";
        SurfaceClip.Text = walls ? "Split" : "Clip";
        SurfacePaint.TooltipText = walls
            ? "Pick (X): click a wall to select its stretch (one side of a path between two points, or one edge of a floor) and give it its own height or material."
            : "Paint (X): click a floor to give it the current material.";
        SurfaceClip.TooltipText = walls
            ? "Split (X): click a wall where it should be cut in two, so each part can have its own height and material."
            : "Clip (X): drag a line across a floor to split it into two parts you can paint separately.";
        PressOnly(clip ? SurfaceClip : SurfacePaint);
    }

    /// <summary>Shows the Floor / Wall bar (Decal and Prop tools) with the given mode pressed.</summary>
    public void SetMountMode(bool visible, bool wall)
    {
        MountModeBar.Visible = visible;
        PressOnly(wall ? MountWall : MountFloor);
    }

    public void SetStatus(string text) { if (Status != null) Status.Text = text; }

    static void SetText(Label l, string text) { if (l != null && l.Text != text) l.Text = text; }

    public void SetToolInfo(string text) => SetText(ToolInfo, text);
    public void SetCursor(string text) => SetText(CursorLabel, text);

    public void SetDocInfo(string name, bool dirty)
    {
        SetText(DocName, name);
        if (DirtyChip != null) DirtyChip.Visible = dirty;
    }

    public void SetUndoAvailable(bool undo, bool redo)
    {
        UndoButton.Disabled = !undo;
        RedoButton.Disabled = !redo;
    }

    public void SetLastExport(bool ok, string text)
    {
        LastExport.Text = text;
        LastExport.ThemeTypeVariation = ok ? "SuccessLabel" : "ErrorLabel";
    }

    /// <summary>Warning chip over the viewport: hidden when the build is clean.</summary>
    public void SetWarnings(IReadOnlyCollection<string> warnings, string error = null)
    {
        int n = error != null ? 1 : warnings.Count;
        WarningButton.Visible = n > 0;
        if (n == 0) WarningButton.ButtonPressed = false;
        WarningButton.Text = error != null ? "Build error" : n == 1 ? "1 warning" : $"{n} warnings";
        Warnings.Text = error != null ? error : string.Join("\n", System.Linq.Enumerable.Select(warnings, w => "•  " + w));
    }

    /// <summary>Header card of the inspector. kind picks the icon and colour of that tool's rail button.</summary>
    public void SetSelectionHeader(Tool? kind, string title, string subtitle)
    {
        SetText(SelectionLabel, title);
        SetText(SelectionSub, subtitle);
        SelectionSub.Visible = !string.IsNullOrEmpty(subtitle);
        var b = kind is Tool t ? ToolButton(t) : null;
        SelectionIcon.Visible = b != null;
        if (b != null)
        {
            SelectionIcon.Texture = b.Icon;
            SelectionIcon.Modulate = b.GetThemeColor("icon_normal_color");
        }
    }

    /// <summary>Per-path wall controls: a side's height only edits while that side has a wall, and nothing
    /// edits while walls are off for the whole map.</summary>
    public void SetPathWallsEnabled(bool walls)
    {
        WallLeftOn.Disabled = WallRightOn.Disabled = WallProfile.Disabled = !walls;
        WallLeftHeight.Editable = walls && WallLeftOn.ButtonPressed;
        WallRightHeight.Editable = walls && WallRightOn.ButtonPressed;
        PathCeilingHeight.Editable = PathCeilingOn.ButtonPressed;
        WallHeight.Editable = walls;
    }

    (Button, BuildMaterial)[] BuildMaterialButtons() => new[]
    {
        (FloorMaterialPick, BuildMaterial.Floor), (WallMaterialPick, BuildMaterial.Wall),
        (ObstacleMaterialPick, BuildMaterial.Obstacle), (CeilingMaterialPick, BuildMaterial.Ceiling),
    };

    /// <summary>Surface material row: the material's name and thumbnail (once loaded), or a prompt to choose one.</summary>
    public void SetMaterial(string material)
    {
        ShowMaterial(MaterialPick, material);
        MaterialPick.Modulate = SurfaceScaleRow.Modulate = Colors.White;
        SurfaceScale.Editable = true;
        MaterialPick.TooltipText = string.IsNullOrEmpty(material) ? "Choose a CS2 material for this surface." : material + "\nClick to choose another.";
    }

    /// <summary>The Material field of a shape that can follow a map default (obstacles): its own material, or the
    /// default shown faded (and its scale locked: that one is set in the Build section).</summary>
    public void SetOwnMaterial(string own, string mapDefault, string defaultName = "the map's material")
    {
        ShowMaterial(MaterialPick, own ?? mapDefault);
        MaterialPick.Modulate = SurfaceScaleRow.Modulate = own == null ? new Color(1, 1, 1, 0.55f) : Colors.White;
        SurfaceScale.Editable = own != null;
        MaterialPick.TooltipText = own == null
            ? $"Map default ({mapDefault})\nClick to give this one its own CS2 material."
            : $"{own}\nClick to choose another, right-click to go back to {defaultName}.";
    }

    string _propShown;

    /// <summary>Prop model field: the model's name and rendered thumbnail, or a prompt to choose one.</summary>
    public void SetPropModel(string model)
    {
        PropModelPick.TooltipText = string.IsNullOrEmpty(model) ? "Choose a CS2 model." : model + "\nClick to choose another.";
        if (_propShown == model) return;
        _propShown = model;
        PropModelPick.Text = string.IsNullOrEmpty(model) ? "Choose model..." : ModelPreviews.ShortName(model);
        PropModelPick.Icon = null;
        if (string.IsNullOrEmpty(model)) return;
        ModelPreviews.Instance?.RequestThumbnail(model, t =>
        {
            if (_propShown != model || t == null) return;
            var img = t.GetImage();
            img.Resize(32, 32, Image.Interpolation.Bilinear);
            PropModelPick.Icon = ImageTexture.CreateFromImage(img);
        });
    }

    /// <summary>The selected shape's wall material; null shows the map's, greyed, as what applies.</summary>
    public void SetShapeWallMaterial(string own, string mapDefault)
    {
        ShowMaterial(ShapeWallMaterialPick, own ?? mapDefault);
        ShapeWallMaterialPick.Modulate = own == null ? new Color(1, 1, 1, 0.55f) : Colors.White;
        // The scale belongs to the shape's own material; the map's has its own in the Build section.
        ShapeWallScale.Editable = own != null;
        ShapeWallScaleRow.Modulate = ShapeWallMaterialPick.Modulate;
        ShapeWallMaterialPick.TooltipText = own == null
            ? $"Map default ({mapDefault})\nClick to give this shape's walls their own CS2 material."
            : $"{own}\nClick to choose another, right-click to go back to the map's wall material.";
    }

    /// <summary>The Pattern field: None, the map's patterns (selected: index, or -1 for None), then New pattern.</summary>
    public void SetPatterns(IReadOnlyList<string> names, int selected)
    {
        PatternPick.Clear();
        PatternPick.AddItem("None", 0);
        for (int i = 0; i < names.Count; i++) PatternPick.AddItem(names[i], i + 1);
        PatternPick.AddSeparator();
        PatternPick.AddItem("New pattern...", NewPatternId);
        PatternPick.Select(PatternPick.GetItemIndex(selected + 1));
    }

    const int NewPatternId = 100000;

    /// <summary>The skybox field of the Lighting section.</summary>
    public void SetSkyMaterial(string material)
    {
        ShowMaterial(SkyMaterialPick, material);
        SkyMaterialPick.TooltipText = $"{material}\nClick to choose a CS2 skybox, right-click to reset to the default.";
    }

    /// <summary>Hammer's "r g b" (0-255) as a colour; white if unreadable.</summary>
    public static Color FromHammerColor(string c)
    {
        var p = Geometry.MapBuilder.Color255(c).Split(' ');
        return Color.Color8((byte)int.Parse(p[0]), (byte)int.Parse(p[1]), (byte)int.Parse(p[2]));
    }

    public static string ToHammerColor(Color c) => $"{c.R8} {c.G8} {c.B8}";

    /// <summary>A build material field (floor, wall, obstacle, ceiling).</summary>
    public void SetBuildMaterial(BuildMaterial which, string material)
    {
        var b = Array.Find(BuildMaterialButtons(), x => x.Item2 == which).Item1;
        ShowMaterial(b, material);
        b.TooltipText = $"{material}\nClick to choose a CS2 material, right-click to reset to the default.";
    }

    readonly Dictionary<Button, string> _materialShown = new();

    /// <summary>A material field: the material's short name, and its thumbnail once loaded (none for materials
    /// outside CS2's paks, such as the dev defaults).</summary>
    void ShowMaterial(Button b, string material)
    {
        if (_materialShown.TryGetValue(b, out var shown) && shown == material) return;
        _materialShown[b] = material;
        b.Text = string.IsNullOrEmpty(material) ? "Choose material..." : MaterialPreviews.ShortName(material);
        b.Icon = null;
        if (string.IsNullOrEmpty(material)) return;
        MaterialPreviews.Instance?.Request(material, MaterialPreviews.ThumbSize, r =>
        {
            if (_materialShown.GetValueOrDefault(b) != material || r.Texture == null) return;
            var img = r.Texture.GetImage();
            img.Resize(32, 32, Image.Interpolation.Bilinear);
            b.Icon = ImageTexture.CreateFromImage(img);
        });
    }

    /// <summary>Selected corner option (0 Sharp, 1 Bevel, 2 Round, 3 Smooth), or -1 when none / mixed.</summary>
    public int CornerSelected => Array.FindIndex(_corners, b => b.ButtonPressed);

    public void SetCorner(int id)
    {
        for (int i = 0; i < _corners.Length; i++) _corners[i].SetPressedNoSignal(i == id);
    }
}
