using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;

namespace XASweep.Core;

public static class ArchiveInspector
{
    public static string InventoryFingerprint(string path, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var stream = PathSafety.OpenRead(path);
        ValidateCentralDirectory(stream, cancellation);
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count == 0 || archive.Entries.Count > 20000) throw new IOException("ZIP inventory is empty or exceeds the 20,000-entry review limit.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in archive.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            // Central-directory metadata only: never extract or decompress an untrusted archive.
            // CRC equivalence is a review signal, never cleanup authorization.
            var name = Encoding.UTF8.GetBytes(entry.FullName);
            hash.AppendData(BitConverter.GetBytes(name.Length));
            hash.AppendData(name);
            hash.AppendData(BitConverter.GetBytes(entry.Length));
            hash.AppendData(BitConverter.GetBytes(entry.Crc32));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void ValidateCentralDirectory(Stream stream, CancellationToken cancellation)
    {
        // Bound metadata before ZipArchive materializes its entry collection. No payload is read.
        if (stream.Length < 22) throw new InvalidDataException("ZIP end record is missing.");
        var tail = new byte[(int)Math.Min(stream.Length, 65557)];
        stream.Position = stream.Length - tail.Length;
        stream.ReadExactly(tail);
        var end = -1;
        for (var offset = tail.Length - 22; offset >= 0; offset--)
        {
            cancellation.ThrowIfCancellationRequested();
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(offset, 4)) == 0x06054b50 && offset + 22 + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(offset + 20, 2)) == tail.Length)
            { end = offset; break; }
        }
        if (end < 0) throw new InvalidDataException("ZIP end record is missing or trailing data is unsupported.");
        var record = tail.AsSpan(end, 22);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
        var start = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
        if (count == ushort.MaxValue || size == uint.MaxValue || start == uint.MaxValue) throw new IOException("ZIP64 metadata is outside the bounded ZIP review format.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(record[4..]) != 0 || BinaryPrimitives.ReadUInt16LittleEndian(record[6..]) != 0 || BinaryPrimitives.ReadUInt16LittleEndian(record[8..]) != count)
            throw new IOException("Multi-volume ZIP metadata is unsupported.");
        if (count is 0 or > 20000 || size > 16 * 1024 * 1024 || (long)start + size > stream.Length - tail.Length + end)
            throw new IOException("ZIP inventory exceeds the 20,000-entry / 16 MiB metadata limit or has invalid bounds.");
        stream.Position = start;
        var limit = (long)start + size;
        Span<byte> header = stackalloc byte[46];
        for (var index = 0; index < count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (stream.Position > limit - header.Length) throw new InvalidDataException("ZIP central-directory entry count is inconsistent.");
            stream.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x02014b50) throw new InvalidDataException("ZIP central-directory entry is invalid.");
            var next = stream.Position + BinaryPrimitives.ReadUInt16LittleEndian(header[28..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[30..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
            if (next > limit) throw new InvalidDataException("ZIP entry metadata exceeds its declared directory bounds.");
            stream.Position = next;
        }
        if (stream.Position != limit) throw new InvalidDataException("ZIP central-directory entry count is inconsistent.");
    }
}
