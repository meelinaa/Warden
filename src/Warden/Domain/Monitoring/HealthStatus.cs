namespace Warden.Domain.Monitoring;

/// <summary>
/// Represents the current health status of a monitored target. 
/// This allows the state machine to determine if a target is functioning correctly or has failed.
/// </summary>
public enum HealthStatus
{
    Stopped,
    StartPending,
    StopPending,
    Running,
    ContinuePending,
    PausePending,
    Paused,
    Crashed,
}
