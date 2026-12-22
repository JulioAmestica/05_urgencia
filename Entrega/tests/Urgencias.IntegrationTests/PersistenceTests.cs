using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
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

    private sealed class Clock : TimeProvider
    {
        private long ticks = new DateTime(2026, 12, 16, 13, 0, 0, DateTimeKind.Utc).Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref ticks, duration.Ticks);
    }

    private readonly Clock clock = new();

    private WebApplicationFactory<Urgencias.Api.Program> Host(string fallback = "", string? apiKey = null) =>
        new WebApplicationFactory<Urgencias.Api.Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddSingleton<TimeProvider>(clock))
                .UseSetting("ConnectionStrings:Urgencias", database.ConnectionString)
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
    public async Task DuplicateRetryRefreshesQueueAfterMissedCommitNotification()
    {
        using var host = Host();
        using var api = host.CreateClient();
        api.DefaultRequestHeaders.Add("X-API-Key", key);
        const string events = "/api/v1/events";
        object Event(string tipo) => new { event_id = tipo, tipo, paciente_id = "P",
            fecha_hora = "2026-12-16T10:00:00", categoria = 3 };
        Assert.Equal(HttpStatusCode.Created, (await api.PostAsJsonAsync(events, Event("llegada"))).StatusCode);
        var before = await api.GetFromJsonAsync<JsonElement>("/api/v1/queue");
        Assert.Empty(before.GetProperty("pacientes").EnumerateArray());

        // A second host commits without notifying the first host's in-memory projection.
        using var writer = Host();
        using var other = writer.CreateClient();
        other.DefaultRequestHeaders.Add("X-API-Key", key);
        Assert.Equal(HttpStatusCode.Created, (await other.PostAsJsonAsync(events, Event("triage"))).StatusCode);
        var retry = await api.PostAsJsonAsync(events, Event("triage"));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var decision = await retry.Content.ReadFromJsonAsync<JsonElement>();
        var after = await api.GetFromJsonAsync<JsonElement>("/api/v1/queue");
        Assert.Equal(decision.GetProperty("version").GetInt64(), after.GetProperty("version").GetInt64());
        Assert.Equal("P", Assert.Single(after.GetProperty("pacientes").EnumerateArray())
            .GetProperty("paciente_id").GetString());
    }

    [DatabaseFact]
    public async Task StartingCareRetainsOnlyDeadlinesAlreadyPassed()
    {
        using var host = Host();
        using var api = host.CreateClient();
        api.DefaultRequestHeaders.Add("X-API-Key", key);
        foreach (var tipo in new[] { "llegada", "triage", "inicio_atencion" })
        {
            var time = tipo == "inicio_atencion" ? "11:30" : "10:00";
            var response = await api.PostAsJsonAsync("/api/v1/events", new { event_id = tipo,
                paciente_id = "P", tipo, fecha_hora = $"2026-12-16T{time}:00", categoria = 3, box = "B1" });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
        clock.Advance(TimeSpan.FromHours(3));
        var result = await api.GetFromJsonAsync<JsonElement>("/api/v1/alerts");
        var alert = Assert.Single(result.GetProperty("alertas").EnumerateArray());
        Assert.Equal("demora", alert.GetProperty("tipo").GetString());
        Assert.Equal("P", alert.GetProperty("paciente_id").GetString());
        Assert.Equal(new DateTime(2026, 12, 16, 11, 0, 0).AddTicks(1), alert.GetProperty("fecha_hora").GetDateTime());
    }

    [DatabaseFact]
    public async Task DeadlinesAdvanceWithoutNewEventsAndRecoverAfterRestart()
    {
        using (var first = Host())
        using (var api = first.CreateClient())
        {
            api.DefaultRequestHeaders.Add("X-API-Key", key);
            for (var i = 0; i < 5; i++)
                foreach (var tipo in new[] { "llegada", "triage" })
                    Assert.Equal(HttpStatusCode.Created, (await api.PostAsJsonAsync("/api/v1/events",
                        new { event_id = tipo + i, paciente_id = "P" + i, tipo,
                            fecha_hora = "2026-12-16T10:00:00", categoria = 3 })).StatusCode);
            clock.Advance(TimeSpan.FromHours(1));
            var worker = first.Services.GetRequiredService<Urgencias.Api.LiveQueue>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (worker.Current?.Alerts.Length != 2)
                await Task.Delay(25, timeout.Token);
            var alerts = await api.GetFromJsonAsync<JsonElement>("/api/v1/alerts");
            Assert.Equal(2, alerts.GetProperty("alertas").GetArrayLength());
            clock.Advance(TimeSpan.FromTicks(1));
            alerts = await api.GetFromJsonAsync<JsonElement>("/api/v1/alerts");
            Assert.Equal(5, alerts.GetProperty("alertas").EnumerateArray()
                .Count(a => a.GetProperty("tipo").GetString() == "demora"));
        }
        clock.Advance(TimeSpan.FromHours(1));
        using var second = Host();
        using var client = second.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", key);
        var queue = await client.GetFromJsonAsync<JsonElement>("/api/v1/queue");
        Assert.All(queue.GetProperty("pacientes").EnumerateArray(),
            p => Assert.Equal(2, p.GetProperty("categoria_efectiva").GetInt32()));
        for (var i = 0; i < 2; i++)
        {
            var result = await client.GetFromJsonAsync<JsonElement>("/api/v1/alerts");
            var alerts = result.GetProperty("alertas").EnumerateArray().ToArray();
            Assert.Equal(13, alerts.Length);
            Assert.Equal(5, alerts.Count(a => a.GetProperty("tipo").GetString() == "escalamiento"));
        }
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
