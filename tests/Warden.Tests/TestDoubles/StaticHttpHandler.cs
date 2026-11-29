using System.Net;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Answers every request with the same status code.
/// </summary>
public sealed class StaticHttpHandler(HttpStatusCode statusCode) : HttpMessageHandler
{
    public HttpStatusCode StatusCode { get; set; } = statusCode;

    public HttpContent? Content { get; init; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(new HttpResponseMessage(StatusCode) { Content = Content });
}
