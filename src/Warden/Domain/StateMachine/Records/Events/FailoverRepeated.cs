namespace Warden.Domain.StateMachine;

/// <summary>
/// After a restart of Warden, the failover of an earlier outage has been repeated. The admin already knows about this outage.
/// </summary>
public sealed record FailoverRepeated(string Message) : PairEvent(Message);
