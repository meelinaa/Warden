using System.Collections.Concurrent;
using Warden.Domain.StateMachine;

namespace Warden.Application.Monitoring;

/// <summary>
/// Central instance for managing all active PairStateMachines.
/// Serves as a bridge between the background worker and the API controllers.
/// </summary>
public class PairManager
{
    private readonly ConcurrentDictionary<string, PairStateMachine> _machines = new();

    /// <summary>
    /// Registers a new StateMachine for a monitor pair.
    /// </summary>
    public void Register(string pairName, PairStateMachine stateMachine)
    {
        _machines.AddOrUpdate(pairName, stateMachine, (_, _) => stateMachine);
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
