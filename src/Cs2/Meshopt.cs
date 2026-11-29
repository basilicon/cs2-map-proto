using System;
using System.Numerics;

namespace Cs2MapProto.Cs2;

/// <summary>Decoders for meshoptimizer's vertex and index buffer codecs (versions 0 and 1), which compiled
/// Source 2 meshes use. Scalar port of meshoptimizer's vertexcodec / indexcodec, as in ValveResourceFormat (MIT).</summary>
public static class Meshopt
{
    // ------------------------------------------------------------------ vertices

    const int VertexBlockSizeBytes = 8192, VertexBlockMaxSize = 256, ByteGroupSize = 16, ByteGroupDecodeLimit = 24;
    static readonly int[] BitsV0 = { 0, 2, 4, 8 };
    static readonly int[] BitsV1 = { 0, 1, 2, 4, 8 };

    public static byte[] DecodeVertexBuffer(int vertexCount, int vertexSize, ReadOnlySpan<byte> buffer)
    {
        if (vertexSize <= 0 || vertexSize > 256 || vertexSize % 4 != 0) throw new ArgumentException("Bad vertex size");
        if (buffer.Length < 1 || (buffer[0] & 0xF0) != 0xA0) throw new ArgumentException("Not a meshopt vertex buffer");
        int version = buffer[0] & 0x0F;
        if (version > 1) throw new ArgumentException($"Vertex codec version {version}");
        buffer = buffer[1..];

        int tailSize = vertexSize + (version == 0 ? 0 : vertexSize / 4);
        int tailSizePad = Math.Max(tailSize, version == 0 ? 32 : 24);
        if (buffer.Length < tailSizePad) throw new ArgumentException("Vertex buffer too short");

        var result = new byte[vertexCount * vertexSize];
        var lastVertex = buffer.Slice(buffer.Length - tailSize, vertexSize).ToArray();
        var channels = version == 0 ? ReadOnlySpan<byte>.Empty : buffer.Slice(buffer.Length - tailSize + vertexSize, vertexSize / 4);
        int blockSize = Math.Min((VertexBlockSizeBytes / vertexSize) & ~(ByteGroupSize - 1), VertexBlockMaxSize);

        var scratch = new byte[VertexBlockMaxSize * 4];
        var transposed = new byte[VertexBlockSizeBytes];
        for (int offset = 0; offset < vertexCount; offset += blockSize)
        {
            int count = Math.Min(blockSize, vertexCount - offset);
            buffer = DecodeVertexBlock(buffer, result.AsSpan(offset * vertexSize), count, vertexSize, lastVertex, channels, version, scratch, transposed);
        }
        if (buffer.Length != tailSizePad) throw new ArgumentException("Vertex buffer tail size mismatch");
        return result;
    }

    static ReadOnlySpan<byte> DecodeVertexBlock(ReadOnlySpan<byte> data, Span<byte> vertexData, int vertexCount, int vertexSize,
        byte[] lastVertex, ReadOnlySpan<byte> channels, int version, byte[] buffer, byte[] transposed)
    {
        int aligned = (vertexCount + ByteGroupSize - 1) & ~(ByteGroupSize - 1);
        int controlSize = version == 0 ? 0 : vertexSize / 4;
        if (data.Length < controlSize) throw new InvalidOperationException("Vertex block too short");
        var control = data[..controlSize];
        data = data[controlSize..];

        for (int k = 0; k < vertexSize; k += 4)
        {
            byte ctrlByte = version == 0 ? (byte)0 : control[k / 4];
            for (int j = 0; j < 4; j++)
            {
                int ctrl = (ctrlByte >> (j * 2)) & 3;
                var lane = buffer.AsSpan(j * vertexCount);
                if (ctrl == 3)
                {
                    if (data.Length < vertexCount) throw new InvalidOperationException("Vertex block too short");
                    data[..vertexCount].CopyTo(lane);
                    data = data[vertexCount..];
                }
                else if (ctrl == 2) lane[..vertexCount].Clear();
                else data = DecodeBytes(data, lane[..aligned], version == 0 ? BitsV0 : BitsV1.AsSpan(ctrl));
            }

            int channel = version == 0 ? 0 : channels[k / 4];
            switch (channel & 3)
            {
                case 0: DecodeDeltas(1, buffer, transposed.AsSpan(k), vertexCount, vertexSize, lastVertex.AsSpan(k), 0); break;
                case 1: DecodeDeltas(2, buffer, transposed.AsSpan(k), vertexCount, vertexSize, lastVertex.AsSpan(k), 0); break;
                case 2: DecodeDeltas(4, buffer, transposed.AsSpan(k), vertexCount, vertexSize, lastVertex.AsSpan(k), (32 - (channel >> 4)) & 31); break;
                default: throw new InvalidOperationException("Bad vertex channel");
            }
        }

        transposed.AsSpan(0, vertexCount * vertexSize).CopyTo(vertexData);
        transposed.AsSpan(vertexSize * (vertexCount - 1), vertexSize).CopyTo(lastVertex);
        return data;
    }

    static ReadOnlySpan<byte> DecodeBytes(ReadOnlySpan<byte> data, Span<byte> buffer, ReadOnlySpan<int> bits)
    {
        int headerSize = (buffer.Length / ByteGroupSize + 3) / 4;
        if (data.Length < headerSize) throw new InvalidOperationException("Vertex data too short");
        var header = data[..headerSize];
        data = data[headerSize..];
        for (int i = 0; i < buffer.Length; i += ByteGroupSize)
        {
            if (data.Length < ByteGroupDecodeLimit) throw new InvalidOperationException("Vertex data too short");
            int g = i / ByteGroupSize;
            int bitsk = (header[g / 4] >> ((g % 4) * 2)) & 3;
            data = DecodeBytesGroup(data, buffer[i..], bits[bitsk]);
        }
        return data;
    }

    static ReadOnlySpan<byte> DecodeBytesGroup(ReadOnlySpan<byte> data, Span<byte> buffer, int bits)
    {
        if (bits == 0) { buffer[..ByteGroupSize].Clear(); return data; }
        if (bits == 8) { data[..ByteGroupSize].CopyTo(buffer); return data[ByteGroupSize..]; }

        // 16 values of `bits` bits, packed high bits first; an all-ones value means "the next extra byte".
        int perByte = 8 / bits, headerBytes = ByteGroupSize / perByte, extra = headerBytes, sentinel = (1 << bits) - 1;
        for (int h = 0; h < headerBytes; h++)
        {
            int b = data[h];
            // Version 1's 1-bit groups store each byte's bits in reverse.
            if (bits == 1) b = (byte)((((ulong)b * 0x80200802UL) & 0x0884422110UL) * 0x0101010101UL >> 32);
            for (int k = 0; k < perByte; k++)
            {
                int enc = (b >> (8 - bits)) & sentinel;
                b = (b << bits) & 0xFF;
                buffer[h * perByte + k] = enc == sentinel ? data[extra++] : (byte)enc;
            }
        }
        return data[extra..];
    }

    static void DecodeDeltas(int size, byte[] buffer, Span<byte> transposed, int vertexCount, int vertexSize, ReadOnlySpan<byte> lastVertex, int rot)
    {
        int at = 0;
        for (int k = 0; k < 4; k += size)
        {
            int vo = k;
            uint p = lastVertex[0];
            for (int j = 1; j < size; j++) p |= (uint)lastVertex[j] << (8 * j);
            for (int i = 0; i < vertexCount; i++)
            {
                uint v = buffer[at + i];
                for (int j = 1; j < size; j++) v |= (uint)buffer[at + i + vertexCount * j] << (8 * j);
                v = size switch
                {
                    1 => (uint)(byte)(((byte)(0 - (v & 1)) ^ ((byte)v >> 1)) + p),
                    2 => (uint)(ushort)(((ushort)(0 - (v & 1)) ^ ((ushort)v >> 1)) + p),
                    _ => BitOperations.RotateLeft(v, rot) ^ p,
                };
                for (int j = 0; j < size; j++) transposed[vo + j] = (byte)(v >> (j * 8));
                p = v;
                vo += vertexSize;
            }
            at += vertexCount * size;
            lastVertex = lastVertex[size..];
        }
    }

    // ------------------------------------------------------------------ indices

    static uint DecodeVByte(ReadOnlySpan<byte> data, ref int pos)
    {
        uint lead = data[pos++];
        if (lead < 128) return lead;
        uint result = lead & 127;
        int shift = 7;
        for (int i = 0; i < 4; i++)
        {
            uint group = data[pos++];
            result |= (group & 127) << shift;
            shift += 7;
            if (group < 128) break;
        }
        return result;
    }

    static uint DecodeIndex(ReadOnlySpan<byte> data, uint last, ref int pos)
    {
        uint v = DecodeVByte(data, ref pos);
        return last + (uint)((v >> 1) ^ -(int)(v & 1));
    }

    /// <summary>Decodes a meshopt index buffer to 32-bit indices.</summary>
    public static uint[] DecodeIndexBuffer(int indexCount, ReadOnlySpan<byte> buffer)
    {
        if (indexCount % 3 != 0) throw new ArgumentException("Index count not a multiple of 3");
        int dataOffset = 1 + indexCount / 3;
        if (buffer.Length < dataOffset + 16 || (buffer[0] & 0xF0) != 0xE0) throw new ArgumentException("Not a meshopt index buffer");
        int version = buffer[0] & 0x0F;
        if (version > 1) throw new ArgumentException($"Index codec version {version}");

        Span<uint> edgeA = stackalloc uint[16], edgeB = stackalloc uint[16], vfifo = stackalloc uint[16];
        int eo = 0, vo = 0;
        uint next = 0, last = 0;
        int fecmax = version >= 1 ? 13 : 15;
        var code = buffer[1..dataOffset];
        var data = buffer[dataOffset..];
        int pos = 0, safeEnd = data.Length - 16;
        var codeaux = data[safeEnd..];
        var outIdx = new uint[indexCount];
        int w = 0;

        void PushEdge(Span<uint> ea, Span<uint> eb, uint a, uint b) { ea[eo] = a; eb[eo] = b; eo = (eo + 1) & 15; }
        void PushVertex(Span<uint> f, uint v, bool cond = true) { f[vo] = v; vo = (vo + (cond ? 1 : 0)) & 15; }

        foreach (byte codetri in code)
        {
            if (codetri < 0xF0)
            {
                int fe = codetri >> 4;
                uint a = edgeA[(eo - 1 - fe) & 15], b = edgeB[(eo - 1 - fe) & 15], c;
                int fec = codetri & 15;
                if (fec < fecmax)
                {
                    uint cf = vfifo[(vo - 1 - fec) & 15];
                    c = fec == 0 ? next : cf;
                    if (fec == 0) next++;
                    PushVertex(vfifo, c, fec == 0);
                }
                else
                {
                    if (pos > safeEnd) throw new InvalidOperationException("Index data truncated");
                    last = c = fec != 15 ? last + (uint)(fec * 2 - 27) : DecodeIndex(data, last, ref pos);
                    PushVertex(vfifo, c);
                }
                PushEdge(edgeA, edgeB, c, b);
                PushEdge(edgeA, edgeB, a, c);
                outIdx[w++] = a; outIdx[w++] = b; outIdx[w++] = c;
            }
            else if (codetri < 0xFE)
            {
                byte aux = codeaux[codetri & 15];
                int feb = aux >> 4, fec = aux & 15;
                uint a = next++;
                uint bf = vfifo[(vo - feb) & 15];
                uint b = feb == 0 ? next : bf;
                if (feb == 0) next++;
                uint cf = vfifo[(vo - fec) & 15];
                uint c = fec == 0 ? next : cf;
                if (fec == 0) next++;
                outIdx[w++] = a; outIdx[w++] = b; outIdx[w++] = c;
                PushVertex(vfifo, a);
                PushVertex(vfifo, b, feb == 0);
                PushVertex(vfifo, c, fec == 0);
                PushEdge(edgeA, edgeB, b, a);
                PushEdge(edgeA, edgeB, c, b);
                PushEdge(edgeA, edgeB, a, c);
            }
            else
            {
                if (pos > safeEnd) throw new InvalidOperationException("Index data truncated");
                byte aux = data[pos++];
                int fea = codetri == 0xFE ? 0 : 15, feb = aux >> 4, fec = aux & 15;
                if (aux == 0) next = 0;
                uint a = fea == 0 ? next++ : 0;
                uint b = feb == 0 ? next++ : vfifo[(vo - feb) & 15];
                uint c = fec == 0 ? next++ : vfifo[(vo - fec) & 15];
                if (fea == 15) last = a = DecodeIndex(data, last, ref pos);
                if (feb == 15) last = b = DecodeIndex(data, last, ref pos);
                if (fec == 15) last = c = DecodeIndex(data, last, ref pos);
                outIdx[w++] = a; outIdx[w++] = b; outIdx[w++] = c;
                PushVertex(vfifo, a);
                PushVertex(vfifo, b, feb == 0 || feb == 15);
                PushVertex(vfifo, c, fec == 0 || fec == 15);
                PushEdge(edgeA, edgeB, b, a);
                PushEdge(edgeA, edgeB, c, b);
                PushEdge(edgeA, edgeB, a, c);
            }
        }
        if (pos != safeEnd) throw new InvalidOperationException("Index data malformed");
        return outIdx;
    }
}
