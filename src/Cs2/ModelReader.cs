using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace Cs2MapProto.Cs2;

/// <summary>One material's triangles of a model, in the model's own space (Hammer units, Z up).</summary>
public sealed class ModelPart
{
    public string Material;
    public Vector3[] Positions;
    /// <summary>Same length as Positions; zero when the mesh has no texture coordinates.</summary>
    public Vector2[] Uvs;
    /// <summary>Triangles, counter-clockwise seen from outside (as stored).</summary>
    public int[] Indices;
}

/// <summary>The geometry of a compiled model (*.vmdl_c): its highest level of detail in the default body
/// groups, and its bounds.</summary>
public sealed class ModelGeometry
{
    public readonly List<ModelPart> Parts = new();
    public Vector3 Min, Max;
    public int TriangleCount { get { int n = 0; foreach (var p in Parts) n += p.Indices.Length / 3; return n; } }
}

/// <summary>Reads the embedded meshes of a compiled Source 2 model: the CTRL block lists them, each has a
/// CRenderMesh KV3 block (draw calls, bounds) and vertex / index buffers, either in an MBUF block or in MVTX / MIDX
/// blocks described by CTRL, usually compressed with meshoptimizer.</summary>
public static class ModelReader
{
    sealed class Buffer
    {
        public int Count, Stride;
        public byte[] Data;
        public readonly List<(string name, int format, int offset)> Fields = new();
    }

    /// <summary>The model's geometry, or null when it has none this reader understands (zstd-compressed
    /// buffers, unusual vertex formats).</summary>
    public static ModelGeometry Read(byte[] vmdl)
    {
        var blocks = Source2Resource.BlockList(vmdl);
        int Find(string type) => blocks.FindIndex(b => b.type == type);
        object Kv(int index) => index >= 0 && index < blocks.Count && Kv3.IsKv3(vmdl, blocks[index].offset)
            ? Kv3.Read(vmdl, blocks[index].offset, blocks[index].size) : null;

        var ctrl = Kv(Find("CTRL"));
        var data = Kv(Find("DATA"));
        if (ctrl == null) return null;

        // Which meshes the model shows by default: LOD 0 and the default body groups.
        var lodMasks = Kv3.Get(data, "m_refLODGroupMasks");
        var groupMasks = Kv3.Get(data, "m_refMeshGroupMasks");
        ulong defaultGroups = (ulong)Kv3.Long(Kv3.Get(data, "m_nDefaultMeshGroupMask"), -1);
        bool Shown(int meshIndex)
        {
            if (lodMasks is uint[] lm && meshIndex < lm.Length && (lm[meshIndex] & 1) == 0) return false;
            if (groupMasks is ulong[] gm && meshIndex < gm.Length && (gm[meshIndex] & defaultGroups) == 0) return false;
            return true;
        }

        var geo = new ModelGeometry { Min = new Vector3(float.MaxValue), Max = new Vector3(float.MinValue) };
        foreach (var em in Kv3.Arr(ctrl, "embedded_meshes"))
        {
            bool legacy = Kv3.Get(em, "vbib_block") != null;
            int meshIndex = Kv3.Int(em, legacy ? "mesh_index" : "m_nMeshIndex");
            if (!Shown(meshIndex)) continue;
            var mesh = Kv(Kv3.Int(em, legacy ? "data_block" : "m_nDataBlock", -1));
            if (mesh == null) continue;

            List<Buffer> vbs, ibs;
            try
            {
                if (legacy)
                {
                    var vbib = blocks[Kv3.Int(em, "vbib_block")];
                    (vbs, ibs) = ReadVbib(vmdl, vbib.offset);
                }
                else
                {
                    vbs = new(); ibs = new();
                    foreach (var d in Kv3.Arr(em, "m_vertexBuffers")) vbs.Add(BufferFromKv(vmdl, blocks, d, true));
                    foreach (var d in Kv3.Arr(em, "m_indexBuffers")) ibs.Add(BufferFromKv(vmdl, blocks, d, false));
                }
            }
            catch (NotSupportedException) { continue; }

            foreach (var so in Kv3.Arr(mesh, "m_sceneObjects"))
            {
                var mn = Kv3.Vec3(so, "m_vMinBounds");
                var mx = Kv3.Vec3(so, "m_vMaxBounds");
                foreach (var dc in Kv3.Arr(so, "m_drawCalls"))
                {
                    var part = DrawCall(dc, vbs, ibs);
                    if (part == null) continue;
                    geo.Parts.Add(part);
                    geo.Min = Vector3.Min(geo.Min, mn);
                    geo.Max = Vector3.Max(geo.Max, mx);
                }
            }
        }
        if (geo.Parts.Count == 0) return null;
        // Scene object bounds can be loose; the vertices are exact.
        geo.Min = new Vector3(float.MaxValue); geo.Max = new Vector3(float.MinValue);
        foreach (var p in geo.Parts)
            foreach (var v in p.Positions) { geo.Min = Vector3.Min(geo.Min, v); geo.Max = Vector3.Max(geo.Max, v); }
        return geo;
    }

    static ModelPart DrawCall(object dc, List<Buffer> vbs, List<Buffer> ibs)
    {
        var prim = Kv3.Get(dc, "m_nPrimitiveType");
        if (prim is string s && s != "RENDER_PRIM_TRIANGLES") return null;
        var vbRefs = Kv3.Arr(dc, "m_vertexBuffers");
        var ibRef = Kv3.Obj(dc, "m_indexBuffer");
        if (vbRefs.Count == 0 || ibRef == null) return null;
        int vbi = Kv3.Int(vbRefs[0], "m_hBuffer"), ibi = Kv3.Int(ibRef, "m_hBuffer");
        if (vbi < 0 || vbi >= vbs.Count || ibi < 0 || ibi >= ibs.Count) return null;
        var vb = vbs[vbi];
        var ib = ibs[ibi];
        int vbOffset = Kv3.Int(vbRefs[0], "m_nBindOffsetBytes");
        int ibOffset = Kv3.Int(ibRef, "m_nBindOffsetBytes");
        int baseVertex = Kv3.Int(dc, "m_nBaseVertex"), startIndex = Kv3.Int(dc, "m_nStartIndex"), indexCount = Kv3.Int(dc, "m_nIndexCount");

        int pos = -1, uv = -1, uvFormat = 0;
        foreach (var (name, format, offset) in vb.Fields)
        {
            if (name == "POSITION" && pos < 0 && format == 6) pos = offset;
            else if (name == "TEXCOORD" && uv < 0 && format is 16 or 34 or 35 or 37) { uv = offset; uvFormat = format; }
        }
        if (pos < 0) return null;

        // Re-index to just the vertices this draw call uses.
        var remap = new Dictionary<int, int>();
        var positions = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new int[indexCount];
        int first = startIndex + ibOffset / ib.Stride;
        for (int k = 0; k < indexCount; k++)
        {
            int at = (first + k) * ib.Stride;
            if (at + ib.Stride > ib.Data.Length) return null;
            int v = (ib.Stride == 2 ? BitConverter.ToUInt16(ib.Data, at) : (int)BitConverter.ToUInt32(ib.Data, at)) + baseVertex;
            if (!remap.TryGetValue(v, out int nv))
            {
                int o = vbOffset + v * vb.Stride;
                if (o + vb.Stride > vb.Data.Length) return null;
                nv = remap[v] = positions.Count;
                positions.Add(new Vector3(BitConverter.ToSingle(vb.Data, o + pos), BitConverter.ToSingle(vb.Data, o + pos + 4), BitConverter.ToSingle(vb.Data, o + pos + 8)));
                uvs.Add(uv < 0 ? default : ReadUv(vb.Data, o + uv, uvFormat));
            }
            indices[k] = nv;
        }
        return new ModelPart { Material = Kv3.String(dc, "m_material") ?? Kv3.String(dc, "m_pMaterial") ?? "", Positions = positions.ToArray(), Uvs = uvs.ToArray(), Indices = indices };
    }

    static Vector2 ReadUv(byte[] d, int o, int format) => format switch
    {
        16 => new Vector2(BitConverter.ToSingle(d, o), BitConverter.ToSingle(d, o + 4)),
        34 => new Vector2((float)BitConverter.ToHalf(d, o), (float)BitConverter.ToHalf(d, o + 2)),
        35 => new Vector2(BitConverter.ToUInt16(d, o) / 65535f, BitConverter.ToUInt16(d, o + 2) / 65535f),
        _ => new Vector2(BitConverter.ToInt16(d, o) / 32767f, BitConverter.ToInt16(d, o + 2) / 32767f),
    };

    /// <summary>A VBIB / MBUF block: vertex and index buffer descriptors, each with its layout and data.</summary>
    static (List<Buffer>, List<Buffer>) ReadVbib(byte[] b, int start)
    {
        uint vbOffset = BitConverter.ToUInt32(b, start), vbCount = BitConverter.ToUInt32(b, start + 4);
        uint ibOffset = BitConverter.ToUInt32(b, start + 8), ibCount = BitConverter.ToUInt32(b, start + 12);
        var vbs = new List<Buffer>();
        var ibs = new List<Buffer>();
        for (int i = 0; i < vbCount; i++) vbs.Add(ReadDiskBuffer(b, start + (int)vbOffset + 24 * i, true));
        for (int i = 0; i < ibCount; i++) ibs.Add(ReadDiskBuffer(b, start + 8 + (int)ibOffset + 24 * i, false));
        return (vbs, ibs);
    }

    static Buffer ReadDiskBuffer(byte[] b, int p, bool vertex)
    {
        var buf = new Buffer { Count = (int)BitConverter.ToUInt32(b, p) };
        int size = BitConverter.ToInt32(b, p + 4);
        buf.Stride = size & 0x3FFFFFF;
        bool meshopt = (size & 0x4000000) == 0, zstd = (size & 0x8000000) != 0;
        int refA = p + 8;
        int attrOffset = (int)BitConverter.ToUInt32(b, refA), attrCount = (int)BitConverter.ToUInt32(b, refA + 4);
        int refB = p + 16;
        int dataOffset = (int)BitConverter.ToUInt32(b, refB), stored = BitConverter.ToInt32(b, refB + 4);
        for (int i = 0; i < attrCount; i++)
        {
            int a = refA + attrOffset + 56 * i;
            int end = Array.IndexOf(b, (byte)0, a, 32);
            var name = Encoding.ASCII.GetString(b, a, (end < 0 ? a + 32 : end) - a).ToUpperInvariant();
            buf.Fields.Add((name, (int)BitConverter.ToUInt32(b, a + 36), (int)BitConverter.ToUInt32(b, a + 40)));
        }
        buf.Data = Decode(buf, b.AsSpan(refB + dataOffset, stored), vertex, meshopt, zstd);
        return buf;
    }

    static Buffer BufferFromKv(byte[] b, List<(string type, int offset, int size)> blocks, object d, bool vertex)
    {
        var buf = new Buffer { Count = Kv3.Int(d, "m_nElementCount"), Stride = Kv3.Int(d, "m_nElementSizeInBytes") };
        foreach (var f in Kv3.Arr(d, "m_inputLayoutFields"))
        {
            var n = Kv3.Get(f, "m_pSemanticName");
            string name = n is string s ? s : n is byte[] bytes ? Encoding.ASCII.GetString(bytes).TrimEnd('\0') : "";
            buf.Fields.Add((name.ToUpperInvariant(), Kv3.Int(f, "m_Format"), Kv3.Int(f, "m_nOffset")));
        }
        if (Kv3.Get(d, "m_pData") is byte[] inline)
        {
            buf.Data = inline.Length == buf.Count * buf.Stride ? inline : Decode(buf, inline, vertex, true, false);
            return buf;
        }
        int bi = Kv3.Int(d, "m_nBlockIndex", -1);
        if (bi < 0 || bi >= blocks.Count) throw new NotSupportedException("Mesh buffer block missing");
        if (Kv3.Long(Kv3.Get(d, "m_bMeshoptIndexSequence")) != 0 || Kv3.Long(Kv3.Get(d, "m_bCompressedZ3")) != 0)
            throw new NotSupportedException("Mesh buffer codec");
        bool meshopt = Kv3.Long(Kv3.Get(d, "m_bMeshoptCompressed")) != 0, zstd = Kv3.Long(Kv3.Get(d, "m_bCompressedZSTD")) != 0;
        buf.Data = Decode(buf, b.AsSpan(blocks[bi].offset, blocks[bi].size), vertex, meshopt, zstd);
        return buf;
    }

    static byte[] Decode(Buffer buf, ReadOnlySpan<byte> stored, bool vertex, bool meshopt, bool zstd)
    {
        int raw = buf.Count * buf.Stride;
        if (zstd) throw new NotSupportedException("zstd mesh buffer");
        if (!meshopt || stored.Length >= raw) return stored.Length >= raw ? stored[..raw].ToArray() : throw new NotSupportedException("Short mesh buffer");
        if (vertex) return Meshopt.DecodeVertexBuffer(buf.Count, buf.Stride, stored);
        var idx = Meshopt.DecodeIndexBuffer(buf.Count, stored);
        // Keep the stored index width so draw calls' byte offsets still apply.
        var outBytes = new byte[raw];
        if (buf.Stride == 2) for (int i = 0; i < idx.Length; i++) BitConverter.TryWriteBytes(outBytes.AsSpan(2 * i), (ushort)idx[i]);
        else System.Buffer.BlockCopy(idx, 0, outBytes, 0, raw);
        return outBytes;
    }
}
