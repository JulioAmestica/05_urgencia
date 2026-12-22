using Microsoft.EntityFrameworkCore;
using Urgencias.Domain;

namespace Urgencias.Infrastructure;

public sealed class BoxRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Episode { get; set; }
    public required string Patient { get; set; }
    public string Status { get; set; } = "solicitando";
    public string? Box { get; set; }
    public long Version { get; set; }
    public long Due { get; set; }
    public long? FailedAt { get; set; }
    public string[] Cycles { get; set; } = [];
}

public sealed class Notice
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public required string Kind { get; set; }
    public long Version { get; set; }
    public bool Sent { get; set; }
}

public sealed partial class EventJournal
{
    // EnsureCreated skips existing databases. Add only the two new tables on upgrades.
    public void Initialize()
    {
        Database.EnsureCreated();
        Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS urgencias_boxes (
                "Id" uuid PRIMARY KEY, "Episode" text UNIQUE NOT NULL, "Patient" text NOT NULL,
                "Status" text NOT NULL, "Box" text, "Version" bigint NOT NULL,
                "Due" bigint NOT NULL, "FailedAt" bigint, "Cycles" text[] NOT NULL
            );
            CREATE TABLE IF NOT EXISTS urgencias_outbox (
                "Id" text PRIMARY KEY, "Kind" text NOT NULL, "Version" bigint NOT NULL, "Sent" boolean NOT NULL
            );
            CREATE INDEX IF NOT EXISTS urgencias_unsent ON urgencias_outbox ("Version") WHERE NOT "Sent";
            """);
    }

    private void Notify(string kind, long version) => Add(new Notice { Kind = kind, Version = version });

    private async Task<long> NextVersion(CancellationToken ct) =>
        (await Database.SqlQueryRaw<long>("""
            SELECT nextval(pg_get_serial_sequence('urgencias_events', 'Id')) AS "Value"
            """).ToListAsync(ct)).Single();

    private Task LockQueue(CancellationToken ct) =>
        Database.ExecuteSqlRawAsync("LOCK TABLE urgencias_events IN SHARE ROW EXCLUSIVE MODE", ct);

    public async Task<BoxRequest?> RequestAsync(string patient, long version, DateTime now, CancellationToken ct)
    {
        await using var tx = await Database.BeginTransactionAsync(ct);
        await LockQueue(ct);
        var state = await ReadAsync(ct);
        if (state.Version != version) return null;
        var next = state.Snapshot(state.Corte > now ? state.Corte.Value : now)
            .FirstOrDefault(p => p.EstadoBox == "sin_asignar");
        if (next == null || next.PacienteId != patient) return null;
        var request = new BoxRequest
        {
            Episode = state.Episodes[patient], Patient = patient, Version = await NextVersion(ct)
        };
        Add(request);
        Notify("QueueUpdated", request.Version);
        await SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return request;
    }

    public async Task<(Guid Id, QueueEntry Patient)?> ClaimAsync(DateTime local, long utc, CancellationToken ct)
    {
        if (!await Set<BoxRequest>().AnyAsync(x => x.Due <= utc &&
            (x.Status == "solicitando" || x.Status == "pendiente"), ct)) return null;
        await using var tx = await Database.BeginTransactionAsync(ct);
        await LockQueue(ct);
        var state = await ReadAsync(ct);
        foreach (var patient in state.Snapshot(state.Corte > local ? state.Corte.Value : local))
        {
            if (!state.Boxes.TryGetValue(state.Episodes[patient.PacienteId], out var box)
                || box.Due > utc || box.Status is not ("pendiente" or "solicitando")) continue;
            var row = await Set<BoxRequest>().SingleAsync(x => x.Id == box.Id, ct);
            // A crashed process releases its claim by expiry. HTTP runs outside this transaction.
            row.Due = utc + TimeSpan.TicksPerMinute;
            await SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (row.Id, patient);
        }
        return null;
    }

    public async Task CompleteAsync(Guid id, Assignment result, List<string> attempts, DateTime local,
        long utc, CancellationToken ct)
    {
        await using var tx = await Database.BeginTransactionAsync(ct);
        await LockQueue(ct);
        // Care may have started while the claim was waiting for the HTTP response.
        var row = Set<BoxRequest>().Local.FirstOrDefault(x => x.Id == id);
        if (row != null)
            await Entry(row).ReloadAsync(ct);
        else
            row = await Set<BoxRequest>().SingleAsync(x => x.Id == id, ct);
        if (attempts.Count > 0)
            row.Cycles = [.. row.Cycles, string.Join(',', attempts)];
        if (row.Status == "finalizado")
        {
            if (result.Box != null && row.Box != result.Box)
                row.Cycles = [.. row.Cycles, "conciliar:" + result.Box];
        }
        else if (row.Status != "asignado")
        {
            row.Version = await NextVersion(ct);
            row.Box = result.Box;
            row.Status = result.Box == null ? "pendiente" : "asignado";
            row.Due = utc + 30 * TimeSpan.TicksPerSecond;
            if (result.Box != null) Notify("BoxAssigned", row.Version);
            else if (row.FailedAt == null)
            {
                row.FailedAt = local.Ticks;
                Notify("BoxAssignmentFailed", row.Version);
            }
            Notify("QueueUpdated", row.Version);
        }
        await SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task RecordAlertsAsync(IEnumerable<QueueAlert> alerts, long version, CancellationToken ct)
    {
        await using var tx = await Database.BeginTransactionAsync(ct);
        foreach (var alert in alerts)
        {
            var kind = alert.Tipo switch
            {
                "demora" => "WaitingTimeExceeded",
                "escalamiento" => "PatientEscalated",
                "saturacion" => "SaturationDetected",
                _ => null
            };
            if (kind == null) continue;
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(alert)));
            await Database.ExecuteSqlAsync($"""
                INSERT INTO urgencias_outbox ("Id","Kind","Version","Sent")
                VALUES ({id},{kind},{version},false) ON CONFLICT DO NOTHING
                """, ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<object> MetricsAsync(QueueEntry[] patients, CancellationToken ct)
    {
        var boxes = await Set<BoxRequest>().AsNoTracking().ToListAsync(ct);
        var cycles = boxes.SelectMany(b => b.Cycles).Where(s => !s.StartsWith("conciliar:", StringComparison.Ordinal))
            .Select(s => s.Split(',')).ToList();
        var attempts = cycles.SelectMany(c => c).ToArray();
        return new
        {
            pendientes = boxes.Count(b => b.Status == "pendiente"),
            demoras = patients.Count(p => p.ObjetivoExcedido),
            escalamientos = patients.Count(p => p.Escalada),
            reintentos = cycles.Sum(c => c.Length - 1),
            timeouts = attempts.Count(a => a == "timeout"),
            errores_503 = attempts.Count(a => a == "503"),
            errores = attempts.Count(a => a != "ok"),
            conciliaciones = boxes.Count(b => b.Cycles.Any(s => s.StartsWith("conciliar:", StringComparison.Ordinal))),
            publicaciones_pendientes = await Set<Notice>().CountAsync(n => !n.Sent, ct)
        };
    }
}
