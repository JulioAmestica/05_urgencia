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

    private sealed class Beds : HttpMessageHandler
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Keys = new();
        public volatile bool Available;
        public TaskCompletionSource? Hold;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Keys.Enqueue(body.GetProperty("clave").GetString()!);
            Started.TrySetResult();
            if (Hold != null) await Hold.Task.WaitAsync(ct);
            var patient = body.GetProperty("paciente_id").GetString();
            return Available ? new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { paciente_id = patient, box = patient == "P" ? "BOX-7" : "BOX-8" })
            } : new(HttpStatusCode.ServiceUnavailable);
        }
    }

    [DatabaseFact]
    public Task LateSuccessPreservesCareBoxAndRecordsConflict() => CompleteDuringCare(true);

    [DatabaseFact]
    public Task LateFailureDoesNotReopenCareOrRaiseAlert() => CompleteDuringCare(false);

    private async Task CompleteDuringCare(bool success)
    {
        var beds = new Beds { Available = success, Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var host = Host().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddHttpClient("Camas").ConfigurePrimaryHttpMessageHandler(() => beds)));
        using var api = host.CreateClient();
        api.DefaultRequestHeaders.Add("X-API-Key", key);
        async Task Send(string tipo)
        {
            var response = await api.PostAsJsonAsync("/api/v1/events", new { event_id = tipo,
                paciente_id = "P", tipo, fecha_hora = "2026-12-16T10:00:00", categoria = 2, box = "BOX-1" });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
        await Send("llegada");
        await Send("triage");
        var next = await api.GetFromJsonAsync<JsonElement>("/api/v1/queue/next");
        var command = new { paciente_id = "P", version = next.GetProperty("version").GetInt64() };
        Assert.Equal(HttpStatusCode.Accepted, (await api.PostAsJsonAsync("/api/v1/box-assignments", command)).StatusCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await beds.Started.Task.WaitAsync(timeout.Token);
        try { await Send("inicio_atencion"); }
        finally { beds.Hold.SetResult(); }

        await using var db = new Npgsql.NpgsqlConnection(database.ConnectionString);
        await db.OpenAsync();
        await using var query = new Npgsql.NpgsqlCommand("""
            SELECT "Status", "Box", "Cycles", "FailedAt",
                (SELECT count(*) FROM urgencias_outbox WHERE "Kind" IN ('BoxAssigned','BoxAssignmentFailed'))
            FROM urgencias_boxes WHERE cardinality("Cycles") > 0
            """, db);
        while (true)
        {
            await using var reader = await query.ExecuteReaderAsync(timeout.Token);
            if (await reader.ReadAsync(timeout.Token))
            {
                Assert.Equal("finalizado", reader.GetString(0));
                Assert.Equal("BOX-1", reader.GetString(1));
                Assert.Equal(success, reader.GetFieldValue<string[]>(2).Contains("conciliar:BOX-7"));
                Assert.True(reader.IsDBNull(3));
                Assert.Equal(0L, reader.GetInt64(4));
                break;
            }
            await Task.Delay(50, timeout.Token);
        }
    }

    [DatabaseFact]
    public async Task CircuitDefersSecondRequestUntilRecovery()
    {
        var beds = new Beds();
        using var host = Host().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddHttpClient("Camas").ConfigurePrimaryHttpMessageHandler(() => beds)));
        using var api = host.CreateClient();
        api.DefaultRequestHeaders.Add("X-API-Key", key);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        async Task WaitForCount(string status, int count)
        {
            while (true)
            {
                var snapshot = await api.GetFromJsonAsync<JsonElement>("/api/v1/queue", deadline.Token);
                if (snapshot.GetProperty("pacientes").EnumerateArray()
                    .Count(p => p.GetProperty("estado_box").GetString() == status) == count) return;
                await Task.Delay(100, deadline.Token);
            }
        }
        foreach (var patient in new[] { "P", "Q" })
        {
            foreach (var tipo in new[] { "llegada", "triage" })
                Assert.Equal(HttpStatusCode.Created, (await api.PostAsJsonAsync("/api/v1/events", new
                    { event_id = tipo + patient, paciente_id = patient, tipo, fecha_hora = "2026-12-16T10:00:00", categoria = 2 })).StatusCode);
            var next = await api.GetFromJsonAsync<JsonElement>("/api/v1/queue/next");
            var command = new { paciente_id = patient, version = next.GetProperty("version").GetInt64() };
            Assert.Equal(HttpStatusCode.Accepted, (await api.PostAsJsonAsync("/api/v1/box-assignments", command)).StatusCode);
            await WaitForCount("pendiente", patient == "P" ? 1 : 2);
        }
        Assert.Equal(3, beds.Keys.Count);
        beds.Available = true;
        clock.Advance(TimeSpan.FromSeconds(31));
        await WaitForCount("asignado", 2);
        Assert.Equal(5, beds.Keys.Count);
    }

    [DatabaseFact]
    public async Task AssignmentSurvivesOutageAndRestartsWithOneKey()
    {
        var beds = new Beds();
        WebApplicationFactory<Urgencias.Api.Program> Service() => Host().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddHttpClient("Camas").ConfigurePrimaryHttpMessageHandler(() => beds)));
        async Task<JsonElement> WaitFor(HttpClient api, string status)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                var queue = await api.GetFromJsonAsync<JsonElement>("/api/v1/queue", deadline.Token);
                var patient = Assert.Single(queue.GetProperty("pacientes").EnumerateArray(),
                    p => p.GetProperty("paciente_id").GetString() == "P");
                if (patient.GetProperty("estado_box").GetString() == status) return patient;
                await Task.Delay(100, deadline.Token);
            }
        }
        using (var first = Service())
        using (var api = first.CreateClient())
        {
            api.DefaultRequestHeaders.Add("X-API-Key", key);
            foreach (var tipo in new[] { "llegada", "triage" })
                Assert.Equal(HttpStatusCode.Created, (await api.PostAsJsonAsync("/api/v1/events", new
                    { event_id = tipo, paciente_id = "P", tipo, fecha_hora = "2026-12-16T10:00:00", categoria = 2 })).StatusCode);
            var next = await api.GetFromJsonAsync<JsonElement>("/api/v1/queue/next");
            var command = new { paciente_id = "P", version = next.GetProperty("version").GetInt64() };
            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                api.PostAsJsonAsync("/api/v1/box-assignments", command)));
            Assert.Single(results, r => r.StatusCode == HttpStatusCode.Accepted);
            Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
            await WaitFor(api, "pendiente");
            Assert.Equal(3, beds.Keys.Count);
            var alerts = await api.GetFromJsonAsync<JsonElement>("/api/v1/alerts");
            Assert.Single(alerts.GetProperty("alertas").EnumerateArray(),
                a => a.GetProperty("tipo").GetString() == "pendiente_box");
        }
        clock.Advance(TimeSpan.FromHours(2));
        using (var outage = Service())
        using (var api = outage.CreateClient())
        {
            api.DefaultRequestHeaders.Add("X-API-Key", key);
            var waiting = await WaitFor(api, "pendiente");
            Assert.True(waiting.GetProperty("objetivo_excedido").GetBoolean());
            Assert.Equal(120, waiting.GetProperty("espera_minutos").GetInt32());
            foreach (var tipo in new[] { "llegada", "triage" })
                Assert.Equal(HttpStatusCode.Created, (await api.PostAsJsonAsync("/api/v1/events", new
                    { event_id = tipo + "2", paciente_id = "C1", tipo, fecha_hora = "2026-12-16T12:00:00", categoria = 1 })).StatusCode);
            var next = await api.GetFromJsonAsync<JsonElement>("/api/v1/queue/next");
            Assert.Equal("C1", next.GetProperty("paciente").GetProperty("paciente_id").GetString());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while ((await api.GetFromJsonAsync<JsonElement>("/api/v1/metrics", timeout.Token))
                   .GetProperty("errores_503").GetInt32() < 6)
                await Task.Delay(100, timeout.Token);
        }
        beds.Available = true;
        clock.Advance(TimeSpan.FromMinutes(1));
        using var second = Service();
        using var client = second.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", key);
        Assert.Equal("BOX-7", (await WaitFor(client, "asignado")).GetProperty("box").GetString());
        Assert.Equal(7, beds.Keys.Count);
        Assert.Single(beds.Keys.Distinct());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/queue/next")).StatusCode);
        var metrics = await client.GetFromJsonAsync<JsonElement>("/api/v1/metrics");
        Assert.Equal(0, metrics.GetProperty("pendientes").GetInt32());
        Assert.Equal(6, metrics.GetProperty("errores_503").GetInt32());
        Assert.Equal(4, metrics.GetProperty("reintentos").GetInt32());
    }

    [DatabaseFact]
    public async Task RestartPublishesUnsentNoticeAndRetainsItsIdentity()
    {
        using (var first = Host())
        using (var api = first.CreateClient())
            Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("/health")).StatusCode);
        await using var db = new Npgsql.NpgsqlConnection(database.ConnectionString);
        await db.OpenAsync();
        await using var seed = new Npgsql.NpgsqlCommand("""
            INSERT INTO urgencias_outbox ("Id","Kind","Version","Sent")
            VALUES ('before-restart','QueueUpdated',1,false)
            """, db);
        Assert.Equal(1, await seed.ExecuteNonQueryAsync());
        using var second = Host();
        using var client = second.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var check = new Npgsql.NpgsqlCommand("""
            SELECT "Sent" FROM urgencias_outbox WHERE "Id"='before-restart'
            """, db);
        while (await check.ExecuteScalarAsync(timeout.Token) is false)
            await Task.Delay(100, timeout.Token);
        Assert.Equal(true, await check.ExecuteScalarAsync());
    }

    [DatabaseFact]
    public async Task HubRequiresKeyAndPublishesCommittedQueueChanges()
    {
        using var host = Host();
        using var api = host.CreateClient();
        const string path = "/hubs/urgencias";
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.PostAsync(path + "/negotiate", null)).StatusCode);
        api.DefaultRequestHeaders.Add("X-API-Key", key);
        var negotiation = await api.PostAsync(path + "/negotiate?negotiateVersion=1", null);
        var token = (await negotiation.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionToken").GetString();
        var url = path + "?id=" + Uri.EscapeDataString(token!);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        await api.GetAsync(url, ct);
        await api.PostAsync(url, new StringContent("{\"protocol\":\"json\",\"version\":1}\u001e"), ct);
        await api.GetAsync(url, ct);
        var response = await api.PostAsJsonAsync("/api/v1/events", new { event_id = "A", paciente_id = "P",
            tipo = "llegada", fecha_hora = "2026-12-16T10:00:00" }, ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var payload = await api.GetStringAsync(url, ct);
        Assert.Contains("QueueUpdated", payload);
        Assert.Contains("message_id", payload);
        await api.DeleteAsync(url, ct);
    }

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
