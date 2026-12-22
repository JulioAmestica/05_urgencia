namespace Urgencias.CamasSimulator;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddHealthChecks();

        var app = builder.Build();
        app.MapHealthChecks("/health");
        var registry = new BedRegistry(app.Configuration["Simulation:Mode"], app.Configuration["Simulation:StoragePath"]);
        app.MapGet("/estado", registry.Snapshot);
        app.MapPost("/asignar", registry.AssignAsync);
        app.Run();
    }
}
