using Warden.Domain.StateMachine;

namespace Warden.Application.Storage;

/// <summary>
/// A change of a pair's state.
/// </summary>
/// <param name="Pair">The name of the pair.</param>
public sealed record HistoryEntry(string Pair, DateTimeOffset Time, PairState From, PairState To, string Reason);
