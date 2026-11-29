using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Cs2MapProto.Cs2;

namespace Cs2MapProto.Editor;

/// <summary>Picks one of CS2's prop models: search by words of the path, narrow by folder; thumbnails are
/// rendered from the models themselves as they load. Controls are premade in Main.tscn and bound here.</summary>
public partial class PropBrowser : Window
{
    [Export] public LineEdit Search { get; set; }
    [Export] public OptionButton Folder { get; set; }
    [Export] public ItemList List { get; set; }
    [Export] public Label Info { get; set; }
    [Export] public Button UseButton { get; set; }
    [Export] public Button CancelButton { get; set; }

    const int MaxShown = 300;

    Action<string> _chosen;
    string _current;
    List<string> _shown = new();
    readonly List<string> _folders = new();
    int _generation;

    public override void _Ready()
    {
        CloseRequested += Hide;
        CancelButton.Pressed += Hide;
        UseButton.Pressed += Choose;
        Search.TextChanged += _ => Refresh();
        Search.TextSubmitted += _ => Choose();
        Folder.ItemSelected += _ => Refresh();
        List.ItemActivated += _ => Choose();
        List.ItemSelected += i => UpdateInfo((int)i);
        VisibilityChanged += () =>
        {
            if (Visible) return;
            _chosen = null;
            ModelPreviews.Instance?.ForgetThumbnails();
        };
    }

    /// <summary>Shows the browser with current selected (if listed); chosen gets the picked model path.</summary>
    public void Open(string current, Action<string> chosen)
    {
        _chosen = chosen;
        _current = current;
        var previews = ModelPreviews.Instance;
        if (previews.Library == null && previews.Opening)
        {
            Info.Text = "Reading CS2's models...";
            previews.LibraryOpened -= OnLibraryOpened;
            previews.LibraryOpened += OnLibraryOpened;
        }
        FillFolders();
        // Start in the current model's folder, so its neighbours show.
        if (current != null && Folder.Selected <= 0 && _folders.Count > 0)
        {
            int f = _folders.FindIndex(x => x.Equals(ModelLibrary.FolderOf(current), StringComparison.OrdinalIgnoreCase));
            if (f >= 0) Folder.Select(f + 1);
        }
        Refresh();
        PopupCentered(new Vector2I(900, 680));
        Search.GrabFocus();
        Search.SelectAll();
    }

    void OnLibraryOpened()
    {
        ModelPreviews.Instance.LibraryOpened -= OnLibraryOpened;
        if (!Visible) return;
        FillFolders();
        Refresh();
    }

    void FillFolders()
    {
        var lib = ModelPreviews.Instance.Library;
        if (lib == null || _folders.Count > 0) return;
        _folders.AddRange(lib.Models.Select(ModelLibrary.FolderOf).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
        Folder.Clear();
        Folder.AddItem("All folders");
        foreach (var f in _folders) Folder.AddItem(f);
    }

    void Refresh()
    {
        var previews = ModelPreviews.Instance;
        var lib = previews.Library;
        previews.ForgetThumbnails();
        List.Clear();
        _shown.Clear();
        int gen = ++_generation;
        if (lib == null)
        {
            if (!previews.Opening) Info.Text = "No CS2 install found (looked through Steam's libraries). Type a model path in the layout file instead.";
            UseButton.Disabled = true;
            return;
        }

        var words = Search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string folder = Folder.Selected > 0 ? _folders[Folder.Selected - 1] : null;
        var matches = lib.Models.Where(m =>
            (folder == null || ModelLibrary.FolderOf(m).Equals(folder, StringComparison.OrdinalIgnoreCase)) &&
            words.All(w => m.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        _shown = matches.Take(MaxShown).ToList();

        var placeholder = new GradientTexture2D { Width = ModelPreviews.ThumbSize, Height = ModelPreviews.ThumbSize };
        for (int i = 0; i < _shown.Count; i++)
        {
            var m = _shown[i];
            int idx = List.AddItem(ModelPreviews.ShortName(m), placeholder);
            List.SetItemTooltip(idx, m);
            List.SetItemIconModulate(idx, new Color(1, 1, 1, 0.08f));
            previews.RequestThumbnail(m, t =>
            {
                if (gen != _generation || idx >= List.ItemCount) return;
                if (t != null) { List.SetItemIcon(idx, t); List.SetItemIconModulate(idx, Colors.White); }
                else List.SetItemIconModulate(idx, new Color(1, 0.4f, 0.4f, 0.25f)); // couldn't be read
            });
            if (string.Equals(m, _current, StringComparison.OrdinalIgnoreCase)) { List.Select(idx); List.EnsureCurrentIsVisible(); }
        }
        Info.Text = matches.Count > MaxShown ? $"{matches.Count} models, showing the first {MaxShown}: type more or pick a folder to narrow down."
            : matches.Count == 0 ? "No models match." : $"{matches.Count} model{(matches.Count == 1 ? "" : "s")}";
        UseButton.Disabled = _shown.Count == 0;
        if (List.GetSelectedItems().Length > 0) UpdateInfo(List.GetSelectedItems()[0]);
    }

    void UpdateInfo(int i)
    {
        if (i < 0 || i >= _shown.Count) return;
        var m = _shown[i];
        var v = ModelPreviews.Instance.Loaded(m);
        if (v == null) { Info.Text = m; return; }
        var size = v.Max - v.Min;
        Info.Text = $"{m}   ·   {size.X:0} x {size.Y:0} x {size.Z:0}u, {v.Triangles} triangles";
    }

    void Choose()
    {
        if (_shown.Count == 0) return;
        var sel = List.GetSelectedItems();
        var m = _shown[sel.Length > 0 ? sel[0] : 0];
        var cb = _chosen;
        Hide();
        cb?.Invoke(m);
    }
}
