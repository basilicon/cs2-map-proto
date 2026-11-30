using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Cs2MapProto.Cs2;

/// <summary>The world materials that ship with CS2 (read from game\csgo\pak01_dir.vpk), as the paths Hammer
/// uses ("materials/de_dust/....vmat"), plus their colour textures for previews.</summary>
public sealed class MaterialLibrary
{
    // Top-level folders under materials/ that hold no world surfaces (props, decals, UI, effects...).
    static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "models", "decals", "effects", "particle", "sprites", "skybox", "ui", "vgui", "hud", "lobby_mapveto",
        "editor", "engine", "renderingpipeline", "sun", "voice", "lights", "materials", "pbr_defaults", "composite",
    };

    readonly VpkArchive _pak;

    /// <summary>All world materials, sorted, as "materials/....vmat".</summary>
    public IReadOnlyList<string> Materials { get; }
    /// <summary>Skybox materials (materials/skybox/...), for env_sky.</summary>
    public IReadOnlyList<string> Skies { get; }
    /// <summary>Decal and overlay materials (in a decals / overlays folder, or named like one), for decals.</summary>
    public IReadOnlyList<string> Decals { get; }
    public string GameDir { get; }
    /// <summary>The game's main pak, for other readers of CS2's assets (models).</summary>
    public VpkArchive Pak => _pak;

    MaterialLibrary(VpkArchive pak, string gameDir)
    {
        _pak = pak;
        GameDir = gameDir;
        Materials = pak.Paths
            .Where(p => p.EndsWith(".vmat_c", StringComparison.OrdinalIgnoreCase) && p.StartsWith("materials/", StringComparison.OrdinalIgnoreCase))
            .Where(p => { int s = p.IndexOf('/', 10); return s < 0 || !Excluded.Contains(p[10..s]); })
            .Select(p => p[..^2])
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Decals = pak.Paths
            .Where(p => p.StartsWith("materials/", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".vmat_c", StringComparison.OrdinalIgnoreCase))
            .Where(IsDecal)
            .Select(p => p[..^2])
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Skies = pak.Paths
            .Where(p => p.StartsWith("materials/skybox/", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".vmat_c", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[..^2])
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    static readonly string[] DecalWords = { "decal", "overlay", "graffiti", "poster", "crosswalk", "stripe", "roadline", "road_line" };

    static bool IsDecal(string p)
    {
        var parts = p.ToLowerInvariant().Split('/');
        if (parts.Length < 2 || parts[1] is "models" or "particle" or "effects" or "editor" or "ui" or "vgui" or "hud" || parts.Contains("system")) return false;
        if (parts[..^1].Any(s => s is "decals" or "overlays" or "graffiti")) return true;
        return DecalWords.Any(w => parts[^1].Contains(w));
    }

    /// <summary>Opens the library of a CS2 install: the one holding hintPath (e.g. the export target) if any,
    /// otherwise the first found through Steam. Null when there's no CS2 install.</summary>
    public static MaterialLibrary Open(string hintPath = null)
    {
        foreach (var root in Export.Cs2Tools.FindInstallRoots(hintPath))
        {
            var game = Path.Combine(root, "game", "csgo");
            var dir = Path.Combine(game, "pak01_dir.vpk");
            if (!File.Exists(dir)) continue;
            try { return new MaterialLibrary(new VpkArchive(dir), game); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return null;
    }

    public bool Contains(string material) => _pak.Contains(material + "_c");

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int, int)?> _sizes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Full-size width and height of the material's colour texture (cached; reads only the smallest mip),
    /// or null when unknown. For the exporter's texture coordinates.</summary>
    public (int w, int h)? TextureSize(string material) =>
        string.IsNullOrEmpty(material) ? null : _sizes.GetOrAdd(material, m => ColorTexture(m, 1) is { } t ? (t.FullWidth, t.FullHeight) : null);

    /// <summary>The material's colour texture (largest mip within maxSize), or null when it has none the
    /// preview can show. Reads from disk; call off the main thread.</summary>
    public Source2Resource.TextureMip ColorTexture(string material, int maxSize)
    {
        var mat = _pak.Read(material + "_c");
        if (mat == null) return null;
        var textures = Source2Resource.ExternalReferences(mat).Where(r => r.EndsWith(".vtex", StringComparison.OrdinalIgnoreCase)).ToList();
        static int Rank(string t)
        {
            var n = Path.GetFileName(t).ToLowerInvariant();
            if (n.Contains("_color") || n.Contains("_albedo") || n.Contains("_diffuse")) return 0;
            if (n.Contains("color")) return 1;
            if (n.Contains("normal") || n.Contains("rough") || n.Contains("_ao") || n.Contains("mask") || n.Contains("metal") || n.Contains("height") || n.Contains("blend")) return 3;
            return 2;
        }
        foreach (var t in textures.OrderBy(Rank))
        {
            if (Rank(t) == 3) break;
            if (!_pak.Contains(t + "_c")) continue;
            try
            {
                var mip = Source2Resource.ReadTexture(n => _pak.Read(t + "_c", n), maxSize);
                if (mip != null) { _sizes.TryAdd(material, (mip.FullWidth, mip.FullHeight)); return mip; }
            }
            catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or InvalidOperationException or IOException) { }
        }
        return null;
    }
}
