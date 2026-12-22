using System.Globalization;
using Urgencias.Domain;

namespace Urgencias.Application;

public sealed record ReplayRequest(DateTime Corte, PatientEvent[] Eventos, bool SoloEventos = false)
{
    public bool IsValid() => Corte != default && Corte.Kind == DateTimeKind.Unspecified &&
        Eventos is not null && Eventos.All(e => e is not null && !string.IsNullOrWhiteSpace(e.EventId) &&
            !string.IsNullOrWhiteSpace(e.PacienteId) && !string.IsNullOrWhiteSpace(e.Tipo) &&
            e.FechaHora != default && e.FechaHora.Kind == DateTimeKind.Unspecified);
}
public sealed record ReplayResult(int EventosHastaElCorte, int DuplicadosIgnorados,
    List<string> Rechazados, QueueEntry[] Cola, string[] AlertasSaturacion);

public static class Replay
{
    private static int Phase(PatientEvent item) => item.Tipo switch
    {
        "llegada" => 0,
        "triage" => 1,
        "inicio_atencion" => 2,
        "alta" or "hospitalizacion" => 3,
        _ => 4
    };

    public static ReplayResult Run(ReplayRequest request, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var queue = new EmergencyQueue();
        var rejected = new List<string>();
        int count = 0, duplicates = 0;
        var ordered = request.Eventos.Where(e => e.FechaHora <= request.Corte)
            .OrderBy(e => e.FechaHora).ThenBy(Phase).ThenBy(e => e.EventId, StringComparer.Ordinal);
        foreach (var item in ordered)
        {
            cancellation.ThrowIfCancellationRequested();
            // An event at the exact deadline takes precedence over a reminder.
            if (!request.SoloEventos)
                queue.AdvanceSaturation(item.FechaHora.Ticks - 1, cancellation);
            count++;
            switch (queue.Apply(item))
            {
                case EventResult.Duplicate:
                    duplicates++;
                    break;
                case EventResult.Rejected:
                    rejected.Add(item.EventId);
                    break;
                case EventResult.Accepted:
                    queue.EvaluateSaturation(item.FechaHora);
                    break;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        if (!request.SoloEventos)
            queue.AdvanceSaturation(request.Corte.Ticks, cancellation);
        return new(count, duplicates, rejected, queue.Snapshot(request.Corte),
            queue.Saturation.Select(t => t.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture)).ToArray());
    }
}
