using System.Text.Json;
using System.Text.Json.Serialization;

namespace Urgencias.CamasSimulator;

internal sealed record AssignmentRequest([property: JsonPropertyName("paciente_id")] string Patient, string Clave);
internal sealed record Reservation([property: JsonPropertyName("paciente_id")] string Patient, string Box);

internal sealed class BedRegistry(string? mode, string? storagePath)
{
    private readonly Dictionary<string, Reservation> reservations = Load(storagePath);
    private readonly Lock gate = new();
    private int failures;

    private static Dictionary<string, Reservation> Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return [];
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            using var input = File.OpenRead(path);
            return JsonSerializer.Deserialize<Dictionary<string, Reservation>>(input)
                ?? throw new InvalidDataException("Registro de reservas vacío.");
        }
        catch (FileNotFoundException) { return []; }
    }

    private void Persist()
    {
        if (string.IsNullOrWhiteSpace(storagePath)) return;
        var temporary = storagePath + ".tmp";
        using (var output = File.Create(temporary))
        {
            JsonSerializer.Serialize(output, reservations);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, storagePath, overwrite: true);
    }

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
            try { Persist(); }
            catch
            {
                reservations.Remove(request.Clave);
                throw;
            }
            return Results.Ok(reservation);
        }
    }
}
