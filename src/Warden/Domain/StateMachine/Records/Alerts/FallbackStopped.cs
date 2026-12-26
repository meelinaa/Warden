namespace Warden.Domain.StateMachine;

/// <summary>
/// The fallback is not running any more, although it was running next to a healthy main service.
/// </summary>
public sealed record FallbackStopped(string Message) : PairAlert(Message);
