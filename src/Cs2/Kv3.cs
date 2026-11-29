using System;
using System.Collections.Generic;
using System.Text;

namespace Cs2MapProto.Cs2;

/// <summary>Reader for binary KeyValues3 blocks (versions 2-5, uncompressed or LZ4), the format of a compiled
/// model's DATA / CTRL / MDAT blocks. Values come back as plain objects: Dictionary&lt;string, object&gt; for
/// objects, object[] for arrays, typed arrays (int[], float[], byte[]...) for packed arrays and blobs, and
/// bool / int / uint / long / ulong / float / double / string for the rest. Layout follows ValveResourceFormat's
/// BinaryKV3 reader (MIT).</summary>
public static class Kv3
{
    enum T : byte
    {
        Null = 1, Bool = 2, Int64 = 3, UInt64 = 4, Double = 5, String = 6, Blob = 7, Array = 8, Object = 9,
        ArrayTyped = 10, Int32 = 11, UInt32 = 12, True = 13, False = 14, Int64Zero = 15, Int64One = 16,
        DoubleZero = 17, DoubleOne = 18, Float = 19, Int16 = 20, UInt16 = 21, Int8 = 22, UInt8 = 23,
        ArrayTypedByteLength = 24, ArrayTypedAux = 25, UInt32Zero = 26, UInt32One = 27,
    }

    /// <summary>A read cursor over one lane (1, 2, 4 or 8 byte values) of a decompressed buffer.</summary>
    sealed class Lane
    {
        public byte[] Data; public int Pos, End;
        public Lane(byte[] data, int start, int length) { Data = data; Pos = start; End = start + length; }
        public static readonly Lane Empty = new(System.Array.Empty<byte>(), 0, 0);
        public byte U8() => Data[Pos++];
        public short I16() { var v = BitConverter.ToInt16(Data, Pos); Pos += 2; return v; }
        public int I32() { var v = BitConverter.ToInt32(Data, Pos); Pos += 4; return v; }
        public long I64() { var v = BitConverter.ToInt64(Data, Pos); Pos += 8; return v; }
        public ReadOnlySpan<byte> Take(int n) { var s = Data.AsSpan(Pos, n); Pos += n; return s; }
    }

    sealed class Lanes { public Lane B1 = Lane.Empty, B2 = Lane.Empty, B4 = Lane.Empty, B8 = Lane.Empty; }

    sealed class Ctx
    {
        public int Version;
        public Lane Types, ObjectLengths;
        public Lanes Main, Aux;
        public string[] Strings;
        public byte[][] Blobs = System.Array.Empty<byte[]>();
        public int NextBlob;
    }

    public static bool IsKv3(byte[] b, int offset) =>
        offset + 4 <= b.Length && (BitConverter.ToUInt32(b, offset) & 0xFFFFFF00) == 0x4B563300;

    /// <summary>Parses the binary KV3 block at offset; the root is usually a Dictionary&lt;string, object&gt;.
    /// Throws NotSupportedException for compression it doesn't handle (zstd).</summary>
    public static object Read(byte[] b, int offset, int size)
    {
        uint magic = BitConverter.ToUInt32(b, offset);
        if ((magic & 0xFFFFFF00) != 0x4B563300) throw new NotSupportedException("Not binary KV3");
        int version = (int)(magic & 0xFF);
        if (version < 2 || version > 5) throw new NotSupportedException($"KV3 version {version}");

        int p = offset + 4 + 16; // magic, format guid
        int I() { int v = BitConverter.ToInt32(b, p); p += 4; return v; }
        int compression = I();
        if (compression > 1) throw new NotSupportedException($"KV3 compression {compression}");
        p += 2; // dictionary id
        int frameSize = BitConverter.ToUInt16(b, p); p += 2;
        int count1 = I(), count4 = I(), count8 = I(), countTypes = I();
        p += 4; // object / array counts
        int sizeTotal = I(), sizeCompressedTotal = I(), countBlobs = I(), sizeBlobs = I();
        int count2 = 0;
        if (version >= 4) { count2 = I(); I(); }
        int size1 = sizeTotal, compressed1 = sizeCompressedTotal, size2 = 0, compressed2 = 0;
        int b2c1 = 0, b2c2 = 0, b2c4 = 0, b2c8 = 0, objects2 = 0;
        if (version >= 5)
        {
            size1 = I(); compressed1 = I(); size2 = I(); compressed2 = I();
            b2c1 = I(); b2c2 = I(); b2c4 = I(); b2c8 = I();
            I(); objects2 = I(); I(); I();
        }

        byte[] ReadBuffer(int rawSize, int storedSize)
        {
            byte[] r;
            if (compression == 0) { r = new byte[rawSize]; Buffer.BlockCopy(b, p, r, 0, rawSize); p += rawSize; }
            else { r = Lz4.DecodeBlock(b, p, storedSize, rawSize); p += storedSize; }
            return r;
        }

        var ctx = new Ctx { Version = version };
        Lane blobSizes = null;

        // Buffer 1: the lanes, then (before v5) strings and types; from v5 the strings lead the 1-byte lane and the
        // rest of it is the auxiliary buffer.
        var buf1 = ReadBuffer(size1, compressed1);
        int o = 0;
        var lanes1 = new Lanes();
        Lane Slice(byte[] buf, ref int at, int count, int width)
        {
            if (count <= 0) return Lane.Empty;
            at = (at + width - 1) & ~(width - 1);
            var l = new Lane(buf, at, count * width);
            at += count * width;
            return l;
        }
        lanes1.B1 = Slice(buf1, ref o, count1, 1);
        lanes1.B2 = Slice(buf1, ref o, count2, 2);
        lanes1.B4 = Slice(buf1, ref o, count4, 4);
        lanes1.B8 = Slice(buf1, ref o, count8, 8);
        if (count8 == 0 && version < 5) o = (o + 7) & ~7;
        ctx.Strings = new string[lanes1.B4.I32()];
        ctx.Aux = lanes1;
        if (version >= 5) ReadStrings(lanes1.B1, ctx.Strings);
        else
        {
            ctx.Main = lanes1;
            var s = new Lane(buf1, o, buf1.Length - o);
            ReadStrings(s, ctx.Strings);
            int stringsLength = s.Pos - o;
            o = s.Pos;
            int typesLength = countTypes - stringsLength;
            ctx.Types = new Lane(buf1, o, typesLength);
            o += typesLength;
            if (countBlobs > 0) blobSizes = new Lane(buf1, o, buf1.Length - o);
        }

        if (version >= 5)
        {
            var buf2 = ReadBuffer(size2, compressed2);
            int q = 0;
            ctx.ObjectLengths = new Lane(buf2, 0, objects2 * 4);
            q = objects2 * 4;
            var lanes2 = new Lanes();
            lanes2.B1 = Slice(buf2, ref q, b2c1, 1);
            lanes2.B2 = Slice(buf2, ref q, b2c2, 2);
            lanes2.B4 = Slice(buf2, ref q, b2c4, 4);
            lanes2.B8 = Slice(buf2, ref q, b2c8, 8);
            ctx.Main = lanes2;
            ctx.Types = new Lane(buf2, q, countTypes);
            q += countTypes;
            if (countBlobs > 0) blobSizes = new Lane(buf2, q, buf2.Length - q);
        }

        if (countBlobs > 0)
        {
            var lengths = new int[countBlobs];
            for (int i = 0; i < countBlobs; i++) lengths[i] = blobSizes.I32();
            blobSizes.I32(); // 0xFFEEDD00
            // All blobs end to end: LZ4 frames are chained, so a frame may refer back into earlier blobs.
            var all = new byte[sizeBlobs];
            if (compression == 0) { Buffer.BlockCopy(b, p, all, 0, sizeBlobs); p += sizeBlobs; }
            else
            {
                int w = 0;
                foreach (var len in lengths)
                {
                    int end = w + len;
                    while (w < end)
                    {
                        int frame = BitConverter.ToUInt16(blobSizes.Data, blobSizes.Pos); blobSizes.Pos += 2;
                        w += Lz4.DecodeInto(b, p, frame, all, w, Math.Min(frameSize > 0 ? frameSize : 16384, end - w));
                        p += frame;
                    }
                }
            }
            ctx.Blobs = new byte[countBlobs][];
            for (int i = 0, at = 0; i < countBlobs; at += lengths[i], i++)
                ctx.Blobs[i] = all.AsSpan(at, lengths[i]).ToArray();
        }

        var (rootType, _) = ReadType(ctx);
        return ReadValue(ctx, rootType, ctx.Main);
    }

    static void ReadStrings(Lane lane, string[] strings)
    {
        for (int i = 0; i < strings.Length; i++)
        {
            int end = System.Array.IndexOf(lane.Data, (byte)0, lane.Pos);
            strings[i] = Encoding.UTF8.GetString(lane.Data, lane.Pos, end - lane.Pos);
            lane.Pos = end + 1;
        }
    }

    static (T type, byte flag) ReadType(Ctx c)
    {
        byte t = c.Types.U8();
        byte flag = 0;
        if (c.Version >= 3)
        {
            if ((t & 0x80) != 0) flag = c.Types.U8();
            if ((t & 0x40) != 0) c.Types.U8();
            t &= 0x3F;
        }
        else
        {
            if ((t & 0x80) != 0) flag = c.Types.U8();
            t &= 0x7F;
        }
        return ((T)t, flag);
    }

    static string Str(Ctx c, int id) => (uint)id < (uint)c.Strings.Length ? c.Strings[id] : "";

    static object ReadValue(Ctx c, T type, Lanes lane)
    {
        var main = c.Main;
        switch (type)
        {
            case T.Null: return null;
            case T.True: return true;
            case T.False: return false;
            case T.Int64Zero: return 0L;
            case T.Int64One: return 1L;
            case T.DoubleZero: return 0.0;
            case T.DoubleOne: return 1.0;
            case T.UInt32Zero: return 0u;
            case T.UInt32One: return 1u;
            case T.Bool: return lane.B1.U8() != 0;
            case T.Int8: return (int)(sbyte)lane.B1.U8();
            case T.UInt8: return (uint)lane.B1.U8();
            case T.Int16: return lane.B2.I16();
            case T.UInt16: return (ushort)lane.B2.I16();
            case T.Int32: return lane.B4.I32();
            case T.UInt32: return (uint)lane.B4.I32();
            case T.Float: return BitConverter.Int32BitsToSingle(lane.B4.I32());
            case T.Int64: return lane.B8.I64();
            case T.UInt64: return (ulong)lane.B8.I64();
            case T.Double: return BitConverter.Int64BitsToDouble(lane.B8.I64());
            case T.String: return Str(c, main.B4.I32());
            case T.Blob: return c.NextBlob < c.Blobs.Length ? c.Blobs[c.NextBlob++] : System.Array.Empty<byte>();
            case T.Array:
            {
                int n = main.B4.I32();
                var a = new object[n];
                for (int i = 0; i < n; i++) { var (t, _) = ReadType(c); a[i] = ReadValue(c, t, main); }
                return a;
            }
            case T.ArrayTyped:
            case T.ArrayTypedByteLength:
            case T.ArrayTypedAux:
            {
                int n = type == T.ArrayTyped ? main.B4.I32() : main.B1.U8();
                var (sub, _) = ReadType(c);
                var el = type == T.ArrayTypedAux ? c.Aux : main;
                var packed = ReadPacked(sub, el, n);
                if (packed != null) return packed;
                var a = new object[n];
                for (int i = 0; i < n; i++) a[i] = ReadValue(c, sub, el);
                return a;
            }
            case T.Object:
            {
                int n = c.Version >= 5 ? c.ObjectLengths.I32() : main.B4.I32();
                var d = new Dictionary<string, object>(n);
                for (int i = 0; i < n; i++)
                {
                    var (t, _) = ReadType(c);
                    var name = Str(c, main.B4.I32());
                    d[name] = ReadValue(c, t, main);
                }
                return d;
            }
            default: throw new NotSupportedException($"KV3 type {(int)type}");
        }
    }

    static object ReadPacked(T type, Lanes lane, int n)
    {
        switch (type)
        {
            case T.UInt8: return lane.B1.Take(n).ToArray();
            case T.Int8: { var s = lane.B1.Take(n); var r = new int[n]; for (int i = 0; i < n; i++) r[i] = (sbyte)s[i]; return r; }
            case T.Bool: { var s = lane.B1.Take(n); var r = new bool[n]; for (int i = 0; i < n; i++) r[i] = s[i] != 0; return r; }
            case T.Int16: { var s = lane.B2.Take(n * 2); var r = new short[n]; Buffer.BlockCopy(s.ToArray(), 0, r, 0, n * 2); return r; }
            case T.UInt16: { var s = lane.B2.Take(n * 2); var r = new ushort[n]; Buffer.BlockCopy(s.ToArray(), 0, r, 0, n * 2); return r; }
            case T.Int32: { var s = lane.B4.Take(n * 4); var r = new int[n]; Buffer.BlockCopy(s.ToArray(), 0, r, 0, n * 4); return r; }
            case T.UInt32: { var s = lane.B4.Take(n * 4); var r = new uint[n]; Buffer.BlockCopy(s.ToArray(), 0, r, 0, n * 4); return r; }
            case T.Float: { var s = lane.B4.Take(n * 4); var r = new float[n]; Buffer.BlockCopy(s.ToArray(), 0, r, 0, n * 4); return r; }
            case T.Int64: { var s = lane.B8.Take(n * 8); var r = new long[n]; Buffer.BlockCopy(s.ToArray(), 0, r, 0, n * 8); return r; }
            case T.UInt64: { var s = lane.B8.Take(n * 8); var r = new ulong[n]; Buffer.BlockCopy(s.ToArray(), 0, r, 0, n * 8); return r; }
            case T.Double: { var s = lane.B8.Take(n * 8); var r = new double[n]; Buffer.BlockCopy(s.ToArray(), 0, r, 0, n * 8); return r; }
            default: return null;
        }
    }

    // ---- Lookups on parsed values.

    public static Dictionary<string, object> Obj(object o, string key) =>
        (o as Dictionary<string, object>)?.GetValueOrDefault(key) as Dictionary<string, object>;

    public static object Get(object o, string key) => (o as Dictionary<string, object>)?.GetValueOrDefault(key);

    /// <summary>The value as an array of elements (packed arrays are boxed element by element).</summary>
    public static IReadOnlyList<object> Arr(object o, string key)
    {
        var v = Get(o, key);
        if (v is object[] a) return a;
        if (v is Array arr && v is not byte[]) { var r = new object[arr.Length]; for (int i = 0; i < r.Length; i++) r[i] = arr.GetValue(i); return r; }
        return System.Array.Empty<object>();
    }

    public static long Long(object v, long fallback = 0) => v switch
    {
        bool x => x ? 1 : 0, int x => x, uint x => x, long x => x, ulong x => (long)x, short x => x, ushort x => x,
        float x => (long)x, double x => (long)x, _ => fallback,
    };

    public static int Int(object o, string key, int fallback = 0) => (int)Long(Get(o, key), fallback);

    public static double Num(object v) => v switch
    {
        float x => x, double x => x, _ => Long(v),
    };

    public static string String(object o, string key) => Get(o, key) as string;

    /// <summary>A vector stored as a packed float array or an array of numbers.</summary>
    public static System.Numerics.Vector3 Vec3(object o, string key)
    {
        var v = Get(o, key);
        if (v is float[] f && f.Length >= 3) return new(f[0], f[1], f[2]);
        var a = Arr(o, key);
        return a.Count >= 3 ? new((float)Num(a[0]), (float)Num(a[1]), (float)Num(a[2])) : default;
    }
}
