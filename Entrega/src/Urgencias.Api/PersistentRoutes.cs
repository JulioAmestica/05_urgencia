using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using Urgencias.Domain;
using Urgencias.Infrastructure;

namespace Urgencias.Api;

internal static class PersistentRoutes
{
    public sealed record Command(string PacienteId, long Version);
    public static void MapJournal(this WebApplication app)
    {
        var connection = app.Configuration.GetConnectionString("Urgencias");
        if (string.IsNullOrWhiteSpace(connection) &&
            app.Configuration["JournalPassword"] is { Length: > 0 } password)
            connection = new Npgsql.NpgsqlConnectionStringBuilder
            {
                Host = "postgres", Database = "urgencias", Username = "postgres", Password = password
            }.ConnectionString;
        if (string.IsNullOrWhiteSpace(connection)) return;
        var key = app.Configuration["JournalApiKey"];
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("Se requiere JournalApiKey para habilitar la persistencia.");
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var journal = app.MapGroup("/api/v1");
        bool Authorized(HttpContext context)
        {
            var values = context.Request.Headers["X-API-Key"];
            return values.Count == 1 && values[0] is string supplied &&
                CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(supplied)));
        }
        journal.AddEndpointFilter((context, next) => Authorized(context.HttpContext)
            ? next(context) : ValueTask.FromResult<object?>(Results.Unauthorized()));
        app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.SignalR.HubMetadata>() != null &&
                !Authorized(context))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        app.MapHub<UrgenciasHub>("/hubs/urgencias");
        var options = new DbContextOptionsBuilder<EventJournal>().UseNpgsql(connection).Options;
        using (var db = new EventJournal(options))
            db.Initialize();
        var live = app.Services.GetRequiredService<LiveQueue>();
        live.Configure(options);

        journal.MapGet("/queue/next", async (CancellationToken ct) =>
        {
            var state = await live.ReadAsync(ct);
            var paciente = state.Pacientes.FirstOrDefault(p => p.EstadoBox == "sin_asignar");
            return paciente == null ? Results.NoContent() : Results.Ok(new { state.Version, paciente });
        });
        journal.MapPost("/box-assignments", async (Command command, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(command.PacienteId)) return Results.BadRequest();
            await using var db = new EventJournal(options);
            var row = await db.RequestAsync(command.PacienteId, command.Version, live.LocalNow, ct);
            if (row == null) return Results.Conflict();
            live.Invalidate();
            return Results.Accepted(value: new { row.Id, row.Version, estado = row.Status });
        });
        journal.MapGet("/metrics", async (CancellationToken ct) =>
        {
            var state = await live.ReadAsync(ct);
            await using var db = new EventJournal(options);
            return await db.MetricsAsync(state.Pacientes, ct);
        });

        journal.MapPost("/events", async (PatientEvent item, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(item.EventId) || string.IsNullOrWhiteSpace(item.PacienteId)
                || item.FechaHora == default || item.FechaHora.Kind != DateTimeKind.Unspecified
                || item.Tipo is not ("llegada" or "triage" or "inicio_atencion" or "alta" or "hospitalizacion")
                || item.Tipo == "triage" && item.Categoria is not (>= 1 and <= 5)
                || item.Tipo == "inicio_atencion" && string.IsNullOrWhiteSpace(item.Box))
                return Results.BadRequest("Evento inválido.");
            await using var db = new EventJournal(options);
            var (result, duplicate) = await db.AppendAsync(item, ct);
            // A retry may be the first acknowledgement of an already committed event.
            live.Invalidate();
            return Results.Json(result, statusCode: duplicate ? 200 : result.Motivo == null ? 201 : 422);
        });
        journal.MapGet("/queue", async (CancellationToken ct) =>
        {
            var state = await live.ReadAsync(ct);
            return new { state.Version, state.Corte, state.Pacientes };
        });
        journal.MapGet("/alerts", async (DateTime? since, CancellationToken ct) =>
        {
            if (since is { Kind: not DateTimeKind.Unspecified }) return Results.BadRequest();
            var state = await live.ReadAsync(ct);
            return Results.Ok(new { state.Version, state.Corte, alertas = state.Alerts
                .Where(a => since == null || a.FechaHora >= since) });
        });
    }
}

