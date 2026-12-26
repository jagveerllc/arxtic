using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.TestSupport;

public static class PlainAnswers
{
    /// <summary>The answer has this status and doesn't say why.</summary>
    public static async Task AssertPlainAsync(this HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        if (response.IsSuccessStatusCode)
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        else
            Assert.Equal(ProblemCodes.Detail((int)status), (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
    }
}
