namespace Warden.Domain.StateMachine;

public sealed record FallbackNotStopped(string Message) : PairAlert(Message);
