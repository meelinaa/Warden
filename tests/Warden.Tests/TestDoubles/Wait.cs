namespace Warden.Tests.TestDoubles;

/// <summary>
/// Waits for a condition instead of a fixed time. Tests continue as soon as it is met and fail clearly if it never is.
/// </summary>
public static class Wait
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task UntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Timeout);

        while (!condition())
        {
            if (cts.IsCancellationRequested)
                throw new TimeoutException($"The expected condition was not met within {Timeout.TotalSeconds} seconds.");

            await Task.Delay(10, CancellationToken.None);
        }
    }
}
