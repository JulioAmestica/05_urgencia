using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

public class PersistenceTests
{
    private static readonly string? Connection = Environment.GetEnvironmentVariable("URGENCIAS_TEST_DB");

    private sealed class DatabaseFact : FactAttribute
    {
        public DatabaseFact()
        {
            if (string.IsNullOrEmpty(Connection)) Skip = "Set URGENCIAS_TEST_DB to a disposable PostgreSQL database.";
        }
    }

    private readonly string key = Guid.NewGuid().ToString("N");
    private readonly Npgsql.NpgsqlConnectionStringBuilder database = new(Connection)
    {
        Database = "test_" + Guid.NewGuid().ToString("N")
    };

    private WebApplicationFactory<Urgencias.Api.Program> Host(string fallback = "", string? apiKey = null) =>
        new WebApplicationFactory<Urgencias.Api.Program>().WithWebHostBuilder(b =>
            b.UseSetting("ConnectionStrings:Urgencias", database.ConnectionString)
                .UseSetting("JournalPassword", fallback).UseSetting("JournalApiKey", apiKey ?? key));

    [DatabaseFact]
    public async Task ExplicitDatabaseWinsOverDockerPassword()
    {
        using var host = Host(Guid.NewGuid().ToString("N"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", key);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/queue")).StatusCode);
        await using var db = new Npgsql.NpgsqlConnection(database.ConnectionString);
        await db.OpenAsync();
        await using var query = new Npgsql.NpgsqlCommand("SELECT count(*) FROM urgencias_events", db);
        Assert.Equal(0L, await query.ExecuteScalarAsync());
    }

    [DatabaseFact]
    public async Task JournalRequiresOneValidKeyAndHealthIsPublic()
    {
        using var host = Host();
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        foreach (var keys in new[] { Array.Empty<string>(), new[] { "wrong" }, new[] { key, key } })
        {
            client.DefaultRequestHeaders.Remove("X-API-Key");
            client.DefaultRequestHeaders.Add("X-API-Key", keys);
            foreach (var path in new[] { "queue", "alerts" })
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/" + path)).StatusCode);
            var response = await client.PostAsJsonAsync("/api/v1/events", new { event_id = "denied",
                paciente_id = "P", tipo = "llegada", fecha_hora = "2026-12-16T10:00:00" });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        client.DefaultRequestHeaders.Remove("X-API-Key");
        client.DefaultRequestHeaders.Add("X-API-Key", key);
        var queue = await client.GetFromJsonAsync<JsonElement>("/api/v1/queue");
        Assert.Equal(0, queue.GetProperty("version").GetInt64());
    }

    [DatabaseFact]
    public void MissingKeyPreventsJournalStartup()
    {
        using var host = Host(apiKey: " ");
        Assert.Contains("JournalApiKey", Assert.Throws<InvalidOperationException>(() => host.CreateClient()).Message);
    }

    [DatabaseFact]
    public async Task RestartPreservesQueueAlertsAndDecisions()
    {
        const string events = "/api/v1/events";
        object Event(int i, string tipo) => new { event_id = tipo + i, paciente_id = "P" + i,
            tipo, fecha_hora = "2026-12-16T10:00:00", categoria = 3 };
        using (var first = Host())
        using (var client = first.CreateClient())
        {
            client.DefaultRequestHeaders.Add("X-API-Key", key);
            for (int i = 0; i < 5; i++)
                foreach (var type in new[] { "llegada", "triage" })
                    Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(events, Event(i, type))).StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity,
                (await client.PostAsJsonAsync(events, Event(6, "triage"))).StatusCode);
        }
        using var second = Host();
        using var api = second.CreateClient();
        api.DefaultRequestHeaders.Add("X-API-Key", key);
        foreach (int i in new[] { 0, 6 })
        {
            var duplicate = await api.PostAsJsonAsync(events, Event(i, "triage"));
            Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
            Assert.Equal(i == 0 ? "aceptado" : "rechazado",
                (await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("resultado").GetString());
        }
        var queue = await api.GetFromJsonAsync<JsonElement>("/api/v1/queue");
        Assert.Equal(5, queue.GetProperty("pacientes").GetArrayLength());
        var alerts = await api.GetFromJsonAsync<JsonElement>("/api/v1/alerts");
        Assert.Equal(1, alerts.GetProperty("alertas").GetArrayLength());
        Assert.Equal(queue.GetProperty("version").GetInt64(), alerts.GetProperty("version").GetInt64());
    }
}
