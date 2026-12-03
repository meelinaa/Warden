namespace Warden.Domain.StateMachine;

/// <summary>
/// Something that has happened to a pair. This class is closed, so the compiler knows all kinds of events
/// and warns about every switch expression that forgets one of them.
/// </summary>
/// <param name="Message">Describes the event, for example for the log.</param>
public closed record PairEvent(string Message);

/// <summary>
/// The pair is in another state now.
/// </summary>
public sealed record StateChanged(PairState From, PairState To, DateTimeOffset Time, string Reason)
    : PairEvent($"The state has changed from {From} to {To}. {Reason}");

/// <summary>
/// After a restart of Warden, the failover of an earlier outage has been repeated. The admin already knows about this outage.
/// </summary>
public sealed record FailoverRepeated(string Message) : PairEvent(Message);

/// <summary>
/// Something has not worked. Warden deals with it itself, so the admin does not have to know it at once.
/// </summary>
public sealed record OperationFailed(string Message) : PairEvent(Message);

/// <summary>
/// Something that the admin has to know.
/// </summary>
public closed record PairAlert(string Message) : PairEvent(Message);

public sealed record MainServiceCrashed(string Message) : PairAlert(Message);

public sealed record MainServiceRecovered(string Message) : PairAlert(Message);

public sealed record RecoveryFailed(string Message) : PairAlert(Message);

public sealed record FallbackFailed(string Message) : PairAlert(Message);

public sealed record FallbackRecovered(string Message) : PairAlert(Message);

/// <summary>
/// The fallback is not running any more, although it was running next to a healthy main service.
/// </summary>
public sealed record FallbackStopped(string Message) : PairAlert(Message);

public sealed record FallbackNotStopped(string Message) : PairAlert(Message);

/// <summary>
/// The maintenance has begun, has ended or is still active.
/// </summary>
public sealed record MaintenanceChanged(string Message) : PairAlert(Message);
