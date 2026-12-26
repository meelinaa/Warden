namespace Warden.Domain.StateMachine;

public sealed record FallbackFailed(string Message) : PairAlert(Message);
