using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Cs2MapProto.Cs2;

namespace Cs2MapProto.Editor;

/// <summary>CS2's prop models made viewable: the model list (once MaterialPreviews has opened the paks), meshes
/// decoded on worker threads and built on the main thread, materials textured from MaterialPreviews, and thumbnails
/// for the prop browser rendered in small off-screen viewports. Add one instance to the tree, after MaterialPreviews.</summary>
public partial class ModelPreviews : Node
{
    public static ModelPreviews Instance { get; private set; }

    public const int ThumbSize = 128;

    /// <summary>A model ready to show: one mesh surface per material, in model space converted to Godot axes.</summary>
    public sealed class Visual
    {
        public ArrayMesh Mesh;
        public string[] Materials;
        /// <summary>Bounds in the model's own Hammer space (Z up).</summary>
        public System.Numerics.Vector3 Min, Max;
        public int Triangles;
    }

    volatile ModelLibrary _library;
    Task _opening;
    public ModelLibrary Library => _library;
    /// <summary>The model list isn't ready yet (it starts once MaterialPreviews has opened the paks).</summary>
    public bool Opening => _opening == null ? MaterialPreviews.Instance != null : !_opening.IsCompleted;
    /// <summary>Raised on the main thread once the model list is ready (Library may be null: no CS2).</summary>
    public event Action LibraryOpened;
    volatile bool _libraryEventPending;

    readonly Dictionary<string, Visual> _visuals = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<Action<Visual>>> _waiting = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentQueue<(string model, ModelGeometry geo)> _decoded = new();
    readonly SemaphoreSlim _workers = new(Math.Clamp(System.Environment.ProcessorCount / 2, 1, 4));
    readonly Dictionary<(string, int), ShaderMaterial> _materials = new();
    Shader _shader;
    float _hideAbove = 1e9f;
    volatile bool _closing;
    int _inFlight;

    public bool Busy => Opening || _waiting.Count > 0 || !_decoded.IsEmpty || _thumbQueue.Count > 0 || _thumbLoading > 0 || _thumbReady.Count > 0 || (_rendering != null && _rendering.Any(r => r.model != null));

    public override void _EnterTree() => Instance = this;

    public override void _ExitTree()
    {
        if (Instance == this) Instance = null;
        _closing = true;
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref _inFlight) > 0 && DateTime.UtcNow < until) Thread.Sleep(5);
    }

    public override void _Ready()
    {
        _shader = GD.Load<Shader>("res://shaders/prop.gdshader");
        var mats = MaterialPreviews.Instance;
        if (mats == null) return;
        if (mats.Opening) mats.LibraryOpened += OpenFromMaterials;
        else OpenFromMaterials();
    }

    void OpenFromMaterials()
    {
        if (_opening != null) return;
        var pak = MaterialPreviews.Instance?.Library?.Pak;
        _opening = Task.Run(() =>
        {
            try { if (pak != null) _library = new ModelLibrary(pak); }
            catch (Exception e) { GD.PrintErr("CS2 models: ", e.Message); }
            _libraryEventPending = true;
        });
    }

    /// <summary>Calls done (on the main thread, maybe right away) with the model's visual, or null when it can't be shown.</summary>
    public void Request(string model, Action<Visual> done)
    {
        if (string.IsNullOrEmpty(model)) { done(null); return; }
        if (_visuals.TryGetValue(model, out var v)) { done(v); return; }
        if (_failed.Contains(model)) { done(null); return; }
        if (_waiting.TryGetValue(model, out var list)) { list.Add(done); return; }
        _waiting[model] = new List<Action<Visual>> { done };
        if (_library == null && Opening) return; // decoded once the list is open
        Decode(model);
    }

    /// <summary>The visual if it's already loaded (for picking and bounds), else null.</summary>
    public Visual Loaded(string model) => model != null && _visuals.TryGetValue(model, out var v) ? v : null;

    void Decode(string model)
    {
        var lib = _library;
        if (lib == null) { Finish(model, null); return; }
        Task.Run(async () =>
        {
            await _workers.WaitAsync();
            Interlocked.Increment(ref _inFlight);
            try
            {
                if (_closing) return;
                _decoded.Enqueue((model, lib.Geometry(model)));
            }
            catch (Exception e)
            {
                GD.PrintErr($"CS2 model {model}: {e.Message}");
                _decoded.Enqueue((model, null));
            }
            finally { Interlocked.Decrement(ref _inFlight); _workers.Release(); }
        });
    }

    public override void _Process(double delta)
    {
        if (_libraryEventPending)
        {
            _libraryEventPending = false;
            foreach (var m in _waiting.Keys.ToList()) Decode(m);
            LibraryOpened?.Invoke();
        }
        for (int i = 0; i < 8 && _decoded.TryDequeue(out var d); i++)
            Finish(d.model, d.geo != null ? BuildVisual(d.geo) : null);
        ProcessThumbnails();
    }

    void Finish(string model, Visual v)
    {
        if (v != null) _visuals[model] = v; else _failed.Add(model);
        if (!_waiting.Remove(model, out var list)) return;
        foreach (var cb in list) cb(v);
    }

    static Visual BuildVisual(ModelGeometry geo)
    {
        var mesh = new ArrayMesh();
        var materials = new List<string>();
        foreach (var part in geo.Parts)
        {
            int n = part.Positions.Length;
            var verts = new Vector3[n];
            for (int i = 0; i < n; i++) verts[i] = Space.ToGodot(part.Positions[i]);
            // Smooth normals from the faces (the stored ones are compressed); hard edges are split vertices already.
            // CS2 stores triangles counter-clockwise seen from outside; Godot's front faces are clockwise, so flip them.
            var normals = new Vector3[n];
            var idx = (int[])part.Indices.Clone();
            for (int t = 0; t + 2 < idx.Length; t += 3) (idx[t + 1], idx[t + 2]) = (idx[t + 2], idx[t + 1]);
            for (int t = 0; t + 2 < idx.Length; t += 3)
            {
                var a = verts[idx[t]]; var b = verts[idx[t + 1]]; var c = verts[idx[t + 2]];
                var fn = (c - a).Cross(b - a);
                normals[idx[t]] += fn; normals[idx[t + 1]] += fn; normals[idx[t + 2]] += fn;
            }
            for (int i = 0; i < n; i++) normals[i] = normals[i].LengthSquared() > 1e-12f ? normals[i].Normalized() : Vector3.Up;
            var uvs = new Vector2[n];
            for (int i = 0; i < n; i++) uvs[i] = new Vector2(part.Uvs[i].X, part.Uvs[i].Y);
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = verts;
            arrays[(int)Mesh.ArrayType.Normal] = normals;
            arrays[(int)Mesh.ArrayType.TexUV] = uvs;
            arrays[(int)Mesh.ArrayType.Index] = idx;
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            materials.Add(part.Material);
        }
        return new Visual { Mesh = mesh, Materials = materials.ToArray(), Min = geo.Min, Max = geo.Max, Triangles = geo.TriangleCount };
    }

    /// <summary>The prop material for a CS2 material path, textured at up to size once its texture loads.</summary>
    public ShaderMaterial Material(string material, int size = MaterialPreviews.PreviewSize)
    {
        var key = (material ?? "", size);
        if (_materials.TryGetValue(key, out var m)) return m;
        m = new ShaderMaterial { Shader = _shader };
        m.SetShaderParameter("base_color", MaterialPreviews.FallbackColor(material));
        if (size == MaterialPreviews.PreviewSize) m.SetShaderParameter("hide_above", _hideAbove);
        _materials[key] = m;
        if (!string.IsNullOrEmpty(material))
            MaterialPreviews.Instance?.Request(material, size, r =>
            {
                if (r.Texture == null) return;
                m.SetShaderParameter("albedo_texture", r.Texture);
                m.SetShaderParameter("use_texture", true);
            });
        return m;
    }

    /// <summary>Props whose origin is at or above this height (Hammer Z) aren't drawn in the viewport.</summary>
    public void SetHideAbove(float z)
    {
        if (z == _hideAbove) return;
        _hideAbove = z;
        foreach (var ((_, size), m) in _materials) if (size == MaterialPreviews.PreviewSize) m.SetShaderParameter("hide_above", z);
    }

    /// <summary>Puts a visual on an instance, with the viewport materials (or thumbnail ones).</summary>
    public void Apply(MeshInstance3D mi, Visual v, int textureSize = MaterialPreviews.PreviewSize)
    {
        mi.Mesh = v?.Mesh;
        if (v == null) return;
        for (int i = 0; i < v.Materials.Length; i++) mi.SetSurfaceOverrideMaterial(i, Material(v.Materials[i], textureSize));
    }

    // ------------------------------------------------------------------ thumbnails

    const int ThumbViewports = 6;
    readonly Dictionary<string, Texture2D> _thumbs = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<Action<Texture2D>>> _thumbWaiting = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _thumbQueue = new();
    /// <summary>Thumbnails whose model and textures are loaded, waiting for a free viewport.</summary>
    readonly Queue<(string model, Visual v)> _thumbReady = new();
    int _thumbLoading; // models (or their textures) still loading for a thumbnail
    (SubViewport vp, Camera3D cam, MeshInstance3D mesh, string model, int frames)[] _rendering;

    /// <summary>Calls done (on the main thread) with a rendered thumbnail of the model, or null when it has none.</summary>
    public void RequestThumbnail(string model, Action<Texture2D> done)
    {
        if (_thumbs.TryGetValue(model, out var t)) { done(t); return; }
        if (_thumbWaiting.TryGetValue(model, out var list)) { list.Add(done); return; }
        _thumbWaiting[model] = new List<Action<Texture2D>> { done };
        _thumbQueue.Add(model);
    }

    /// <summary>Drops thumbnail requests nobody waits for any more (the browser's list changed).</summary>
    public void ForgetThumbnails()
    {
        _thumbWaiting.Clear();
        _thumbQueue.Clear();
        _thumbReady.Clear();
    }

    void FinishThumbnail(string model, Texture2D tex)
    {
        _thumbs[model] = tex;
        if (!_thumbWaiting.Remove(model, out var list)) return;
        foreach (var cb in list) cb(tex);
    }

    void EnsureViewports()
    {
        if (_rendering != null) return;
        _rendering = new (SubViewport, Camera3D, MeshInstance3D, string, int)[ThumbViewports];
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.ClearColor,
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.62f, 0.66f, 0.75f),
            AmbientLightEnergy = 0.7f,
            TonemapMode = Godot.Environment.ToneMapper.Filmic,
        };
        for (int i = 0; i < ThumbViewports; i++)
        {
            var vp = new SubViewport
            {
                Name = $"PropThumb{i}", Size = new Vector2I(ThumbSize, ThumbSize), OwnWorld3D = true, TransparentBg = true,
                RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled, Msaa3D = Viewport.Msaa.Msaa4X,
            };
            var cam = new Camera3D { Fov = 30, Current = true };
            var sun = new DirectionalLight3D { LightEnergy = 1.1f, ShadowEnabled = false };
            vp.AddChild(cam);
            vp.AddChild(sun);
            vp.AddChild(new WorldEnvironment { Environment = env });
            sun.LookAtFromPosition(Vector3.Zero, new Vector3(-0.6f, -0.8f, -0.4f), Vector3.Up);
            var mi = new MeshInstance3D();
            vp.AddChild(mi);
            AddChild(vp);
            _rendering[i] = (vp, cam, mi, null, 0);
        }
    }

    void ProcessThumbnails()
    {
        if (_thumbQueue.Count == 0 && _thumbReady.Count == 0 && (_rendering == null || _rendering.All(r => r.model == null))) return;
        EnsureViewports();

        // Load the next few queued models (and their thumbnail textures); they join _thumbReady when complete.
        while (_thumbQueue.Count > 0 && _thumbLoading < 12)
        {
            var model = _thumbQueue[0];
            _thumbQueue.RemoveAt(0);
            _thumbLoading++;
            Request(model, v =>
            {
                if (v == null) { _thumbLoading--; if (_thumbWaiting.ContainsKey(model)) FinishThumbnail(model, null); return; }
                int pending = v.Materials.Length + 1;
                void Done()
                {
                    if (--pending > 0) return;
                    _thumbLoading--;
                    if (_thumbWaiting.ContainsKey(model)) _thumbReady.Enqueue((model, v));
                }
                foreach (var m in v.Materials)
                {
                    Material(m, MaterialPreviews.ThumbSize); // picks its texture up from the same (cached) request
                    if (string.IsNullOrEmpty(m) || MaterialPreviews.Instance == null) Done();
                    else MaterialPreviews.Instance.Request(m, MaterialPreviews.ThumbSize, _ => Done());
                }
                Done();
            });
        }

        for (int i = 0; i < _rendering.Length; i++)
        {
            var r = _rendering[i];
            if (r.model != null)
            {
                // Rendered on the frame after it was scheduled; read it back one frame later.
                if (++r.frames < 3) { _rendering[i] = r; continue; }
                var img = r.vp.GetTexture().GetImage();
                FinishThumbnail(r.model, img != null && !img.IsEmpty() ? ImageTexture.CreateFromImage(img) : null);
                r.model = null;
                r.vp.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
            }
            while (r.model == null && _thumbReady.Count > 0)
            {
                var (model, v) = _thumbReady.Dequeue();
                if (!_thumbWaiting.ContainsKey(model)) continue;
                Apply(r.mesh, v, MaterialPreviews.ThumbSize);
                Frame(r.cam, v);
                r.model = model;
                r.frames = 0;
                r.vp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            }
            _rendering[i] = r;
        }
    }

    /// <summary>Three-quarter view from the front right (Hammer +X is a model's front), fitting its bounds.</summary>
    static void Frame(Camera3D cam, Visual v)
    {
        var min = Space.ToGodot(v.Min); var max = Space.ToGodot(v.Max);
        var center = (min + max) * 0.5f;
        float radius = Mathf.Max(1f, (max - min).Length() * 0.5f);
        var dir = Space.ToGodot(new System.Numerics.Vector3(1f, -0.8f, 0.75f)).Normalized();
        float dist = radius / Mathf.Sin(Mathf.DegToRad(cam.Fov * 0.5f)) * 1.02f;
        cam.Near = Mathf.Max(0.05f, dist - radius * 2f);
        cam.Far = dist + radius * 2f;
        cam.LookAtFromPosition(center + dir * dist, center, Vector3.Up);
    }

    /// <summary>"models/props/de_dust/crate.vmdl" -> "crate".</summary>
    public static string ShortName(string model) =>
        string.IsNullOrEmpty(model) ? "" : System.IO.Path.GetFileNameWithoutExtension(model);
}
