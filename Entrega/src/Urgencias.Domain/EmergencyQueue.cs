namespace Urgencias.Domain;

public sealed record PatientEvent(string EventId, string PacienteId, string Tipo, DateTime FechaHora,
    int? Categoria = null, string? Box = null);

public sealed record QueueEntry(string PacienteId, DateTime Triage, int CategoriaOriginal,
    int CategoriaEfectiva, int EsperaMinutos, bool ObjetivoExcedido, bool Escalada, string? Motivo,
    string EstadoBox)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Box { get; init; }
}

public enum EventResult { Accepted, Duplicate, Rejected }

public sealed class EmergencyQueue
{
    private sealed class Visit
    {
        public DateTime? Triage { get; set; }
        public int Category { get; set; }
        public string? Box { get; set; }
        public bool CountsAsC3 { get; set; }
    }

    private static readonly int[] Targets = [0, 0, 10, 60, 120, 240];
    private readonly Dictionary<string, Visit> active = [];
    private readonly HashSet<string> seen = [];
    private readonly List<DateTime> saturation = [];
    private readonly PriorityQueue<Visit, long> categoryChanges = new();
    private int waitingC3;
    public IReadOnlyList<DateTime> Saturation => saturation;

    public static IEnumerable<QueueAlert> Deadlines(PatientEvent triage)
    {
        var category = triage.Categoria!.Value;
        var target = TimeSpan.FromMinutes(Targets[category]).Ticks;
        var start = triage.FechaHora.Ticks;
        if (start + target < DateTime.MaxValue.Ticks)
            yield return new("demora", new DateTime(start + target + 1), triage.PacienteId, category);
        if (category >= 3 && start + 2 * target < DateTime.MaxValue.Ticks)
            yield return new("escalamiento", new DateTime(start + 2 * target + 1),
                triage.PacienteId, category, category - 1);
    }

    public EventResult Apply(PatientEvent input)
    {
        if (!seen.Add(input.EventId))
            return EventResult.Duplicate;

        active.TryGetValue(input.PacienteId, out var visit);
        switch (input.Tipo)
        {
            case "llegada" when visit is null:
                active.Add(input.PacienteId, new Visit());
                break;
            case "triage" when visit is { Triage: null } && input.Categoria is >= 1 and <= 5:
                visit.Triage = input.FechaHora;
                visit.Category = input.Categoria.Value;
                if (visit.Category is 3 or 4)
                {
                    SetC3(visit, visit.Category == 3);
                    var threshold = TimeSpan.FromMinutes(2 * Targets[visit.Category]);
                    categoryChanges.Enqueue(visit, input.FechaHora.Ticks + threshold.Ticks);
                }
                break;
            case "inicio_atencion" when visit is { Triage: not null, Box: null }
                && !string.IsNullOrWhiteSpace(input.Box):
                visit.Box = input.Box;
                SetC3(visit, false);
                break;
            case "alta" or "hospitalizacion" when visit?.Box is not null:
                active.Remove(input.PacienteId);
                break;
            default:
                return EventResult.Rejected;
        }
        return EventResult.Accepted;
    }

    private void SetC3(Visit visit, bool included)
    {
        if (visit.CountsAsC3 == included)
            return;
        visit.CountsAsC3 = included;
        waitingC3 += included ? 1 : -1;
    }

    // Advance only to instants that can change saturation, including quiet periods.
    public void AdvanceSaturation(long throughTicks, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var next = categoryChanges.TryPeek(out _, out var threshold)
                ? threshold + 1 : long.MaxValue;
            if (waitingC3 >= 5 && saturation.Count > 0)
                next = Math.Min(next, saturation[^1].Ticks + TimeSpan.TicksPerHour);
            if (next > throughTicks)
                return;
            EvaluateSaturation(new DateTime(next));
        }
    }

    // Replay advances chronologically. Only C3 and C4 can change the C3 count.
    public void EvaluateSaturation(DateTime now)
    {
        while (categoryChanges.TryPeek(out var visit, out var threshold) && threshold < now.Ticks)
        {
            categoryChanges.Dequeue();
            if (visit.Box is null)
                SetC3(visit, visit.Category == 4);
        }
        if (saturation.Count > 0 && now - saturation[^1] < TimeSpan.FromHours(1))
            return;
        if (waitingC3 >= 5)
            saturation.Add(now);
    }

    public QueueEntry[] Snapshot(DateTime now) => Waiting(now)
        .OrderBy(p => p.CategoriaEfectiva)
        .ThenBy(p => p.Triage)
        .ThenBy(p => p.PacienteId, StringComparer.Ordinal)
        .ToArray();

    private IEnumerable<QueueEntry> Waiting(DateTime now)
    {
        foreach (var (id, visit) in active)
        {
            if (visit.Triage is not DateTime start || visit.Box is not null)
                continue;
            var category = visit.Category;
            var elapsed = now - start;
            var minutes = (int)(elapsed.Ticks / TimeSpan.TicksPerMinute);
            var target = Targets[category];
            var escalated = category >= 3 && elapsed > TimeSpan.FromMinutes(2 * target);
            var effective = escalated ? category - 1 : category;
            string? reason = null;
            if (escalated)
            {
                var duration = elapsed.Ticks % TimeSpan.TicksPerMinute == 0
                    ? $"{minutes} min" : elapsed.ToString("c");
                reason = $"escalada de C{category} a C{effective}: espera {duration} > 2 x {target} min";
            }
            yield return new(id, start, category, effective, minutes, elapsed > TimeSpan.FromMinutes(target),
                escalated, reason, "sin_asignar");
        }
    }
}

public sealed record QueueAlert(string Tipo, DateTime FechaHora, string? PacienteId = null,
    int? CategoriaOriginal = null, int? CategoriaEfectiva = null);
