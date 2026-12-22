using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Urgencias.IntegrationTests;

public class HealthTests
{
    [Fact]
    public async Task ApiReportsHealthyWhenRunning()
    {
        await using var factory = new WebApplicationFactory<Api.Program>();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }
}
