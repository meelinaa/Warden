namespace Warden.Domain.StateMachine;

public sealed record RecoveryFailed(string Message) : PairAlert(Message);
