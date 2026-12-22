using System.Text.Json.Serialization;

namespace Urgencias.CamasSimulator;

internal sealed record AssignmentRequest([property: JsonPropertyName("paciente_id")] string Patient, string Clave);
internal sealed record Reservation([property: JsonPropertyName("paciente_id")] string Patient, string Box);

internal sealed class BedRegistry(string? mode)
{
    private readonly Dictionary<string, Reservation> reservations = [];
    private readonly Lock gate = new();
    private int failures;

    public Reservation[] Snapshot()
    {
        lock (gate)
            return reservations.Values.ToArray();
    }

    public async Task<IResult> AssignAsync(AssignmentRequest request, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(request.Patient) || string.IsNullOrWhiteSpace(request.Clave))
            return Results.BadRequest();

        var random = mode is not ("success" or "recover" or "unavailable");
        if (random)
            await Task.Delay(Random.Shared.Next(6001), cancellation);

        lock (gate)
        {
            if (reservations.TryGetValue(request.Clave, out var existing))
                return existing.Patient == request.Patient ? Results.Ok(existing) : Results.Conflict();

            if (mode == "unavailable" || (mode == "recover" && failures++ < 2) ||
                (random && Random.Shared.Next(5) == 0))
                return Results.StatusCode(503);

            var reservation = new Reservation(request.Patient, $"BOX-{reservations.Count + 1}");
            reservations.Add(request.Clave, reservation);
            return Results.Ok(reservation);
        }
    }
}
