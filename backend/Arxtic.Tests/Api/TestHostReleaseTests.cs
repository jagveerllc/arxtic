using System.Runtime.CompilerServices;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Api;

/// <summary>
/// A disposed test host is collected. Every API test starts its own host, so a host that outlives its test (a timer
/// or a static event that still holds it) adds its memory, and its timers, to the rest of the run, and the suite
/// stops fitting its CI machine.
/// </summary>
public sealed class TestHostReleaseTests
{
    [Fact]
    public async Task ADisposedHost_IsCollected()
    {
        var services = await ServeAndDisposeAsync();

        for (var attempt = 0; attempt < 20 && services.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (services.IsAlive)
                await Task.Delay(50);
        }

        services.IsAlive.Should().BeFalse("nothing may hold a test host once it is disposed");
    }

    /// <summary>Starts a host, serves a signed-in request and disposes it; returns its services, weakly.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ServeAndDisposeAsync()
    {
        await using var factory = new ArxticApiFactory();
        using var client = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada"));
        (await client.GetAsync("/api/config")).EnsureSuccessStatusCode();
        (await client.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        return new WeakReference(factory.Services);
    }
}
