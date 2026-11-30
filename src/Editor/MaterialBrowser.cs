using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace Cs2MapProto.Editor;

/// <summary>Which of CS2's materials a browser lists.</summary>
public enum MaterialSet { World, Sky, Decal }

/// <summary>Picks one of CS2's world materials: search by words of the path, narrow by folder, thumbnails stream
/// in as they're decoded. Controls are premade in Main.tscn and bound here.</summary>
public partial class MaterialBrowser : Window
{
    [Export] public LineEdit Search { get; set; }
    [Export] public OptionButton Folder { get; set; }
    [Export] public ItemList List { get; set; }
    [Export] public Label Info { get; set; }
    [Export] public Button UseButton { get; set; }
    [Export] public Button CancelButton { get; set; }

    const int MaxShown = 500;

    Action<string> _chosen;
    string _current;
    List<string> _shown = new();
    readonly List<string> _folders = new();
    int _generation;
    MaterialSet _set;
    MaterialSet? _foldersOf;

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
        VisibilityChanged += () => { if (!Visible) _chosen = null; };
    }

    /// <summary>Shows the browser with current selected (if listed); chosen gets the picked material path.</summary>
    public void Open(string current, Action<string> chosen, MaterialSet set = MaterialSet.World)
    {
        _chosen = chosen;
        _set = set;
        Title = set switch { MaterialSet.Sky => "CS2 skyboxes", MaterialSet.Decal => "CS2 decals and overlays", _ => "CS2 materials" };
        _current = current;
        var previews = MaterialPreviews.Instance;
        if (previews.Library == null && previews.Opening)
        {
            Info.Text = "Reading CS2's materials...";
            previews.LibraryOpened -= OnLibraryOpened;
            previews.LibraryOpened += OnLibraryOpened;
        }
        FillFolders();
        Refresh();
        PopupCentered(new Vector2I(860, 640));
        Search.GrabFocus();
        Search.SelectAll();
    }

    void OnLibraryOpened()
    {
        MaterialPreviews.Instance.LibraryOpened -= OnLibraryOpened;
        if (!Visible) return;
        FillFolders();
        Refresh();
    }

    IReadOnlyList<string> Source(Cs2.MaterialLibrary lib) => _set switch { MaterialSet.Sky => lib.Skies, MaterialSet.Decal => lib.Decals, _ => lib.Materials };

    void FillFolders()
    {
        var lib = MaterialPreviews.Instance.Library;
        if (lib == null || _foldersOf == _set) return;
        _foldersOf = _set;
        _folders.Clear();
        _folders.AddRange(Source(lib).Select(FolderOf).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
        Folder.Clear();
        Folder.AddItem("All folders");
        foreach (var f in _folders) Folder.AddItem(f);
    }

    /// <summary>"materials/de_dust/x.vmat" -> "de_dust".</summary>
    static string FolderOf(string m)
    {
        int s = m.IndexOf('/', 10);
        return s < 0 ? "(top level)" : m[10..s];
    }

    void Refresh()
    {
        var previews = MaterialPreviews.Instance;
        var lib = previews.Library;
        foreach (var m in _shown) previews.Forget(m, MaterialPreviews.ThumbSize);
        List.Clear();
        _shown.Clear();
        int gen = ++_generation;
        if (lib == null)
        {
            if (!previews.Opening) Info.Text = "No CS2 install found (looked through Steam's libraries). Type a material path in the layout file instead.";
            UseButton.Disabled = true;
            return;
        }

        var words = Search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string folder = Folder.Selected > 0 ? _folders[Folder.Selected - 1] : null;
        var matches = Source(lib).Where(m =>
            (folder == null || FolderOf(m).Equals(folder, StringComparison.OrdinalIgnoreCase)) &&
            words.All(w => m.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        _shown = matches.Take(MaxShown).ToList();

        var placeholder = new GradientTexture2D { Width = MaterialPreviews.ThumbSize, Height = MaterialPreviews.ThumbSize };
        for (int i = 0; i < _shown.Count; i++)
        {
            var m = _shown[i];
            int idx = List.AddItem(MaterialPreviews.ShortName(m), placeholder);
            List.SetItemTooltip(idx, m);
            List.SetItemIconModulate(idx, MaterialPreviews.FallbackColor(m));
            previews.Request(m, MaterialPreviews.ThumbSize, r =>
            {
                if (gen != _generation || idx >= List.ItemCount) return;
                if (r.Texture != null) { List.SetItemIcon(idx, r.Texture); List.SetItemIconModulate(idx, Colors.White); }
            });
            if (string.Equals(m, _current, StringComparison.OrdinalIgnoreCase)) { List.Select(idx); List.EnsureCurrentIsVisible(); }
        }
        Info.Text = matches.Count > MaxShown ? $"{matches.Count} materials, showing the first {MaxShown}: type more to narrow down."
            : matches.Count == 0 ? "No materials match." : $"{matches.Count} material{(matches.Count == 1 ? "" : "s")}";
        UseButton.Disabled = _shown.Count == 0;
        if (List.GetSelectedItems().Length > 0) UpdateInfo(List.GetSelectedItems()[0]);
    }

    void UpdateInfo(int i)
    {
        if (i >= 0 && i < _shown.Count) Info.Text = _shown[i];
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
