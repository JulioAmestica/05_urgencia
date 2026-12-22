using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using Urgencias.Domain;
using Urgencias.Infrastructure;

namespace Urgencias.Api;

internal static class PersistentRoutes
{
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
        journal.AddEndpointFilter((context, next) =>
        {
            var values = context.HttpContext.Request.Headers["X-API-Key"];
            if (values.Count != 1 || values[0] is not string supplied ||
                !CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(supplied))))
                return ValueTask.FromResult<object?>(Results.Unauthorized());
            return next(context);
        });
        var options = new DbContextOptionsBuilder<EventJournal>().UseNpgsql(connection).Options;
        using (var db = new EventJournal(options))
            db.Database.EnsureCreated();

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
            return Results.Json(result, statusCode: duplicate ? 200 : result.Motivo == null ? 201 : 422);
        });
        journal.MapGet("/queue", async (CancellationToken ct) =>
        {
            await using var db = new EventJournal(options);
            var state = await db.ReadAsync(ct);
            return new { state.Version, state.Corte, pacientes = state.Queue.Snapshot(state.Corte ?? default) };
        });
        journal.MapGet("/alerts", async (DateTime? since, CancellationToken ct) =>
        {
            if (since is { Kind: not DateTimeKind.Unspecified }) return Results.BadRequest();
            await using var db = new EventJournal(options);
            var state = await db.ReadAsync(ct);
            return Results.Ok(new { state.Version, state.Corte, alertas = state.Alerts
                .Where(t => since == null || t >= since).Reverse()
                .Select(t => new { tipo = "saturacion", fecha_hora = t }) });
        });
    }
}

