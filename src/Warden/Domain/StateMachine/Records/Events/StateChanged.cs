namespace Warden.Domain.StateMachine;

/// <summary>
/// The pair is in another state now.
/// </summary>
public sealed record StateChanged(PairState From, PairState To, DateTimeOffset Time, string Reason)
    : PairEvent($"The state has changed from {From} to {To}. {Reason}");
