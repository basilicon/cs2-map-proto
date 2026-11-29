using System;
using System.Collections.Generic;
using System.Text;

namespace Cs2MapProto.Cs2;

/// <summary>Minimal reader for compiled Source 2 resources (*.vmat_c, *.vtex_c): the block table, the external
/// reference list (RERL) and a texture's colour data. Only what the material preview needs.</summary>
public static class Source2Resource
{
    /// <summary>Header size (where a texture's pixel data starts) and the blocks by type ("DATA", "RERL", ...),
    /// each as an absolute offset and size.</summary>
    public static (uint headerSize, Dictionary<string, (int offset, int size)> blocks) Blocks(byte[] b)
    {
        uint size = BitConverter.ToUInt32(b, 0);
        uint blockOffset = BitConverter.ToUInt32(b, 8);
        uint blockCount = BitConverter.ToUInt32(b, 12);
        var blocks = new Dictionary<string, (int, int)>();
        int p = 8 + (int)blockOffset;
        for (int i = 0; i < blockCount; i++, p += 12)
        {
            string type = Encoding.ASCII.GetString(b, p, 4);
            int off = p + 4 + (int)BitConverter.ToUInt32(b, p + 4);
            blocks[type] = (off, (int)BitConverter.ToUInt32(b, p + 8));
        }
        return (size, blocks);
    }

    /// <summary>The blocks in file order (embedded meshes refer to them by index), each as type, absolute
    /// offset and size.</summary>
    public static List<(string type, int offset, int size)> BlockList(byte[] b)
    {
        uint blockOffset = BitConverter.ToUInt32(b, 8);
        uint blockCount = BitConverter.ToUInt32(b, 12);
        var list = new List<(string, int, int)>((int)blockCount);
        int p = 8 + (int)blockOffset;
        for (int i = 0; i < blockCount; i++, p += 12)
            list.Add((Encoding.ASCII.GetString(b, p, 4), p + 4 + (int)BitConverter.ToUInt32(b, p + 4), (int)BitConverter.ToUInt32(b, p + 8)));
        return list;
    }

    /// <summary>Paths of the resources this one references (for a material: its textures), without "_c".</summary>
    public static List<string> ExternalReferences(byte[] b)
    {
        var refs = new List<string>();
        var (_, blocks) = Blocks(b);
        if (!blocks.TryGetValue("RERL", out var rerl)) return refs;
        int listStart = rerl.offset + (int)BitConverter.ToUInt32(b, rerl.offset);
        int count = (int)BitConverter.ToUInt32(b, rerl.offset + 4);
        for (int i = 0; i < count; i++)
        {
            int e = listStart + 16 * i;
            int s = e + 8 + (int)BitConverter.ToInt64(b, e + 8);
            int end = Array.IndexOf(b, (byte)0, s);
            if (end > s) refs.Add(Encoding.UTF8.GetString(b, s, end - s));
        }
        return refs;
    }

    /// <summary>Pixel formats of compiled textures (VTEX), the ones the preview can show.</summary>
    public enum TexFormat : byte { Dxt1 = 1, Dxt5 = 2, Rgba8888 = 4, PngRgba8888 = 16, PngDxt5 = 18, Bc7 = 20, Ati2n = 21, Ati1n = 27, Bgra8888 = 28 }

    /// <summary>One mip level of a compiled texture.</summary>
    public sealed class TextureMip
    {
        public int Width, Height;
        /// <summary>Width of the full-size texture (mip 0); Hammer's texture scale is relative to it.</summary>
        public int FullWidth, FullHeight;
        public TexFormat Format;
        /// <summary>Block-compressed or RGBA8 bytes as stored (BGRA is swapped to RGBA), or PNG file bytes.</summary>
        public byte[] Data;
    }

    static int BlockBytes(TexFormat f) => f switch
    {
        TexFormat.Dxt1 or TexFormat.Ati1n => 8,
        TexFormat.Dxt5 or TexFormat.Bc7 or TexFormat.Ati2n => 16,
        _ => 0,
    };

    static int MipSize(TexFormat f, int w, int h)
    {
        int bb = BlockBytes(f);
        return bb > 0 ? Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * bb : w * h * 4;
    }

    /// <summary>The largest mip no wider/taller than maxSize (or the smallest there is), or null when the
    /// texture's format isn't one the preview handles (cube maps, HDR, ...). readPrefix(n) returns the file's
    /// first n bytes (or all of it if shorter): mips are stored smallest first, so a thumbnail reads only a little.</summary>
    public static TextureMip ReadTexture(Func<int, byte[]> readPrefix, int maxSize)
    {
        var b = readPrefix(64 * 1024);
        if (b.Length < 16 || BitConverter.ToUInt32(b, 0) > b.Length) return null;
        var (headerSize, blocks) = Blocks(b);
        if (!blocks.TryGetValue("DATA", out var data)) return null;
        int o = data.offset;
        int width = BitConverter.ToUInt16(b, o + 20), height = BitConverter.ToUInt16(b, o + 22), depth = BitConverter.ToUInt16(b, o + 24);
        var format = (TexFormat)b[o + 26];
        int mips = b[o + 27];
        if (!Enum.IsDefined(format) || depth > 1 || width == 0 || height == 0 || mips == 0) return null;

        // Extra data: COMPRESSED_MIP_SIZE (4) gives each mip's stored size (LZ4 when smaller than raw).
        int[] stored = null;
        int extraOffset = o + 32 + (int)BitConverter.ToUInt32(b, o + 32);
        int extraCount = (int)BitConverter.ToUInt32(b, o + 36);
        for (int i = 0; i < extraCount; i++)
        {
            int e = extraOffset + 12 * i;
            uint type = BitConverter.ToUInt32(b, e);
            int p = e + 4 + (int)BitConverter.ToUInt32(b, e + 4);
            if (type != 4) continue;
            bool compressed = BitConverter.ToUInt32(b, p) == 1;
            int listAt = p + 4 + (int)BitConverter.ToUInt32(b, p + 4);
            int n = (int)BitConverter.ToUInt32(b, p + 8);
            if (!compressed || n != mips) break;
            stored = new int[n];
            for (int k = 0; k < n; k++) stored[k] = BitConverter.ToInt32(b, listAt + 4 * k);
        }

        bool png = format is TexFormat.PngRgba8888 or TexFormat.PngDxt5;
        int Dim(int full, int level) => Math.Max(1, full >> level);
        int want = 0;
        while (want < mips - 1 && (Dim(width, want) > maxSize || Dim(height, want) > maxSize)) want++;
        if (png) want = 0; // stored as one image file
        else
        {
            long end = headerSize;
            for (int level = mips - 1; level >= want; level--) end += stored?[level] ?? MipSize(format, Dim(width, level), Dim(height, level));
            if (end > b.Length) b = readPrefix((int)end);
        }
        if (png) b = readPrefix(int.MaxValue);

        // Mips are stored smallest first.
        long pos = headerSize;
        for (int level = mips - 1; level >= 0; level--)
        {
            int w = Dim(width, level), h = Dim(height, level);
            int raw = png ? b.Length - (int)pos : MipSize(format, w, h);
            int size = stored?[level] ?? raw;
            if (pos + size > b.Length) return null;
            if (level == want)
            {
                byte[] bytes;
                if (size == raw) { bytes = new byte[raw]; Buffer.BlockCopy(b, (int)pos, bytes, 0, raw); }
                else bytes = Lz4.DecodeBlock(b, (int)pos, size, raw);
                if (format == TexFormat.Bgra8888)
                    for (int i = 0; i + 3 < bytes.Length; i += 4) (bytes[i], bytes[i + 2]) = (bytes[i + 2], bytes[i]);
                return new TextureMip { Width = w, Height = h, FullWidth = width, FullHeight = height, Format = format, Data = bytes };
            }
            pos += size;
        }
        return null;
    }
}

/// <summary>LZ4 block format decoder (no frame header), as used for compressed texture mips and KV3 buffers.</summary>
static class Lz4
{
    public static byte[] DecodeBlock(byte[] src, int start, int length, int outputLength)
    {
        var dst = new byte[outputLength];
        DecodeInto(src, start, length, dst, 0, outputLength);
        return dst;
    }

    /// <summary>Decodes one block into dst at dstOffset (at most maxOutput bytes) and returns the bytes written.
    /// Matches may reach back before dstOffset, so chained blocks decode correctly when written end to end.</summary>
    public static int DecodeInto(byte[] src, int start, int length, byte[] dst, int dstOffset, int maxOutput)
    {
        int i = start, end = start + length, o = dstOffset, limit = dstOffset + maxOutput;
        while (i < end)
        {
            int token = src[i++];
            int lit = token >> 4;
            if (lit == 15) { int x; do { x = src[i++]; lit += x; } while (x == 255); }
            if (o + lit > limit || i + lit > end) throw new InvalidOperationException("Corrupt LZ4 block");
            Buffer.BlockCopy(src, i, dst, o, lit);
            i += lit; o += lit;
            if (i >= end) break;
            int offset = src[i] | src[i + 1] << 8;
            i += 2;
            int match = token & 15;
            if (match == 15) { int x; do { x = src[i++]; match += x; } while (x == 255); }
            match += 4;
            int from = o - offset;
            if (offset == 0 || from < 0 || o + match > limit) throw new InvalidOperationException("Corrupt LZ4 block");
            for (int k = 0; k < match; k++) dst[o++] = dst[from + k]; // may overlap
        }
        return o - dstOffset;
    }
}
