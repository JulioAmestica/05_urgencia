using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Urgencias.Infrastructure;

namespace Urgencias.Api;

public sealed class UrgenciasHub : Hub { }

internal sealed class OperationsWorker(LiveQueue live, TimeProvider clock, IHttpClientFactory clients,
    IHubContext<UrgenciasHub> hub, ILogger<OperationsWorker> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        live.Options == null ? Task.CompletedTask : Task.WhenAll(
            RunAsync(ReserveAsync, stoppingToken), RunAsync(PublishAsync, stoppingToken));

    private async Task RunAsync(Func<EventJournal, CancellationToken, Task<bool>> action, CancellationToken ct)
    {
        var backoff = 1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool more;
                await using (var db = new EventJournal(live.Options!))
                    more = await action(db, ct);
                backoff = 1;
                if (!more) await Task.Delay(500, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                log.LogError(error, "Falló el proceso {Process}. Se reintentará.", action.Method.Name);
                await Task.Delay(TimeSpan.FromSeconds(backoff), ct);
                backoff = Math.Min(30, backoff * 2);
            }
        }
    }

    // Only the sequential reservation loop owns the circuit and its recovery probe.
    private long blockedUntil;

    private async Task<bool> ReserveAsync(EventJournal db, CancellationToken ct)
    {
        var claim = await db.ClaimAsync(live.LocalNow, clock.GetUtcNow().UtcTicks, ct);
        if (claim == null) return false;
        var (id, patient) = claim.Value;
        if (clock.GetUtcNow().UtcTicks < blockedUntil)
        {
            await db.CompleteAsync(id, new Assignment(null, 0), [], live.LocalNow,
                clock.GetUtcNow().UtcTicks, ct);
            live.Invalidate();
            return true;
        }
        using var http = clients.CreateClient("Camas");
        List<string> attempts = [];
        var result = await BedClient.AssignAsync(http, patient, ct, id.ToString("N"), attempts.Add);
        blockedUntil = result.Box == null && result.Intentos == 3
            ? clock.GetUtcNow().AddSeconds(30).UtcTicks : 0;
        await db.CompleteAsync(id, result, attempts, live.LocalNow, clock.GetUtcNow().UtcTicks, ct);
        live.Invalidate();
        return true;
    }

    private async Task<bool> PublishAsync(EventJournal db, CancellationToken ct)
    {
        var batch = await db.Set<Notice>().Where(n => !n.Sent).OrderBy(n => n.Version)
            .ThenBy(n => n.Id).Take(32).ToListAsync(ct);
        foreach (var notice in batch)
        {
            // A committed message can become visible before the command returns to its caller.
            if (live.Current is not { } current || current.Version < notice.Version)
                live.Invalidate();
            await hub.Clients.All.SendAsync(notice.Kind, new
            {
                message_id = notice.Id, version = notice.Version, recursos = new[] { "queue", "alerts" }
            }, ct);
            notice.Sent = true;
            await db.SaveChangesAsync(ct);
        }
        return batch.Count == 32;
    }
}
