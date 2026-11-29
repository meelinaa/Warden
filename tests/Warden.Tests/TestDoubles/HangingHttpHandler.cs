namespace Warden.Tests.TestDoubles;

/// <summary>
/// HTTP handler that never answers. A request only ends when it is cancelled or times out.
/// </summary>
public sealed class HangingHttpHandler : HttpMessageHandler
{
    private readonly TaskCompletionSource _requestReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes as soon as the first request has arrived.
    /// </summary>
    public Task RequestReceived => _requestReceived.Task;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _requestReceived.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("Unreachable, the delay only ends by cancellation.");
    }
}
