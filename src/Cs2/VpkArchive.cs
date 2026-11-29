using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Cs2MapProto.Cs2;

/// <summary>Read-only access to a Valve pak (VPK v1/v2) such as CS2's game\csgo\pak01_dir.vpk: the directory
/// tree is read once, entries are read on demand from the numbered archives (pak01_000.vpk, ...). Thread safe:
/// every read opens its own stream.</summary>
public sealed class VpkArchive
{
    readonly record struct Entry(ushort Archive, uint Offset, uint Length, byte[] Preload);

    const uint Signature = 0x55AA1234;
    const ushort InDirFile = 0x7FFF;

    readonly string _dirPath, _prefix;
    readonly long _dataStart; // where entries stored in the _dir file itself begin
    readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public string DirPath => _dirPath;
    public IEnumerable<string> Paths => _entries.Keys;
    public bool Contains(string path) => _entries.ContainsKey(path);

    public VpkArchive(string dirPath)
    {
        _dirPath = Path.GetFullPath(dirPath);
        var name = Path.GetFileNameWithoutExtension(_dirPath);
        if (!name.EndsWith("_dir", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Expected a *_dir.vpk file", nameof(dirPath));
        _prefix = Path.Combine(Path.GetDirectoryName(_dirPath)!, name[..^4]);

        using var r = new BinaryReader(File.OpenRead(_dirPath));
        if (r.ReadUInt32() != Signature) throw new InvalidDataException("Not a VPK file");
        uint version = r.ReadUInt32();
        uint treeSize = r.ReadUInt32();
        int headerSize = version switch { 1 => 12, 2 => 28, _ => throw new InvalidDataException($"VPK version {version} not supported") };
        if (version == 2) r.ReadBytes(16);
        _dataStart = headerSize + treeSize;

        while (true)
        {
            var ext = ReadString(r);
            if (ext.Length == 0) break;
            while (true)
            {
                var dir = ReadString(r);
                if (dir.Length == 0) break;
                while (true)
                {
                    var file = ReadString(r);
                    if (file.Length == 0) break;
                    r.ReadUInt32(); // crc
                    ushort preload = r.ReadUInt16();
                    ushort archive = r.ReadUInt16();
                    uint offset = r.ReadUInt32();
                    uint length = r.ReadUInt32();
                    r.ReadUInt16(); // terminator 0xFFFF
                    var pre = preload > 0 ? r.ReadBytes(preload) : null;
                    string full = (dir == " " ? "" : dir + "/") + (file == " " ? "" : file) + (ext == " " ? "" : "." + ext);
                    _entries[full] = new Entry(archive, offset, length, pre);
                }
            }
        }
    }

    static string ReadString(BinaryReader r)
    {
        var sb = new StringBuilder();
        for (byte b; (b = r.ReadByte()) != 0;) sb.Append((char)b);
        return sb.ToString();
    }

    /// <summary>The entry's bytes (at most maxBytes from its start), or null when the pak has no such file.</summary>
    public byte[] Read(string path, int maxBytes = int.MaxValue)
    {
        if (!_entries.TryGetValue(path, out var e)) return null;
        int pre = e.Preload?.Length ?? 0;
        var data = new byte[Math.Min((long)pre + e.Length, maxBytes)];
        Buffer.BlockCopy(e.Preload ?? Array.Empty<byte>(), 0, data, 0, Math.Min(pre, data.Length));
        if (data.Length <= pre) return data;
        string file = e.Archive == InDirFile ? _dirPath : $"{_prefix}_{e.Archive:D3}.vpk";
        long offset = e.Archive == InDirFile ? _dataStart + e.Offset : e.Offset;
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
        fs.Position = offset;
        fs.ReadExactly(data, pre, data.Length - pre);
        return data;
    }
}
