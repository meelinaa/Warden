using Warden.Domain.StateMachine;

namespace Warden.Api.Dashboard;

/// <summary>
/// How the dashboard shows a state of a pair.
/// </summary>
/// <param name="CssClass">Gives every state its own color.</param>
/// <param name="Description">What the state means, in the words of the README.</param>
public sealed record StateInfo(PairState State, string CssClass, string Description)
{
    /// <summary>
    /// All states in the order in which a pair usually goes through them.
    /// </summary>
    public static readonly IReadOnlyList<StateInfo> All =
    [
        new(PairState.Startup, "startup", "Warden has just been started, or a maintenance has ended. There is no result of a check yet."),
        new(PairState.Healthy, "healthy", "The main service does the work. The fallback is stopped."),
        new(PairState.Degraded, "degraded", "Checks have failed, but not enough in a row. Nothing has been switched yet."),
        new(PairState.FallbackActive, "fallback", "Warden has stopped the main service and started the fallback."),
        new(PairState.MainDown, "down", "The main service has failed, and there is no fallback that replaces it."),
        new(PairState.Recovering, "recovering", "The main service runs again, but has to prove that it is stable. Until then, the fallback keeps running."),
        new(PairState.Maintenance, "maintenance", "Warden only checks both services, but neither starts nor stops them.")
    ];

    private static readonly Dictionary<PairState, StateInfo> ByState = All.ToDictionary(info => info.State);

    public static StateInfo Get(PairState state) => ByState[state];
}
