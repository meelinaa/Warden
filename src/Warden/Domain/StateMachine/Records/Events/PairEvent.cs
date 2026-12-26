namespace Warden.Domain.StateMachine;

/// <summary>
/// Something that has happened to a pair. This class is closed, so the compiler knows all kinds of events
/// and warns about every switch expression that forgets one of them.
/// </summary>
/// <param name="Message">Describes the event, for example for the log.</param>
public closed record PairEvent(string Message);
