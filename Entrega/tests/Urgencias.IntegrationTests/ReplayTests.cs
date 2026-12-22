using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Urgencias.IntegrationTests;

public class ReplayTests : IClassFixture<WebApplicationFactory<Api.Program>>
{
    private readonly HttpClient client;
    private readonly JsonNode[] events;

    public ReplayTests(WebApplicationFactory<Api.Program> factory)
    {
        client = factory.CreateClient();
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        events = File.ReadLines(Path.Combine(folder, "eventos.jsonl")).Select(s => JsonNode.Parse(s)!).ToArray();
    }

    private async Task<JsonNode> Replay(string cutoff, params JsonNode[] input)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/replay", new { corte = cutoff, eventos = input });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    [Fact]
    public async Task LargestAllowedBatchWithNoTriageHasNoAlerts()
    {
        var time = "2026-12-16T11:00";
        var arrivals = Enumerable.Range(1, 10_000).Select(i => new JsonObject
        {
            ["event_id"] = $"a{i}", ["paciente_id"] = $"p{i}", ["tipo"] = "llegada", ["fecha_hora"] = time
        }).ToArray();
        var result = await Replay(time, arrivals);
        Assert.Equal(10_000, result["eventos_hasta_el_corte"]!.GetValue<int>());
        Assert.Empty(result["cola"]!.AsArray());
        Assert.Empty(result["alertas_saturacion"]!.AsArray());
        Assert.Empty(result["rechazados"]!.AsArray());
    }

    [Fact]
    public async Task SimultaneousEventsFollowVisitOrder()
    {
        var time = "2026-12-16T11:00";
        var arrival = new JsonObject { ["event_id"]="z", ["paciente_id"]="p", ["tipo"]="llegada", ["fecha_hora"]=time };
        var triage = new JsonObject { ["event_id"]="a", ["paciente_id"]="p", ["tipo"]="triage", ["fecha_hora"]=time, ["categoria"]=3 };
        var actual = await Replay(time, triage, arrival);
        Assert.Empty(actual["rechazados"]!.AsArray());
        Assert.Equal("p", Assert.Single(actual["cola"]!.AsArray())!["paciente_id"]!.ToString());
        Assert.True(JsonNode.DeepEquals(await Replay(time, arrival, triage), actual));
    }

    [Theory]
    [InlineData("/api/v1/replay")]
    [InlineData("/api/v1/simulations/assign-next")]
    public async Task OversizedReplayIsRejected(string route)
    {
        using var response = await client.PostAsJsonAsync(route, new {
            corte = "2026-12-16T23:59", eventos = Enumerable.Repeat(events[0], 10_001)
        });
        Assert.Equal(System.Net.HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }
}
