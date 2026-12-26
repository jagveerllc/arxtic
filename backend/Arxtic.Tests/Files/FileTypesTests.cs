using System.Text;
using Arxtic.Application.Documents.Files;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Files;

/// <summary>Upload types come from the bytes; the client's claim only picks between text types.</summary>
public class FileTypesTests
{
    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1 }, "image/png")]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0 }, "image/jpeg")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 1 }, "image/gif")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50, 1 }, "image/webp")]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31 }, "application/pdf")]
    public void Signatures_WinOverTheClaim(byte[] content, string expected) =>
        FileTypes.Detect(content, "text/plain", "whatever.txt").Should().Be(expected);

    [Theory]
    [InlineData("notes.md", null, "text/markdown")]
    [InlineData("notes.MARKDOWN", "application/octet-stream", "text/markdown")]
    [InlineData("data.csv", null, "text/csv")]
    [InlineData("readme.txt", null, "text/plain")]
    [InlineData("noextension", "text/markdown; charset=utf-8", "text/markdown")]
    [InlineData("noextension", "text/plain", "text/plain")]
    public void Text_IsTypedByNameOrClaim(string name, string? claimed, string expected) =>
        FileTypes.Detect("# Héllo, wörld\n"u8, claimed, name).Should().Be(expected);

    [Theory]
    [InlineData("drawing.svg", "image/svg+xml", "<svg><script>alert(1)</script></svg>")]
    [InlineData("page.html", "text/html", "<p>hi</p>")]
    [InlineData("fake.png", "image/png", "not a png")]
    [InlineData("noextension", "application/json", "{}")]
    public void EverythingElse_IsRefused(string name, string claimed, string content) =>
        FileTypes.Detect(Encoding.UTF8.GetBytes(content), claimed, name).Should().BeNull();

    [Fact]
    public void Text_MustBeUtf8_WithoutNul()
    {
        FileTypes.Detect([0x63, 0x61, 0x66, 0xE9], "text/plain", "latin1.txt").Should().BeNull();
        FileTypes.Detect("a\0b"u8, "text/plain", "nul.txt").Should().BeNull();
        FileTypes.Detect([0xEF, 0xBB, 0xBF, 0x61], "text/plain", "bom.txt").Should().Be("text/plain");
    }

    [Theory]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"C:\Users\ada\chart.png", "chart.png")]
    [InlineData("in\u0007voice\".pdf", "in_voice_.pdf")]
    [InlineData("  ..  ", "fallback")]
    [InlineData(null, "fallback")]
    public void FileNames_AreCleaned(string? name, string expected) =>
        FileNames.Clean(name, "fallback").Should().Be(expected);

    [Theory]
    [InlineData("invoice\u202Egnp.exe", "invoicegnp.exe")]
    [InlineData("zero\u200Bwidth\uFEFF.png", "zerowidth.png")]
    [InlineData("tag\U000E0041s.txt", "tags.txt")]
    [InlineData("\u202E\u202D", "fallback")]
    public void FileNames_LoseFormatCharacters(string name, string expected) =>
        FileNames.Clean(name, "fallback").Should().Be(expected);

    [Theory]
    [InlineData("chart.png", "image/png", "chart.png")]
    [InlineData("x.html", "image/png", "x.png")]
    [InlineData("x.png.html", "image/png", "x.png.png")]
    [InlineData("chart", "image/png", "chart.png")]
    [InlineData("photo.jpeg", "image/jpeg", "photo.jpeg")]
    [InlineData("photo.JPG", "image/jpeg", "photo.JPG")]
    [InlineData("photo.png", "image/jpeg", "photo.jpg")]
    [InlineData("anim.svg", "image/gif", "anim.gif")]
    [InlineData("pic", "image/webp", "pic.webp")]
    [InlineData("invoice.exe", "application/pdf", "invoice.pdf")]
    [InlineData(".pdf", "application/pdf", ".pdf")]
    [InlineData("notes.md", "text/markdown", "notes.md")]
    [InlineData("notes.MARKDOWN", "text/markdown", "notes.MARKDOWN")]
    [InlineData("data.csv", "text/csv", "data.csv")]
    [InlineData("readme.txt", "text/plain", "readme.txt")]
    [InlineData("page.html", "text/plain", "page.html.txt")]
    [InlineData("drawing.svg", "text/plain", "drawing.svg.txt")]
    [InlineData("run.bat", "text/plain", "run.bat.txt")]
    [InlineData("notes", "text/markdown", "notes.txt")]
    public void Extensions_FollowTheDetectedType(string name, string contentType, string expected) =>
        FileNames.WithExtensionFor(name, contentType).Should().Be(expected);

    private static readonly string Long = new('x', 195);

    [Fact]
    public void Shortening_NeverSplitsASurrogatePair()
    {
        var png = FileNames.WithExtensionFor(FileNames.Clean(Long + "\U0001F600zzzz.png", "file"), "image/png");
        var script = FileNames.WithExtensionFor(FileNames.Clean(Long + "\U0001F600zz.sh", "file"), "text/plain");

        foreach (var name in new[] { png, script })
        {
            name.Length.Should().BeLessThanOrEqualTo(200);
            IsValidUtf16(name).Should().BeTrue(name);
        }
        png.Should().Be(Long + ".png");
        script.Should().Be(Long + ".txt");
        FileNames.Clean(new string('y', 199) + "\U0001F600", "file").Should().Be(new string('y', 199));
    }

    /// <summary>Whether a strict UTF-8 encoder (as Npgsql's) accepts the string: no lone surrogates.</summary>
    internal static bool IsValidUtf16(string text)
    {
        try
        {
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetByteCount(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    [Fact]
    public void AnAppendedExtension_StaysWithinTheLength()
    {
        var named = FileNames.WithExtensionFor(new string('a', 198) + ".sh", "text/plain");

        named.Should().HaveLength(200).And.EndWith(".txt");
    }

    [Fact]
    public void LongFileNames_KeepTheirExtension()
    {
        var cleaned = FileNames.Clean(new string('a', 300) + ".png", "file");

        cleaned.Should().HaveLength(200).And.EndWith(".png");
    }
}
