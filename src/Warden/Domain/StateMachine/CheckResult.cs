namespace Warden.Domain.StateMachine;

/// <summary>
/// What a health check means for the pair.
/// </summary>
internal enum CheckResult
{
    Success,
    Failure,

    /// <summary>
    /// The target is changing its status, for example while starting. This says nothing about its health yet.
    /// </summary>
    Pending,
}
