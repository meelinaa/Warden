namespace Warden.Domain.StateMachine;

/// <summary>
/// The maintenance has begun, has ended or is still active.
/// </summary>
public sealed record MaintenanceChanged(string Message) : PairAlert(Message);
