using System;
using System.Collections.Generic;
using System.Linq;

namespace Cs2MapProto.Cs2;

/// <summary>The models that ship with CS2 and make sense as map props (from the same pak as the materials), as
/// the paths Hammer uses ("models/props/de_dust/....vmdl"), and their geometry.</summary>
public sealed class ModelLibrary
{
    // Top-level folders under models/ that hold no map props (weapons, characters, UI, effects...).
    static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "weapons", "inventory_items", "keychains", "player", "hostage", "chicken", "chicken_feed", "particle", "effects",
        "editor", "tools", "ui", "mapveto", "photobooth", "sprays",
    };

    readonly VpkArchive _pak;

    /// <summary>All prop models, sorted, as "models/....vmdl".</summary>
    public IReadOnlyList<string> Models { get; }

    public ModelLibrary(VpkArchive pak)
    {
        _pak = pak;
        Models = pak.Paths
            .Where(p => p.EndsWith(".vmdl_c", StringComparison.OrdinalIgnoreCase) && p.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            .Where(p => { int s = p.IndexOf('/', 7); return s > 0 && !Excluded.Contains(p[7..s]); })
            .Select(p => p[..^2])
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool Contains(string model) => _pak.Contains(model + "_c");

    /// <summary>The browser's folder for a model: "models/props/de_dust/x/y.vmdl" -> "props/de_dust", other
    /// models by their first folder ("models/de_inferno/..." -> "de_inferno").</summary>
    public static string FolderOf(string model)
    {
        var parts = model.Split('/');
        if (parts.Length < 3) return "(top level)";
        return parts[1].Equals("props", StringComparison.OrdinalIgnoreCase) && parts.Length > 3 ? $"{parts[1]}/{parts[2]}" : parts[1];
    }

    /// <summary>The model's geometry (LOD 0), or null when it can't be read. Reads from disk; call off the main thread.</summary>
    public ModelGeometry Geometry(string model)
    {
        var bytes = _pak.Read(model + "_c");
        if (bytes == null) return null;
        try { return ModelReader.Read(bytes); }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException) { return null; }
    }
}
