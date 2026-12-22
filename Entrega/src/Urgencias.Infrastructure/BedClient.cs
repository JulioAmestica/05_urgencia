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

    public static async Task<Assignment> AssignAsync(HttpClient http, QueueEntry patient, CancellationToken cancellation,
        string? key = null, Action<string>? record = null)
    {
        var request = new { paciente_id = patient.PacienteId, clave = key ?? $"{patient.PacienteId}:{patient.Triage.Ticks}" };
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                using var result = await http.PostAsJsonAsync("/asignar", request, cancellation);
                if (result.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    record?.Invoke("503");
                    continue;
                }
                if (!result.IsSuccessStatusCode)
                {
                    record?.Invoke("error");
                    return new(null, attempt);
                }
                var body = await result.Content.ReadFromJsonAsync<Response>(cancellation);
                if (body?.Patient == patient.PacienteId && !string.IsNullOrWhiteSpace(body.Box))
                {
                    record?.Invoke("ok");
                    return new(body.Box, attempt);
                }
                record?.Invoke("invalid");
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                record?.Invoke("timeout");
            }
            catch (HttpRequestException)
            {
                record?.Invoke("transport");
            }
            catch (JsonException)
            {
                record?.Invoke("invalid");
            }
        }
        return new(null, 3);
    }
}
