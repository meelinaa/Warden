namespace Warden.Domain.StateMachine;

public sealed record MainServiceCrashed(string Message) : PairAlert(Message);
