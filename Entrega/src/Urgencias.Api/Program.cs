using System.Text.Json;
using Urgencias.Application;
using Urgencias.Infrastructure;

namespace Urgencias.Api;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddHealthChecks();
        builder.Services.AddSignalR();
        builder.Services.AddHostedService<OperationsWorker>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<LiveQueue>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<LiveQueue>());
        builder.Services.AddHttpClient("Camas", http =>
        {
            http.BaseAddress = new Uri(builder.Configuration["Camas:Url"] ?? "http://localhost:5081");
            http.Timeout = TimeSpan.FromSeconds(3);
        });
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

        var app = builder.Build();
        app.MapJournal();
        app.MapHealthChecks("/health");
        var batches = app.MapGroup("/api/v1");
        batches.AddEndpointFilter((context, next) =>
        {
            var request = context.GetArgument<ReplayRequest>(0);
            if (request.Eventos is { Length: > 10_000 })
                return ValueTask.FromResult<object?>(Results.Problem(
                    "El lote admite hasta 10.000 eventos.", statusCode: StatusCodes.Status413PayloadTooLarge));
            return next(context);
        });
        batches.MapPost("/replay", (ReplayRequest request, CancellationToken cancellation) =>
        {
            if (!request.IsValid())
                return Results.BadRequest("Se requieren corte y eventos con identificadores, tipo y fecha.");
            return Results.Ok(Replay.Run(request, cancellation));
        });
        batches.MapPost("/simulations/assign-next", async (ReplayRequest request,
            IHttpClientFactory clients, CancellationToken cancellation) =>
        {
            if (!request.IsValid())
                return Results.BadRequest("Se requieren eventos y corte en hora local sin zona.");
            var queue = Replay.Run(request, cancellation).Cola;
            if (queue.Length == 0)
                return Results.NoContent();
            using var http = clients.CreateClient("Camas");
            var assignment = await BedClient.AssignAsync(http, queue[0], cancellation);
            queue[0] = queue[0] with { EstadoBox = assignment.Box is null ? "pendiente" : "asignado" };
            return Results.Ok(new { cola = queue, assignment.Box, assignment.Intentos,
                alerta = assignment.Box is null ? "Pendiente de box" : null });
        });
        app.Run();
    }
}
