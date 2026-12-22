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

    [Theory]
    [InlineData("recover", "asignado", 1)]
    [InlineData("unavailable", "pendiente", 0)]
    [InlineData("timeout", "pendiente", 0)]
    [InlineData("lost", "asignado", 1)]
    [InlineData("truncated", "asignado", 1)]
    public async Task RetryCycleKeepsPatientWaiting(string mode, string status, int assigned)
    {
        await using var beds = new WebApplicationFactory<CamasSimulator.Program>()
            .WithWebHostBuilder(b => b.UseSetting("Simulation:Mode", mode is "lost" or "truncated" ? "success" : mode));
        var keys = new List<string>();
        using var handler = new AttemptRecorder(keys, mode) { InnerHandler = beds.Server.CreateHandler() };
        await using var api = new WebApplicationFactory<Api.Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(services => services.AddHttpClient("Camas").ConfigurePrimaryHttpMessageHandler(() => handler)));
        using var client = api.CreateClient();
        using var configured = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient("Camas");
        Assert.Equal(TimeSpan.FromSeconds(3), configured.Timeout);
        var request = new
        {
            corte = "2026-12-16T10:05",
            eventos = new object[] {
                new { event_id = "a", paciente_id = "p", tipo = "llegada", fecha_hora = "2026-12-16T10:00" },
                new { event_id = "b", paciente_id = "p", tipo = "triage", fecha_hora = "2026-12-16T10:01", categoria = 2 }
            }
        };
        using var response = await client.PostAsJsonAsync("/api/v1/simulations/assign-next", request);
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        var attempts = mode is "lost" or "truncated" ? 2 : 3;
        Assert.Equal(attempts, result["intentos"]!.GetValue<int>());
        Assert.Equal(attempts, keys.Count);
        Assert.Single(keys.Distinct());
        Assert.Equal(status, result["cola"]![0]!["estado_box"]!.ToString());
        Assert.Equal("p", result["cola"]![0]!["paciente_id"]!.ToString());
        Assert.Equal(assigned == 0, result["alerta"] is not null);
        Assert.Equal(assigned == 1, result["box"] is not null);
        using var bedClient = beds.CreateClient();
        var state = (await bedClient.GetFromJsonAsync<JsonArray>("/estado"))!;
        Assert.Equal(assigned, state.Count);
        if (attempts == 2)
        {
            Assert.NotNull(handler.OriginalBox);
            Assert.Equal(handler.OriginalBox, result["box"]!.ToString());
            Assert.Equal(handler.OriginalBox, Assert.Single(state)!["box"]!.ToString());
        }
    }

    private sealed class AttemptRecorder(List<string> keys, string mode) : DelegatingHandler
    {
        public string? OriginalBox { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonNode>(token);
            keys.Add(body!["clave"]!.ToString());
            if (mode == "timeout")
                await Task.Delay(TimeSpan.FromSeconds(6), token);
            var response = await base.SendAsync(request, token);
            if (keys.Count == 1 && mode is "lost" or "truncated")
            {
                using (response)
                {
                    var saved = await response.Content.ReadFromJsonAsync<JsonNode>(token);
                    OriginalBox = saved!["box"]!.ToString();
                }
                if (mode == "lost")
                    throw new HttpRequestException("Response lost after reservation");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") };
            }
            return response;
        }
    }
}
