using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Arxtic.Application.Archives;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Archives;

/// <summary>Uploaded zips are untrusted (C48.2): every way out of the archive or past its caps is refused whole.</summary>
public sealed class ArchiveZipTests
{
    [Theory]
    [InlineData("../evil.md")]
    [InlineData("notes/../../evil.md")]
    [InlineData("/etc/passwd")]
    [InlineData("\\\\server\\share\\x.md")]
    [InlineData("C:/Windows/x.md")]
    [InlineData("c:x.md")]
    [InlineData("notes\\..\\..\\evil.md")]
    [InlineData("notes/a:b.md")]
    [InlineData("notes/\u0001.md")]
    public void Inspect_RefusesPathsOutsideTheArchive(string name)
    {
        using var zip = Read(Build((name, "x")));

        FluentActions.Invoking(() => ArchiveZip.Inspect(zip)).Should().Throw<InvalidArchiveException>();
    }

    [Fact]
    public void Inspect_RefusesCombinedCompressedSizesLargerThanTheArchive()
    {
        using var zip = Read(Build(("a.md", "first"), ("b.md", "second")));
        var total = zip.Entries.Sum(e => e.CompressedLength);
        FluentActions.Invoking(() => ArchiveZip.Inspect(zip, total - 1)).Should().Throw<InvalidArchiveException>();
        ArchiveZip.Inspect(zip, total).Should().HaveCount(2);
    }

    [Fact]
    public void Inspect_NormalizesPaths_AndSkipsDirectories()
    {
        using var zip = Read(Build(("./Notes/./Roadmap.md", "# Roadmap"), ("Notes/", ""), ("Notes\\img\\a.png", "png")));

        ArchiveZip.Inspect(zip).Select(e => e.Path).Should().Equal("Notes/Roadmap.md", "Notes/img/a.png");
    }

    [Fact]
    public void Inspect_RefusesSymbolicLinks()
    {
        using var zip = Read(Build(("link.md", "/etc/passwd"), entry => entry.ExternalAttributes = unchecked((int)(0xA1FFu << 16))));

        FluentActions.Invoking(() => ArchiveZip.Inspect(zip)).Should().Throw<InvalidArchiveException>().WithMessage("*symbolic link*");
    }

    [Fact]
    public void Inspect_RefusesEncryptedEntries()
    {
        var bytes = Build(("secret.md", "x"));
        // Set bit 0 (encrypted) of the general purpose flags in the central directory header.
        var at = IndexOf(bytes, [0x50, 0x4b, 0x01, 0x02]);
        bytes[at + 8] |= 1;
        using var zip = Read(bytes);

        FluentActions.Invoking(() => ArchiveZip.Inspect(zip)).Should().Throw<InvalidArchiveException>().WithMessage("*encrypted*");
    }

    [Fact]
    public void Inspect_RefusesNamesThatDifferOnlyInCase()
    {
        using var zip = Read(Build(("Notes/Plan.md", "a"), ("notes/plan.md", "b")));

        FluentActions.Invoking(() => ArchiveZip.Inspect(zip)).Should().Throw<InvalidArchiveException>().WithMessage("*two entries*");
    }

    [Fact]
    public void Inspect_RefusesADirectoryWithContent()
    {
        using var zip = Read(Build(("Notes/", "not empty")));

        FluentActions.Invoking(() => ArchiveZip.Inspect(zip)).Should().Throw<InvalidArchiveException>();
    }

    [Fact]
    public void Inspect_RefusesAZipBomb_ByItsRatio()
    {
        var zeros = new string('\0', 4 * 1024 * 1024);
        using var zip = Read(Build(("bomb.md", zeros)));

        FluentActions.Invoking(() => ArchiveZip.Inspect(zip)).Should().Throw<InvalidArchiveException>().WithMessage("*zip bombs*");
    }

    [Fact]
    public void Inspect_AllowsSmallFilesThatCompressWell()
    {
        using var zip = Read(Build(("small.md", new string('a', 60 * 1024))));

        ArchiveZip.Inspect(zip).Should().ContainSingle();
    }

    [Fact]
    public void Open_RefusesMoreEntriesThanAllowed_BeforeReadingThem()
    {
        var bytes = Build(Enumerable.Range(0, ArchiveZip.MaxEntries + 1).Select(i => ($"f{i}.md", "")).ToArray());

        FluentActions.Invoking(() => Read(bytes)).Should().Throw<InvalidArchiveException>().WithMessage("*more than 10000 entries*");
    }

    [Fact]
    public void Open_RefusesAnEndRecordThatUnderstatesItsEntries()
    {
        var bytes = Build(("a.md", "a"), ("b.md", "b"));
        var end = LastIndexOf(bytes, [0x50, 0x4b, 0x05, 0x06]);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 10), 1);

        FluentActions.Invoking(() => ArchiveZip.Inspect(Read(bytes))).Should().Throw<InvalidArchiveException>();
    }

    [Fact]
    public void Open_RefusesAFileThatGoesOnAfterItsEndRecord()
    {
        var bytes = Build(("a.md", "a"));
        var end = LastIndexOf(bytes, [0x50, 0x4b, 0x05, 0x06]);

        FluentActions.Invoking(() => Read([.. bytes, 1, 2, 3])).Should().Throw<InvalidArchiveException>();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 20), 3);
        FluentActions.Invoking(() => Read(bytes)).Should().Throw<InvalidArchiveException>("the comment it announces isn't there");
        ArchiveZip.Inspect(Read([.. bytes, 1, 2, 3])).Should().ContainSingle("a comment may close the file");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a zip at all, just text that is long enough")]
    public void Open_RefusesWhatIsNotAZip(string content)
    {
        FluentActions.Invoking(() => Read(Encoding.UTF8.GetBytes(content))).Should().Throw<InvalidArchiveException>().WithMessage("*isn't a zip*");
    }

    [Fact]
    public async Task ReadAsync_RefusesAnEntryThatInflatesPastItsDeclaredSize()
    {
        var bytes = Build(("a.md", new string('a', 1000)));
        // The central directory says 10 bytes (uncompressed size at offset 24 of its header).
        var at = IndexOf(bytes, [0x50, 0x4b, 0x01, 0x02]);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + 24), 10);
        using var zip = Read(bytes);
        var entry = zip.Entries.Single();

        await FluentActions.Awaiting(() => ArchiveZip.ReadAsync(entry, 1024 * 1024, CancellationToken.None))
            .Should().ThrowAsync<InvalidArchiveException>();
    }

    [Fact]
    public async Task ReadAsync_RefusesAnEntryOverTheCallersCap()
    {
        using var zip = Read(Build(("a.md", new string('a', 1000))));

        await FluentActions.Awaiting(() => ArchiveZip.ReadAsync(zip.Entries.Single(), 999, CancellationToken.None))
            .Should().ThrowAsync<InvalidArchiveException>();
        (await ArchiveZip.ReadAsync(zip.Entries.Single(), 1000, CancellationToken.None)).Should().HaveCount(1000);
    }

    internal static byte[] Build(params (string Name, string Content)[] entries) => Build(entries, null);

    internal static byte[] Build((string Name, string Content) entry, Action<ZipArchiveEntry> change) => Build([entry], change);

    internal static byte[] Build(IEnumerable<(string Name, string Content)> entries, Action<ZipArchiveEntry>? change)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                change?.Invoke(entry);
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        return buffer.ToArray();
    }

    private static ZipArchive Read(byte[] bytes) => ArchiveZip.Open(new MemoryStream(bytes));

    private static int IndexOf(byte[] bytes, byte[] pattern) => bytes.AsSpan().IndexOf(pattern);

    private static int LastIndexOf(byte[] bytes, byte[] pattern) => bytes.AsSpan().LastIndexOf(pattern);
}
