using System.Collections.Concurrent;
using Warden.Domain.StateMachine;

namespace Warden.Application.Monitoring;

/// <summary>
/// Central instance for managing all active PairStateMachines.
/// Serves as a bridge between the background worker and the API controllers.
/// </summary>
public class PairManager
{
    /// <summary>
    /// Pair names are unique regardless of upper and lower case, so the API finds a pair with any spelling.
    /// </summary>
    private readonly ConcurrentDictionary<string, PairStateMachine> _machines = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Registers a new StateMachine for a monitor pair.
    /// </summary>
    public void Register(string pairName, PairStateMachine stateMachine)
    {
        _machines.AddOrUpdate(pairName, stateMachine, (_, _) => stateMachine);
    }

    /// <summary>
    /// Removes the StateMachine of a pair that is no longer monitored.
    /// </summary>
    public void Remove(string pairName)
    {
        _machines.TryRemove(pairName, out _);
    }

    /// <summary>
    /// Returns all currently registered StateMachines.
    /// </summary>
    public IEnumerable<PairStateMachine> GetAll()
    {
        return _machines.Values;
    }

    /// <summary>
    /// Returns a specific StateMachine by name.
    /// </summary>
    public PairStateMachine? Get(string pairName)
    {
        return _machines.TryGetValue(pairName, out PairStateMachine? machine) ? machine : null;
    }
}
