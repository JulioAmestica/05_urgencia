using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Urgencias.Domain;

namespace Urgencias.Infrastructure;

public sealed record Assignment(string? Box, int Intentos);

public static class BedClient
{
    private sealed record Response([property: JsonPropertyName("paciente_id")] string Patient, string Box);

    public static async Task<Assignment> AssignAsync(HttpClient http, QueueEntry patient, CancellationToken cancellation)
    {
        var request = new { paciente_id = patient.PacienteId, clave = $"{patient.PacienteId}:{patient.Triage.Ticks}" };
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                using var result = await http.PostAsJsonAsync("/asignar", request, cancellation);
                if (result.StatusCode == HttpStatusCode.ServiceUnavailable)
                    continue;
                if (!result.IsSuccessStatusCode)
                    return new(null, attempt);
                var body = await result.Content.ReadFromJsonAsync<Response>(cancellation);
                if (body?.Patient == patient.PacienteId && !string.IsNullOrWhiteSpace(body.Box))
                    return new(body.Box, attempt);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                // A timeout can hide a successful assignment. Keep the original key.
            }
            catch (HttpRequestException)
            {
                // The next attempt uses the same request after a transport failure.
            }
            catch (JsonException)
            {
                // The reservation may already exist even when the response was truncated.
            }
        }
        return new(null, 3);
    }
}
