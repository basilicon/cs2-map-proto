using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Cs2MapProto.Cs2;

namespace Cs2MapProto.Editor;

/// <summary>CS2's material library and textures made from it, for the material browser's thumbnails and the
/// textured preview. Paks are read and textures decoded on worker threads; Godot textures are made on the main
/// thread (in _Process) and handed to the callbacks there. Add one instance to the tree.</summary>
public partial class MaterialPreviews : Node
{
    public static MaterialPreviews Instance { get; private set; }

    /// <summary>Thumbnail size in the browser, and the most the 3D preview loads (CPU decoded, so keep it modest).</summary>
    public const int ThumbSize = 128, PreviewSize = 512;

    volatile MaterialLibrary _library;
    Task _opening;
    /// <summary>Null until the library is open (or when there's no CS2 install).</summary>
    public MaterialLibrary Library => _library;
    public bool Opening => _opening is { IsCompleted: false };
    /// <summary>The library is opening or textures are still being decoded.</summary>
    public bool Busy => Opening || _libraryEventPending || !_waiting.IsEmpty || !_decoded.IsEmpty;
    /// <summary>Raised on the main thread once the library is open (Library may still be null: no CS2).</summary>
    public event Action LibraryOpened;

    public sealed class Result
    {
        public Texture2D Texture;   // null when the material has no colour texture the preview can show
        public int FullWidth, FullHeight; // the full-size texture's size (Hammer's texture scale is relative to it)
    }

    readonly Dictionary<(string, int), Result> _done = new();
    // Written on the main thread only; workers just check whether a request is still wanted.
    readonly ConcurrentDictionary<(string, int), List<Action<Result>>> _waiting = new();
    readonly ConcurrentQueue<((string, int) key, Image image, int fullWidth, int fullHeight)> _decoded = new();
    readonly SemaphoreSlim _workers = new(Math.Clamp(System.Environment.ProcessorCount / 2, 1, 4));
    volatile bool _libraryEventPending;

    public override void _EnterTree() => Instance = this;
    public override void _ExitTree()
    {
        if (Instance == this) Instance = null;
        // Decoding uses Godot's Image: let work in flight finish before the engine shuts down.
        _closing = true;
        _waiting.Clear();
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref _inFlight) > 0 && DateTime.UtcNow < until) Thread.Sleep(5);
    }

    volatile bool _closing;
    int _inFlight;

    /// <summary>Opens CS2's paks in the background (first call only). hintPath: the export target, to prefer
    /// the install it's in.</summary>
    public void OpenLibrary(string hintPath)
    {
        if (_opening != null) return;
        _opening = Task.Run(() =>
        {
            try { _library = MaterialLibrary.Open(hintPath); }
            catch (Exception e) { GD.PrintErr("CS2 materials: ", e.Message); }
            _libraryEventPending = true;
        });
    }

    /// <summary>Waits (blocking) for the library; for command-line modes.</summary>
    public MaterialLibrary WaitForLibrary(string hintPath)
    {
        OpenLibrary(hintPath);
        _opening.Wait();
        return _library;
    }

    /// <summary>Like Request, but the texture keeps its alpha channel (decals: cut-outs and translucency).</summary>
    public void RequestWithAlpha(string material, int maxSize, Action<Result> done) => Request(material, -maxSize, done);

    /// <summary>Calls done (on the main thread, maybe right away) with the material's texture at up to maxSize.</summary>
    public void Request(string material, int maxSize, Action<Result> done)
    {
        var key = (material, maxSize);
        if (_done.TryGetValue(key, out var r)) { done(r); return; }
        if (_waiting.TryGetValue(key, out var list)) { list.Add(done); return; }
        _waiting[key] = new List<Action<Result>> { done };
        if (_library == null && Opening) { _afterOpen.Add(key); return; }
        Decode(key);
    }

    readonly List<(string, int)> _afterOpen = new(); // requested while the library was still opening

    void Decode((string material, int maxSize) key)
    {
        var (material, maxSize) = key;
        bool alpha = maxSize < 0; // RequestWithAlpha
        maxSize = Math.Abs(maxSize);
        var lib = _library;
        if (lib == null) { Finish(key, null, 0, 0); return; }
        Task.Run(async () =>
        {
            await _workers.WaitAsync();
            Interlocked.Increment(ref _inFlight);
            try
            {
                if (_closing || !_waiting.ContainsKey(key)) return; // forgotten meanwhile (the browser moved on)
                var mip = lib.ColorTexture(material, maxSize);
                var image = mip != null ? ToImage(mip, mipmaps: maxSize > ThumbSize, alpha) : null;
                _decoded.Enqueue((key, image, mip?.FullWidth ?? 0, mip?.FullHeight ?? 0));
            }
            catch (Exception e)
            {
                GD.PrintErr($"CS2 material {material}: {e.Message}");
                _decoded.Enqueue((key, null, 0, 0));
            }
            finally { Interlocked.Decrement(ref _inFlight); _workers.Release(); }
        });
    }

    /// <summary>Drops requests nobody waits for any more (the browser's list changed).</summary>
    public void Forget(string material, int maxSize) => _waiting.TryRemove((material, maxSize), out _);

    public override void _Process(double delta)
    {
        if (_libraryEventPending)
        {
            _libraryEventPending = false;
            foreach (var key in _afterOpen) if (_waiting.ContainsKey(key)) Decode(key);
            _afterOpen.Clear();
            LibraryOpened?.Invoke();
        }
        // A few per frame keeps the browser responsive while thumbnails stream in.
        for (int i = 0; i < 24 && _decoded.TryDequeue(out var d); i++)
            Finish(d.key, d.image, d.fullWidth, d.fullHeight);
    }

    void Finish((string, int) key, Image image, int fullWidth, int fullHeight)
    {
        var r = new Result { Texture = image != null ? ImageTexture.CreateFromImage(image) : null, FullWidth = fullWidth, FullHeight = fullHeight > 0 ? fullHeight : fullWidth };
        _done[key] = r;
        if (!_waiting.TryRemove(key, out var list)) return;
        foreach (var cb in list) cb(r);
    }

    static Image ToImage(Source2Resource.TextureMip mip, bool mipmaps, bool alpha = false)
    {
        Image img;
        if (mip.Format is Source2Resource.TexFormat.PngRgba8888 or Source2Resource.TexFormat.PngDxt5)
        {
            img = new Image();
            if (img.LoadPngFromBuffer(mip.Data) != Error.Ok) return null;
        }
        else
        {
            var format = mip.Format switch
            {
                Source2Resource.TexFormat.Dxt1 => Image.Format.Dxt1,
                Source2Resource.TexFormat.Dxt5 => Image.Format.Dxt5,
                Source2Resource.TexFormat.Bc7 => Image.Format.BptcRgba,
                Source2Resource.TexFormat.Ati1n => Image.Format.RgtcR,
                Source2Resource.TexFormat.Ati2n => Image.Format.RgtcRg,
                _ => Image.Format.Rgba8,
            };
            // Block formats need whole 4x4 blocks.
            if (format != Image.Format.Rgba8 && (mip.Width % 4 != 0 || mip.Height % 4 != 0)) return null;
            img = Image.CreateFromData(mip.Width, mip.Height, false, format, mip.Data);
            if (img.IsCompressed()) img.Decompress();
        }
        if (img.IsEmpty()) return null;
        // Opaque: some colour textures keep other data (masks, translucency) in alpha.
        img.Convert(alpha ? Image.Format.Rgba8 : Image.Format.Rgb8);
        if (mipmaps) img.GenerateMipmaps();
        return img;
    }

    /// <summary>Stand-in colour for a material without a texture: stable per name, muted.</summary>
    public static Color FallbackColor(string material)
    {
        uint h = 2166136261;
        foreach (char c in material ?? "") h = (h ^ char.ToLowerInvariant(c)) * 16777619;
        return Color.FromHsv((h % 360) / 360f, 0.35f, 0.7f);
    }

    /// <summary>"materials/de_dust/dust_floor_tile01.vmat" -> "dust_floor_tile01".</summary>
    public static string ShortName(string material) =>
        string.IsNullOrEmpty(material) ? "" : System.IO.Path.GetFileNameWithoutExtension(material);
}
