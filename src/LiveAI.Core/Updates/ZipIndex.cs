using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace LiveAI.Core.Updates;

/// <summary>One file in the package, as its central-directory record describes it.</summary>
public sealed record ZipEntry(string Name, ushort Method, long CompressedSize, long Size, long HeaderOffset)
{
    public const ushort Stored = 0;
    public const ushort Deflate = 8;
}

/// <summary>
/// The package's own index, read from the end of the file. A zip keeps a central directory last, so a
/// single range request over the tail is enough to learn where every file in the package sits — and
/// each file is compressed on its own, so one can be read without the rest.
/// </summary>
public sealed class ZipIndex
{
    /// <summary>
    /// How much of the end to ask for. It only has to cover the central directory — LiveAI's ~375 files
    /// need about 45 KB — and a package with far more files costs one more request rather than a bigger
    /// one every time, which matters because this is paid on top of the files actually being fetched.
    /// </summary>
    public const int TailBytes = 256 * 1024;

    private const uint EndOfCentralDirectory = 0x06054b50;
    private const uint Zip64EndLocator = 0x07064b50;
    private const uint Zip64End = 0x06064b50;
    private const uint CentralFileHeader = 0x02014b50;
    private const uint LocalFileHeader = 0x04034b50;

    private ZipIndex(IReadOnlyList<ZipEntry> entries, long centralDirectoryOffset)
    {
        Entries = entries;
        CentralDirectoryOffset = centralDirectoryOffset;
    }

    /// <summary>In the order they are stored, which is the order the build wrote them.</summary>
    public IReadOnlyList<ZipEntry> Entries { get; }

    public long CentralDirectoryOffset { get; }

    public ZipEntry? Find(string name) =>
        Entries.FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));

    public static async Task<ZipIndex> ReadAsync(IRemoteFile file, CancellationToken token = default)
    {
        var tailLength = (int)Math.Min(TailBytes, file.Length);
        var tailStart = file.Length - tailLength;
        var tail = await file.ReadAsync(tailStart, tailLength, token).ConfigureAwait(false);

        var end = FindFromEnd(tail, EndOfCentralDirectory)
                  ?? throw new RangeUpdateException("The package does not end in a zip index.");

        var count = (long)BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10));
        var size = (long)BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 12));
        var offset = (long)BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));

        // Over 65535 entries or 4 GB, the real numbers are in the zip64 index.
        if (count == 0xFFFF || size == 0xFFFFFFFF || offset == 0xFFFFFFFF)
        {
            var locator = FindFromEnd(tail, Zip64EndLocator)
                          ?? throw new RangeUpdateException("The package needs a zip64 index and has none.");
            var zip64Offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(locator + 8));
            var zip64 = zip64Offset >= tailStart
                ? tail.AsSpan((int)(zip64Offset - tailStart), 56).ToArray()
                : await file.ReadAsync(zip64Offset, 56, token).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(zip64) != Zip64End)
                throw new RangeUpdateException("The package's zip64 index is not where it says it is.");
            count = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64.AsSpan(32));
            size = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64.AsSpan(40));
            offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64.AsSpan(48));
        }

        if (size <= 0 || offset < 0 || offset + size > file.Length)
            throw new RangeUpdateException("The package's index points outside the file.");

        // Usually already in the tail; a package with very many files needs one more request.
        var directory = offset >= tailStart
            ? tail.AsSpan((int)(offset - tailStart), (int)size).ToArray()
            : await file.ReadAsync(offset, (int)size, token).ConfigureAwait(false);

        return new ZipIndex(ParseDirectory(directory, count), offset);
    }

    private static List<ZipEntry> ParseDirectory(byte[] directory, long count)
    {
        var entries = new List<ZipEntry>((int)Math.Min(count, 100_000));
        var position = 0;
        while (position + 46 <= directory.Length && BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(position)) == CentralFileHeader)
        {
            var method = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(position + 10));
            long compressed = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(position + 20));
            long size = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(position + 24));
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(position + 28));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(position + 30));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(position + 32));
            long headerOffset = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(position + 42));

            var name = Encoding.UTF8.GetString(directory, position + 46, nameLength).Replace('\\', '/');
            var extra = directory.AsSpan(position + 46 + nameLength, extraLength);
            ReadZip64Extra(extra, ref size, ref compressed, ref headerOffset);

            // Directory entries are stored as names ending in "/" with no content.
            if (!name.EndsWith('/')) entries.Add(new ZipEntry(name, method, compressed, size, headerOffset));
            position += 46 + nameLength + extraLength + commentLength;
        }

        if (entries.Count == 0) throw new RangeUpdateException("The package's index lists no files.");
        return entries;
    }

    /// <summary>Field 0x0001 carries the sizes and the offset that did not fit in 32 bits.</summary>
    private static void ReadZip64Extra(ReadOnlySpan<byte> extra, ref long size, ref long compressed, ref long headerOffset)
    {
        var position = 0;
        while (position + 4 <= extra.Length)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(extra[position..]);
            var length = BinaryPrimitives.ReadUInt16LittleEndian(extra[(position + 2)..]);
            if (position + 4 + length > extra.Length) return;
            if (id == 0x0001)
            {
                var field = extra.Slice(position + 4, length);
                var read = 0;
                // Only the values that were 0xFFFFFFFF are present, in this order.
                if (size == 0xFFFFFFFF && read + 8 <= field.Length) { size = (long)BinaryPrimitives.ReadUInt64LittleEndian(field[read..]); read += 8; }
                if (compressed == 0xFFFFFFFF && read + 8 <= field.Length) { compressed = (long)BinaryPrimitives.ReadUInt64LittleEndian(field[read..]); read += 8; }
                if (headerOffset == 0xFFFFFFFF && read + 8 <= field.Length) headerOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(field[read..]);
                return;
            }
            position += 4 + length;
        }
    }

    private static int? FindFromEnd(byte[] buffer, uint signature)
    {
        Span<byte> wanted = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(wanted, signature);
        for (var position = buffer.Length - 4; position >= 0; position--)
            if (buffer.AsSpan(position, 4).SequenceEqual(wanted)) return position;
        return null;
    }

    /// <summary>
    /// Where an entry's bytes end: the next entry's header, or the start of the index for the last one.
    /// Fetching a whole entry region needs no guess about the length of its local header.
    /// </summary>
    public long RegionEnd(int index) =>
        index + 1 < Entries.Count ? Entries[index + 1].HeaderOffset : CentralDirectoryOffset;

    /// <summary>
    /// Writes an entry out of a stream standing at its local header, and returns how many bytes of the
    /// stream that took. The local header is read for the length of its name and extra field, which the
    /// central directory's copy of them may differ from, so the count cannot be worked out in advance.
    /// </summary>
    public static long WriteEntry(ZipEntry entry, Stream region, Stream destination)
    {
        var header = new byte[30];
        region.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != LocalFileHeader)
            throw new RangeUpdateException($"The package has no file header where {entry.Name} should start.");

        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26));
        var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
        Skip(region, nameLength + extraLength);

        switch (entry.Method)
        {
            case ZipEntry.Stored:
                Copy(region, destination, entry.CompressedSize);
                break;
            case ZipEntry.Deflate:
                // Reads exactly the entry's compressed bytes and leaves the region open, so the caller
                // can read the next entry from it.
                var limited = new LimitedStream(region, entry.CompressedSize);
                using (var deflate = new DeflateStream(limited, CompressionMode.Decompress, leaveOpen: true))
                {
                    deflate.CopyTo(destination);
                }
                // The decompressor stops at the end of the deflate stream, which may be a few bytes
                // before the end of the entry's data; read the rest so the region stands at the next entry.
                Copy(region, Stream.Null, entry.CompressedSize - limited.Position);
                break;
            default:
                throw new RangeUpdateException($"{entry.Name} is compressed in a way LiveAI cannot read ({entry.Method}).");
        }

        return 30 + nameLength + extraLength + entry.CompressedSize;
    }

    private static void Skip(Stream stream, int count)
    {
        var buffer = new byte[Math.Min(count, 4096)];
        while (count > 0)
        {
            var read = stream.Read(buffer, 0, Math.Min(buffer.Length, count));
            if (read <= 0) throw new RangeUpdateException("The package's file header ended early.");
            count -= read;
        }
    }

    private static void Copy(Stream from, Stream to, long count)
    {
        if (count <= 0) return;
        var buffer = new byte[1 << 16];
        while (count > 0)
        {
            var read = from.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read <= 0) throw new RangeUpdateException("The package's file ended early.");
            to.Write(buffer, 0, read);
            count -= read;
        }
    }

    /// <summary>The next <paramref name="count"/> bytes of a stream, so one entry stops where it ends.</summary>
    private sealed class LimitedStream(Stream inner, long count) : Stream
    {
        private readonly long _count = count;
        private long _left = count;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _count;
        public override long Position { get => _count - _left; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int size) => Read(buffer.AsSpan(offset, size));

        public override int Read(Span<byte> buffer)
        {
            if (_left <= 0) return 0;
            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
            _left -= read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int size) => throw new NotSupportedException();
    }
}
