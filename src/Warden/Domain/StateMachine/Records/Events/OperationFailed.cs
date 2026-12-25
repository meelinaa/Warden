namespace Warden.Domain.StateMachine;

/// <summary>
/// Something has not worked. Warden deals with it itself, so the admin does not have to know it at once.
/// </summary>
public sealed record OperationFailed(string Message) : PairEvent(Message);
