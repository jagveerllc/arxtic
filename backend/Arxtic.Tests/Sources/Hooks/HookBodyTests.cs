using System.IO.Pipelines;
using Arxtic.Api.Endpoints;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Arxtic.Tests.Sources.Hooks;

public sealed class HookBodyTests
{
    [Fact]
    public async Task ABodyThatBreaksOff_Is400()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("{\"ref\":"u8.ToArray());
        await pipe.Writer.CompleteAsync(new IOException("The client reset the request stream."));

        Assert.Equal(400, (await Assert.ThrowsAsync<RuleException>(() => Read(pipe.Reader.AsStream(), max: 1024))).Status);
    }

    [Fact]
    public async Task AWholeBody_IsRead_AndOneOverTheCap_Is413()
    {
        Assert.Equal("{}"u8.ToArray(), await Read(new MemoryStream("{}"u8.ToArray())));
        Assert.Equal(413, (await Assert.ThrowsAsync<RuleException>(() => Read(new MemoryStream("{ }"u8.ToArray())))).Status);
        Assert.Equal(413, (await Assert.ThrowsAsync<RuleException>(() => Read(new MemoryStream(), length: 3))).Status);
    }

    private static Task<byte[]> Read(Stream body, long? length = null, int max = 2) =>
        HookEndpoints.ReadBodyAsync(new DefaultHttpContext { Request = { Body = body, ContentLength = length } }, max, default);
}
