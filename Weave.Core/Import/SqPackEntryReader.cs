using System.Buffers.Binary;
using System.IO.Compression;

namespace Weave.Core.Import;

public sealed class SqPackEntryReader(Stream source, ImportLimits? limits = null)
{
    private readonly ImportLimits limits = limits ?? new();
    private readonly byte[] buffer = new byte[128 * 1024];
    private long start;
    private long end;
    private long rawSize;
    private Stream output = Stream.Null;
    private CancellationToken token;

    public long Extract(long offset, long packedSize, Stream destination, CancellationToken cancellationToken = default, long? maximumBytes = null)
    {
        if (!source.CanRead || !source.CanSeek || !destination.CanWrite || !destination.CanSeek || destination.Length != 0)
            throw new ArgumentException("SqPack extraction requires a seekable source and an empty seekable destination.");
        if (offset < 0 || packedSize < 0 || offset > source.Length - 24 || packedSize > source.Length - offset)
            throw new InvalidDataException("Invalid SqPack entry range.");
        start = offset; end = packedSize == 0 ? source.Length : checked(offset + packedSize); output = destination; token = cancellationToken;
        var info = Read(offset, 24); var headerSize = U32(info, 0); var type = U32(info, 4); rawSize = U32(info, 8);
        if (headerSize < 24 || headerSize > end - start || rawSize > limits.MaxAssetBytes || rawSize > (maximumBytes ?? long.MaxValue))
            throw new InvalidDataException("Invalid SqPack file size.");
        var dataStart = checked(start + headerSize);
        output.Position = 0;
        switch (type)
        {
            case 1: throw new InvalidDataException("SqPack entry is empty.");
            case 2: Standard(info, dataStart, headerSize); break;
            case 3: Model(dataStart, headerSize); break;
            case 4: Texture(info, dataStart, headerSize); break;
            default: throw new NotSupportedException($"Unsupported SqPack file type {type}.");
        }
        if (output.Length != rawSize) throw new InvalidDataException("SqPack decoded size differs from its header.");
        return rawSize;
    }

    private void Standard(byte[] info, long dataStart, uint headerSize)
    {
        var count = U32(info, 20); HeaderRange(24, checked(count * 8L), headerSize);
        for (var i = 0L; i < count; i++)
        {
            var block = Read(start + 24 + 8 * i, 8);
            Block(checked(dataStart + U32(block, 0)));
        }
    }

    private void Model(long dataStart, uint headerSize)
    {
        HeaderRange(0, 208, headerSize); var model = Read(start, 208);
        var total = U16(model, 178) + U16(model, 180);
        for (var i = 0; i < 3; i++) total += U16(model, 182 + 2 * i) + U16(model, 188 + 2 * i) + U16(model, 194 + 2 * i);
        HeaderRange(208, total * 2L, headerSize);
        Write(new byte[0x44]);
        long Region(uint offset, ushort index, ushort count)
        {
            if (index + count > total) throw new InvalidDataException("Invalid model block index.");
            var before = output.Position; var position = checked(dataStart + offset);
            for (var i = 0; i < count; i++)
            {
                var stride = U16(Read(start + 208 + 2L * (index + i), 2), 0);
                var consumed = Block(position);
                if (stride < consumed) throw new InvalidDataException("Model block stride is shorter than its data.");
                position = checked(position + stride);
            }
            return output.Position - before;
        }
        var stackSize = Region(U32(model, 112), U16(model, 156), U16(model, 178));
        var runtimeSize = Region(U32(model, 116), U16(model, 158), U16(model, 180));
        var vertices = new uint[3]; var indices = new uint[3]; var vertexSizes = new uint[3]; var indexSizes = new uint[3];
        for (var i = 0; i < 3; i++)
        {
            if (U16(model, 182 + 2 * i) != 0) vertices[i] = checked((uint)output.Position);
            vertexSizes[i] = checked((uint)Region(U32(model, 120 + 4 * i), U16(model, 160 + 2 * i), U16(model, 182 + 2 * i)));
            Region(U32(model, 132 + 4 * i), U16(model, 166 + 2 * i), U16(model, 188 + 2 * i));
            if (U16(model, 194 + 2 * i) != 0) indices[i] = checked((uint)output.Position);
            indexSizes[i] = checked((uint)Region(U32(model, 144 + 4 * i), U16(model, 172 + 2 * i), U16(model, 194 + 2 * i)));
        }
        var header = new byte[0x44]; Put32(header, 0, U32(model, 20)); Put32(header, 4, checked((uint)stackSize)); Put32(header, 8, checked((uint)runtimeSize));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), U16(model, 200)); BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), U16(model, 202));
        for (var i = 0; i < 3; i++)
        {
            Put32(header, 16 + 4 * i, vertices[i]); Put32(header, 28 + 4 * i, indices[i]);
            Put32(header, 40 + 4 * i, vertexSizes[i]); Put32(header, 52 + 4 * i, indexSizes[i]);
        }
        model.AsSpan(204, 3).CopyTo(header.AsSpan(64));
        output.Position = 0; Write(header); output.Position = output.Length;
    }

    private void Texture(byte[] info, long dataStart, uint headerSize)
    {
        var count = U32(info, 20); HeaderRange(24, count * 20L, headerSize);
        if (count == 0) return;
        var first = Read(start + 24, 20); var prefix = U32(first, 0);
        Copy(dataStart, prefix);
        var stridesStart = 24 + count * 20L;
        for (var i = 0L; i < count; i++)
        {
            var lod = Read(start + 24 + 20 * i, 20);
            if (U32(lod, 4) == 0) continue;
            var blockIndex = U32(lod, 12); var blocks = U32(lod, 16);
            HeaderRange(stridesStart + blockIndex * 2L, blocks * 2L, headerSize);
            var position = checked(dataStart + U32(lod, 0)); var before = output.Position;
            for (var j = 0L; j < blocks; j++)
            {
                var stride = U16(Read(start + stridesStart + 2 * (blockIndex + j), 2), 0);
                var consumed = Block(position);
                if (stride < consumed) throw new InvalidDataException("Texture block stride is shorter than its data.");
                position = checked(position + stride);
            }
            if (output.Position - before != U32(lod, 8)) throw new InvalidDataException("Texture LOD decoded size differs from its header.");
        }
    }

    private long Block(long position)
    {
        token.ThrowIfCancellationRequested();
        var header = Read(position, 16);
        if (U32(header, 0) != 16) throw new InvalidDataException("Unsupported SqPack block header size.");
        var packed = U32(header, 8); var unpacked = U32(header, 12);
        if (unpacked > rawSize - output.Position) throw new InvalidDataException("SqPack block exceeds its decoded file size.");
        var size = packed == 32000 ? unpacked : packed;
        Range(position + 16, size);
        if (packed == 32000) Copy(position + 16, size);
        else
        {
            using var segment = new SegmentStream(source, position + 16, size);
            using var deflate = new DeflateStream(segment, CompressionMode.Decompress);
            long decoded = 0; int read;
            while ((read = deflate.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested(); decoded = checked(decoded + read);
                if (decoded > unpacked) throw new InvalidDataException("SqPack block expands beyond its declared size.");
                Write(buffer.AsSpan(0, read));
            }
            if (decoded != unpacked) throw new InvalidDataException("Truncated SqPack block.");
        }
        return 16 + size;
    }

    private void Copy(long offset, long count)
    {
        Range(offset, count); source.Position = offset;
        while (count > 0)
        {
            token.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read == 0) throw new EndOfStreamException();
            Write(buffer.AsSpan(0, read)); count -= read;
        }
    }
    private void Write(ReadOnlySpan<byte> data)
    {
        if (data.Length > rawSize - output.Position) throw new InvalidDataException("SqPack data exceeds its decoded file size.");
        output.Write(data);
    }
    private byte[] Read(long offset, int count)
    {
        token.ThrowIfCancellationRequested(); Range(offset, count); source.Position = offset;
        var bytes = new byte[count]; source.ReadExactly(bytes); return bytes;
    }
    private void Range(long offset, long count)
    {
        if (offset < start || offset > end || count < 0 || count > end - offset) throw new InvalidDataException("SqPack read exceeds its entry range.");
    }
    private static void HeaderRange(long offset, long count, uint size)
    {
        if (offset < 0 || offset > size || count < 0 || count > size - offset) throw new InvalidDataException("SqPack table exceeds its file header.");
    }
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static void Put32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    private sealed class SegmentStream(Stream stream, long offset, long length) : Stream
    {
        private long position;
        public override int Read(byte[] buffer, int offsetInBuffer, int count) => Read(buffer.AsSpan(offsetInBuffer, count));
        public override int Read(Span<byte> buffer)
        {
            stream.Position = offset + position;
            var read = stream.Read(buffer[..(int)Math.Min(buffer.Length, length - position)]); position += read; return read;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
