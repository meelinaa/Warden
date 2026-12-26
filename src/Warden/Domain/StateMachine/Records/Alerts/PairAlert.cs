namespace Warden.Domain.StateMachine;

/// <summary>
/// Something that the admin has to know.
/// </summary>
public closed record PairAlert(string Message) : PairEvent(Message);
