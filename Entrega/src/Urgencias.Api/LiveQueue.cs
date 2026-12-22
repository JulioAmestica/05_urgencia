using Microsoft.EntityFrameworkCore;
using Urgencias.Domain;
using Urgencias.Infrastructure;

namespace Urgencias.Api;

public sealed class LiveQueue(TimeProvider clock, ILogger<LiveQueue> logger) : BackgroundService
{
    public sealed record View(long Version, DateTime? Corte, QueueEntry[] Pacientes, QueueAlert[] Alerts);

    private static readonly TimeZoneInfo Santiago = TimeZoneInfo.FindSystemTimeZoneById("America/Santiago");
    private readonly SemaphoreSlim gate = new(1);
    private readonly SemaphoreSlim wake = new(0, 1);
    private DbContextOptions<EventJournal>? options;
    internal DbContextOptions<EventJournal>? Options => options;
    internal DateTime LocalNow => TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Santiago).DateTime;
    private EventJournal.State? state;
    private long generation;
    private long loaded = -1;
    private DateTime? advanced;
    private long lastRefresh;
    private View? current;
    public View? Current => Volatile.Read(ref current);

    internal void Configure(DbContextOptions<EventJournal> configuration) => options = configuration;

    internal void Invalidate()
    {
        Interlocked.Increment(ref generation);
        try { wake.Release(); }
        catch (SemaphoreFullException) { /* A refresh is already queued. */ }
    }

    internal async Task<View> ReadAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var revision = Interlocked.Read(ref generation);
            var now = LocalNow;
            if (state == null || loaded != revision || now < advanced ||
                clock.GetElapsedTime(lastRefresh) >= TimeSpan.FromMinutes(1))
            {
                await using var db = new EventJournal(options!);
                state = await db.ReadAsync(ct);
                loaded = revision;
                lastRefresh = clock.GetTimestamp();
            }
            advanced = now;
            DateTime? cutoff = state.Corte is DateTime last && now > last ? now : state.Corte;
            var at = cutoff ?? default;
            state.Queue.AdvanceSaturation(at.Ticks, ct);
            var saturation = state.Alerts.Concat(state.Queue.Saturation.Skip(state.Alerts.Count));
            var alerts = state.Deadlines.Where(a => a.FechaHora <= at)
                .Concat(saturation.Select(t => new QueueAlert("saturacion", t)))
                .OrderByDescending(a => a.FechaHora).ToArray();
            var added = alerts.Except(current?.Alerts ?? []).ToArray();
            if (added.Length > 0)
            {
                await using var db = new EventJournal(options!);
                await db.RecordAlertsAsync(added, state.Version, ct);
            }
            var view = new View(state.Version, cutoff, state.Snapshot(at), alerts);
            Volatile.Write(ref current, view);
            return view;
        }
        finally { gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options == null) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReadAsync(stoppingToken);
                await wake.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogError(error, "No se pudo actualizar la cola de urgencias.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
