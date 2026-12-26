namespace Warden.Domain.StateMachine;

public sealed record FallbackRecovered(string Message) : PairAlert(Message);
