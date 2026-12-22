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
    public async Task ConcurrentLoadKeepsOneBoxPerVisitAcrossRestarts()
    {
        var directory = Directory.CreateTempSubdirectory("urgencias-load-");
        var path = Path.Combine(directory.FullName, "reservations.json");
        WebApplicationFactory<CamasSimulator.Program> Start() =>
            new WebApplicationFactory<CamasSimulator.Program>().WithWebHostBuilder(b =>
                b.UseSetting("Simulation:Mode", "success").UseSetting("Simulation:StoragePath", path));
        try
        {
            using (var first = Start())
            using (var api = first.CreateClient())
            {
                var requests = Enumerable.Range(0, 256).Select(async i =>
                {
                    var patient = $"P{i % 32}";
                    using var response = await api.PostAsJsonAsync("/asignar",
                        new { paciente_id = patient, clave = $"visit-{patient}" });
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    var result = await response.Content.ReadFromJsonAsync<JsonNode>();
                    Assert.Equal(patient, result!["paciente_id"]!.ToString());
                    return (patient, box: result["box"]!.ToString());
                });
                var results = await Task.WhenAll(requests);
                Assert.Equal(32, results.Distinct().Count());
                Assert.Equal(32, results.Select(r => r.box).Distinct().Count());
                api.Dispose();
                first.Dispose();
                using var restart = Start();
                using var reader = restart.CreateClient();
                var saved = await reader.GetFromJsonAsync<JsonArray>("/estado");
                Assert.Equal(32, saved!.Count);
                Assert.True(results.ToHashSet().SetEquals(saved.Select(r =>
                    (r!["paciente_id"]!.ToString(), r["box"]!.ToString()))));
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task RestartKeepsReservationsAndAllocatesTheNextBox()
    {
        var directory = Directory.CreateTempSubdirectory("urgencias-beds-");
        var path = Path.Combine(directory.FullName, "reservations.json");
        WebApplicationFactory<CamasSimulator.Program> Start() =>
            new WebApplicationFactory<CamasSimulator.Program>().WithWebHostBuilder(b =>
                b.UseSetting("Simulation:Mode", "success").UseSetting("Simulation:StoragePath", path));
        try
        {
            var body = new { paciente_id = "P", clave = "visit" };
            using (var first = Start())
            using (var client = first.CreateClient())
                Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/asignar", body)).StatusCode);
            using var second = Start();
            using var api = second.CreateClient();
            var saved = Assert.Single((await api.GetFromJsonAsync<JsonArray>("/estado"))!);
            Assert.Equal("BOX-1", saved!["box"]!.ToString());
            var retry = await api.PostAsJsonAsync("/asignar", body);
            Assert.True(JsonNode.DeepEquals(saved, await retry.Content.ReadFromJsonAsync<JsonNode>()));
            var next = await api.PostAsJsonAsync("/asignar", new { paciente_id = "Q", clave = "next" });
            Assert.Equal("BOX-2", (await next.Content.ReadFromJsonAsync<JsonNode>())!["box"]!.ToString());
            Assert.Equal(2, (await api.GetFromJsonAsync<JsonArray>("/estado"))!.Count);
        }
        finally { directory.Delete(true); }
    }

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
