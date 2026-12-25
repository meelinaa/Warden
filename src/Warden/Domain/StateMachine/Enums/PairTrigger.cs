namespace Warden.Domain.StateMachine;

/// <summary>
/// Defines the triggers that cause state transitions in the monitor pair state machine. 
/// These events are fired based on health check results.
/// </summary>
public enum PairTrigger
{
    Initialized,
    HealthCheckFailed,
    DegradedThresholdReached,
    HealthCheckOk,
    RecoveryStarted,
    RecoveryConfirmed,
    RecoveryCancelled,
    MaintenanceStarted,
    MaintenanceEnded,
}
