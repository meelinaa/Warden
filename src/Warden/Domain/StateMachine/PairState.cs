namespace Warden.Domain.StateMachine;

/// <summary>
/// Represents the current state of a monitor pair within the state machine. 
/// This tracks the lifecycle from startup to failure and recovery.
/// </summary>
public enum PairState
{
    Startup,
    Healthy,
    Degraded,
    ManuallyStopped,
    MainDown,
    FallbackActive,
    Recovering,
}
