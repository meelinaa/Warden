namespace Warden.Tests.TestDoubles;

/// <summary>
/// HTTP handler that never answers. A request only ends when it is cancelled or times out.
/// </summary>
public sealed class HangingHttpHandler : HttpMessageHandler
{
    private readonly TaskCompletionSource _requestReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationToken _cancellationToken;

    /// <summary>
    /// True as soon as the request has been cancelled.
    /// </summary>
    public bool IsCancelled => _cancellationToken.IsCancellationRequested;

    /// <summary>
    /// Waits until the first request has arrived. Without a request, the test fails instead of waiting forever.
    /// </summary>
    public Task WaitForRequestAsync() => _requestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        _requestReceived.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("Unreachable, the delay only ends by cancellation.");
    }
}
