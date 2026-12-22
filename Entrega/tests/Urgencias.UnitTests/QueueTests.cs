using Urgencias.Domain;
using Urgencias.Application;
using Xunit;

namespace Urgencias.UnitTests;

public class QueueTests
{
    private static readonly DateTime Start = new(2026, 12, 16, 7, 0, 0);

    [Theory]
    [InlineData(3, 61, "2026-12-16T07:00,2026-12-16T08:00")]
    [InlineData(4, 240, "")]
    [InlineData(4, 241, "2026-12-16T11:00")]
    public void ReplayAdvancesSaturationThroughSilentIntervals(int category, int minutes, string expected)
    {
        var events = Enumerable.Range(1, 5).SelectMany(i => new PatientEvent[]
        {
            new($"a{i}", $"p{i}", "llegada", Start),
            new($"t{i}", $"p{i}", "triage", Start, category)
        }).ToArray();
        var result = Replay.Run(new(Start.AddMinutes(minutes), events));
        Assert.Equal(expected, string.Join(",", result.AlertasSaturacion));
        Assert.Equal(5, result.Cola.Length);
    }

    [Fact]
    public void CancelledReplayStopsBeforeProcessing()
    {
        Assert.Throws<OperationCanceledException>(() =>
            Replay.Run(new(Start, []), new CancellationToken(canceled: true)));
    }

    [Fact]
    public void SaturationCountsOnlyWaitingPatientsAfterEscalation()
    {
        var queue = new EmergencyQueue();
        for (int i = 0; i < 6; i++)
        {
            queue.Apply(new($"a{i}", $"p{i}", "llegada", Start));
            queue.Apply(new($"t{i}", $"p{i}", "triage", Start, 4));
        }
        queue.Apply(new("care", "p0", "inicio_atencion", Start.AddHours(1), Box: "BOX-1"));
        var boundary = Start.AddHours(4);
        queue.EvaluateSaturation(boundary);
        Assert.Empty(queue.Saturation);
        queue.EvaluateSaturation(boundary.AddTicks(1));
        queue.Apply(new("care2", "p1", "inicio_atencion", boundary.AddMinutes(1), Box: "BOX-2"));
        queue.EvaluateSaturation(boundary.AddHours(2));
        Assert.Equal(boundary.AddTicks(1), Assert.Single(queue.Saturation));
    }

    [Fact]
    public void FractionalEscalationUsesExactDuration()
    {
        var queue = new EmergencyQueue();
        queue.Apply(new("a", "p", "llegada", Start));
        queue.Apply(new("t", "p", "triage", Start, 3));
        var row = Assert.Single(queue.Snapshot(Start.AddMinutes(120).AddSeconds(1)));
        Assert.Equal(2, row.CategoriaEfectiva);
        Assert.Equal("escalada de C3 a C2: espera 02:00:01 > 2 x 60 min", row.Motivo);
    }

    [Fact]
    public void RepeatedEventDoesNotReopenVisitOrChangeQueue()
    {
        var queue = new EmergencyQueue();
        var arrival = new PatientEvent("a", "p", "llegada", Start);
        Assert.Equal(EventResult.Accepted, queue.Apply(arrival));
        queue.Apply(new("t", "p", "triage", Start, 3));
        var before = queue.Snapshot(Start);
        Assert.Equal(EventResult.Duplicate, queue.Apply(arrival));
        Assert.Equal(before, queue.Snapshot(Start));
        Assert.Equal(EventResult.Rejected, queue.Apply(arrival with { EventId = "b" }));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 10)]
    [InlineData(3, 60)]
    [InlineData(4, 120)]
    [InlineData(5, 240)]
    public void TargetIsStrictAndEscalationIsLimited(int category, int minutes)
    {
        var queue = new EmergencyQueue();
        queue.Apply(new("a", "p", "llegada", Start));
        queue.Apply(new("t", "p", "triage", Start, category));
        var deadline = Start.AddMinutes(minutes);
        Assert.False(Assert.Single(queue.Snapshot(deadline)).ObjetivoExcedido);
        Assert.True(Assert.Single(queue.Snapshot(deadline.AddTicks(1))).ObjetivoExcedido);
        Assert.Equal(category, Assert.Single(queue.Snapshot(Start.AddMinutes(2 * minutes))).CategoriaEfectiva);
        Assert.Equal(category >= 3 ? category - 1 : category,
            Assert.Single(queue.Snapshot(Start.AddDays(2))).CategoriaEfectiva);
    }
}
