using Bunit;
using Warden.Api.Dashboard;
using Warden.Api.Dashboard.Pages;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Api.Dashboard;

/// <summary>
/// Tests the sketch of the states on the overview. It is drawn by hand, so these tests compare it with the state machine.
/// </summary>
public class StateDiagramTests : DashboardTests
{
    /// <summary>
    /// All changes that the state machine allows. A pair without a fallback goes to MainDown instead of FallbackActive.
    /// </summary>
    private static IEnumerable<(PairState From, PairState To)> GetAllowedChanges(bool hasFallback)
    {
        IMonitorTarget fallback = hasFallback ? new FakeMonitorTarget(HealthStatus.Stopped) : new NoOpMonitor();
        var machine = new PairStateMachine("Shop", new FakeMonitorTarget(HealthStatus.Running), fallback);
        return machine.GetInfo().States.SelectMany(state => state.FixedTransitions.Select(change =>
            ((PairState)state.UnderlyingState, (PairState)change.DestinationState.UnderlyingState)));
    }

    private static PairState[] Parse(string? states) => [.. states!.Split(' ').Select(Enum.Parse<PairState>)];

    // [C]ROSS-CHECK: Every arrow is a change that the state machine allows, and every change that it allows has an arrow.
    // A new state or a new change therefore fails this test until the sketch shows it.
    [Fact]
    public void Arrows_AreExactlyTheChangesOfTheStateMachine()
    {
        // Arrange
        string[] allowed = [.. GetAllowedChanges(hasFallback: true).Concat(GetAllowedChanges(hasFallback: false))
            .Select(change => $"{change.From} -> {change.To}").Distinct().Order()];

        // Act
        var diagram = Render<StateDiagram>();

        // Assert
        string[] drawn = [.. diagram.FindAll("path.sd-arrow")
            .SelectMany(arrow => Parse(arrow.GetAttribute("data-from")).SelectMany(from => Parse(arrow.GetAttribute("data-to")).Select(to => $"{from} -> {to}")))
            .Distinct().Order()];
        Assert.Equal(allowed, drawn);
        Assert.Equal(18, drawn.Length); // 14 changes with a fallback and 4 more with MainDown, so the comparison cannot pass with nothing
    }

    // [R]IGHT: Every state has exactly one box. FallbackActive and MainDown share one, because a pair only has one of them.
    [Fact]
    public void Boxes_ShowEveryStateOnce()
    {
        // Act
        var diagram = Render<StateDiagram>();

        // Assert
        PairState[] shown = [.. diagram.FindAll("g.sd-box").SelectMany(box => Parse(box.GetAttribute("data-states")))];
        Assert.Equal(Enum.GetValues<PairState>().Order(), shown.Order());
        Assert.Equal(["Startup", "Healthy", "Degraded", "FallbackActive", "Recovering", "Maintenance"], diagram.FindAll(".sd-name").Select(name => name.TextContent));
    }

    // [R]IGHT: The arrows name the default thresholds, and screen readers get the same as a text
    [Fact]
    public void Diagram_UsesDefaultThresholds_AndCanBeRead()
    {
        // Act
        var diagram = Render<StateDiagram>();

        // Assert
        string[] labels = [.. diagram.FindAll(".sd-label").Select(label => label.TextContent)];
        Assert.Contains($"{PairPolicy.Default.FailureThreshold} failures", labels);
        Assert.Contains($"{PairPolicy.Default.RecoveryThreshold} successes in a row", labels);
        var svg = diagram.Find("svg");
        Assert.Equal(("img", "When a pair changes its state"), (svg.GetAttribute("role"), diagram.Find("#" + svg.GetAttribute("aria-labelledby")).TextContent));
        Assert.Contains($"After {PairPolicy.Default.FailureThreshold} failures in a row, Warden stops the main service", diagram.Find("#" + svg.GetAttribute("aria-describedby")).TextContent);
    }

    // [R]IGHT: The explanation of the states on the overview contains the sketch
    [Fact]
    public async Task Overview_ShowsDiagram_WithTheStates()
    {
        // Arrange
        await UsePairsAsync(TestPairs.Ping("Shop"));

        // Act
        var overview = Render<Overview>();

        // Assert
        Assert.Single(overview.FindAll("details.legend figure.state-diagram svg"));
    }
}
