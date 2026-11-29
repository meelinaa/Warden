namespace Warden.Domain.StateMachine;

/// <summary>
/// Counts how many checks in a row had the same result.
/// </summary>
internal sealed class CheckStreak
{
    public int Failures { get; private set; }
    public int Successes { get; private set; }

    public void AddFailure()
    {
        Failures++;
        Successes = 0;
    }

    public void AddSuccess()
    {
        Successes++;
        Failures = 0;
    }

    public void Reset()
    {
        Failures = 0;
        Successes = 0;
    }
}
