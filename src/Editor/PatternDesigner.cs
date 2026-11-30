using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Cs2MapProto.Geometry;
using Cs2MapProto.Model;

namespace Cs2MapProto.Editor;

/// <summary>The Pattern Designer: makes and edits the map's wall texturing patterns. A pattern is a base material
/// with layers over it, each repeating its own material as a grid of panels or as horizontal / vertical stripes;
/// the preview shows it on a stretch of wall as the builder lays it out. It edits the document through the editor
/// (every change is one undo step and rebuilds the map), and stays open beside the viewport so walls and obstacles
/// can be picked while it's up. Controls are premade in PatternDesigner.tscn and bound here.</summary>
public partial class PatternDesigner : Window
{
    [ExportGroup("Patterns")]
    [Export] public ItemList PatternList { get; set; }
    [Export] public Button NewButton { get; set; }
    [Export] public Button DuplicateButton { get; set; }
    [Export] public Button DeleteButton { get; set; }
    [Export] public LineEdit NameEdit { get; set; }

    [ExportGroup("Preview")]
    [Export] public PatternPreview Preview { get; set; }
    [Export] public Label Info { get; set; }

    [ExportGroup("Base")]
    [Export] public Button BaseMaterialPick { get; set; }
    [Export] public SpinBox BaseScale { get; set; }

    [ExportGroup("Layers")]
    [Export] public ItemList LayerList { get; set; }
    [Export] public Button AddLayerButton { get; set; }
    [Export] public Button RemoveLayerButton { get; set; }
    [Export] public Button LayerUpButton { get; set; }
    [Export] public Button LayerDownButton { get; set; }
    [Export] public Control LayerProps { get; set; }
    [Export] public OptionButton LayerKind { get; set; }
    [Export] public Button LayerMaterialPick { get; set; }
    [Export] public SpinBox LayerScale { get; set; }
    [Export] public SpinBox LayerDepth { get; set; }
    [Export] public Control SpacingXRow { get; set; }
    [Export] public SpinBox SpacingX { get; set; }
    [Export] public Control SpacingYRow { get; set; }
    [Export] public SpinBox SpacingY { get; set; }
    [Export] public Control WidthRow { get; set; }
    [Export] public SpinBox LayerWidth { get; set; }
    [Export] public Control HeightRow { get; set; }
    [Export] public SpinBox LayerHeight { get; set; }
    [Export] public Control OffsetXRow { get; set; }
    [Export] public SpinBox OffsetX { get; set; }
    [Export] public Control OffsetYRow { get; set; }
    [Export] public SpinBox OffsetY { get; set; }
    [Export] public SpinBox FromHeight { get; set; }
    [Export] public SpinBox ToHeight { get; set; }

    [ExportGroup("Bottom")]
    [Export] public Button UseButton { get; set; }
    [Export] public Button CloseButton { get; set; }

    /// <summary>Set by the editor: the current document (undo replaces it, so always read it through this), a hook
    /// before each change (an undo step) and after it (rebuild), the material browser, and what "Use on selection"
    /// does (null when the selection can't take a pattern).</summary>
    public Func<MapDocument> Document;
    public Action BeforeEdit, AfterEdit;
    public MaterialBrowser Browser;
    public Func<Action<Guid>> UseOnSelection;

    Guid? _pattern;
    int _layer = -1;
    bool _silent;

    MapDocument Doc => Document?.Invoke();
    WallPattern Current => Doc?.PatternById(_pattern);
    PatternLayer CurrentLayer => Current is { } p && _layer >= 0 && _layer < p.Layers.Count ? p.Layers[_layer] : null;

    public override void _Ready()
    {
        CloseRequested += Hide;
        CloseButton.Pressed += Hide;
        if (LayerKind.ItemCount == 0)
        {
            LayerKind.AddItem("Grid of panels", (int)PatternLayerKind.Grid);
            LayerKind.AddItem("Horizontal bands", (int)PatternLayerKind.HorizontalBands);
            LayerKind.AddItem("Vertical bands", (int)PatternLayerKind.VerticalBands);
        }

        PatternList.ItemSelected += i => { _pattern = Doc.Patterns[(int)i].Id; _layer = Current.Layers.Count > 0 ? 0 : -1; Refresh(); };
        NewButton.Pressed += () => Edit(d =>
        {
            var p = WallPattern.Windows(UniqueName(d, "Pattern"));
            d.Patterns.Add(p);
            _pattern = p.Id; _layer = 0;
        });
        DuplicateButton.Pressed += () => { if (Current is { } cur) Edit(d => { var p = cur.Clone(UniqueName(d, cur.Name)); d.Patterns.Add(p); _pattern = p.Id; }); };
        DeleteButton.Pressed += () =>
        {
            if (Current is not { } cur) return;
            Edit(d =>
            {
                int i = d.Patterns.FindIndex(p => p.Id == cur.Id);
                d.Patterns.RemoveAt(i);
                // Nothing keeps using a deleted pattern.
                foreach (var w in d.WallSections) if (w.Pattern == cur.Id) w.Pattern = null;
                foreach (var r in d.Regions) if (r.Pattern == cur.Id) r.Pattern = null;
                _pattern = d.Patterns.Count > 0 ? d.Patterns[Math.Min(i, d.Patterns.Count - 1)].Id : null;
                _layer = Current?.Layers.Count > 0 ? 0 : -1;
            });
        };
        NameEdit.TextSubmitted += _ => ApplyName();
        NameEdit.FocusExited += ApplyName;

        BaseMaterialPick.Pressed += () =>
        {
            if (Current is not { } cur) return;
            var id = cur.Id;
            Browser.Open(cur.BaseMaterial, m => { if (_pattern == id) EditPattern(p => p.BaseMaterial = m); });
        };
        BaseScale.ValueChanged += v => { if (!_silent) EditPattern(p => p.BaseTextureScale = Scale((float)v)); };

        LayerList.ItemSelected += i => { _layer = (int)i; Refresh(); };
        AddLayerButton.Pressed += () => EditPattern(p =>
        {
            // A new layer starts as a copy of the one selected (so a second row of panels is one click away), else
            // as a grid of panels in the base material.
            var l = CurrentLayer?.Clone() ?? new PatternLayer { Material = p.BaseMaterial };
            p.Layers.Insert(_layer + 1, l);
            _layer++;
        });
        RemoveLayerButton.Pressed += () => { if (CurrentLayer != null) EditPattern(p => { p.Layers.RemoveAt(_layer); _layer = Math.Min(_layer, p.Layers.Count - 1); }); };
        LayerUpButton.Pressed += () => MoveLayer(-1);
        LayerDownButton.Pressed += () => MoveLayer(+1);

        LayerKind.ItemSelected += i => EditLayer(l => l.Kind = (PatternLayerKind)LayerKind.GetItemId((int)i));
        LayerMaterialPick.Pressed += () =>
        {
            if (CurrentLayer is not { } cur) return;
            var (id, layer) = (_pattern, _layer);
            Browser.Open(cur.Material ?? Current.BaseMaterial, m => { if (_pattern == id && _layer == layer) EditLayer(l => l.Material = m); });
        };
        void Bind(SpinBox s, Action<PatternLayer, float> set) => s.ValueChanged += v => { if (!_silent) EditLayer(l => set(l, (float)v)); };
        Bind(LayerScale, (l, v) => l.TextureScale = Scale(v));
        Bind(LayerDepth, (l, v) => l.Depth = MathF.Max(0, v));
        Bind(SpacingX, (l, v) => l.SpacingX = MathF.Max(1, v));
        Bind(SpacingY, (l, v) => l.SpacingY = MathF.Max(1, v));
        Bind(LayerWidth, (l, v) => l.Width = MathF.Max(0, v));
        Bind(LayerHeight, (l, v) => l.Height = MathF.Max(0, v));
        Bind(OffsetX, (l, v) => l.OffsetX = v);
        Bind(OffsetY, (l, v) => l.OffsetY = v);
        // 0 = no limit (from the bottom / to the top).
        Bind(FromHeight, (l, v) => l.From = v > 0.01f ? v : null);
        Bind(ToHeight, (l, v) => l.To = v > 0.01f ? v : null);

        UseButton.Pressed += () => { if (_pattern is Guid id && UseOnSelection?.Invoke() is { } use) use(id); Refresh(); };
        VisibilityChanged += () => { if (Visible) Refresh(); };
    }

    static float? Scale(float v) => MathF.Abs(v - Mat.DefaultScale) < 1e-4f ? null : v;

    static string UniqueName(MapDocument d, string name)
    {
        string baseName = name.TrimEnd(' ', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9').TrimEnd();
        if (baseName.Length == 0) baseName = "Pattern";
        for (int i = 1; ; i++)
        {
            string n = $"{baseName} {i}";
            if (!d.Patterns.Any(p => p.Name == n)) return n;
        }
    }

    /// <summary>Opens the designer on a pattern (null: the first one, if any).</summary>
    public void Open(Guid? pattern)
    {
        _pattern = pattern ?? Doc?.Patterns.FirstOrDefault()?.Id;
        _layer = Current?.Layers.Count > 0 ? 0 : -1;
        if (!Visible) PopupCentered(new Vector2I(1180, 700));
        else GrabFocus();
        Refresh();
    }

    void ApplyName()
    {
        if (_silent || Current is not { } cur) return;
        string name = NameEdit.Text.Trim();
        if (name.Length == 0 || name == cur.Name) return;
        EditPattern(p => p.Name = name);
    }

    void MoveLayer(int dir)
    {
        if (CurrentLayer == null) return;
        int to = _layer + dir;
        if (to < 0 || to >= Current.Layers.Count) return;
        EditPattern(p => { (p.Layers[_layer], p.Layers[to]) = (p.Layers[to], p.Layers[_layer]); _layer = to; });
    }

    void Edit(Action<MapDocument> change)
    {
        if (Doc == null) return;
        BeforeEdit?.Invoke();
        change(Doc); // the document after the undo step (BeforeEdit doesn't replace it)
        AfterEdit?.Invoke();
        Refresh();
    }

    void EditPattern(Action<WallPattern> change) { if (Current != null) Edit(_ => change(Current)); }
    void EditLayer(Action<PatternLayer> change) { if (CurrentLayer != null) Edit(_ => change(CurrentLayer)); }

    /// <summary>Shows the document's patterns and the selected one's settings (also after undo / redo).</summary>
    public void Refresh()
    {
        if (!IsInsideTree() || Doc == null) return;
        _silent = true;
        try
        {
            var d = Doc;
            if (Current == null) { _pattern = d.Patterns.FirstOrDefault()?.Id; _layer = Current?.Layers.Count > 0 ? 0 : -1; }
            var cur = Current;
            if (cur != null) _layer = Math.Clamp(_layer, -1, cur.Layers.Count - 1);

            PatternList.Clear();
            foreach (var p in d.Patterns) PatternList.AddItem($"{p.Name}   ({Uses(d, p.Id)})");
            if (cur != null) PatternList.Select(d.Patterns.IndexOf(cur));

            bool has = cur != null;
            DuplicateButton.Disabled = DeleteButton.Disabled = !has;
            NameEdit.Editable = has;
            BaseMaterialPick.Disabled = !has; BaseScale.Editable = has; AddLayerButton.Disabled = !has;
            NameEdit.Text = cur?.Name ?? "";
            ShowMaterial(BaseMaterialPick, cur?.BaseMaterial);
            BaseScale.Value = Mat.Valid(cur?.BaseTextureScale);

            LayerList.Clear();
            if (cur != null)
                for (int i = 0; i < cur.Layers.Count; i++)
                {
                    var l = cur.Layers[i];
                    LayerList.AddItem($"{i + 1}. {KindName(l.Kind)}: {MaterialPreviews.ShortName(l.Material ?? cur.BaseMaterial)}" + (l.Depth >= PatternFaces.MinDepth ? $", {l.Depth:0.#}u deep" : ""));
                }
            if (_layer >= 0) LayerList.Select(_layer);
            RemoveLayerButton.Disabled = CurrentLayer == null;
            LayerUpButton.Disabled = CurrentLayer == null || _layer == 0;
            LayerDownButton.Disabled = CurrentLayer == null || _layer == cur.Layers.Count - 1;

            var layer = CurrentLayer;
            LayerProps.Visible = layer != null;
            if (layer != null)
            {
                LayerKind.Select(LayerKind.GetItemIndex((int)layer.Kind));
                ShowMaterial(LayerMaterialPick, layer.Material ?? cur.BaseMaterial);
                LayerScale.Value = Mat.Valid(layer.TextureScale);
                LayerDepth.Value = layer.Depth;
                SpacingX.Value = layer.SpacingX; SpacingY.Value = layer.SpacingY;
                LayerWidth.Value = layer.Width; LayerHeight.Value = layer.Height;
                OffsetX.Value = layer.OffsetX; OffsetY.Value = layer.OffsetY;
                FromHeight.Value = layer.From ?? 0; ToHeight.Value = layer.To ?? 0;
                // Bands repeat in one direction only.
                bool across = layer.Kind != PatternLayerKind.HorizontalBands, up = layer.Kind != PatternLayerKind.VerticalBands;
                SpacingXRow.Visible = WidthRow.Visible = OffsetXRow.Visible = across;
                SpacingYRow.Visible = HeightRow.Visible = OffsetYRow.Visible = up;
            }

            var use = UseOnSelection?.Invoke();
            UseButton.Disabled = !has || use == null;
            UseButton.TooltipText = use == null
                ? "Select a wall section (Wall tool) or an obstacle to use this pattern on it."
                : "Put this pattern on the selected wall section or obstacle.";
            Info.Text = has
                ? $"{cur.Layers.Count} layer(s) over the base; later layers cover earlier ones. Preview: {Preview.WallWidth:0} x {Preview.WallHeight:0}u of wall, from its left end and its floor."
                : "No patterns yet: New makes one (steel frame with glass windows) to start from.";
            Preview.SetPattern(cur, _layer);
        }
        finally { _silent = false; }
    }

    static int Uses(MapDocument d, Guid id) => d.WallSections.Count(w => w.Pattern == id) + d.Regions.Count(r => r.Pattern == id);

    static string KindName(PatternLayerKind k) => k switch
    {
        PatternLayerKind.HorizontalBands => "Horizontal bands",
        PatternLayerKind.VerticalBands => "Vertical bands",
        _ => "Panels",
    };

    readonly Dictionary<Button, string> _shown = new();

    void ShowMaterial(Button b, string material)
    {
        if (_shown.TryGetValue(b, out var s) && s == material) return;
        _shown[b] = material;
        b.Text = string.IsNullOrEmpty(material) ? "Choose material..." : MaterialPreviews.ShortName(material);
        b.TooltipText = string.IsNullOrEmpty(material) ? "Choose a CS2 material." : material + "\nClick to choose another.";
        b.Icon = null;
        if (string.IsNullOrEmpty(material)) return;
        MaterialPreviews.Instance?.Request(material, MaterialPreviews.ThumbSize, r =>
        {
            if (_shown.GetValueOrDefault(b) != material || r.Texture == null) return;
            var img = r.Texture.GetImage();
            img.Resize(32, 32, Image.Interpolation.Bilinear);
            b.Icon = ImageTexture.CreateFromImage(img);
        });
    }
}
