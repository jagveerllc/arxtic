using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Arxtic.Application.Archives;

/// <summary>One file of an uploaded zip, by its normalized path (<c>/</c>-separated, no <c>.</c> or empty segments).</summary>
public sealed record ArchiveEntryInfo(string Path, long Length, long CompressedLength);

/// <summary>
/// Reads uploaded zips without trusting them (C48.2). <see cref="Inspect"/> checks the central directory before
/// anything is unpacked, and refuses the whole archive (<see cref="InvalidArchiveException"/>) for: a path outside it
/// (absolute, a drive, <c>..</c>), a symbolic link, an encrypted entry, two entries whose paths differ only in case,
/// control characters or an overlong path, more than <see cref="MaxEntries"/> entries, more than
/// <see cref="MaxExpandedBytes"/> once unpacked, or an entry over <see cref="RatioFloorBytes"/> that unpacks more than
/// <see cref="MaxRatio"/> times its stored size. <see cref="ReadAsync"/> then never inflates an entry past the size its
/// directory declares.
/// </summary>
public static class ArchiveZip
{
    public const int MaxEntries = 10_000;
    public const long MaxExpandedBytes = 1L * 1024 * 1024 * 1024;
    public const int MaxRatio = 100;
    public const long RatioFloorBytes = 64 * 1024;
    public const int MaxPathLength = 1024;
    public const int MaxDepth = 32;

    /// <summary>
    /// The most bytes the central directory may span. Every entry it lists becomes an object in memory when the zip is
    /// opened, so it is bounded before that (10,000 honest entries take a few MiB).
    /// </summary>
    public const int MaxDirectoryBytes = 16 * 1024 * 1024;

    /// <summary>The zip's files (directories left out), in the order the directory lists them.</summary>
    /// <exception cref="InvalidArchiveException">Not a zip, or one refused whole.</exception>
    public static IReadOnlyList<ArchiveEntryInfo> Inspect(ZipArchive zip, long archiveLength = long.MaxValue)
    {
        ReadOnlyCollectionOfEntries(zip, out var entries);
        if (entries.Count > MaxEntries)
            throw new InvalidArchiveException($"The archive has {entries.Count} entries; at most {MaxEntries} are allowed.");

        var files = new List<ArchiveEntryInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        long remaining = archiveLength;
        foreach (var entry in entries)
        {
            var path = NormalizePath(entry.FullName)
                       ?? throw new InvalidArchiveException($"The entry '{Printable(entry.FullName)}' points outside the archive.");
            if (IsSymbolicLink(entry))
                throw new InvalidArchiveException($"The entry '{Printable(path)}' is a symbolic link.");
            if (entry.IsEncrypted)
                throw new InvalidArchiveException($"The entry '{Printable(path)}' is encrypted.");
            var directory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            if (directory)
            {
                if (entry.Length > 0)
                    throw new InvalidArchiveException($"The directory entry '{Printable(path)}' has content.");
                continue;
            }
            if (path.Length == 0)
                throw new InvalidArchiveException("The archive has an entry without a name.");
            if (!seen.Add(path))
                throw new InvalidArchiveException($"The archive has two entries named '{Printable(path)}'.");
            if (entry.Length < 0 || entry.CompressedLength < 0)
                throw new InvalidArchiveException($"The entry '{Printable(path)}' has an invalid size.");
            if (entry.CompressedLength > remaining)
                throw new InvalidArchiveException("The compressed entries exceed the archive length.");
            remaining -= entry.CompressedLength;
            if (entry.Length > MaxExpandedBytes - expanded)
                throw new InvalidArchiveException($"The archive unpacks to more than {MaxExpandedBytes / (1024 * 1024)} MiB.");
            expanded += entry.Length;
            // ceil(length / ratio), without multiplying two potentially untrusted sizes.
            if (entry.Length > RatioFloorBytes && (entry.Length - 1) / MaxRatio >= Math.Max(1, entry.CompressedLength))
                throw new InvalidArchiveException(
                    $"The entry '{Printable(path)}' unpacks to more than {MaxRatio} times its stored size, as zip bombs do.");
            files.Add(new ArchiveEntryInfo(path, entry.Length, entry.CompressedLength));
        }
        return files;
    }

    /// <summary>
    /// An entry's bytes, at most its declared length: an entry that inflates past what its directory says is refused
    /// (<see cref="InvalidArchiveException"/>), and so is one larger than <paramref name="maxBytes"/>. The reader stops
    /// at the declared length, so a longer entry would come back cut short: its CRC-32 tells (a damaged one too).
    /// </summary>
    public static async Task<byte[]> ReadAsync(ZipArchiveEntry entry, long maxBytes, CancellationToken cancellationToken)
    {
        if (entry.Length > maxBytes)
            throw new InvalidArchiveException($"The entry is larger than {maxBytes} bytes.");
        var content = new byte[entry.Length];
        try
        {
            await using var stream = entry.Open();
            var read = await stream.ReadAtLeastAsync(content, content.Length, throwOnEndOfStream: false, cancellationToken);
            if (read < content.Length)
                throw new InvalidArchiveException($"The entry '{Printable(entry.FullName)}' is shorter than its directory says.");
            var probe = new byte[1];
            if (await stream.ReadAsync(probe, cancellationToken) != 0)
                throw new InvalidArchiveException($"The entry '{Printable(entry.FullName)}' unpacks to more than its directory says.");
        }
        catch (InvalidDataException)
        {
            throw new InvalidArchiveException($"The entry '{Printable(entry.FullName)}' is damaged.");
        }
        if (Crc32(content) != entry.Crc32)
            throw new InvalidArchiveException($"The entry '{Printable(entry.FullName)}' is damaged, or unpacks to more than its directory says.");
        return content;
    }

    private static readonly Lazy<uint[]> CrcTable = new(() =>
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    });

    /// <summary>The zip format's CRC-32 (IEEE 802.3) of <paramref name="data"/>.</summary>
    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        var table = CrcTable.Value;
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    /// <summary>
    /// A zip path as <c>/</c>-separated segments (a backslash counts as a separator), without empty or <c>.</c> segments;
    /// null for one that leaves the archive or can't be a file name: absolute, a drive (<c>C:</c>), <c>..</c>, control
    /// characters, more than <see cref="MaxPathLength"/> characters or <see cref="MaxDepth"/> segments.
    /// </summary>
    public static string? NormalizePath(string name)
    {
        if (name.Length == 0 || name.Length > MaxPathLength)
            return null;
        if (name.Any(c => char.IsControl(c)))
            return null;
        var unified = name.Replace('\\', '/');
        if (unified.StartsWith('/') || (unified.Length >= 2 && char.IsAsciiLetter(unified[0]) && unified[1] == ':'))
            return null;
        var segments = new List<string>();
        foreach (var segment in unified.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == ".." || segment.Contains(':'))
                return null;
            segments.Add(segment);
        }
        return segments.Count > MaxDepth ? null : string.Join('/', segments);
    }

    /// <summary>A Unix symbolic link: the mode's file type bits (the external attributes' high 16 bits) are 0xA000.</summary>
    public static bool IsSymbolicLink(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

    private static void ReadOnlyCollectionOfEntries(ZipArchive zip, out IReadOnlyList<ZipArchiveEntry> entries)
    {
        try
        {
            entries = zip.Entries;
        }
        catch (InvalidDataException)
        {
            throw new InvalidArchiveException("The file isn't a zip archive, or it is damaged.");
        }
    }

    /// <summary>A path for a message: control characters replaced, at most 200 characters.</summary>
    public static string Printable(string path)
    {
        var builder = new StringBuilder(Math.Min(path.Length, 200));
        foreach (var c in path.Take(200))
            builder.Append(char.IsControl(c) ? '?' : c);
        return path.Length > 200 ? builder + "…" : builder.ToString();
    }

    /// <summary>
    /// Opens <paramref name="stream"/> (seekable) as a zip to read, or refuses it: not a zip, or a directory that lists
    /// more than <see cref="MaxEntries"/> entries or spans more than <see cref="MaxDirectoryBytes"/>, checked from its
    /// end records before anything is read into memory.
    /// </summary>
    public static ZipArchive Open(Stream stream)
    {
        try
        {
            CheckDirectory(stream);
            stream.Position = 0;
            return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: Encoding.UTF8);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentOutOfRangeException)
        {
            throw NotAZip();
        }
    }

    private static InvalidArchiveException NotAZip() => new("The file isn't a zip archive, or it is damaged.");

    /// <summary>Reads the end of central directory record (and its Zip64 form) to bound the directory.</summary>
    private static void CheckDirectory(Stream stream)
    {
        const int EndRecordBytes = 22;
        var length = stream.Length;
        if (length < EndRecordBytes)
            throw NotAZip();
        var tailLength = (int)Math.Min(length, EndRecordBytes + ushort.MaxValue);
        var tail = new byte[tailLength];
        stream.Position = length - tailLength;
        stream.ReadExactly(tail);

        var end = -1;
        for (var i = tailLength - EndRecordBytes; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4b && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                end = i;
                break;
            }
        }
        if (end < 0)
            throw NotAZip();
        // The end record's comment closes the file. Anything else there means that programs may disagree about which record counts.
        if (end + EndRecordBytes + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 20)) != tailLength)
            throw NotAZip();

        long entries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10));
        long directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));
        var directoryEnd = length - tailLength + end;
        if (entries == ushort.MaxValue || directoryOffset == uint.MaxValue)
        {
            // Zip64: a locator just before the end record points at the Zip64 end record, which has the real values.
            if (directoryEnd < 20)
                throw NotAZip();
            var locator = new byte[20];
            stream.Position = directoryEnd - 20;
            stream.ReadExactly(locator);
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != 0x07064b50)
                throw NotAZip();
            var record = BinaryPrimitives.ReadInt64LittleEndian(locator.AsSpan(8));
            if (record < 0 || record > directoryEnd - 56)
                throw NotAZip();
            var zip64 = new byte[56];
            stream.Position = record;
            stream.ReadExactly(zip64);
            if (BinaryPrimitives.ReadUInt32LittleEndian(zip64) != 0x06064b50)
                throw NotAZip();
            entries = BinaryPrimitives.ReadInt64LittleEndian(zip64.AsSpan(32));
            directoryOffset = BinaryPrimitives.ReadInt64LittleEndian(zip64.AsSpan(48));
            directoryEnd = record;
        }
        if (entries < 0 || entries > MaxEntries)
            throw new InvalidArchiveException($"The archive has more than {MaxEntries} entries.");
        if (directoryOffset < 0 || directoryOffset > directoryEnd)
            throw NotAZip();
        if (directoryEnd - directoryOffset > MaxDirectoryBytes)
            throw new InvalidArchiveException("The archive's directory is too large.");
    }
}
