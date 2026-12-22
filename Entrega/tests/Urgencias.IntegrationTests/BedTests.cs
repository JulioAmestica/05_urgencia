using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Urgencias.IntegrationTests;

public class BedTests
{
    [Fact]
    public async Task ConcurrentRequestsReserveOnlyOneBox()
    {
        await using var factory = new WebApplicationFactory<CamasSimulator.Program>()
            .WithWebHostBuilder(b => b.UseSetting("Simulation:Mode", "success"));
        using var client = factory.CreateClient();
        Assert.Equal("Healthy", await client.GetStringAsync("/health"));
        var body = new { paciente_id = "PAC-201", clave = "visit-201" };
        var requests = await Task.WhenAll(client.PostAsJsonAsync("/asignar", body),
            client.PostAsJsonAsync("/asignar", body));
        using var first = requests[0];
        using var second = requests[1];
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        var state = await client.GetFromJsonAsync<JsonArray>("/estado");
        Assert.Equal("PAC-201", Assert.Single(state!)!["paciente_id"]!.ToString());
    }
}
