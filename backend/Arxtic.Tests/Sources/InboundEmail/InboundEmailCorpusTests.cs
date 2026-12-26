using System.Text;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.InboundEmail;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources.InboundEmail;

/// <summary>
/// The MIME corpus (Connectors/Fixtures/InboundEmail/corpus, README there) through the real parser (MimeKit), HTML
/// sanitizer (the web page extractor) and document parser (PdfPig), as the route reads a message: structure, encodings,
/// attachments, hostile HTML, and mail flow. Nothing in any message is fetched: every HTTP request reading a message
/// starts is recorded, and none goes to a host the corpus names.
/// </summary>
public sealed class InboundEmailCorpusTests
{
    private const int Mib = 1024 * 1024;

    private static readonly string Corpus = Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "InboundEmail", "corpus");
    private static readonly InboundAddressTemplate Template = InboundAddressTemplate.Parse("{token}@in.example.org");

    private static InboundEmailOptions Settings(int maxAttachments = 5, int maxAttachmentBytes = 5 * Mib) => new()
    {
        Format = "mime", AddressTemplate = "{token}@in.example.org", Secret = "mime-secret-0123456789",
        MaxAttachments = maxAttachments, MaxAttachmentBytes = maxAttachmentBytes
    };

    private static readonly InboundMailParser Parser = new();

    private static InboundMessageBuilder Builder(InboundEmailOptions? options = null) => new(
        new InboundHtml(new InboundHtmlGate()), Parser, new DocumentParser(NullLogger<DocumentParser>.Instance),
        Options.Create(options ?? Settings()), NullLogger<InboundMessageBuilder>.Instance);

    private static async Task<(InboundMail Mail, InboundMessageContent Content)> Read(byte[] raw, InboundEmailOptions? options = null)
    {
        options ??= Settings();
        // Only this read's requests: other tests (Jira's, say) send theirs to example.org hosts at the same time.
        using var requests = new OutgoingRequests(thisFlowOnly: true);
        var mail = Parser.ParseMime(raw, options.MaxAttachmentBytes);
        var content = await Builder(options).BuildAsync(mail, readAttachments: true, raw.Length, default);
        requests.Hosts.Should().NotContain(h => h.EndsWith("example.net") || h.EndsWith("example.org"), "nothing a message names is fetched");
        return (mail, content);
    }

    private static Task<(InboundMail Mail, InboundMessageContent Content)> Read(string file, InboundEmailOptions? options = null) =>
        Read(File.ReadAllBytes(Path.Combine(Corpus, file)), options);

    [Fact]
    public async Task TheRequestRecorder_SeesItsOwnFlowsRequests_AndNotAnotherTestsAtTheSameTime()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var requests = new OutgoingRequests(thisFlowOnly: true);

        Task other;
        using (ExecutionContext.SuppressFlow())
            other = Task.Run(() => client.GetAsync("http://localhost:9/"));
        // Nothing listens on port 9 (discard): the requests are refused, after their diagnostics name them.
        await client.GetAsync("http://127.0.0.1:9/").ContinueWith(_ => { });
        await other.ContinueWith(_ => { });

        requests.Hosts.Should().Contain("127.0.0.1").And.NotContain("localhost");
    }

    [Fact]
    public void TheCorpus_HasAtLeastTwentyMessages()
    {
        Directory.GetFiles(Corpus, "*.eml").Should().HaveCountGreaterThanOrEqualTo(20);
    }

    [Fact]
    public async Task APlainTextMessage_KeepsItsText_SenderName_Subject_AndTime()
    {
        var (mail, content) = await Read("01-plain-text.eml");

        Template.TokenOf(mail.Recipients.Single()).Should().Be("abcdefghijklmnopqrst");
        mail.FromAddress.Should().Be("ada@example.org");
        content.SenderName.Should().Be("Ada Lovelace");
        content.Subject.Should().Be("Plain text");
        content.SentAt.Should().Be(new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc));
        content.SentAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
        content.Body.Should().Be("Revenue grew 12% this quarter.\nCosts fell 3%.");
        content.MessageIdHash.Should().Be(InboundMessageBuilder.MessageIdHash("plain-text@example.org", ""));
        content.Attachments.Should().BeEmpty();
    }

    [Fact]
    public async Task HtmlOnly_BecomesMarkdown_WithItsLinks()
    {
        var (_, content) = await Read("02-html-only.eml");

        content.Body.Should().Contain("# Launch update")
            .And.Contain("**beta**")
            .And.Contain("[Monday](https://example.org/beta)")
            .And.Contain("- First item")
            .And.NotContain("Ignored title").And.NotContain("<");
    }

    [Fact]
    public async Task Alternative_PrefersTheTextPart()
    {
        var (_, content) = await Read("03-alternative.eml");
        content.Body.Should().Be("The plain version wins.");
    }

    [Fact]
    public async Task NestedMultiparts_FindTheBody_SkipInlineImages_AndKeepAttachments()
    {
        var (_, content) = await Read("04-nested-multiparts.eml");

        content.Body.Should().Be("Deep inside three multiparts.");
        content.Attachments.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Name = "agenda.txt", Type = "text/plain", Text = "1. Budget\n2. Hiring" });
    }

    [Fact]
    public async Task EncodedWords_AreDecoded_InTheSubjectAndName_AndQuotedPrintableInTheBody()
    {
        var (_, content) = await Read("05-encoded-words.eml");

        content.Subject.Should().Be("Prévisions trimestrielles été");
        content.SenderName.Should().Be("Zoë Müller");
        content.Body.Should().Be("Les prévisions sont prêtes.");
    }

    [Fact]
    public async Task ACharsetLie_NeverFails_AndAnUnknownCharsetReadsAsUtf8()
    {
        var (_, content) = await Read("06-charset-lie.eml");

        content.Body.Should().StartWith("Caf").And.Contain("EUR");
        content.Attachments.Should().ContainSingle().Which.Text.Should().Be("Plain ASCII notes.");
    }

    [Fact]
    public async Task HostileHtml_LosesEverythingActive_AndKeepsOnlySafeLinks()
    {
        var (_, content) = await Read("07-hostile-html.eml");
        var body = content.Body;

        body.Should().Contain("Visible paragraph.")
            .And.Contain("[safe link](https://example.org/ok)")
            .And.Contain("[mail link](mailto:ada@example.org)")
            .And.Contain("script link").And.Contain("data link").And.Contain("relative link");
        foreach (var gone in new[]
                 {
                     "javascript:", "data:", "vbscript:", "alert", "<script", "fetch(", "onload", "onclick", "style", "background",
                     "a comment with a secret", "Password", "Log in", "phish", "iframe", "frame", "x.swf", "svg", "tracker", "relative/page",
                     "about:", "<", ">"
                 })
            body.Should().NotContainEquivalentOf(gone);
    }

    [Fact]
    public async Task TrackingPixelsAndRemoteImages_AreGone()
    {
        var (_, content) = await Read("08-tracking-pixels.eml");

        content.Body.Should().Contain("Your weekly digest.").And.Contain("Cell text");
        content.Body.Should().NotContain("tracker").And.NotContain("cdn.example.net").And.NotContain("![").And.NotContain("Hero")
            .And.NotContain("[](", "a link around nothing but an image goes too");
    }

    [Theory]
    [InlineData("09-attachment-zip.eml", "archive.zip", "application/zip")]
    [InlineData("10-attachment-exe.eml", "setup.exe", "application/x-msdownload")]
    public async Task ZipsAndExecutables_AreListedOnly(string file, string name, string type)
    {
        var (_, content) = await Read(file);

        var attachment = content.Attachments.Should().ContainSingle().Subject;
        attachment.Name.Should().Be(name);
        attachment.Type.Should().Be(type);
        attachment.Size.Should().BeGreaterThan(0);
        attachment.Text.Should().BeNull();
    }

    [Fact]
    public async Task APdf_IsReadThroughTheDocumentParser()
    {
        var (_, content) = await Read("11-attachment-pdf.eml");

        content.Attachments.Should().ContainSingle().Which.Text.Should().Contain("Quarterly revenue grew twelve percent");
    }

    [Fact]
    public async Task TextMarkdownAndCsv_AreDecoded_InTheirCharset()
    {
        var (_, content) = await Read("12-attachments-text.eml");

        content.Attachments.Select(a => (a.Name, a.Text)).Should().Equal(
            ("notes.txt", "Plain notes."), ("plan.md", "# Plan\n\n- Ship it"), ("people.csv", "| name | city |\n| --- | --- |\n| José | Málaga |"));
    }

    [Fact]
    public async Task AForwardedMessage_IsReadAsAnAttachment()
    {
        var (_, content) = await Read("13-forwarded.eml");

        content.Body.Should().Be("Forwarding the minutes.");
        content.Attachments.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Name = "Board minutes.eml", Type = "message/rfc822", Text = "The board approved the budget." });
    }

    [Fact]
    public async Task AReplyQuote_IsKept()
    {
        var (_, content) = await Read("14-reply-quote.eml");

        content.Body.Should().Contain("Agreed, let's ship on Friday.")
            .And.Contain("Grace Hopper <grace@example.org> wrote:")
            .And.Contain("> Should we move the launch?");
    }

    [Fact]
    public async Task WithoutAMessageId_TheBodysHashDedupes()
    {
        var (mail, content) = await Read("15-no-message-id.eml");

        mail.MessageId.Should().BeNull();
        content.MessageIdHash.Should().Be(InboundMessageBuilder.MessageIdHash(null, "A message without a Message-ID."));
    }

    [Fact]
    public async Task SpamAssassinsVerdict_MarksItSpam()
    {
        (await Read("16-spam-flag.eml")).Mail.Spam.Should().BeTrue();
        (await Read("01-plain-text.eml")).Mail.Spam.Should().BeFalse();
    }

    [Fact]
    public async Task WithoutADate_SentAtIsUnknown()
    {
        (await Read("17-no-date.eml")).Content.SentAt.Should().BeNull();
    }

    [Fact]
    public async Task ADisplayNameThatIsAnAddress_IsDropped_AndTheSubjectIsOneLine()
    {
        var (mail, content) = await Read("18-address-as-name.eml");

        mail.FromAddress.Should().Be("attacker@example.net");
        content.SenderName.Should().BeNull("never an address");
        // MimeKit drops the line break inside the encoded word; the tab becomes a space. (InboundText.Line collapses the
        // breaks a provider's own fields may carry: InboundEmailUnitTests.)
        content.Subject.Should().Be("Lineone two").And.NotContainAny("\r", "\n", "\t");
    }

    [Fact]
    public async Task ControlCharacters_AreRemoved()
    {
        var (_, content) = await Read("19-control-characters.eml");

        content.Body.Should().Be("NUL here: and bell: and done.");
        content.Body.Should().NotContain("\0");
    }

    [Fact]
    public async Task OnlyTheFirstMaxAttachments_AreKept()
    {
        var (mail, content) = await Read("20-many-attachments.eml");

        mail.Attachments.Should().HaveCount(7);
        content.Attachments.Select(a => a.Name).Should().Equal("file1.txt", "file2.txt", "file3.txt", "file4.txt", "file5.txt");
        (await Read("20-many-attachments.eml", Settings(maxAttachments: 0))).Content.Attachments.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAddressOnlyInTheEnvelopeHeaders_StillMatches_WhateverItsCase()
    {
        var (mail, _) = await Read("21-delivered-to.eml");

        mail.Recipients.Select(Template.TokenOf).OfType<string>().Distinct().Should().Equal("abcdefghijklmnopqrst");
    }

    [Fact]
    public async Task AnAttachmentName_KeepsOnlyTheFileName()
    {
        var (_, content) = await Read("22-path-names.eml");
        content.Attachments.Should().ContainSingle().Which.Name.Should().Be("passwd.txt");
    }

    [Fact]
    public async Task TwoHundredParts_AreRead()
    {
        var builder = new StringBuilder("From: ada@example.org\r\nTo: abcdefghijklmnopqrst@in.example.org\r\nSubject: Parts\r\n" +
                                        "Message-ID: <parts@example.org>\r\nContent-Type: multipart/mixed; boundary=\"x\"\r\n\r\n");
        builder.Append("--x\r\nContent-Type: text/plain\r\n\r\nTwo hundred parts.\r\n");
        for (var i = 1; i < 200; i++)
            builder.Append($"--x\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"p{i}.bin\"\r\n\r\npart {i}\r\n");
        builder.Append("--x--\r\n");

        var (mail, content) = await Read(Encoding.ASCII.GetBytes(builder.ToString()));

        mail.Attachments.Should().HaveCount(199);
        content.Body.Should().Be("Two hundred parts.");
        content.Attachments.Should().HaveCount(5);
    }

    [Fact]
    public async Task MimeNestedPastTheLimit_IsReadAsFarAsItGoes()
    {
        var depth = InboundMailParser.MaxMimeDepth * 4;
        var builder = new StringBuilder("From: ada@example.org\r\nTo: abcdefghijklmnopqrst@in.example.org\r\nSubject: Deep\r\nMessage-ID: <deep@example.org>\r\n");
        for (var i = 0; i < depth; i++)
            builder.Append($"Content-Type: multipart/mixed; boundary=\"b{i}\"\r\n\r\n--b{i}\r\n");
        builder.Append("Content-Type: text/plain\r\n\r\nAt the bottom.\r\n");
        for (var i = depth - 1; i >= 0; i--)
            builder.Append($"--b{i}--\r\n");

        var act = () => Read(Encoding.ASCII.GetBytes(builder.ToString()));

        (await act.Should().NotThrowAsync()).Subject.Content.Subject.Should().Be("Deep");
    }

    [Fact]
    public async Task AnAttachmentOverTheCap_IsListedOnly_WithItsSize()
    {
        var big = new string('a', 3000);
        var raw = $"From: ada@example.org\r\nTo: abcdefghijklmnopqrst@in.example.org\r\nSubject: Big\r\nMessage-ID: <big@example.org>\r\n" +
                  "Content-Type: multipart/mixed; boundary=\"x\"\r\n\r\n--x\r\nContent-Type: text/plain\r\n\r\nSee attached.\r\n" +
                  $"--x\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=\"big.txt\"\r\n\r\n{big}\r\n--x--\r\n";

        var (_, content) = await Read(Encoding.ASCII.GetBytes(raw), Settings(maxAttachmentBytes: 2048));

        content.Attachments.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Name = "big.txt", Text = (string?)null });
        content.Attachments[0].Size.Should().BeGreaterThan(2048);
    }

    [Fact]
    public async Task HtmlTooDeepForTheExtractor_LeavesANote_NotAFailure()
    {
        var html = string.Concat(Enumerable.Repeat("<div>", 5000)) + "deep" + string.Concat(Enumerable.Repeat("</div>", 5000));
        var raw = "From: ada@example.org\r\nTo: abcdefghijklmnopqrst@in.example.org\r\nSubject: Deep HTML\r\nMessage-ID: <dh@example.org>\r\n" +
                  $"Content-Type: text/html\r\n\r\n{html}\r\n";

        var (_, content) = await Read(Encoding.ASCII.GetBytes(raw));

        content.Body.Should().Be("[This message's HTML is too large or too complex to read.]");
    }

    [Fact]
    public async Task ALongBody_IsCutAt100KB_WithAMarker()
    {
        var raw = "From: ada@example.org\r\nTo: abcdefghijklmnopqrst@in.example.org\r\nSubject: Long\r\nMessage-ID: <long@example.org>\r\n" +
                  $"Content-Type: text/plain\r\n\r\n{new string('x', 300_000)}\r\n";

        var (_, content) = await Read(Encoding.ASCII.GetBytes(raw));

        content.Body.Should().HaveLength(100 * 1024).And.EndWith(InboundMessageBuilder.BodyCutMarker);
    }

    [Fact]
    public void NotMime_IsAFormatError()
    {
        var act = () => Parser.ParseMime(Array.Empty<byte>(), 1024);
        act.Should().Throw<InboundMailFormatException>();
    }

    // ---- Bounded parsing: a few megabytes can't hold gigabytes of memory or the CPU (R6-a finding 1) ----

    /// <summary>Bytes allocated on this thread by <paramref name="act"/> (every parse here is synchronous).</summary>
    private static long Allocated(Action act)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        act();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private const long Budget = 128L * Mib;

    private static string Repeat(string unit, int bytes)
    {
        var builder = new StringBuilder(bytes + unit.Length);
        while (builder.Length < bytes)
            builder.Append(unit);
        return builder.ToString();
    }

    private const string Envelope = "From: ada@example.org\r\nTo: abcdefghijklmnopqrst@in.example.org\r\nSubject: Bomb\r\nMessage-ID: <bomb@example.org>\r\n";

    /// <summary>A message of <paramref name="bytes"/> of empty parts: unbounded, about 1.2 million parts and 3.4 GiB.</summary>
    private static byte[] ManyParts(int bytes) =>
        Encoding.ASCII.GetBytes(Envelope + "Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n" + Repeat("--b\r\n\r\n\r\n", bytes) + "--b--\r\n");

    public static TheoryData<string> Bombs => ["many parts", "a folded header", "a long header", "many headers", "a part's long header",
        "a forwarded message's long header", "a long preamble", "many nested parts"];

    private static byte[] Bomb(string kind) => Encoding.ASCII.GetBytes(kind switch
    {
        "many parts" => Encoding.ASCII.GetString(ManyParts(10 * Mib)),
        "a folded header" => Envelope + "X-Big: " + Repeat("ab\r\n ", 10 * Mib) + "\r\nContent-Type: text/plain\r\n\r\nhi\r\n",
        "a long header" => Envelope + "X-Big: " + Repeat("ab ", 10 * Mib) + "\r\nContent-Type: text/plain\r\n\r\nhi\r\n",
        "many headers" => Envelope + Repeat("A:b\r\n", 10 * Mib) + "Content-Type: text/plain\r\n\r\nhi\r\n",
        "a part's long header" => Envelope + "Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nX-Big: " + Repeat("ab\r\n ", 10 * Mib) + "\r\n\r\nx\r\n--b--\r\n",
        "a forwarded message's long header" => Envelope + "Content-Type: message/rfc822\r\n\r\nFrom: c@example.org\r\nX-Big: " + Repeat("ab\r\n ", 10 * Mib) + "\r\n\r\nx\r\n",
        "a long preamble" => Envelope + "Content-Type: multipart/mixed; boundary=b\r\n\r\n" + Repeat("preamble\r\n", 10 * Mib) + "--b\r\n\r\nx\r\n--b--\r\n",
        // Forwarded messages inside forwarded messages: their parts count with the outer message's.
        "many nested parts" => Envelope + "Content-Type: multipart/mixed; boundary=o\r\n\r\n" +
                               Repeat("--o\r\nContent-Type: message/rfc822\r\n\r\nContent-Type: multipart/mixed; boundary=i\r\n\r\n--i\r\n\r\n\r\n--i--\r\n", 10 * Mib) + "--o--\r\n",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    });

    [Theory]
    [MemberData(nameof(Bombs))]
    public void TenMibOfHostileMime_IsRefusedAtOnce_WithinAFewMegabytes(string kind)
    {
        var raw = Bomb(kind);
        raw.Length.Should().BeGreaterThanOrEqualTo(10 * Mib);

        var allocated = Allocated(() => Parser.Invoking(p => p.ParseMime(raw, 5 * Mib)).Should().Throw<InboundMailFormatException>());

        allocated.Should().BeLessThan(Budget, "the parse stops at the first bound, not after building the whole tree");
    }

    [Fact]
    public void MimeLargerThanTheRouteTakes_IsRefusedUnread()
    {
        var raw = new byte[InboundMailParser.MaxMimeBytes + 1];

        Parser.Invoking(p => p.ParseMime(raw, 1024)).Should().Throw<InboundMailFormatException>().WithMessage("*too large*");
    }

    [Fact]
    public async Task AForwardedEmlFullOfParts_IsListedOnly_AndTheMessageIsRead()
    {
        var eml = ManyParts(4 * Mib);
        var raw = Envelope + "Content-Type: multipart/mixed; boundary=\"x\"\r\n\r\n--x\r\nContent-Type: text/plain\r\n\r\nSee attached.\r\n" +
                  "--x\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"bomb.eml\"\r\n" +
                  "Content-Transfer-Encoding: base64\r\n\r\n" + Convert.ToBase64String(eml, Base64FormattingOptions.InsertLineBreaks) + "\r\n--x--\r\n";

        var (_, content) = await Read(Encoding.ASCII.GetBytes(raw));

        content.Body.Should().Be("See attached.");
        content.Attachments.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Name = "bomb.eml", Text = (string?)null });
        // The re-parse the builder does is the bounded one.
        Allocated(() => Parser.Invoking(p => p.ParseMime(eml, 0)).Should().Throw<InboundMailFormatException>()).Should().BeLessThan(Budget);
    }

    [Fact]
    public void ManyLegitimateParts_AndHeaders_StillRead()
    {
        var builder = new StringBuilder(Envelope);
        for (var i = 0; i < 60; i++)
            builder.Append($"Received: from relay{i}.example.org by mx.example.org; Tue, 1 Dec 2026 09:30:00 +0000\r\n");
        builder.Append("Cc: " + string.Join(",\r\n ", Enumerable.Range(0, 400).Select(i => $"person{i}@example.org")) + "\r\n");
        builder.Append("Content-Type: multipart/mixed; boundary=\"x\"\r\n\r\n--x\r\nContent-Type: text/plain\r\n\r\nMany parts.\r\n");
        for (var i = 1; i < 1500; i++)
            builder.Append($"--x\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=\"p{i}.txt\"\r\n\r\npart {i}\r\n");
        builder.Append("--x--\r\n");

        var mail = Parser.ParseMime(Encoding.ASCII.GetBytes(builder.ToString()), 1024);

        mail.Text.Should().Be("Many parts.");
        mail.Attachments.Should().HaveCount(InboundMailParser.MaxParts - 1, "parts walked for attachments stay capped (the first is the text)");
        mail.Recipients.Should().HaveCount(401);
    }

    // ---- Mailgun's form: the proof is read from the bytes, and the form parsed only after it ----

    private const string Boundary = "mg-boundary";

    private static byte[] MailgunMultipart(string fieldParts, int padTo)
    {
        var builder = new StringBuilder(padTo + 1024);
        while (builder.Length < padTo)
            builder.Append($"--{Boundary}\r\n\r\n\r\n");
        builder.Append(fieldParts).Append($"--{Boundary}--\r\n");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }

    private static string FormField(string name, string value, string? fileName = null, string newline = "\r\n") =>
        $"--{Boundary}{newline}Content-Disposition: form-data; name=\"{name}\"{(fileName is null ? "" : $"; filename=\"{fileName}\"")}{newline}{newline}{value}{newline}";

    private static string ProofParts(string timestamp = "1764581400", string token = "tok-1", string signature = "abc123") =>
        FormField("timestamp", timestamp) + FormField("token", token) + FormField("signature", signature);

    [Fact]
    public void MailgunsProof_IsReadFromTenMibOfParts_WithoutParsingThem()
    {
        var body = MailgunMultipart(ProofParts(), 10 * Mib);
        IReadOnlyDictionary<string, string> proof = null!;

        var allocated = Allocated(() => proof = Parser.ReadMailgunProof(body, $"multipart/form-data; boundary={Boundary}"));

        proof.Should().BeEquivalentTo(new Dictionary<string, string> { ["timestamp"] = "1764581400", ["token"] = "tok-1", ["signature"] = "abc123" });
        allocated.Should().BeLessThan(Mib, "nothing is kept per part");
        Allocated(() => Parser.Invoking(p => p.ParseMailgun(body, $"multipart/form-data; boundary={Boundary}", 1024))
            .Should().Throw<InboundMailFormatException>()).Should().BeLessThan(Budget, "the form's parse, after the proof, is bounded too");
    }

    [Fact]
    public void MailgunsProof_IsReadFromTenMibOfUrlencodedPairs_WithoutSplittingThem()
    {
        var body = Encoding.ASCII.GetBytes(Repeat("a=b&", 10 * Mib) + "timestamp=1764581400&token=tok%2D1&signature=abc123");
        IReadOnlyDictionary<string, string> proof = null!;

        var allocated = Allocated(() => proof = Parser.ReadMailgunProof(body, "application/x-www-form-urlencoded"));

        proof.Should().BeEquivalentTo(new Dictionary<string, string> { ["timestamp"] = "1764581400", ["token"] = "tok-1", ["signature"] = "abc123" });
        allocated.Should().BeLessThan(Mib);
        Parser.ParseMailgun(body, "application/x-www-form-urlencoded", 1024).Fields.Should().HaveCount(1, "the form's first 1,000 pairs, all named a");
    }

    [Fact]
    public void MailgunsProof_TakesTheFirstOfEach_NeverAFile_NorAValueTooLong_WithEitherLineEnding()
    {
        var parts = FormField("timestamp", "1", fileName: "t.txt") + FormField("timestamp", "2", newline: "\n") + FormField("timestamp", "3") +
                    FormField("token", new string('t', InboundMailParser.MaxProofValueBytes + 1)) + FormField("TOKEN", "tok") +
                    $"--{Boundary}\r\nContent-Disposition: form-data; filename=\"x\"; name=signature\r\n\r\nfile\r\n" +
                    $"--{Boundary}\r\nContent-Disposition: form-data; name=signature\r\n\r\nsig\r\n";
        var body = MailgunMultipart(parts, 0);

        var proof = Parser.ReadMailgunProof(body, $"multipart/form-data; boundary=\"{Boundary}\"");

        proof.Should().BeEquivalentTo(new Dictionary<string, string> { ["timestamp"] = "2", ["token"] = "tok", ["signature"] = "sig" });
        Parser.ReadMailgunProof("timestamp=9&token=t&signature=s&timestamp=8"u8.ToArray(), null)["timestamp"].Should().Be("9");
        Parser.Invoking(p => p.ReadMailgunProof(body, "multipart/form-data")).Should().Throw<InboundMailFormatException>("no boundary");
        Parser.Invoking(p => p.ReadMailgunProof(body, "application/json")).Should().Throw<InboundMailFormatException>();
    }
}
