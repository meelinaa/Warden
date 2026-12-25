namespace Warden.Domain.StateMachine;

public sealed record MainServiceRecovered(string Message) : PairAlert(Message);
