using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Urgencias.Domain;

namespace Urgencias.Infrastructure;

public sealed partial class EventJournal(DbContextOptions<EventJournal> options) : DbContext(options)
{
    private sealed class JournalRow
    {
        public long Id { get; set; }
        public required string EventId { get; set; }
        public required string Payload { get; set; }
        public string? Rejection { get; set; }
        public required string Alerts { get; set; }
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<JournalRow>().ToTable("urgencias_events").HasIndex(e => e.EventId).IsUnique();
        model.Entity<BoxRequest>().ToTable("urgencias_boxes").HasIndex(x => x.Episode).IsUnique();
        model.Entity<Notice>().ToTable("urgencias_outbox");
    }

    public sealed record Decision(long Version, string EventId, string Resultado, string? Motivo);
    private static Decision Result(JournalRow row) => new(row.Id, row.EventId,
        row.Rejection == null ? "aceptado" : "rechazado", row.Rejection);

    public sealed record State(long Version, DateTime? Corte, EmergencyQueue Queue, List<DateTime> Alerts)
    {
        public List<QueueAlert> Deadlines { get; } = [];
        public Dictionary<string, string> Episodes { get; } = [];
        public Dictionary<string, BoxRequest> Boxes { get; } = [];
        public QueueEntry[] Snapshot(DateTime at) => Queue.Snapshot(at).Select(p =>
            Boxes.TryGetValue(Episodes[p.PacienteId], out var request)
                ? p with { EstadoBox = request.Status, Box = request.Box } : p).ToArray();
    }

    public async Task<State> ReadAsync(CancellationToken ct)
    {
        await using var snapshot = Database.CurrentTransaction == null
            ? await Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct) : null;
        var queue = new EmergencyQueue();
        DateTime? cutoff = null;
        long version = 0;
        List<DateTime> alerts = [];
        Dictionary<string, PatientEvent> waiting = [];
        List<QueueAlert> deadlines = [];
        await foreach (var row in Set<JournalRow>().AsNoTracking().OrderBy(e => e.Id)
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            version = row.Id;
            if (row.Rejection != null) continue;
            var item = JsonSerializer.Deserialize<PatientEvent>(row.Payload)!;
            Apply(queue, item, ct);
            if (item.Tipo == "triage") waiting[item.PacienteId] = item;
            if (item.Tipo == "inicio_atencion" && waiting.Remove(item.PacienteId, out var triage))
                deadlines.AddRange(EmergencyQueue.Deadlines(triage).Where(a => a.FechaHora < item.FechaHora));
            cutoff = item.FechaHora;
            alerts.AddRange(JsonSerializer.Deserialize<DateTime[]>(row.Alerts)!);
        }
        var boxes = await Set<BoxRequest>().AsNoTracking().ToListAsync(ct);
        var state = new State(Math.Max(version, boxes.Select(x => x.Version).DefaultIfEmpty().Max()), cutoff, queue, alerts);
        foreach (var (patient, triage) in waiting) state.Episodes[patient] = triage.EventId;
        foreach (var box in boxes)
        {
            state.Boxes[box.Episode] = box;
            if (box.FailedAt is long ticks)
                deadlines.Add(new("pendiente_box", new DateTime(ticks), box.Patient));
        }
        state.Deadlines.AddRange(deadlines);
        state.Deadlines.AddRange(waiting.Values.SelectMany(EmergencyQueue.Deadlines));
        return state;
    }

    private static EventResult Apply(EmergencyQueue queue, PatientEvent item, CancellationToken ct)
    {
        queue.AdvanceSaturation(item.FechaHora.Ticks - 1, ct);
        var result = queue.Apply(item);
        if (result == EventResult.Accepted) queue.EvaluateSaturation(item.FechaHora);
        return result;
    }

    public async Task<(Decision Outcome, bool Duplicate)> AppendAsync(PatientEvent item, CancellationToken ct)
    {
        await using var tx = await Database.BeginTransactionAsync(ct);
        // Serialize decisions for the global queue, including the first insert.
        await LockQueue(ct);
        var prior = await Set<JournalRow>().SingleOrDefaultAsync(e => e.EventId == item.EventId, ct);
        if (prior != null) return (Result(prior), true);

        var state = await ReadAsync(ct);
        BoxRequest? assigned = null;
        if (item.Tipo == "inicio_atencion" && state.Episodes.TryGetValue(item.PacienteId, out var episode))
            state.Boxes.TryGetValue(episode, out assigned);
        var previous = state.Queue.Saturation.Count;
        string? reason = item.FechaHora < state.Corte ? "Evento anterior al último evento aceptado."
            : assigned?.Box is string expected && expected != item.Box ? "Box distinto de la reserva confirmada."
            : Apply(state.Queue, item, ct) == EventResult.Accepted ? null
            : "Transición incompatible con el estado de la visita.";
        var row = new JournalRow
        {
            EventId = item.EventId,
            Payload = JsonSerializer.Serialize(item),
            Rejection = reason,
            Alerts = reason == null ? JsonSerializer.Serialize(state.Queue.Saturation.Skip(previous)) : "[]"
        };
        Add(row);
        await SaveChangesAsync(ct);
        if (reason == null)
        {
            if (assigned != null)
            {
                var tracked = await Set<BoxRequest>().SingleAsync(x => x.Id == assigned.Id, ct);
                tracked.Status = "finalizado";
                tracked.Box = item.Box;
            }
            Notify("QueueUpdated", row.Id);
            await SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return (Result(row), false);
    }
}

